using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AdminToys;
using MEC;
using Mirror;
using ProjectMER.Configs;
using ProjectMER.Features.Objects;
using ProjectMER.Features.Enums;
using ProjectMER.Features.Extensions;
using ProjectMER.Features.Serializable.Schematics;
using UnityEngine;

namespace ProjectMER.Features;

/// <summary>
/// ProjectMER-integrated MEROptimizer backend. Eligible schematic primitives become compact
/// client-side spawn records, large/excluded primitives remain always visible, and the rest are
/// grouped with MEROptimizer's proximity-cluster model. Unity/Mirror work remains on the main
/// thread; only immutable cluster coordinates are processed by worker tasks.
/// </summary>
public static class PrimitiveOptimizationManager
{
    private const int ConstructionFlushSize = 256;
    private const int NativeRestoreQuantum = 64;
    private const int FinalizationCommitChunkSize = 512;

    /// <summary>Low-overhead current primitive optimization counters.</summary>
    public readonly struct DiagnosticsSnapshot
    {
        public readonly int OptimizedPrimitives;
        public readonly int FallbackPrimitives;
        public readonly int PendingGroups;
        public readonly int PendingPrimitives;
        public readonly int CompletedGroups;
        public readonly int DeactivatedPrimitives;

        public DiagnosticsSnapshot(
            int optimizedPrimitives,
            int fallbackPrimitives,
            int pendingGroups,
            int pendingPrimitives,
            int completedGroups,
            int deactivatedPrimitives)
        {
            OptimizedPrimitives = optimizedPrimitives;
            FallbackPrimitives = fallbackPrimitives;
            PendingGroups = pendingGroups;
            PendingPrimitives = pendingPrimitives;
            CompletedGroups = completedGroups;
            DeactivatedPrimitives = deactivatedPrimitives;
        }
    }

    private sealed class OptimizedPrimitive
    {
        public SchematicObject Owner = null!;
        public PrimitiveObjectToy Primitive = null!;
        public ClientPrimitive Client = null!;
        public bool WasEnabled;
        public bool WasRendererEnabled;
        public bool WasColliderEnabled;
        public bool WasActiveSelf;
        public bool WasDeactivated;
    }

    private sealed class OwnerState
    {
        public int Generation;
        public readonly List<OptimizedPrimitive> Items = [];
    }

    private sealed class FinalizeWork
    {
        public SchematicObject Owner = null!;
        public int Generation;
        public List<PrimitiveObjectToy> Candidates = null!;
        public Matrix4x4 OwnerWorldToLocal;
        public bool AllowAlwaysVisible;
        public bool Invalidated;
        public int Index;
        public readonly List<OptimizedPrimitive> Optimized = [];
        public readonly List<ClusterInput> ClusterInputs = [];
    }

    private readonly struct ClusterInput
    {
        public readonly int Index;
        public readonly PackedVector3 WorldPosition;
        public readonly PackedVector3 OwnerLocalPosition;
        public readonly float HalfDiagonal;
        public readonly float SizePriority;
        public readonly bool IsCollidable;

        public ClusterInput(
            int index,
            PackedVector3 worldPosition,
            PackedVector3 ownerLocalPosition,
            float halfDiagonal,
            float sizePriority,
            bool isCollidable)
        {
            Index = index;
            WorldPosition = worldPosition;
            OwnerLocalPosition = ownerLocalPosition;
            HalfDiagonal = halfDiagonal;
            SizePriority = sizePriority;
            IsCollidable = isCollidable;
        }
    }

    // Worker-side value type. Keeping Unity vectors out of the worker lets cluster construction stay
    // independent from Unity/Mirror state and makes the ownership boundary explicit.
    private readonly struct PackedVector3
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public PackedVector3(Vector3 value)
        {
            X = value.x;
            Y = value.y;
            Z = value.z;
        }

        public PackedVector3(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public Vector3 ToUnity() => new(X, Y, Z);
    }

    private sealed class ClusterSpec
    {
        public int[] Indices = Array.Empty<int>();
        public PackedVector3 LocalCenter;
        public float Radius;
        public bool AlwaysVisible;
    }

    private sealed class ClusterPlan
    {
        public ClusterSpec[] Clusters = Array.Empty<ClusterSpec>();
    }

    private readonly struct ClusterSettings
    {
        public readonly float CellSize;
        public readonly int MaxPerCluster;
        public readonly float AlwaysVisibleSize;

        public ClusterSettings(float cellSize, int maxPerCluster, float alwaysVisibleSize)
        {
            CellSize = cellSize;
            MaxPerCluster = maxPerCluster;
            AlwaysVisibleSize = alwaysVisibleSize;
        }
    }

    private sealed class ClusterJob
    {
        public SchematicObject Owner = null!;
        public int Generation;
        public List<OptimizedPrimitive> Items = null!;
        public Task<ClusterPlan> Task = null!;
        public int ApplyIndex;
    }

    private sealed class PendingBatch
    {
        internal readonly List<PrimitiveObjectToy> Visuals = [];
        internal readonly HashSet<PrimitiveObjectToy> Solids = [];
        internal IEnumerable<PrimitiveObjectToy> All => Solids.Concat(Visuals);
    }

    private static readonly Dictionary<SchematicObject, PendingBatch> Pending = [];
    private static readonly Dictionary<SchematicObject, List<StaticCollisionGroup>> CollisionGroups = [];
    private static readonly Dictionary<SchematicObject, OwnerState> Owners = [];
    private static readonly Queue<FinalizeWork> FinalizationQueue = new();
    private static readonly Queue<OptimizedPrimitive> NativeRestoreQueue = new();
    private static readonly List<ClusterJob> ClusterJobs = [];
    private static readonly Dictionary<SchematicObject, Dictionary<int, bool>> StaticHierarchySafety = [];
    private static readonly Dictionary<SchematicObject, bool> AssumedStaticOwners = [];
    private static readonly Dictionary<SchematicObject, bool> ExcludedOwners = [];
    private static readonly Dictionary<SchematicObject, Dictionary<string, bool>> ExcludedPrimitiveNames = [];
    private static readonly List<Transform> HierarchyScratch = [];
    private static readonly List<Component> ComponentScratch = [];

    private static CoroutineHandle _finalizationCoroutine;
    private static CancellationTokenSource? _lifecycleCancellation;
    private static SemaphoreSlim? _clusterWorkers;
    private static int _mainThreadId;
    private static bool _started;
    private static bool _externalMeroOptimizerLoaded;
    private static int _optimizedPrimitiveCount;
    private static int _fallbackPrimitiveCount;
    private static int _completedGroupCount;
    private static int _deactivatedPrimitiveCount;
    private static int _clusterApplyCursor;

    private static Config? CurrentConfig => ProjectMER.Singleton?.Config;

    private static bool IsEnabled
    {
        get
        {
            Config? config = CurrentConfig;
            return config?.EnablePrimitiveOptimization == true &&
                config.EnableCulling && !_externalMeroOptimizerLoaded;
        }
    }

    /// <summary>
    /// Records a visible primitive immediately before its native NetworkServer.Spawn call. Returning
    /// true tells the caller to skip that spawn; no Unity work is performed on a worker thread.
    /// </summary>
    public static bool TryDefer(SchematicObject owner, PrimitiveObjectToy primitive)
        => TryDefer(owner, primitive, primitive != null && primitive.transform.childCount == 0);

    internal static bool TryDefer(SchematicObject owner, PrimitiveObjectToy primitive, bool isLeaf)
    {
        if (!IsMainThread() || owner == null || primitive == null || !NetworkServer.active || !IsEnabled ||
            !owner.AllowPrimitiveOptimization || !isLeaf || !IsStaticCandidate(owner, primitive))
            return false;

        if ((primitive.PrimitiveFlags & PrimitiveFlags.Collidable) != 0)
        {
            // Spawn structural surfaces with their parent. Even an always-visible
            // cluster waits for construction, worker planning and per-client tokens.
            if (CurrentConfig?.PrimitiveOptimizeOnlyNonCollidable == true ||
                IsStructuralSurface(primitive))
                return false;
        }

        if (!Pending.TryGetValue(owner, out PendingBatch? pending))
            Pending[owner] = pending = new PendingBatch();

        // Wait for animators, rigidbodies and prefab scripts before combining solids.
        if ((primitive.PrimitiveFlags & PrimitiveFlags.Collidable) != 0)
        {
            pending.Solids.Add(primitive);
            return true;
        }

        var primitives = pending.Visuals;
        if (!primitives.Contains(primitive))
            primitives.Add(primitive);

        // Explicitly assumed-static schematics may be finalized while they are still being built.
        // This overlaps main-thread payload creation, worker clustering and network delivery with
        // the remaining construction instead of leaving clients with no clusters for several minutes.
        if (primitives.Count >= ConstructionFlushSize)
        {
            List<PrimitiveObjectToy> batch = primitives.ToList();
            primitives.Clear();
            EnqueueFinalizationBatch(owner, batch, allowAlwaysVisible: false);
        }
        return true;
    }

    /// <summary>
    /// 見た目専用の末端プリミティブを、最初から休眠状態（非アクティブ）で作ってよいか。
    /// 本体は最終的に <see cref="TryOptimize"/> で非アクティブ化されるため、生成時点でそうしておけば
    /// Start（部屋判定レイキャスト・コライダー作り直し）と毎フレームの LateUpdate を丸ごと省ける。
    /// 静的判定などの本審査は従来どおり <see cref="TryDefer(SchematicObject, PrimitiveObjectToy, bool)"/> 以降で行う。
    /// </summary>
    internal static bool CanCreateDormant(SchematicObject owner, SchematicBlockData block, Transform parent)
    {
        return block.BlockType == BlockType.Primitive && IsEnabled &&
            CurrentConfig?.PrimitiveDeactivateNoncollidableAssumedStatic == true &&
            IsMainThread() && NetworkServer.active && owner.AllowPrimitiveOptimization &&
            string.IsNullOrEmpty(block.AnimatorName) &&
            block.GetPrimitiveFlags() == PrimitiveFlags.Visible &&
            owner.transform.parent == null &&
            parent.TryGetComponent(out NetworkIdentity identity) && identity.netId != 0 &&
            block.Properties.GetString("CustomHitboxGroup").Length == 0;
    }

    private static bool IsStructuralSurface(PrimitiveObjectToy toy)
    {
        Vector3 dimensions = toy.NetworkPrimitiveType switch
        {
            PrimitiveToyType.Cube => Vector3.one,
            PrimitiveToyType.Quad => new Vector3(1f, 1f, 0f),
            PrimitiveToyType.Plane => new Vector3(10f, 0f, 10f),
            _ => Vector3.zero,
        };
        if (dimensions == Vector3.zero)
            return false;

        Matrix4x4 matrix = toy.transform.localToWorldMatrix;
        return StructuralSurface.IsBroad(new Vector3(
            dimensions.x * matrix.MultiplyVector(Vector3.right).magnitude,
            dimensions.y * matrix.MultiplyVector(Vector3.up).magnitude,
            dimensions.z * matrix.MultiplyVector(Vector3.forward).magnitude));
    }

    /// <summary>Queues finalization after all schematic runtime components have been attached.</summary>
    public static void FinalizeSchematic(SchematicObject owner)
    {
        if (!IsMainThread() || owner == null || !Pending.TryGetValue(owner, out PendingBatch? pending))
            return;

        Pending.Remove(owner);
        // Components such as Animator/Rigidbody are attached after block creation. Rebuild the
        // hierarchy cache during finalization so deferred candidates are validated against the
        // completed runtime schematic, not the construction-time snapshot.
        StaticHierarchySafety.Remove(owner);
        if (pending.Solids.Count > 1 && NetworkServer.active && owner.transform.parent == null)
            CombineStaticBoxes(owner, pending.Solids);
        var candidates = pending.All.ToList();
        if (candidates.Count > 0)
            EnqueueFinalizationBatch(owner, candidates, allowAlwaysVisible: true);
    }

    private static void CombineDetailPanels(SchematicObject owner, HashSet<PrimitiveObjectToy> solids,
        List<StaticCollisionGroup> groups)
    {
        // A panel needs a direct, axis-aligned backing. Check each potential
        // parent only once, before sibling merging changes any collision flags.
        HashSet<int> visited = [];
        foreach (var toy in solids)
        {
            if (toy == null || toy.NetworkPrimitiveType != PrimitiveToyType.Cube ||
                !toy.transform.localRotation.Equals(Quaternion.identity))
                continue;

            Transform root = toy.transform.parent;
            if (root == null || !visited.Add(root.GetInstanceID()) ||
                !owner.TryGetBlockEntry(root.gameObject, out SchematicBlockEntry block) || block.BlockType != BlockType.Empty ||
                block.HasObjectPrefabKey || block.HasObjectPrefabTag ||
                !root.TryGetComponent(out NetworkIdentity identity) || identity.netId == 0 || identity.serverOnly ||
                !IsStaticHierarchy(owner, root))
                continue;

            Matrix4x4 world = root.localToWorldMatrix;
            Vector3 x = world.MultiplyVector(Vector3.right);
            Vector3 y = world.MultiplyVector(Vector3.up);
            Vector3 z = world.MultiplyVector(Vector3.forward);
            Vector3 scale = new(x.magnitude, y.magnitude, z.magnitude);
            if (scale.x < 0.001f || scale.y < 0.001f || scale.z < 0.001f)
                continue;
            x /= scale.x;
            y /= scale.y;
            z /= scale.z;
            // A BoxCollider cannot represent shear or a mirrored basis reliably.
            if (Vector3.Dot(Vector3.Cross(x, y), z) < 0.99999f)
                continue;

            DetailPanel panel = new(scale);
            List<PrimitiveObjectToy> members = [];
            int remaining = 512;
            if (!CollectPanel(owner, root, Matrix4x4.identity, solids, panel, members, ref remaining, 0) ||
                !panel.TryGetBounds(new Vector3(x.y, y.y, z.y), out Bounds bounds))
                continue;

            var group = StaticCollisionGroup.Create(root, members, bounds);
            if (group == null)
                continue;
            groups.Add(group);
            if (CurrentConfig?.PrimitiveDiagnosticsEnabled == true)
                Logger.Info($"[Collision] {owner.Name}/{block.Data.Name} (id={block.Data.ObjectId}): " +
                            $"{members.Count} panel colliders -> 1, size={Vector3.Scale(bounds.size, scale):F3} m.");
        }
    }

    private static bool CollectPanel(SchematicObject owner, Transform parent, Matrix4x4 parentMatrix,
        HashSet<PrimitiveObjectToy> solids, DetailPanel panel, List<PrimitiveObjectToy> members,
        ref int remaining, int depth)
    {
        if (depth >= 12 || parent.childCount > remaining)
            return false;

        for (int i = 0; i < parent.childCount; i++)
        {
            Transform t = parent.GetChild(i);
            if (--remaining < 0 || !t.gameObject.activeInHierarchy ||
                !owner.TryGetBlockEntry(t.gameObject, out SchematicBlockEntry block) ||
                block.HasObjectPrefabKey || block.HasObjectPrefabTag ||
                !IsStaticHierarchy(owner, t))
                return false;

            Matrix4x4 local = parentMatrix * Matrix4x4.TRS(t.localPosition, t.localRotation, t.localScale);
            if (block.BlockType == BlockType.Primitive)
            {
                // A nested solid may itself be the network parent of decorative
                // dots. Keep its identity and transform, changing only collision.
                if (!t.TryGetComponent(out PrimitiveObjectToy part) ||
                    part.PrimitiveFlags != (PrimitiveFlags.Visible | PrimitiveFlags.Collidable) ||
                    (part._collider != null && (part._collider.isTrigger || !part._collider.enabled)) ||
                    (t.childCount == 0 ? !solids.Contains(part) || !IsStaticCandidate(owner, part)
                                       : part.netId == 0 || IsExcluded(owner, part.name)))
                    return false;

                PrimitiveToyType type = part.NetworkPrimitiveType;
                Vector3 half = type switch
                {
                    PrimitiveToyType.Cylinder or PrimitiveToyType.Capsule => new Vector3(0.5f, 1f, 0.5f),
                    PrimitiveToyType.Quad => new Vector3(0.5f, 0.5f, 0f),
                    PrimitiveToyType.Cube or PrimitiveToyType.Sphere => Vector3.one * 0.5f,
                    _ => Vector3.zero,
                };
                if (half == Vector3.zero || !panel.Add(local, half,
                        depth == 0 && type == PrimitiveToyType.Cube && t.localRotation.Equals(Quaternion.identity)))
                    return false;
                members.Add(part);
            }
            else if (block.BlockType != BlockType.Empty)
                return false;

            if (t.childCount > 0 && !CollectPanel(owner, t, local, solids, panel, members, ref remaining, depth + 1))
                return false;
        }
        return true;
    }

    private static void CombineStaticBoxes(SchematicObject owner, HashSet<PrimitiveObjectToy> solids)
    {
        Dictionary<int, List<CollisionBox<PrimitiveObjectToy>>> parents = [];
        Dictionary<(int, Vector3, Quaternion, Vector3), PrimitiveObjectToy> unique = [];
        List<StaticCollisionGroup> groups = [];
        CombineDetailPanels(owner, solids, groups);
        foreach (var toy in solids)
        {
            if (toy == null || toy.NetworkPrimitiveType != PrimitiveToyType.Cube ||
                (toy.PrimitiveFlags & PrimitiveFlags.Collidable) == 0 ||
                !IsStaticCandidate(owner, toy) || !IsStaticHierarchy(owner, toy.transform))
                continue;

            Transform t = toy.transform;
            Vector3 p = t.localPosition, s = t.localScale;
            if (!(s.x > 0 && s.y > 0 && s.z > 0) ||
                float.IsInfinity(s.sqrMagnitude) || !(p.sqrMagnitude < float.PositiveInfinity))
                continue;

            int parent = t.parent.GetInstanceID();
            var key = (parent, p, t.localRotation, s);
            if (unique.TryGetValue(key, out var original))
            {
                groups.Add(StaticCollisionGroup.Share(original, toy));
                continue;
            }
            unique.Add(key, toy);
            if (!t.localRotation.Equals(Quaternion.identity))
                continue;
            if (!parents.TryGetValue(parent, out var boxes))
                parents[parent] = boxes = [];
            boxes.Add(new CollisionBox<PrimitiveObjectToy>(toy, p.x, p.y, p.z, s.x, s.y, s.z));
        }

        foreach (var siblings in parents.Values)
        {
            if (siblings.Count < 2)
                continue;
            foreach (var box in CollisionBox<PrimitiveObjectToy>.Merge(siblings))
            {
                var group = StaticCollisionGroup.Create(box);
                if (group == null)
                    continue;
                groups.Add(group);
            }
        }

        if (groups.Count == 0)
            return;
        CollisionGroups[owner] = groups;
        if (CurrentConfig?.PrimitiveDiagnosticsEnabled == true)
            Logger.Info($"[Collision] {owner.Name}: removed {groups.Sum(group => group.Members.Count - 1)} redundant colliders.");
    }

    private static void ReleaseCollisionGroups(SchematicObject owner, bool restore)
    {
        if (!CollisionGroups.TryGetValue(owner, out var groups))
            return;
        CollisionGroups.Remove(owner);
        foreach (var group in groups)
            group.Release(restore);
    }

    private static void EnqueueFinalizationBatch(
        SchematicObject owner,
        List<PrimitiveObjectToy> candidates,
        bool allowAlwaysVisible)
    {
        if (candidates.Count == 0 || owner == null)
            return;

        if (!Owners.TryGetValue(owner, out OwnerState? state))
            Owners[owner] = state = new OwnerState();

        FinalizationQueue.Enqueue(new FinalizeWork
        {
            Owner = owner,
            Generation = state.Generation,
            Candidates = candidates,
            OwnerWorldToLocal = owner.transform.worldToLocalMatrix,
            AllowAlwaysVisible = allowAlwaysVisible,
        });
    }

    /// <summary>Starts the frame-budgeted main-thread finalizer and bounded cluster workers.</summary>
    public static void Start()
    {
        if (_mainThreadId == 0)
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
        if (!IsMainThread())
            return;

        Stop();
        // Plugin assemblies are all loaded before LabAPI enables ProjectMER. Cache this once instead
        // of scanning the complete AppDomain for every primitive in a large schematic.
        _externalMeroOptimizerLoaded = DetectExternalMeroOptimizer();
        if (_externalMeroOptimizerLoaded && CurrentConfig?.EnablePrimitiveOptimization == true)
        {
            Logger.Warn(
                "ProjectMER's integrated MEROptimizer backend is disabled because the standalone " +
                "MEROptimizer assembly is loaded. Remove MEROptimizerLabAPI.dll and restart the server.");
        }
        _lifecycleCancellation = new CancellationTokenSource();
        int workerCount = Math.Max(1, CurrentConfig?.PrimitiveClusterWorkerCount ?? 1);
        _clusterWorkers = new SemaphoreSlim(workerCount, workerCount);
        _started = true;
        if (IsEnabled)
            _finalizationCoroutine = Timing.RunCoroutine(FinalizationLoop());
    }

    /// <summary>
    /// Stops processing and invalidates pending worker plans. Existing synthetic objects are removed
    /// through CullingManager, but native objects are never mass-spawned during shutdown.
    /// </summary>
	public static void Stop(bool restoreNative = false)
	{
        if (_started && !IsMainThread())
            return;

        Timing.KillCoroutines(_finalizationCoroutine);
        _finalizationCoroutine = default;
        _started = false;
        _lifecycleCancellation?.Cancel();
        _lifecycleCancellation?.Dispose();
        _lifecycleCancellation = null;

		foreach (OwnerState state in Owners.Values)
		{
			foreach (OptimizedPrimitive item in state.Items)
			{
				if (item.Client != null)
					CullingManager.UnregisterClientPrimitive(item.Client);
				if (restoreNative)
					RestoreNative(item, spawn: NetworkServer.active);
				item.Client?.Invalidate();
			}
		}

		if (restoreNative)
		{
			foreach (PendingBatch primitives in Pending.Values)
				foreach (PrimitiveObjectToy primitive in primitives.All)
					SpawnNative(primitive);

			foreach (FinalizeWork work in FinalizationQueue)
			{
				foreach (OptimizedPrimitive item in work.Optimized)
					RestoreNative(item, spawn: NetworkServer.active);
				foreach (PrimitiveObjectToy primitive in work.Candidates)
					SpawnNative(primitive);
			}
		}

        foreach (ClusterJob job in ClusterJobs)
            foreach (OptimizedPrimitive item in job.Items)
            {
                if (restoreNative)
                    RestoreNative(item, spawn: NetworkServer.active);
                item.Client?.Invalidate();
            }

        // Round teardown owns all spawned objects. Only a live plugin disable
        // should destroy proxies and reinstate the original network flags.
        if (restoreNative)
            foreach (var owner in CollisionGroups.Keys.ToArray())
                ReleaseCollisionGroups(owner, true);
        CollisionGroups.Clear();
        Pending.Clear();
        Owners.Clear();
        FinalizationQueue.Clear();
        NativeRestoreQueue.Clear();
        ClusterJobs.Clear();
        StaticHierarchySafety.Clear();
        AssumedStaticOwners.Clear();
        ExcludedOwners.Clear();
        ExcludedPrimitiveNames.Clear();
        _clusterWorkers = null;
        _optimizedPrimitiveCount = 0;
        _fallbackPrimitiveCount = 0;
        _completedGroupCount = 0;
        _deactivatedPrimitiveCount = 0;
        _clusterApplyCursor = 0;
    }

    /// <summary>Unregisters all pending and optimized primitives owned by a schematic.</summary>
    public static void UnregisterSchematic(SchematicObject owner)
    {
        if (!IsMainThread() || owner == null)
            return;

        ReleaseCollisionGroups(owner, false);
        Pending.Remove(owner);
        StaticHierarchySafety.Remove(owner);
        AssumedStaticOwners.Remove(owner);
        ExcludedOwners.Remove(owner);
        ExcludedPrimitiveNames.Remove(owner);
        foreach (FinalizeWork work in FinalizationQueue.Where(work => work.Owner == owner).ToArray())
        {
            // Queue<T> cannot remove an arbitrary item. Mark it dead so the next budget pass drops
            // it without depending on a destroyed Unity object as a dictionary key.
            work.Invalidated = true;
            foreach (OptimizedPrimitive item in work.Optimized)
                item.Client.Invalidate();
        }

        if (!Owners.TryGetValue(owner, out OwnerState? state))
        {
            RemoveClusterJobs(owner);
            return;
        }

        state.Generation++;
        foreach (OptimizedPrimitive item in state.Items)
        {
            CullingManager.UnregisterClientPrimitive(item.Client);
            item.Client.Invalidate();
        }
        state.Items.Clear();
        Owners.Remove(owner);

        RemoveClusterJobs(owner);
    }

    /// <summary>
    /// Restores every deferred or optimized primitive owned by a schematic to native Mirror
    /// objects and permanently excludes that schematic from primitive optimization. Call this
    /// before changing synchronized primitive state at runtime.
    /// </summary>
    public static bool PromoteSchematic(SchematicObject owner)
    {
        if (owner == null || (_mainThreadId != 0 && !IsMainThread()))
            return false;

        ReleaseCollisionGroups(owner, true);
        ExcludedOwners[owner] = true;
        ExcludedPrimitiveNames.Remove(owner);
        StaticHierarchySafety.Remove(owner);
        AssumedStaticOwners.Remove(owner);

        var restored = new HashSet<PrimitiveObjectToy>();

        if (Pending.TryGetValue(owner, out PendingBatch? pending))
        {
            Pending.Remove(owner);
            foreach (PrimitiveObjectToy primitive in pending.All)
            {
                if (primitive != null && restored.Add(primitive))
                    SpawnNative(primitive);
            }
        }

        foreach (FinalizeWork work in FinalizationQueue.Where(work => work.Owner == owner).ToArray())
        {
            work.Invalidated = true;
            foreach (OptimizedPrimitive item in work.Optimized)
                RestoreDynamicPrimitive(item, restored);

            for (int i = work.Index; i < work.Candidates.Count; i++)
            {
                PrimitiveObjectToy primitive = work.Candidates[i];
                if (primitive != null && restored.Add(primitive))
                    SpawnNative(primitive);
            }
        }

        if (Owners.TryGetValue(owner, out OwnerState? state))
        {
            state.Generation++;
            foreach (OptimizedPrimitive item in state.Items)
                RestoreDynamicPrimitive(item, restored);
            state.Items.Clear();
            Owners.Remove(owner);
        }

        for (int i = ClusterJobs.Count - 1; i >= 0; i--)
        {
            ClusterJob job = ClusterJobs[i];
            if (job.Owner != owner)
                continue;

            foreach (OptimizedPrimitive item in job.Items)
                RestoreDynamicPrimitive(item, restored);
            ClusterJobs.RemoveAt(i);
        }

        return true;
    }

    private static void RestoreDynamicPrimitive(
        OptimizedPrimitive item,
        HashSet<PrimitiveObjectToy> restored)
    {
        if (item.Primitive == null || item.Client.IsDestroyed || !restored.Add(item.Primitive))
            return;

        CullingManager.UnregisterClientPrimitive(item.Client);
        item.Client.Invalidate();
        RestoreNative(item, spawn: NetworkServer.active);
    }

    private static void RemoveClusterJobs(SchematicObject owner)
    {
        for (int i = ClusterJobs.Count - 1; i >= 0; i--)
        {
            if (ClusterJobs[i].Owner != owner)
                continue;
            foreach (OptimizedPrimitive item in ClusterJobs[i].Items)
                item.Client.Invalidate();
            ClusterJobs.RemoveAt(i);
        }
    }

    /// <summary>
    /// Explicitly restores one deferred primitive and gives it a native server identity. No automatic
    /// change detection or promotion is performed by this manager.
    /// </summary>
    public static bool Promote(PrimitiveObjectToy primitive)
    {
        if (!IsMainThread() || primitive == null)
            return false;

        SchematicObject? owner = primitive.GetComponentInParent<SchematicObject>(true);
        if (owner == null)
            return false;

        if (CollisionGroups.TryGetValue(owner, out var groups) &&
            groups.Any(group => group.Members.Contains(primitive)))
            return PromoteSchematic(owner);

        if (Owners.TryGetValue(owner, out OwnerState? state))
        {
            int index = state.Items.FindIndex(candidate => ReferenceEquals(candidate.Primitive, primitive));
            if (index >= 0)
            {
                OptimizedPrimitive item = state.Items[index];
                state.Items.RemoveAt(index);
                CullingManager.UnregisterClientPrimitive(item.Client);
                item.Client.Invalidate();
                RestoreNative(item, spawn: NetworkServer.active);
                if (state.Items.Count == 0)
                    Owners.Remove(owner);
                return true;
            }
        }

        if (Pending.TryGetValue(owner, out PendingBatch? pending) &&
            (pending.Solids.Remove(primitive) || pending.Visuals.Remove(primitive)))
        {
            SpawnNative(primitive);
            return true;
        }

        // 最適化待ちの行列にいる間も昇格できるようにする。ここで false を返すと、呼び出し側は
        // スキマティック全体の昇格へフォールバックし、数千個がネイティブ同期へ落ちる。
        foreach (FinalizeWork work in FinalizationQueue)
        {
            if (work.Invalidated || !ReferenceEquals(work.Owner, owner))
                continue;

            int candidate = work.Candidates.FindIndex(work.Index, item => ReferenceEquals(item, primitive));
            if (candidate >= 0)
            {
                work.Candidates[candidate] = null!;
                SpawnNative(primitive);
                return true;
            }

            // ClusterInputs がリスト内の位置を参照しているので、要素は残したままクライアント側だけ無効化する。
            OptimizedPrimitive? optimized = work.Optimized.Find(item => ReferenceEquals(item.Primitive, primitive));
            if (optimized != null && !optimized.Client.IsDestroyed)
            {
                optimized.Client.Invalidate();
                RestoreNative(optimized, spawn: NetworkServer.active);
                return true;
            }
        }

        return false;
    }

    private static IEnumerator<float> FinalizationLoop()
    {
        while (_started)
        {
            ProcessOptimizationBudget();
            yield return Timing.WaitForOneFrame;
        }

        ProcessOptimizationBudget();
    }

    private static void ProcessOptimizationBudget()
    {
        float configuredBudgetMs = Math.Max(0.1f, CurrentConfig?.PrimitiveFinalizeFrameBudgetMs ?? 2f);
        float previousFrameMs = Time.unscaledDeltaTime * 1000f;
        float frameScale = previousFrameMs > 33f
            ? 0.5f
            : previousFrameMs > 25f ? 0.75f : previousFrameMs > 20f ? 0.9f : 1f;
        // A near-zero budget makes initial payload generation take minutes because each primitive
        // requires main-thread Unity/Mirror serialization. Preserve at least 1 ms of forward
        // progress while still backing off from the configured ceiling on slow frames.
        float budgetMs = MapUtils.IsUnattended
            ? MapUtils.GetLoadFrameBudgetMs(configuredBudgetMs)
            : Math.Max(Math.Min(1f, configuredBudgetMs), configuredBudgetMs * frameScale);
        Stopwatch stopwatch = Stopwatch.StartNew();
        // Failed plans already have disabled native primitives, so restoration takes priority over
        // applying or creating more optimized work.
        ProcessNativeRestoreBudget(stopwatch, budgetMs);
        ApplyCompletedPlans(stopwatch, budgetMs);
        ProcessFinalizationBudget(stopwatch, budgetMs);
    }

    private static void ProcessNativeRestoreBudget(Stopwatch stopwatch, float budgetMs)
    {
        if (NativeRestoreQueue.Count == 0)
            return;

        int processed = 0;
        while (NativeRestoreQueue.Count > 0 &&
               processed++ < NativeRestoreQuantum &&
               stopwatch.Elapsed.TotalMilliseconds < budgetMs)
        {
            OptimizedPrimitive item = NativeRestoreQueue.Dequeue();
            if (item.Owner == null || item.Primitive == null ||
                !Owners.TryGetValue(item.Owner, out OwnerState? state) || !state.Items.Remove(item) ||
                item.Client.IsDestroyed)
                continue;

            CullingManager.UnregisterClientPrimitive(item.Client);
            item.Client.Invalidate();
            RestoreNative(item, spawn: NetworkServer.active);
            if (state.Items.Count == 0)
                Owners.Remove(item.Owner);
        }
    }

    private static void ProcessFinalizationBudget(Stopwatch stopwatch, float budgetMs)
    {
        if (FinalizationQueue.Count == 0)
            return;

        // Rotate work items after each bounded burst. This lets several schematics make progress
        // in one frame while still giving a large schematic more than the old fixed 64-item slice
        // whenever the frame budget has room.
        while (FinalizationQueue.Count > 0 &&
               stopwatch.Elapsed.TotalMilliseconds < budgetMs)
        {
            FinalizeWork work = FinalizationQueue.Dequeue();
            if (work.Invalidated || !IsOwnerGenerationAlive(work.Owner, work.Generation))
                continue;

            int burst = GetAdaptiveFinalizationBurst(FinalizationQueue.Count + 1);
            int processed = 0;
            while (work.Index < work.Candidates.Count &&
                   processed++ < burst &&
                   stopwatch.Elapsed.TotalMilliseconds < budgetMs)
            {
                PrimitiveObjectToy primitive = work.Candidates[work.Index++];
                TryOptimize(work, primitive);
            }

            if (work.Index >= work.Candidates.Count)
            {
                SubmitFinalizationBatch(work, work.AllowAlwaysVisible);
            }
            else
            {
                // Do not wait for every primitive in a huge schematic before anything becomes
                // visible. Submit bounded batches to the cluster workers and continue validating
                // the remainder on later frames.
                if (work.Optimized.Count >= FinalizationCommitChunkSize)
                    SubmitFinalizationBatch(work, allowAlwaysVisible: false);
                FinalizationQueue.Enqueue(work);
            }
        }
    }

    private static int GetAdaptiveFinalizationBurst(int pendingGroups)
    {
        int configured = Math.Max(1, CurrentConfig?.PrimitiveFinalizeAdaptiveBurst ?? 256);
        // Keep each pending schematic represented in the frame, while allowing the same queue
        // item to receive multiple bursts when it is the only remaining producer.
        int fairnessDivisor = Math.Max(1, Math.Min(pendingGroups, 8));
        return Math.Max(1, configured / fairnessDivisor);
    }

    private static void TryOptimize(FinalizeWork work, PrimitiveObjectToy primitive)
    {
        // Start creates the stock collider. Hibernating before Start would leave a
        // client-only wall with no server collision. Keep that toy native instead.
        if (primitive == null || !IsStaticCandidate(work.Owner, primitive) ||
            ((primitive.PrimitiveFlags & PrimitiveFlags.Collidable) != 0 && primitive._collider == null) ||
            !ClientPrimitive.TryCreate(work.Owner, primitive, out ClientPrimitive? client) || client == null)
        {
            if (primitive != null)
                _fallbackPrimitiveCount++;
            if (primitive != null)
                SpawnNative(primitive);
            return;
        }

        OptimizedPrimitive optimized = new()
        {
            Owner = work.Owner,
            Primitive = primitive,
            Client = client,
            WasEnabled = primitive.enabled,
            WasRendererEnabled = primitive._renderer != null && primitive._renderer.enabled,
            WasColliderEnabled = primitive._collider != null && primitive._collider.enabled,
            // 休眠状態で生成した個体も、ネイティブへ戻すときは有効化して構築させる。
            WasActiveSelf = primitive.gameObject.activeSelf || !primitive.didAwake,
            WasDeactivated = !primitive.didAwake,
        };
        int optimizedIndex = work.Optimized.Count;
        ClusterInput clusterInput = CreateClusterInput(optimized, work.OwnerWorldToLocal, optimizedIndex);

        // The primitive stays in the hierarchy for collisions, scripts and SchematicBlock lookups.
        // Only its network behaviour and renderer are hibernated; non-collidable colliders are disabled.
        // Explicitly assumed-static decorative leaves may additionally be soft-deactivated below;
        // no GameObject/component is destroyed or removed from metadata lists.
        primitive.enabled = false;
        if (primitive._renderer != null)
            primitive._renderer.enabled = false;
        if (primitive._collider != null)
            primitive._collider.enabled = client.IsCollidable;
        primitive.transform.hasChanged = false;
        if (optimized.WasDeactivated)
        {
            _deactivatedPrimitiveCount++;
        }
        else if (!client.IsCollidable && optimized.WasActiveSelf && IsLocallyStatic(primitive.transform) &&
            CurrentConfig?.PrimitiveDeactivateNoncollidableAssumedStatic == true)
        {
            // Capture all Unity/Mirror state before deactivation. No hierarchy/component lookup is
            // performed after this call; explicit schematic metadata remains the source of truth.
            primitive.gameObject.SetActive(false);
            optimized.WasDeactivated = true;
            _deactivatedPrimitiveCount++;
        }
        work.Optimized.Add(optimized);
        work.ClusterInputs.Add(clusterInput);
        _optimizedPrimitiveCount++;
    }

    private static void SubmitFinalizationBatch(FinalizeWork work, bool allowAlwaysVisible)
    {
        if (work.Optimized.Count == 0)
            return;
        if (!Owners.TryGetValue(work.Owner, out OwnerState? state) || state.Generation != work.Generation ||
            !IsOwnerGenerationAlive(work.Owner, work.Generation))
        {
            foreach (OptimizedPrimitive item in work.Optimized)
                item.Client.Invalidate();
            work.Optimized.Clear();
            work.ClusterInputs.Clear();
            return;
        }

        List<OptimizedPrimitive> items = work.Optimized.ToList();
        ClusterInput[] inputs = work.ClusterInputs.ToArray();
        work.Optimized.Clear();
        work.ClusterInputs.Clear();
        state.Items.AddRange(items);
        CancellationToken token = _lifecycleCancellation?.Token ?? CancellationToken.None;
        Config? config = CurrentConfig;
        ClusterSettings settings = new(
            Math.Max(0.5f, config?.PrimitiveClusterSize ?? 8f),
            Math.Max(1, config?.PrimitiveClusterMaxObjects ?? 256),
            allowAlwaysVisible ? Math.Max(0f, config?.PrimitiveAlwaysVisibleSize ?? 0f) : 0f);
        Task<ClusterPlan> task = BuildClusterPlanAsync(inputs, settings, token);
        ClusterJobs.Add(new ClusterJob
        {
            Owner = work.Owner,
            Generation = work.Generation,
            Items = items,
            Task = task,
        });
    }

    private static ClusterInput CreateClusterInput(
        OptimizedPrimitive item,
        Matrix4x4 ownerWorldToLocal,
        int index)
    {
        PrimitiveObjectToy primitive = item.Primitive;
        Vector3 worldPosition = primitive.transform.position;
        Vector3 ownerLocalPosition = ownerWorldToLocal.MultiplyPoint3x4(worldPosition);
        // 当たり判定なしの個体は従来から 0（無効なコライダーの bounds は空）。描画距離の基準を変えない。
        float halfDiagonal = item.Client.IsCollidable ? primitive._collider.bounds.extents.magnitude : 0f;
        return new ClusterInput(
            index,
            new PackedVector3(worldPosition),
            new PackedVector3(ownerLocalPosition),
            halfDiagonal,
            IsAlwaysVisible(primitive)
                ? float.PositiveInfinity
                : item.Client.SizePriority,
            item.Client.IsCollidable);
    }

    private static async Task<ClusterPlan> BuildClusterPlanAsync(
        ClusterInput[] inputs,
        ClusterSettings settings,
        CancellationToken token)
    {
        SemaphoreSlim? workers = _clusterWorkers;
        bool acquired = false;
        if (workers != null)
        {
            await workers.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
        }

        try
        {
            return await Task.Run(() => BuildClusterPlan(inputs, settings, token), token).ConfigureAwait(false);
        }
        finally
        {
            if (acquired)
                workers!.Release();
        }
    }

    private static ClusterPlan BuildClusterPlan(
        ClusterInput[] inputs,
        ClusterSettings settings,
        CancellationToken token)
    {
        List<ClusterSpec> clusters = [];

        List<ClusterInput> alwaysVisible = [];
        List<ClusterInput> clustered = [];
        foreach (ClusterInput input in inputs)
        {
            token.ThrowIfCancellationRequested();
            if (input.IsCollidable || (settings.AlwaysVisibleSize > 0f && input.SizePriority >= settings.AlwaysVisibleSize))
                alwaysVisible.Add(input);
            else
                clustered.Add(input);
        }

        // Solids must remain present on the client even when a teleport skips the
        // preload radius or an early construction batch disables the size rule.
        // Bounded batches keep each reliable-message burst within the budget.
        for (int offset = 0; offset < alwaysVisible.Count; offset += settings.MaxPerCluster)
        {
            token.ThrowIfCancellationRequested();
            clusters.Add(CreateCluster(
                alwaysVisible.Skip(offset).Take(settings.MaxPerCluster).ToList(),
                alwaysVisible: true));
        }

        if (clustered.Count > 0)
        {
            float centerX = clustered.Average(input => input.WorldPosition.X);
            float centerY = clustered.Average(input => input.WorldPosition.Y);
            float centerZ = clustered.Average(input => input.WorldPosition.Z);
            clustered = clustered
                .OrderBy(input => DistanceSquared(input.WorldPosition, centerX, centerY, centerZ))
                .ThenBy(input => input.Index)
                .ToList();
        }

        // MEROptimizer 2.0.8 grows each cluster from the next unassigned primitive and takes its
        // nearest neighbours inside MaxDistanceForPrimitiveCluster. Keep that model while avoiding
        // the standalone plugin's duplicate seed entry.
        float maxDistanceSquared = settings.CellSize * settings.CellSize;
        while (clustered.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            ClusterInput seed = clustered[0];
            List<ClusterInput> neighbours = clustered
                .Where(input => DistanceSquared(input.WorldPosition, seed.WorldPosition) <= maxDistanceSquared)
                .OrderBy(input => DistanceSquared(input.WorldPosition, seed.WorldPosition))
                .ThenBy(input => input.Index)
                .Take(settings.MaxPerCluster)
                .OrderBy(input => input.WorldPosition.Y)
                .ToList();

            var assigned = new HashSet<int>(neighbours.Select(input => input.Index));
            clustered.RemoveAll(input => assigned.Contains(input.Index));
            clusters.Add(CreateCluster(neighbours, alwaysVisible: false));
        }

        return new ClusterPlan { Clusters = clusters.ToArray() };
    }

    private static ClusterSpec CreateCluster(List<ClusterInput> inputs, bool alwaysVisible)
    {
        float localX = 0f;
        float localY = 0f;
        float localZ = 0f;
        float worldX = 0f;
        float worldY = 0f;
        float worldZ = 0f;
        foreach (ClusterInput input in inputs)
        {
            localX += input.OwnerLocalPosition.X;
            localY += input.OwnerLocalPosition.Y;
            localZ += input.OwnerLocalPosition.Z;
            worldX += input.WorldPosition.X;
            worldY += input.WorldPosition.Y;
            worldZ += input.WorldPosition.Z;
        }
        localX /= inputs.Count;
        localY /= inputs.Count;
        localZ /= inputs.Count;
        worldX /= inputs.Count;
        worldY /= inputs.Count;
        worldZ /= inputs.Count;

        float radius = 0f;
        foreach (ClusterInput input in inputs)
        {
            float dx = worldX - input.WorldPosition.X;
            float dy = worldY - input.WorldPosition.Y;
            float dz = worldZ - input.WorldPosition.Z;
            float distance = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            radius = Math.Max(radius, distance + input.HalfDiagonal);
        }

        return new ClusterSpec
        {
            Indices = inputs.Select(input => input.Index).ToArray(),
            LocalCenter = new PackedVector3(localX, localY, localZ),
            Radius = radius,
            AlwaysVisible = alwaysVisible,
        };
    }

    private static void ApplyCompletedPlans(Stopwatch stopwatch, float budgetMs)
    {
        // Process completed jobs round-robin. A single pass with a fixed per-job quantum can leave
        // a large plan disabled for many frames, while a rotating burst lets all ready schematics
        // converge fairly under the same frame budget.
        int index = ClusterJobs.Count == 0 ? 0 : _clusterApplyCursor % ClusterJobs.Count;
        int remainingThisPass = ClusterJobs.Count;
        while (ClusterJobs.Count > 0 && remainingThisPass-- > 0 && stopwatch.Elapsed.TotalMilliseconds < budgetMs)
        {
            if (index >= ClusterJobs.Count)
                index = 0;
            ClusterJob job = ClusterJobs[index];
            if (!job.Task.IsCompleted)
            {
                index++;
                continue;
            }

            if (job.Task.IsCanceled || job.Task.IsFaulted)
            {
                ClusterJobs.RemoveAt(index);
                foreach (OptimizedPrimitive item in job.Items)
                    NativeRestoreQueue.Enqueue(item);
                if (job.Task.IsFaulted)
                    Logger.Error($"[PrimitiveOptimizationManager] Cluster planning failed; restoring native primitives over subsequent frames: {job.Task.Exception}");
                continue;
            }

            if (!IsOwnerGenerationAlive(job.Owner, job.Generation) || !Owners.TryGetValue(job.Owner, out OwnerState? state))
            {
                ClusterJobs.RemoveAt(index);
                foreach (OptimizedPrimitive item in job.Items)
                    item.Client.Invalidate();
                continue;
            }

            ClusterPlan plan = job.Task.GetAwaiter().GetResult();
            int appliedThisPass = 0;
            while (job.ApplyIndex < plan.Clusters.Length &&
                   appliedThisPass < GetAdaptiveFinalizationBurst(ClusterJobs.Count) &&
                   stopwatch.Elapsed.TotalMilliseconds < budgetMs)
            {
                ClusterSpec cluster = plan.Clusters[job.ApplyIndex++];
                appliedThisPass++;
                ClientPrimitive[] clientItems = cluster.Indices
                    .Where(index => index >= 0 && index < job.Items.Count)
                    .Select(index => job.Items[index].Client)
                    .Where(client => !client.IsDestroyed)
                    .ToArray();
                if (clientItems.Length == 0)
                    continue;
                CullingManager.PrepareClientPrimitives(
                    job.Owner,
                    clientItems,
                    cluster.LocalCenter.ToUnity(),
                    cluster.Radius,
                    cluster.AlwaysVisible);
            }

			if (job.ApplyIndex >= plan.Clusters.Length)
			{
				ClusterJobs.RemoveAt(index);
				_completedGroupCount++;
			}
			else
				index++;
        }

        _clusterApplyCursor = ClusterJobs.Count == 0 ? 0 : index % ClusterJobs.Count;
    }

    /// <summary>Returns a snapshot without allocating or touching Unity objects.</summary>
    public static DiagnosticsSnapshot GetDiagnosticsSnapshot()
    {
        int pendingPrimitives = 0;
        foreach (FinalizeWork work in FinalizationQueue)
            pendingPrimitives += Math.Max(0, work.Candidates.Count - work.Index) + work.Optimized.Count;
        foreach (ClusterJob job in ClusterJobs)
        {
            if (!job.Task.IsCompleted || job.Task.IsCanceled || job.Task.IsFaulted)
            {
                pendingPrimitives += job.Items.Count;
                continue;
            }

            ClusterPlan plan = job.Task.Result;
            for (int i = job.ApplyIndex; i < plan.Clusters.Length; i++)
                pendingPrimitives += plan.Clusters[i].Indices.Length;
        }

        return new DiagnosticsSnapshot(
            _optimizedPrimitiveCount,
            _fallbackPrimitiveCount,
            FinalizationQueue.Count + ClusterJobs.Count,
            pendingPrimitives,
            _completedGroupCount,
            _deactivatedPrimitiveCount);
    }

    private static bool IsStaticCandidate(SchematicObject owner, PrimitiveObjectToy primitive)
    {
		if (owner == null || primitive == null || primitive.netIdentity == null || primitive.netIdentity.netId != 0 ||
			!primitive.PrimitiveFlags.HasFlag(PrimitiveFlags.Visible) || primitive._renderer == null ||
			!primitive._renderer.enabled)
			return false;
		bool assumedStatic = IsAssumedStatic(owner);
		// A schematic parented under a player or another runtime object is explicitly dynamic even if
		// its exported blocks were marked static (for example SCP-513 manifestations).
		if (owner.transform.parent != null)
			return false;

        Transform? parent = primitive.transform.parent;
        if (parent == null || !parent.TryGetComponent(out NetworkIdentity parentIdentity) || parentIdentity.netId == 0 ||
            parentIdentity.serverOnly)
            return false;

        // A primitive with any child is a network parent, not a leaf candidate. Keeping this strict
        // also protects marker/trigger components nested below an otherwise visual primitive.
        if (primitive.transform.childCount != 0)
            return false;
        if (owner.TryGetBlockEntry(primitive.gameObject, out SchematicBlockEntry block) && block.HasObjectPrefabKey)
            return false;

        // Explicitly allowlisted schematics skip the component walk. Other schematics are still
        // eligible by default, matching MEROptimizer, but dynamic/animated ancestors are rejected.
        if (!assumedStatic && !IsStaticHierarchy(owner, primitive.transform))
            return false;

		return !IsExcluded(owner, primitive.name);
    }

    private static bool IsStaticHierarchy(SchematicObject owner, Transform leaf)
    {
        if (!StaticHierarchySafety.TryGetValue(owner, out Dictionary<int, bool>? cache))
            StaticHierarchySafety[owner] = cache = [];

        HierarchyScratch.Clear();
        Transform? current = leaf;
        bool chainSafe = true;
        while (current != null)
        {
            int instanceId = current.GetInstanceID();
            if (cache.TryGetValue(instanceId, out bool cached))
            {
                chainSafe = cached;
                break;
            }

            HierarchyScratch.Add(current);
            if (current == owner.transform)
                break;
            current = current.parent;
        }

        if (current == null)
            chainSafe = false;

        for (int i = HierarchyScratch.Count - 1; i >= 0; i--)
        {
            Transform transform = HierarchyScratch[i];
            chainSafe = chainSafe && IsLocallyStatic(transform);
            cache[transform.GetInstanceID()] = chainSafe;
        }

        HierarchyScratch.Clear();
        return cache.TryGetValue(leaf.GetInstanceID(), out bool result) && result;
    }

    private static bool IsLocallyStatic(Transform transform)
    {
        if (transform.TryGetComponent<Animator>(out _) || transform.TryGetComponent<Rigidbody>(out _))
            return false;

        ComponentScratch.Clear();
        transform.GetComponents(ComponentScratch);
        foreach (Component component in ComponentScratch)
        {
            if (component == null || component is Transform || component is Renderer || component is Collider ||
                component is MeshFilter || component is NetworkIdentity || component is AdminToyBase ||
                component is SchematicObject || component is SchematicBlock ||
                // マップ配置の目印。生成完了後にルートへ付くため、拒否すると審査のタイミング次第で
                // スキマティック全体がネイティブ同期へ落ちる。ルートの移動は親子関係で追従する。
                component is MapEditorObject)
                continue;
            // Anything else (including audio, particle or runtime movement components) can alter
            // state after the cached snapshot and therefore must remain a native object.
            return false;
        }
        ComponentScratch.Clear();
        return true;
    }

    private static float DistanceSquared(PackedVector3 value, PackedVector3 other) =>
        DistanceSquared(value, other.X, other.Y, other.Z);

    private static float DistanceSquared(PackedVector3 value, float x, float y, float z)
    {
        float dx = value.X - x;
        float dy = value.Y - y;
        float dz = value.Z - z;
        return dx * dx + dy * dy + dz * dz;
    }

    private static bool IsAlwaysVisible(PrimitiveObjectToy primitive)
    {
        if (CurrentConfig?.PrimitiveClusterizeSchematic == false)
            return true;

        float threshold = Math.Max(0f, CurrentConfig?.PrimitiveAlwaysVisibleSize ?? 0f);
        if (threshold > 0f && ClientPrimitive.GetSizePriority(primitive) >= threshold)
            return true;

        IEnumerable<string>? patterns = CurrentConfig?.PrimitiveAlwaysVisibleNamePatterns;
        if (patterns == null)
            return false;

        string primitiveName = primitive.name ?? string.Empty;
        foreach (string? pattern in patterns)
        {
            if (!string.IsNullOrWhiteSpace(pattern) && GlobMatch(primitiveName, pattern.Trim()))
                return true;
        }

        return false;
    }

	private static bool IsExcluded(SchematicObject owner, string? primitiveName)
	{
		IEnumerable<string>? patterns = CurrentConfig?.PrimitiveExcludedSchematicNamePatterns;
		if (patterns == null)
			return false;

        if (!ExcludedOwners.TryGetValue(owner, out bool ownerExcluded))
        {
            ownerExcluded = false;
            foreach (string? pattern in patterns)
            {
                if (!string.IsNullOrWhiteSpace(pattern) && GlobMatch(owner.Name ?? string.Empty, pattern.Trim()))
                {
                    ownerExcluded = true;
                    break;
                }
            }
            ExcludedOwners[owner] = ownerExcluded;
        }
        if (ownerExcluded)
            return true;

        string name = primitiveName ?? string.Empty;
        if (!ExcludedPrimitiveNames.TryGetValue(owner, out Dictionary<string, bool>? primitiveCache))
            ExcludedPrimitiveNames[owner] = primitiveCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (primitiveCache.TryGetValue(name, out bool primitiveExcluded))
            return primitiveExcluded;

        foreach (string? pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                continue;
            string value = pattern.Trim();
            if (GlobMatch(name, value))
            {
                primitiveCache[name] = true;
                return true;
            }
        }
		primitiveCache[name] = false;
		return false;
	}

    private static bool IsAssumedStatic(SchematicObject owner)
    {
        if (!AssumedStaticOwners.TryGetValue(owner, out bool assumedStatic))
        {
            assumedStatic = MatchesAny(owner.Name, CurrentConfig?.PrimitiveAssumeStaticSchematicNamePatterns);
            AssumedStaticOwners[owner] = assumedStatic;
        }
        return assumedStatic;
    }

	private static bool MatchesAny(string? input, IEnumerable<string>? patterns)
	{
		if (patterns == null)
			return false;
		foreach (string? pattern in patterns)
		{
			if (!string.IsNullOrWhiteSpace(pattern) && GlobMatch(input ?? string.Empty, pattern.Trim()))
				return true;
		}
		return false;
	}

    private static bool GlobMatch(string input, string pattern)
    {
        if (pattern.IndexOfAny(['*', '?']) < 0)
            return input.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0;

        int inputIndex = 0;
        int patternIndex = 0;
        int starIndex = -1;
        int matchIndex = 0;
        while (inputIndex < input.Length)
        {
            if (patternIndex < pattern.Length &&
                (pattern[patternIndex] == '?' || char.ToUpperInvariant(pattern[patternIndex]) == char.ToUpperInvariant(input[inputIndex])))
            {
                inputIndex++;
                patternIndex++;
            }
            else if (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            {
                starIndex = patternIndex++;
                matchIndex = inputIndex;
            }
            else if (starIndex >= 0)
            {
                patternIndex = starIndex + 1;
                inputIndex = ++matchIndex;
            }
            else
                return false;
        }
        while (patternIndex < pattern.Length && pattern[patternIndex] == '*')
            patternIndex++;
        return patternIndex == pattern.Length;
    }

    private static void RestoreNative(OptimizedPrimitive item, bool spawn)
    {
        PrimitiveObjectToy primitive = item.Primitive;
        if (primitive == null)
            return;
        if (item.WasDeactivated && primitive.gameObject != null)
            primitive.gameObject.SetActive(item.WasActiveSelf);
        primitive.enabled = item.WasEnabled;
        if (primitive._renderer != null)
            primitive._renderer.enabled = item.WasRendererEnabled;
        if (primitive._collider != null)
            primitive._collider.enabled = item.WasColliderEnabled || (primitive.PrimitiveFlags & PrimitiveFlags.Collidable) != 0;
        primitive.Position = primitive.transform.localPosition;
        primitive.Rotation = primitive.transform.localRotation;
        primitive.Scale = primitive.transform.localScale;
        primitive.transform.hasChanged = false;
        if (spawn)
            SpawnNative(primitive);
    }

    private static void SpawnNative(PrimitiveObjectToy primitive)
    {
        if (primitive == null)
            return;

        // 休眠状態で作った個体。有効化で Awake が、次フレームの Start でメッシュとコライダーが揃う。
        if (!primitive.didAwake)
            primitive.gameObject.SetActive(true);

        if (NetworkServer.active && primitive.netIdentity != null && primitive.netIdentity.netId == 0)
        {
            NetworkServer.Spawn(primitive.gameObject);
            PrimitiveTransformSync.Track(primitive);
        }
    }

    private static bool IsOwnerGenerationAlive(SchematicObject owner, int generation)
    {
        return owner != null && owner.gameObject != null && Owners.TryGetValue(owner, out OwnerState? state) &&
            state.Generation == generation && _lifecycleCancellation?.IsCancellationRequested != true;
    }

    private static bool IsMainThread() => _mainThreadId != 0 && Thread.CurrentThread.ManagedThreadId == _mainThreadId;

    private static bool DetectExternalMeroOptimizer()
    {
        // The standalone MEROptimizer owns the same PrimitiveObjectToy spawn path. Never activate
        // both implementations; the integrated backend logs the conflict and remains disabled.
        return AppDomain.CurrentDomain.GetAssemblies().Any(assembly =>
            assembly.GetName().Name?.IndexOf("MEROptimizer", StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
