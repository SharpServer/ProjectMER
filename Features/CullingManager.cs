using System;
using System.Collections.Generic;
using CentralAuth;
using LabApi.Features.Wrappers;
using LiteNetLib;
using MEC;
using Mirror;
using Mirror.LiteNetLib4Mirror;
using PlayerRoles;
using ProjectMER.Features.Objects;
using ProjectMER.Features.Serializable.Schematics;
using UnityEngine;

namespace ProjectMER.Features;

/// <summary>
/// Applies distance/LOD visibility to native network identities and compact client primitives.
/// Unity and Mirror operations stay on the main thread; registration groups many objects behind a
/// single distance check and a global, fair send budget.
/// </summary>
public static class CullingManager
{
    // Spawn/Destroy must remain reliable and ordered for vanilla clients. Throughput is therefore
    // controlled with byte/object token buckets and AIMD feedback instead of a fixed tiny cap.
    private const float MinimumSchedulerInterval = 0.02f;
    private const float AbsoluteMinimumPrimitiveRate = 20f;
    private const float PressureSampleInterval = 0.25f;
    private const int TransitionAttemptMultiplier = 4;

    private sealed class CullEntry
    {
        public NetworkIdentity? Identity;
        public ClientPrimitive? ClientPrimitive;
        public int Order;

        public bool IsPrimitive => ClientPrimitive != null;
        public bool IsAlive => Identity != null || ClientPrimitive is { IsDestroyed: false };
    }

    private sealed class CullGroup
    {
        public string Key = string.Empty;
        public Transform? Anchor;
        public Vector3 LocalAnchor;
        public bool UsesLocalAnchor;
        public bool IsPrimitiveGroup;
        public bool AlwaysVisible;
        public SpatialCell? Cell;
        public bool HasCollidablePrimitive;
        public float DrawPriority;
        public SchematicObject? Owner;
        public float HighDetailDistance;
        public float MediumDetailDistance;
        public float CullingDistance;
        public float Hysteresis;
        public bool PersistLowestLod;
        public float HardCullDistance;
        public readonly Dictionary<int, List<CullEntry>> Lods = [];
        public bool EntriesUnsorted = true;
        private Vector3 _ownedAnchorPosition;

        /// <summary>
        /// アンカーのワールド座標。スキマティック所属のグループは <see cref="RefreshMovedGroups"/> が
        /// 移動を検知したときだけ更新する値を使い、距離判定のたびに Transform へ問い合わせない。
        /// </summary>
        public Vector3 AnchorPosition => Owner is null ? ReadAnchorPosition() : _ownedAnchorPosition;

        public void RefreshAnchorPosition() => _ownedAnchorPosition = ReadAnchorPosition();

        private Vector3 ReadAnchorPosition()
        {
            if (Anchor == null)
                return Vector3.zero;
            return UsesLocalAnchor ? Anchor.TransformPoint(LocalAnchor) : Anchor.position;
        }

        public int LowestLod
        {
            get
            {
                int result = -1;
                foreach (int lod in Lods.Keys)
                    result = Math.Max(result, lod);
                return result;
            }
        }

        public IReadOnlyList<CullEntry> GetLod(int lod)
        {
            if (lod < 0 || !Lods.TryGetValue(lod, out List<CullEntry>? entries))
                return Array.Empty<CullEntry>();

            entries.RemoveAll(entry => !entry.IsAlive);
            if (!EntriesUnsorted)
                return entries;

            // 除去は順序を崩さないので、並べ替えは登録内容が変わったときだけでよい。
            EntriesUnsorted = false;
            foreach (List<CullEntry> lodEntries in Lods.Values)
                SortEntries(lodEntries);
            return entries;
        }

        private static void SortEntries(List<CullEntry> entries)
        {
            entries.Sort((left, right) =>
            {
                ClientPrimitive? leftPrimitive = left.ClientPrimitive;
                ClientPrimitive? rightPrimitive = right.ClientPrimitive;
                if (leftPrimitive != null && rightPrimitive != null)
                {
                    if (leftPrimitive.IsCollidable != rightPrimitive.IsCollidable)
                        return leftPrimitive.IsCollidable ? -1 : 1;
                    int collisionPriority = rightPrimitive.CollisionPriority.CompareTo(leftPrimitive.CollisionPriority);
                    if (collisionPriority != 0)
                        return collisionPriority;
                    int sizePriority = rightPrimitive.SizePriority.CompareTo(leftPrimitive.SizePriority);
                    if (sizePriority != 0)
                        return sizePriority;
                }
                return left.Order.CompareTo(right.Order);
            });
        }

        public int SelectLod(float squaredDistance, int currentLod)
        {
            if (AlwaysVisible)
                return Lods.ContainsKey(0) ? 0 : LowestLod;

            float limit = CullingDistance + (currentLod >= 0 ? Hysteresis : 0f);
            if (squaredDistance > limit * limit)
            {
                if (PersistLowestLod && Lods.Count > 1)
                {
                    float hardLimit = Mathf.Max(HardCullDistance, limit);
                    if (squaredDistance <= hardLimit * hardLimit)
                        return LowestLod;
                }
                return -1;
            }

            int requested;
            if (currentLod == 0 && IsWithin(squaredDistance, HighDetailDistance + Hysteresis))
                requested = 0;
            else if (currentLod == 1 && IsWithin(squaredDistance, MediumDetailDistance + Hysteresis))
                requested = IsWithin(squaredDistance, HighDetailDistance) ? 0 : 1;
            else
                requested = IsWithin(squaredDistance, HighDetailDistance)
                    ? 0
                    : IsWithin(squaredDistance, MediumDetailDistance) ? 1 : 2;

            if (Lods.ContainsKey(requested))
                return requested;
            if (Lods.ContainsKey(0))
                return 0;

            int nearest = -1;
            int nearestDelta = int.MaxValue;
            foreach (int lod in Lods.Keys)
            {
                int delta = Math.Abs(lod - requested);
                if (delta >= nearestDelta)
                    continue;
                nearest = lod;
                nearestDelta = delta;
            }
            return nearest;
        }

        private static bool IsWithin(float squaredDistance, float distance) =>
            squaredDistance <= distance * distance;
    }

    private sealed class ViewState
    {
        public int CurrentLod = -1;
        public int TargetLod = -1;
        public int RequestedLod = -1;
        public int ShowIndex;
        public int HideIndex;
        public IReadOnlyList<CullEntry> Showing = Array.Empty<CullEntry>();
        public IReadOnlyList<CullEntry> Hiding = Array.Empty<CullEntry>();
        public bool IsTransitioning;
        public float LastSquaredDistance = float.PositiveInfinity;
        public int PendingDowngradeLod = NoPendingDowngrade;
        public float PendingDowngradeSince;
    }

    private sealed class PlayerState
    {
        public readonly Dictionary<CullGroup, ViewState> Views = [];
        public readonly HashSet<CullGroup> ScanGroups = [];
        public readonly List<TransitionWork> Transitions = [];
        public readonly List<CullGroup> StaleGroups = [];
        public int IdentityTransitionCursor;
        public int PrimitiveTransitionCursor;
        public float PrimitiveTokens;
        public float PrimitiveByteTokens;
        public float PrimitiveRate;
        public float LastTokenUpdate;
        public float NextPressureSample;
        public float BaselineRttMs = float.PositiveInfinity;
        public bool PausePrimitiveSends;
        public bool NeedsResync;
        public bool ForceScan;
        public bool HasTransitions;
        public float NextScan;
    }

    private readonly struct SendUsage
    {
        public readonly int Operations;
        public readonly int CostUnits;
        public readonly int Bytes;

        public SendUsage(int operations, int costUnits, int bytes)
        {
            Operations = operations;
            CostUnits = costUnits;
            Bytes = bytes;
        }
    }

    private readonly struct ConnectionPressure
    {
        public readonly float RttMs;
        public readonly int ReliableQueue;
        public readonly int PendingBatchBytes;

        public ConnectionPressure(float rttMs, int reliableQueue, int pendingBatchBytes)
        {
            RttMs = rttMs;
            ReliableQueue = reliableQueue;
            PendingBatchBytes = pendingBatchBytes;
        }
    }

    private enum EntryApplyResult
    {
        Sent,
        Complete,
        RetryLater,
    }

    private sealed class OwnerIndexState
    {
        public SchematicObject Owner = null!;
        public Vector3 Position;
        public Quaternion Rotation;
        public Vector3 Scale;
        public readonly List<CullGroup> Groups = [];
    }

    private readonly struct TransitionWork
    {
        public readonly CullGroup Group;
        public readonly ViewState State;

        public TransitionWork(CullGroup group, ViewState state)
        {
            Group = group;
            State = state;
        }
    }

    private readonly struct SpatialCell : IEquatable<SpatialCell>
    {
        public readonly int X;
        public readonly int Y;
        public readonly int Z;

        public SpatialCell(int x, int y, int z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public bool Equals(SpatialCell other) => X == other.X && Y == other.Y && Z == other.Z;
        public override bool Equals(object? obj) => obj is SpatialCell other && Equals(other);
        public override int GetHashCode()
        {
            unchecked
            {
                int hash = X;
                hash = (hash * 397) ^ Y;
                return (hash * 397) ^ Z;
            }
        }
    }

    private static readonly Dictionary<string, CullGroup> Groups = [];
    private static readonly Dictionary<NetworkIdentity, CullGroup> IdentityGroups = [];
    private static readonly Dictionary<ClientPrimitive, CullGroup> ClientPrimitiveGroups = [];
    private static readonly Dictionary<NetworkConnectionToClient, PlayerState> PlayerStates = [];
    private static readonly Dictionary<SpatialCell, HashSet<CullGroup>> SpatialBuckets = [];
    private static readonly Dictionary<SchematicObject, OwnerIndexState> OwnerIndexes = [];
    private static readonly HashSet<CullGroup> DynamicGroups = [];
    private static readonly HashSet<CullGroup> AlwaysVisibleGroups = [];
    private static readonly List<(Player Player, NetworkConnectionToClient Connection)> ReadyPlayers = [];
    private static readonly HashSet<NetworkConnectionToClient> AliveConnections = [];
    private static readonly List<NetworkConnectionToClient> DisconnectedConnections = [];
	private static readonly List<CullGroup> GroupScratch = [];
	private static readonly List<SchematicObject> OwnerScratch = [];
	private static readonly Dictionary<string, float> PrimitiveSchematicDistances = new(StringComparer.OrdinalIgnoreCase);

    private const int NoPendingDowngrade = int.MinValue;
    private static CoroutineHandle _cullingCoroutine;
    private static bool _running;
    private static bool _textEnabled;
    private static bool _primitiveEnabled;
    private static float _defaultDistance;
    private static float _primitiveDistance;
    private static float _defaultHysteresis;
    private static float _updateInterval;
    private static float _sendInterval;
    private static int _objectsPerUpdate;
    private static int _primitiveObjectsPerUpdate;
    private static int _globalObjectsPerUpdate;
    private static int _globalPrimitiveObjectsPerUpdate;
    private static int _primitiveTransitionBurst;
    private static float _downgradeDelay;
    private static bool _persistLowestLod;
    private static float _defaultHardCullDistance;
    private static float _spatialCellSize;
    private static float _maxSpatialDistance;
    private static bool _spatialDistanceDirty;
    private static float _nextErrorLogTime;
    private static int _playerCursor;
    private static int _nextPrimitiveGroupId;
    private static float _globalPrimitiveTokens;
    private static float _globalPrimitiveRate;
    private static float _globalPrimitiveByteTokens;
    private static float _lastGlobalTokenUpdate;
    private static float _nextGlobalPressureSample;
    private static float _initialPrimitiveRate;
    private static float _minimumPrimitiveRate;
    private static int _primitiveInitialBurstObjects;
    private static float _maximumPrimitiveRate;
    private static float _initialGlobalPrimitiveRate;
    private static float _maximumGlobalPrimitiveRate;
    private static int _mirrorBatchSoftLimitBytes;
    private static int _mirrorBatchHardLimitBytes;
    private static int _primitiveByteBurst;
    private static int _globalPrimitiveByteBurst;
    private static int _maximumPrimitiveBytesPerSecond;
    private static int _maximumGlobalPrimitiveBytesPerSecond;
    private static int _reliableQueueSoftLimit;
    private static int _reliableQueueHardLimit;
    private static bool _diagnosticsEnabled;
    private static float _nextDiagnosticsLog;
    private static long _diagnosticSentObjects;
    private static long _diagnosticSentBytes;
    private static long _diagnosticPressureSamples;

    public static void PrepareStandalone(NetworkIdentity identity)
    {
        if (!_textEnabled || identity == null)
            return;

        CullGroup group = new()
        {
            Key = $"standalone:{identity.GetInstanceID()}",
            Anchor = identity.transform,
            HighDetailDistance = _defaultDistance,
            MediumDetailDistance = _defaultDistance,
            CullingDistance = _defaultDistance,
            Hysteresis = _defaultHysteresis,
            PersistLowestLod = _persistLowestLod,
            HardCullDistance = _defaultHardCullDistance,
        };
        RegisterGroup(group);
        AddIdentity(group, identity, 0, 0);
    }

    public static void PrepareSchematicText(SchematicObject schematic, SchematicBlockData block, NetworkIdentity identity)
    {
        if (!_textEnabled || schematic == null || block == null || identity == null)
            return;

        Dictionary<string, object> properties = block.Properties ?? [];
        string imageGroup = GetString(properties, "ImageGroup");
        string text = GetString(properties, "Text");
        if (string.IsNullOrWhiteSpace(imageGroup) && text.Length < 2048)
            return;

        string keyPart = string.IsNullOrWhiteSpace(imageGroup) ? $"legacy:{block.ParentId}" : imageGroup;
        string key = $"schematic:{schematic.GetInstanceID()}:{keyPart}";
        if (!Groups.TryGetValue(key, out CullGroup? group))
        {
            float cullingDistance = Math.Max(0.1f, GetFloat(properties, "ImageCullingDistance", _defaultDistance));
            float hardCullDistance = Math.Max(
                cullingDistance,
                GetFloat(properties, "ImageHardCullDistance", _defaultHardCullDistance));
            group = new CullGroup
            {
                Key = key,
                Anchor = schematic.transform,
                LocalAnchor = schematic.transform.InverseTransformPoint(identity.transform.position),
                UsesLocalAnchor = true,
                Owner = schematic,
                HighDetailDistance = Math.Max(0.1f, GetFloat(properties, "ImageHighDetailDistance", _defaultDistance)),
                MediumDetailDistance = Math.Max(0.1f, GetFloat(properties, "ImageMediumDetailDistance", _defaultDistance)),
                CullingDistance = cullingDistance,
                Hysteresis = Math.Max(0f, GetFloat(properties, "ImageCullingHysteresis", _defaultHysteresis)),
                PersistLowestLod = _persistLowestLod,
                HardCullDistance = hardCullDistance,
            };
            RegisterGroup(group);
        }

        AddIdentity(group, identity, GetInt(properties, "ImageLod", 0), GetInt(properties, "ImageTileOrder", block.ObjectId));
    }

    /// <summary>Registers one worker-planned cluster on the main thread.</summary>
    internal static void PrepareClientPrimitives(
        SchematicObject owner,
        IReadOnlyList<ClientPrimitive> primitives,
        Vector3 localCenter,
        float radius,
        bool alwaysVisible)
    {
        if (!_primitiveEnabled || owner == null || primitives == null || primitives.Count == 0)
            return;

		float baseDistance = PrimitiveSchematicDistances.TryGetValue(owner.Name ?? string.Empty, out float configuredDistance)
			? Math.Max(0.1f, configuredDistance)
			: _primitiveDistance;
		float effectiveDistance = baseDistance + Math.Max(0f, radius);
        CullGroup group = new()
        {
            Key = $"primitive:{owner.GetInstanceID()}:{_nextPrimitiveGroupId++}",
            Anchor = owner.transform,
            LocalAnchor = localCenter,
            UsesLocalAnchor = true,
            IsPrimitiveGroup = true,
            AlwaysVisible = alwaysVisible,
            Owner = owner,
            HighDetailDistance = effectiveDistance,
            MediumDetailDistance = effectiveDistance,
            CullingDistance = effectiveDistance,
            Hysteresis = _defaultHysteresis,
            HardCullDistance = effectiveDistance,
        };

        List<CullEntry> entries = [];
        group.Lods[0] = entries;
        foreach (ClientPrimitive primitive in primitives)
        {
            if (primitive == null || primitive.IsDestroyed)
                continue;
            entries.Add(new CullEntry
            {
                ClientPrimitive = primitive,
                Order = primitive.Order,
            });
            ClientPrimitiveGroups[primitive] = group;
            if (primitive.IsCollidable)
                group.HasCollidablePrimitive = true;
            group.DrawPriority = Math.Max(group.DrawPriority, primitive.CollisionPriority);
        }

        if (entries.Count == 0)
            return;
        RegisterGroup(group);
    }

    public static void RegisterCullable(NetworkIdentity identity) => PrepareStandalone(identity);

    public static bool IsCullable(NetworkIdentity identity) => identity != null && IdentityGroups.ContainsKey(identity);

    public static void UnregisterCullable(NetworkIdentity identity)
    {
        if (identity == null || !IdentityGroups.TryGetValue(identity, out CullGroup? group))
            return;

        IdentityGroups.Remove(identity);
        foreach (List<CullEntry> entries in group.Lods.Values)
            entries.RemoveAll(entry => entry.Identity == null || entry.Identity == identity);
        if (IsEmpty(group))
            RemoveGroup(group);
    }

    internal static void UnregisterClientPrimitive(ClientPrimitive primitive)
    {
        if (primitive == null || !ClientPrimitiveGroups.TryGetValue(primitive, out CullGroup? group))
            return;

        ClientPrimitiveGroups.Remove(primitive);
        foreach (NetworkConnectionToClient connection in PlayerStates.Keys)
            primitive.Hide(connection);
        foreach (List<CullEntry> entries in group.Lods.Values)
            entries.RemoveAll(entry => entry.ClientPrimitive == null || entry.ClientPrimitive == primitive);
        if (IsEmpty(group))
            RemoveGroup(group);
    }

    public static void UnregisterSchematic(SchematicObject schematic)
    {
        if (schematic == null)
            return;
        GroupScratch.Clear();
        foreach (CullGroup group in Groups.Values)
            if (group.Owner == schematic)
                GroupScratch.Add(group);
        foreach (CullGroup group in GroupScratch)
            RemoveGroup(group);
        GroupScratch.Clear();
    }

    public static void Start()
    {
        Stop();
        if (ProjectMER.Singleton?.Config == null)
            return;

        var config = ProjectMER.Singleton.Config;
        _textEnabled = config.EnableCulling && config.EnableTextToyOptimization;
        _primitiveEnabled = config.EnableCulling && config.EnablePrimitiveOptimization;
        _running = _textEnabled || _primitiveEnabled;
        _defaultDistance = Math.Max(0.1f, config.CullingDistance);
		_primitiveDistance = Math.Max(0.1f, config.PrimitiveCullingDistance);
		PrimitiveSchematicDistances.Clear();
		foreach (KeyValuePair<string, float> pair in config.PrimitiveSchematicCullingDistances ?? [])
		{
			if (!string.IsNullOrWhiteSpace(pair.Key))
				PrimitiveSchematicDistances[pair.Key.Trim()] = Math.Max(0.1f, pair.Value);
		}
        _defaultHysteresis = Math.Max(0f, config.CullingHysteresis);
        // Distance scans stay deliberately coarse, while the sender runs at network-frame
        // granularity. Its token buckets preserve small bursts and adapt the sustained rate.
        _updateInterval = Math.Max(_primitiveEnabled ? 0.1f : 0.05f, config.CullingUpdateInterval);
        _sendInterval = Math.Max(MinimumSchedulerInterval, config.CullingSendInterval);
        _objectsPerUpdate = Math.Max(1, config.CullingObjectsPerUpdate);
        _primitiveObjectsPerUpdate = Math.Max(1, config.PrimitiveObjectsPerUpdate);
        _globalObjectsPerUpdate = Math.Max(_objectsPerUpdate, config.CullingGlobalObjectsPerUpdate);
        _globalPrimitiveObjectsPerUpdate = Math.Max(
            _primitiveObjectsPerUpdate,
            config.PrimitiveGlobalObjectsPerUpdate);
        _primitiveTransitionBurst = Math.Max(1, config.PrimitiveTransitionBurstObjects);
        _minimumPrimitiveRate = Math.Max(AbsoluteMinimumPrimitiveRate, config.PrimitiveMinObjectsPerSecond);
        _initialPrimitiveRate = Math.Max(_minimumPrimitiveRate, config.PrimitiveInitialObjectsPerSecond);
        _primitiveInitialBurstObjects = Math.Max(1, config.PrimitiveInitialBurstObjects);
        _maximumPrimitiveRate = Math.Max(_initialPrimitiveRate, config.PrimitiveMaxObjectsPerSecond);
        _initialGlobalPrimitiveRate = Math.Max(_initialPrimitiveRate, config.PrimitiveGlobalInitialObjectsPerSecond);
        _maximumGlobalPrimitiveRate = Math.Max(_initialGlobalPrimitiveRate, config.PrimitiveGlobalMaxObjectsPerSecond);
        _mirrorBatchSoftLimitBytes = Math.Max(1024, config.PrimitiveBatchSoftLimitBytes);
        _mirrorBatchHardLimitBytes = Math.Max(_mirrorBatchSoftLimitBytes, config.PrimitiveBatchHardLimitBytes);
        // Keep the per-client token burst at least as large as the hard batch ceiling so a valid
        // configured batch limit is not silently made unreachable by a smaller byte bucket.
        _primitiveByteBurst = Math.Max(_mirrorBatchHardLimitBytes, config.PrimitiveByteBurstBytes);
        _globalPrimitiveByteBurst = Math.Max(_primitiveByteBurst, config.PrimitiveGlobalByteBurstBytes);
        _maximumPrimitiveBytesPerSecond = Math.Max(32 * 1024, config.PrimitiveMaxBytesPerSecond);
        _maximumGlobalPrimitiveBytesPerSecond = Math.Max(
            _maximumPrimitiveBytesPerSecond,
            config.PrimitiveGlobalMaxBytesPerSecond);
        _reliableQueueSoftLimit = Math.Max(1, config.PrimitiveReliableQueueSoftLimit);
        _reliableQueueHardLimit = Math.Max(_reliableQueueSoftLimit, config.PrimitiveReliableQueueHardLimit);
        _diagnosticsEnabled = config.PrimitiveDiagnosticsEnabled;
        _diagnosticSentObjects = 0;
        _diagnosticSentBytes = 0;
        _diagnosticPressureSamples = 0;
        _nextDiagnosticsLog = Time.realtimeSinceStartup + 10f;
        foreach (PlayerState state in PlayerStates.Values)
            state.PrimitiveRate = _initialPrimitiveRate;
        _globalPrimitiveTokens = Math.Min(
            _globalPrimitiveObjectsPerUpdate,
            Math.Max(_primitiveInitialBurstObjects, _initialGlobalPrimitiveRate * _sendInterval));
        _globalPrimitiveRate = Math.Min(GetMaximumGlobalRate(), _initialGlobalPrimitiveRate);
        _globalPrimitiveByteTokens = _globalPrimitiveByteBurst;
        _lastGlobalTokenUpdate = Time.realtimeSinceStartup;
        _nextGlobalPressureSample = _lastGlobalTokenUpdate + PressureSampleInterval;
        _downgradeDelay = Math.Max(0f, config.CullingDowngradeDelay);
        _persistLowestLod = config.CullingPersistLowestLod;
        _defaultHardCullDistance = Math.Max(_defaultDistance, config.CullingHardCullDistance);
        _spatialCellSize = Math.Max(10f, config.CullingSpatialCellSize);
        if (_primitiveEnabled)
        {
            Logger.Info(
                $"[CullingManager] Adaptive primitive sender enabled: {_initialPrimitiveRate:0}-" +
                $"{GetMaximumPlayerRate():0} work/s per client, {_globalPrimitiveRate:0}-" +
                $"{GetMaximumGlobalRate():0} global work/s, {_primitiveObjectsPerUpdate}/" +
                $"{_globalPrimitiveObjectsPerUpdate} emergency tick ceilings.");
        }
        if (_running)
            _cullingCoroutine = Timing.RunCoroutine(CullingLoop());
    }

    public static void Stop() => Stop(reconcileClientVisibility: true);

    /// <summary>
    /// Stops culling at a round boundary and forgets its internal state without
    /// sending Hide/Spawn traffic for scene objects owned by the server teardown.
    /// </summary>
    public static void ResetRoundState() => Stop(reconcileClientVisibility: false);

    private static void Stop(bool reconcileClientVisibility)
    {
        _running = false;
        Timing.KillCoroutines(_cullingCoroutine);
        _cullingCoroutine = default;
        RestoreAndClear(reconcileClientVisibility);
        _textEnabled = false;
        _primitiveEnabled = false;
    }

    /// <summary>Requests an immediate visibility scan after a spectator changes targets.</summary>
    internal static void RequestPlayerRescan(Player? player)
    {
        if (player == null || !TryGetReadyConnection(player, out NetworkConnectionToClient? connection))
            return;

        if (PlayerStates.TryGetValue(connection!, out PlayerState? state))
        {
            // A previous target may still have a partially applied transition. Reconcile against
            // what this connection actually has before calculating the new target's visibility.
            state.NeedsResync = true;
            state.ForceScan = true;
        }
    }

    private static void RegisterGroup(CullGroup group)
    {
        Groups[group.Key] = group;
        if (group.AlwaysVisible)
        {
            AlwaysVisibleGroups.Add(group);
            return;
        }

        _maxSpatialDistance = Math.Max(_maxSpatialDistance, group.CullingDistance + group.Hysteresis);
        if (group.Owner == null)
        {
            DynamicGroups.Add(group);
            return;
        }

        if (!OwnerIndexes.TryGetValue(group.Owner, out OwnerIndexState? ownerState))
        {
            ownerState = new OwnerIndexState
            {
                Owner = group.Owner,
                Position = group.Owner.transform.position,
                Rotation = group.Owner.transform.rotation,
                Scale = group.Owner.transform.lossyScale,
            };
            OwnerIndexes[group.Owner] = ownerState;
        }
        ownerState.Groups.Add(group);
        AddToSpatialBucket(group);
    }

    private static void AddIdentity(CullGroup group, NetworkIdentity identity, int lod, int order)
    {
        identity.visible = Visibility.ForceHidden;
        if (!group.Lods.TryGetValue(lod, out List<CullEntry>? entries))
            group.Lods[lod] = entries = [];
        entries.Add(new CullEntry { Identity = identity, Order = order });
        group.EntriesUnsorted = true;
        IdentityGroups[identity] = group;
    }

    private static void AddToSpatialBucket(CullGroup group)
    {
        if (group.Anchor == null)
            return;
        group.RefreshAnchorPosition();
        SpatialCell cell = GetSpatialCell(group.AnchorPosition);
        if (!SpatialBuckets.TryGetValue(cell, out HashSet<CullGroup>? bucket))
            SpatialBuckets[cell] = bucket = [];
        bucket.Add(group);
        group.Cell = cell;
    }

    private static void RemoveFromSpatialBucket(CullGroup group)
    {
        if (!group.Cell.HasValue)
            return;
        SpatialCell cell = group.Cell.Value;
        if (SpatialBuckets.TryGetValue(cell, out HashSet<CullGroup>? bucket))
        {
            bucket.Remove(group);
            if (bucket.Count == 0)
                SpatialBuckets.Remove(cell);
        }
        group.Cell = null;
    }

    private static SpatialCell GetSpatialCell(Vector3 position) => new(
        Mathf.FloorToInt(position.x / _spatialCellSize),
        Mathf.FloorToInt(position.y / _spatialCellSize),
        Mathf.FloorToInt(position.z / _spatialCellSize));

    private static bool IsEmpty(CullGroup group)
    {
        foreach (List<CullEntry> entries in group.Lods.Values)
            if (entries.Count > 0)
                return false;
        return true;
    }

    private static void RemoveGroup(CullGroup group)
    {
        if (!Groups.Remove(group.Key))
            return;

        AlwaysVisibleGroups.Remove(group);
        DynamicGroups.Remove(group);
        RemoveFromSpatialBucket(group);
        if (group.Owner != null && OwnerIndexes.TryGetValue(group.Owner, out OwnerIndexState? ownerState))
        {
            ownerState.Groups.Remove(group);
            if (ownerState.Groups.Count == 0)
                OwnerIndexes.Remove(group.Owner);
        }

        foreach (List<CullEntry> entries in group.Lods.Values)
        {
            foreach (CullEntry entry in entries)
            {
                if (entry.Identity != null)
                    IdentityGroups.Remove(entry.Identity);
                if (entry.ClientPrimitive == null)
                    continue;
                ClientPrimitiveGroups.Remove(entry.ClientPrimitive);
                foreach (NetworkConnectionToClient connection in PlayerStates.Keys)
                    entry.ClientPrimitive.Hide(connection);
            }
        }

        foreach (PlayerState playerState in PlayerStates.Values)
            playerState.Views.Remove(group);
        _spatialDistanceDirty = true;
    }

    private static IEnumerator<float> CullingLoop()
    {
        float nextScan = 0f;
        while (_running)
        {
            float now = Time.realtimeSinceStartup;
            if (now >= nextScan)
            {
                nextScan = now + _updateInterval;
                RefreshMovedGroups();
                if (_spatialDistanceDirty)
                    RecalculateMaximumSpatialDistance();
            }

            UpdateAllPlayers();
            yield return Timing.WaitForSeconds(_sendInterval);
        }
    }

    private static void UpdateAllPlayers()
    {
        ReadyPlayers.Clear();
        foreach (Player player in Player.List)
        {
            if (TryGetReadyConnection(player, out NetworkConnectionToClient? connection))
                ReadyPlayers.Add((player, connection!));
        }
        AliveConnections.Clear();
        foreach ((Player _, NetworkConnectionToClient connection) in ReadyPlayers)
            AliveConnections.Add(connection);
        DisconnectedConnections.Clear();
        foreach (NetworkConnectionToClient connection in PlayerStates.Keys)
            if (!AliveConnections.Contains(connection))
                DisconnectedConnections.Add(connection);
        foreach (NetworkConnectionToClient connection in DisconnectedConnections)
        {
            if (NetworkServer.connections.TryGetValue(connection.connectionId, out NetworkConnectionToClient? current) &&
                ReferenceEquals(current, connection))
            {
                // Authentication/round transitions can temporarily leave a live connection non-ready.
                // Preserve the desired state, then destroy/re-show it through the paced sender once
                // ReadyClient returns. This works whether the client kept or reset its spawned world.
                if (PlayerStates.TryGetValue(connection, out PlayerState? suspendedState))
                    suspendedState.NeedsResync = true;
                continue;
            }
            foreach (ClientPrimitive primitive in ClientPrimitiveGroups.Keys)
            {
                primitive.Hide(connection);
                primitive.ForgetViewer(connection);
            }
            PlayerStates.Remove(connection);
        }
        DisconnectedConnections.Clear();

        if (ReadyPlayers.Count == 0)
            return;

        float now = Time.realtimeSinceStartup;
        int identityGlobalBudget = _globalObjectsPerUpdate;
        int primitiveGlobalBudget = GetGlobalPrimitiveBudget(now);
        int primitiveGlobalByteBudget = Mathf.FloorToInt(_globalPrimitiveByteTokens);
        int primitiveGlobalUsed = 0;
        int primitiveGlobalBytesUsed = 0;
        int start = _playerCursor % ReadyPlayers.Count;
        int lastServed = -1;
        for (int offset = 0; offset < ReadyPlayers.Count; offset++)
        {
            int playerIndex = (start + offset) % ReadyPlayers.Count;
            (Player player, NetworkConnectionToClient connection) = ReadyPlayers[playerIndex];
            try
            {
                int bytesBefore = primitiveGlobalByteBudget;
                int used = UpdatePlayer(
                    player,
                    connection,
                    ref identityGlobalBudget,
                    ref primitiveGlobalBudget,
                    ref primitiveGlobalByteBudget,
                    now,
                    out bool served);
                primitiveGlobalUsed += used;
                primitiveGlobalBytesUsed += bytesBefore - primitiveGlobalByteBudget;
                if (served)
                    lastServed = playerIndex;
            }
            catch (Exception exception)
            {
                if (Time.realtimeSinceStartup < _nextErrorLogTime)
                    continue;
                _nextErrorLogTime = Time.realtimeSinceStartup + 30f;
                Logger.Error($"[CullingManager] Update failed (further errors suppressed for 30s): {exception}");
            }
        }
        _globalPrimitiveTokens = Math.Max(0f, _globalPrimitiveTokens - primitiveGlobalUsed);
        _globalPrimitiveByteTokens = Math.Max(0f, _globalPrimitiveByteTokens - primitiveGlobalBytesUsed);
        if (_diagnosticsEnabled && Time.realtimeSinceStartup >= _nextDiagnosticsLog)
        {
            _nextDiagnosticsLog = Time.realtimeSinceStartup + 10f;
            PrimitiveOptimizationManager.DiagnosticsSnapshot snapshot =
                PrimitiveOptimizationManager.GetDiagnosticsSnapshot();
            int pendingTransitions = 0;
            long pendingObjects = 0;
            int pausedPlayers = 0;
            float minimumPlayerRate = float.PositiveInfinity;
            float maximumPlayerRate = 0f;
            foreach (PlayerState state in PlayerStates.Values)
            {
                if (state.PausePrimitiveSends)
                    pausedPlayers++;
                minimumPlayerRate = Math.Min(minimumPlayerRate, state.PrimitiveRate);
                maximumPlayerRate = Math.Max(maximumPlayerRate, state.PrimitiveRate);
                foreach (ViewState view in state.Views.Values)
                {
                    if (view.IsTransitioning)
                    {
                        pendingTransitions++;
                        pendingObjects += Math.Max(0, view.Showing.Count - view.ShowIndex);
                        pendingObjects += Math.Max(0, view.Hiding.Count - view.HideIndex);
                    }
                }
            }
            if (float.IsPositiveInfinity(minimumPlayerRate))
                minimumPlayerRate = 0f;
            Logger.Info($"[CullingManager] Primitive snapshot optimized={snapshot.OptimizedPrimitives} fallback={snapshot.FallbackPrimitives} " +
                $"deactivated={snapshot.DeactivatedPrimitives} pendingGroups={snapshot.PendingGroups} pending={snapshot.PendingPrimitives} completed={snapshot.CompletedGroups} " +
                $"groups={ClientPrimitiveGroups.Count} players={PlayerStates.Count} transitions={pendingTransitions} pendingObjects={pendingObjects} " +
                $"playerRate={minimumPlayerRate:0}-{maximumPlayerRate:0} paused={pausedPlayers} " +
                $"rate={_globalPrimitiveRate:0} sent={_diagnosticSentObjects} bytes={_diagnosticSentBytes} pressure={_diagnosticPressureSamples}.");
            _diagnosticSentObjects = 0;
            _diagnosticSentBytes = 0;
            _diagnosticPressureSamples = 0;
        }
        _playerCursor = ((lastServed >= 0 ? lastServed : start) + 1) % ReadyPlayers.Count;
    }

	private static void RefreshMovedGroups()
	{
		OwnerScratch.Clear();
        foreach (SchematicObject owner in OwnerIndexes.Keys)
            OwnerScratch.Add(owner);

        foreach (SchematicObject owner in OwnerScratch)
        {
            if (!OwnerIndexes.TryGetValue(owner, out OwnerIndexState? state))
                continue;
            if (owner == null)
            {
                foreach (CullGroup group in state.Groups.ToArray())
                    RemoveGroup(group);
                OwnerIndexes.Remove(owner!);
                continue;
            }
            Transform tf = owner.transform;
            if ((tf.position - state.Position).sqrMagnitude <= 0.0001f &&
                Quaternion.Angle(tf.rotation, state.Rotation) <= 0.05f &&
                (tf.lossyScale - state.Scale).sqrMagnitude <= 0.0001f)
                continue;

            foreach (CullGroup group in state.Groups)
            {
                RemoveFromSpatialBucket(group);
                AddToSpatialBucket(group);
            }
            state.Position = tf.position;
            state.Rotation = tf.rotation;
            state.Scale = tf.lossyScale;
        }
        OwnerScratch.Clear();
    }

    private static void RecalculateMaximumSpatialDistance()
    {
        float maximum = 0f;
        foreach (CullGroup group in Groups.Values)
        {
            if (!group.AlwaysVisible)
                maximum = Math.Max(maximum, group.CullingDistance + group.Hysteresis);
        }
        _maxSpatialDistance = maximum;
        _spatialDistanceDirty = false;
    }

    private static int UpdatePlayer(
        Player player,
        NetworkConnectionToClient connection,
        ref int identityGlobalBudget,
        ref int primitiveGlobalBudget,
        ref int primitiveGlobalByteBudget,
        float now,
        out bool served)
    {
        served = false;
        if (!PlayerStates.TryGetValue(connection, out PlayerState? playerState))
        {
            PlayerStates[connection] = playerState = new PlayerState
            {
                PrimitiveRate = _initialPrimitiveRate,
                PrimitiveTokens = Math.Min(
                    _primitiveObjectsPerUpdate,
                    Math.Max(_primitiveInitialBurstObjects, _initialPrimitiveRate * _sendInterval)),
                PrimitiveByteTokens = _primitiveByteBurst,
                LastTokenUpdate = now,
                NextPressureSample = now,
                NextScan = now,
            };
        }

        if (playerState.NeedsResync)
            PrepareConnectionResync(playerState, connection);

        bool forceScan = playerState.ForceScan;
        if (now >= playerState.NextScan || forceScan)
        {
            // 全員の距離判定が同じティックに重ならないよう、接続ごとに位相をずらす。
            float phase = connection.connectionId % 5 / 5f * _updateInterval;
            playerState.NextScan = (Mathf.Floor((now - phase) / _updateInterval) + 1f) * _updateInterval + phase;
            playerState.ForceScan = false;
            ScanPlayer(player, playerState, forceScan);
        }

        playerState.Transitions.Clear();
        if (playerState.HasTransitions)
        {
            foreach (KeyValuePair<CullGroup, ViewState> pair in playerState.Views)
                if (pair.Value.IsTransitioning)
                    playerState.Transitions.Add(new TransitionWork(pair.Key, pair.Value));
            playerState.Transitions.Sort(CompareTransitions);
            playerState.HasTransitions = playerState.Transitions.Count > 0;
        }

        int identityBudget = Math.Min(_objectsPerUpdate, identityGlobalBudget);
        SendUsage identityUsage = ProcessTransitionLane(
            playerState.Transitions,
            connection,
            primitiveLane: false,
            identityBudget,
            int.MaxValue,
            ref playerState.IdentityTransitionCursor);
        identityGlobalBudget -= identityUsage.CostUnits;
        served = identityUsage.Operations > 0;

        UpdatePrimitiveController(playerState, connection, now);
        if (primitiveGlobalBudget <= 0 || playerState.PausePrimitiveSends)
            return 0;

        int primitiveBudget = Math.Min(
            Math.Min(_primitiveObjectsPerUpdate, primitiveGlobalBudget),
            Mathf.FloorToInt(playerState.PrimitiveTokens));
        int pendingBatchBytes = GetPendingBatchBytes(connection);
        int primitiveByteBudget = Math.Min(
            Math.Min(Mathf.FloorToInt(playerState.PrimitiveByteTokens), primitiveGlobalByteBudget),
            Math.Max(0, _mirrorBatchHardLimitBytes - pendingBatchBytes));
        if (primitiveBudget <= 0 || primitiveByteBudget <= 0)
            return 0;

        SendUsage primitiveUsage = ProcessTransitionLane(
            playerState.Transitions,
            connection,
            primitiveLane: true,
            primitiveBudget,
            primitiveByteBudget,
            ref playerState.PrimitiveTransitionCursor);
        primitiveGlobalBudget -= primitiveUsage.CostUnits;
        primitiveGlobalByteBudget -= primitiveUsage.Bytes;
        playerState.PrimitiveTokens = Math.Max(0f, playerState.PrimitiveTokens - primitiveUsage.CostUnits);
        playerState.PrimitiveByteTokens = Math.Max(0f, playerState.PrimitiveByteTokens - primitiveUsage.Bytes);
        served |= primitiveUsage.Operations > 0;
        _diagnosticSentObjects += primitiveUsage.Operations;
        _diagnosticSentBytes += primitiveUsage.Bytes;
        return primitiveUsage.CostUnits;
    }

    private static void PrepareConnectionResync(PlayerState playerState, NetworkConnectionToClient connection)
    {
        foreach (KeyValuePair<CullGroup, ViewState> pair in playerState.Views)
        {
            CullGroup group = pair.Key;
            ViewState state = pair.Value;
            int desiredLod = state.IsTransitioning ? state.RequestedLod : state.CurrentLod;
            List<CullEntry> visible = [];
            foreach (List<CullEntry> entries in group.Lods.Values)
            {
                foreach (CullEntry entry in entries)
                {
                    bool isVisible = entry.ClientPrimitive != null
                        ? entry.ClientPrimitive.IsVisibleTo(connection)
                        : entry.Identity != null && entry.Identity.isServer &&
                            entry.Identity.observers.ContainsKey(connection.connectionId);
                    if (isVisible && !visible.Contains(entry))
                        visible.Add(entry);
                }
            }

            state.CurrentLod = visible.Count > 0 ? 0 : -1;
            state.TargetLod = -1;
            state.RequestedLod = desiredLod;
            state.Showing = Array.Empty<CullEntry>();
            state.Hiding = visible;
            state.ShowIndex = 0;
            state.HideIndex = 0;
            state.IsTransitioning = visible.Count > 0 || desiredLod >= 0;
            playerState.HasTransitions |= state.IsTransitioning;
            state.PendingDowngradeLod = NoPendingDowngrade;
        }
        playerState.NeedsResync = false;
    }

    private static SendUsage ProcessTransitionLane(
        List<TransitionWork> transitions,
        NetworkConnectionToClient connection,
        bool primitiveLane,
        int operationBudget,
        int byteBudget,
        ref int cursor)
    {
        if (operationBudget <= 0 || byteBudget <= 0 || transitions.Count == 0)
            return default;

        int index = cursor % transitions.Count;
        int attempts = 0;
        int maxAttempts = Math.Max(
            transitions.Count,
            operationBudget * TransitionAttemptMultiplier + transitions.Count);
        int operations = 0;
        int costUnits = 0;
        int bytes = 0;

        while (costUnits < operationBudget && bytes < byteBudget && attempts < maxAttempts)
        {
            TransitionWork transition = transitions[index];
            index = (index + 1) % transitions.Count;
            attempts++;
            if (transition.Group.IsPrimitiveGroup != primitiveLane || !transition.State.IsTransitioning)
                continue;

            SendUsage usage = ProcessTransition(
                transition.Group,
                transition.State,
                connection,
                operationBudget - costUnits,
                byteBudget - bytes,
                primitiveLane ? _primitiveTransitionBurst : 1);
            operations += usage.Operations;
            costUnits += usage.CostUnits;
            bytes += usage.Bytes;
        }

        // Advance to the item after the last one examined, not merely one player/group per tick.
        // This bounds wait time even when the global budget is exhausted by a large active set.
        cursor = index;
        return new SendUsage(operations, costUnits, bytes);
    }

    private static void UpdatePrimitiveController(
        PlayerState state,
        NetworkConnectionToClient connection,
        float now)
    {
        float elapsed = Mathf.Clamp(now - state.LastTokenUpdate, 0f, 0.5f);
        state.LastTokenUpdate = now;

        if (now >= state.NextPressureSample)
        {
            state.NextPressureSample = now + PressureSampleInterval;
            ConnectionPressure pressure = GetConnectionPressure(connection);
            _diagnosticPressureSamples++;
            if (pressure.RttMs > 0f)
            {
                if (float.IsPositiveInfinity(state.BaselineRttMs) || pressure.RttMs < state.BaselineRttMs)
                    state.BaselineRttMs = pressure.RttMs;
                else if (pressure.ReliableQueue == 0 && pressure.PendingBatchBytes < _mirrorBatchSoftLimitBytes)
                    state.BaselineRttMs = Mathf.Lerp(state.BaselineRttMs, pressure.RttMs, 0.05f);
            }

            float baseline = float.IsPositiveInfinity(state.BaselineRttMs)
                ? Math.Max(1f, pressure.RttMs)
                : state.BaselineRttMs;
            bool hardPressure = pressure.PendingBatchBytes >= _mirrorBatchHardLimitBytes ||
                pressure.ReliableQueue >= _reliableQueueHardLimit ||
                pressure.RttMs > Math.Max(baseline * 3f, baseline + 180f);
            bool softPressure = pressure.PendingBatchBytes >= _mirrorBatchSoftLimitBytes ||
                pressure.ReliableQueue >= _reliableQueueSoftLimit ||
                pressure.RttMs > Math.Max(baseline * 1.75f, baseline + 75f) ||
                Time.unscaledDeltaTime > 0.025f;

            float maximumRate = GetMaximumPlayerRate();
            if (hardPressure)
                state.PrimitiveRate = Math.Max(_minimumPrimitiveRate, state.PrimitiveRate * 0.5f);
            else if (softPressure)
                state.PrimitiveRate = Math.Max(_minimumPrimitiveRate, state.PrimitiveRate * 0.8f);
            else
                state.PrimitiveRate = Math.Min(
                    maximumRate,
                    state.PrimitiveRate + Math.Max(5f, state.PrimitiveRate * 0.04f));

            state.PausePrimitiveSends = hardPressure;
        }

        state.PrimitiveRate = Math.Min(state.PrimitiveRate, GetMaximumPlayerRate());
        if (state.PausePrimitiveSends)
        {
            state.PrimitiveTokens = Math.Min(
                state.PrimitiveTokens,
                Math.Max(2f, state.PrimitiveRate * _sendInterval));
            state.PrimitiveByteTokens = Math.Min(state.PrimitiveByteTokens, 8 * 1024f);
            return;
        }
        state.PrimitiveTokens = Math.Min(
            _primitiveObjectsPerUpdate,
            state.PrimitiveTokens + state.PrimitiveRate * elapsed);
        float byteRate = Mathf.Clamp(
            state.PrimitiveRate * 512f,
            32 * 1024f,
            _maximumPrimitiveBytesPerSecond);
        state.PrimitiveByteTokens = Math.Min(
            _primitiveByteBurst,
            state.PrimitiveByteTokens + byteRate * elapsed);
    }

    private static ConnectionPressure GetConnectionPressure(NetworkConnectionToClient connection)
    {
        float rttMs = connection.rtt > 0d ? (float)(connection.rtt * 1000d) : 0f;
        int reliableQueue = 0;
        try
        {
            if (LiteNetLib4MirrorServer.Peers != null &&
                LiteNetLib4MirrorServer.Peers.TryGetValue(connection.connectionId, out NetPeer? peer) &&
                peer != null)
            {
                if (peer.Ping > 0)
                    rttMs = Math.Max(rttMs, peer.Ping);
                reliableQueue = peer.GetPacketsCountInReliableQueue(0, ordered: true);
                const int reliableOrderedChannelIndex = 2;
                if (peer._channels.Length > reliableOrderedChannelIndex &&
                    peer._channels[reliableOrderedChannelIndex] is ReliableChannel reliableChannel)
                {
                    lock (reliableChannel._pendingPackets)
                    {
                        foreach (ReliableChannel.PendingPacket packet in reliableChannel._pendingPackets)
                            if (!packet.IsEmpty)
                                reliableQueue++;
                    }
                }
            }
        }
        catch
        {
            // Mirror RTT and batch bytes remain transport-independent fallbacks.
        }

        return new ConnectionPressure(rttMs, reliableQueue, GetPendingBatchBytes(connection));
    }

    private static int GetPendingBatchBytes(NetworkConnectionToClient connection)
    {
        if (!connection.batches.TryGetValue(Channels.Reliable, out Batcher? batcher))
            return 0;

        long total = batcher.batch?.Position ?? 0;
        foreach (NetworkWriterPooled writer in batcher.batches)
            total += writer?.Position ?? 0;
        return total >= int.MaxValue ? int.MaxValue : (int)total;
    }

    private static int GetGlobalPrimitiveBudget(float now)
    {
        float elapsed = Mathf.Clamp(now - _lastGlobalTokenUpdate, 0f, 0.5f);
        _lastGlobalTokenUpdate = now;
        if (now >= _nextGlobalPressureSample)
        {
            _nextGlobalPressureSample = now + PressureSampleInterval;
            // 1 人あたりの最低レートを全員分は必ず確保する。固定の下限だと、人数が多いときや
            // マップロードで一時的にフレームが伸びた直後に、全員の表示が極端に遅くなる。
            float floor = Math.Min(
                _initialGlobalPrimitiveRate,
                Math.Max(_initialPrimitiveRate, _minimumPrimitiveRate * ReadyPlayers.Count));
            if (Time.unscaledDeltaTime > 0.03f)
                _globalPrimitiveRate = Math.Max(floor, _globalPrimitiveRate * 0.5f);
            else if (Time.unscaledDeltaTime > 0.022f)
                _globalPrimitiveRate = Math.Max(floor, _globalPrimitiveRate * 0.8f);
            else if (_globalPrimitiveRate < _initialGlobalPrimitiveRate)
                // 一時的な負荷から初期レートまでは素早く戻し、そこから先だけ慎重に上げる。
                _globalPrimitiveRate = Math.Min(_initialGlobalPrimitiveRate, Math.Max(floor, _globalPrimitiveRate * 1.5f));
            else
                _globalPrimitiveRate = Math.Min(
                    GetMaximumGlobalRate(),
                    _globalPrimitiveRate + Math.Max(20f, _globalPrimitiveRate * 0.04f));
        }

        _globalPrimitiveRate = Math.Min(_globalPrimitiveRate, GetMaximumGlobalRate());
        _globalPrimitiveTokens = Math.Min(
            _globalPrimitiveObjectsPerUpdate,
            _globalPrimitiveTokens + _globalPrimitiveRate * elapsed);
        float globalByteRate = Mathf.Clamp(
            _globalPrimitiveRate * 512f,
            256 * 1024f,
            _maximumGlobalPrimitiveBytesPerSecond);
        _globalPrimitiveByteTokens = Math.Min(
            _globalPrimitiveByteBurst,
            _globalPrimitiveByteTokens + globalByteRate * elapsed);
        return Mathf.FloorToInt(_globalPrimitiveTokens);
    }

    private static float GetMaximumPlayerRate() => Math.Max(
        _minimumPrimitiveRate,
        Math.Min(_maximumPrimitiveRate, _primitiveObjectsPerUpdate / _sendInterval));

    private static float GetMaximumGlobalRate() => Math.Max(
        _initialPrimitiveRate,
        Math.Min(_maximumGlobalPrimitiveRate, _globalPrimitiveObjectsPerUpdate / _sendInterval));

    private static void ScanPlayer(Player player, PlayerState playerState, bool forceImmediate)
    {
        bool hasViewPosition = TryGetViewPosition(player, out Vector3 viewPosition);
        HashSet<CullGroup> scanGroups = playerState.ScanGroups;
        scanGroups.Clear();
        scanGroups.UnionWith(AlwaysVisibleGroups);
        scanGroups.UnionWith(DynamicGroups);

        if (hasViewPosition)
        {
            SpatialCell min = GetSpatialCell(viewPosition - Vector3.one * _maxSpatialDistance);
            SpatialCell max = GetSpatialCell(viewPosition + Vector3.one * _maxSpatialDistance);
            for (int x = min.X; x <= max.X; x++)
                for (int y = min.Y; y <= max.Y; y++)
                    for (int z = min.Z; z <= max.Z; z++)
                        if (SpatialBuckets.TryGetValue(new SpatialCell(x, y, z), out HashSet<CullGroup>? bucket))
                            scanGroups.UnionWith(bucket);
        }

        foreach (KeyValuePair<CullGroup, ViewState> pair in playerState.Views)
            if (pair.Value.CurrentLod >= 0 || pair.Value.TargetLod >= 0 || pair.Value.IsTransitioning)
                scanGroups.Add(pair.Key);

        float now = Time.realtimeSinceStartup;
        foreach (CullGroup group in scanGroups)
        {
            // 距離判定つきのスキマティック所属グループは、破棄を RefreshMovedGroups が片付ける。
            if ((group.AlwaysVisible || group.Owner is null) && group.Anchor == null)
                continue;
            if (!playerState.Views.TryGetValue(group, out ViewState? state))
                playerState.Views[group] = state = new ViewState();

            float squaredDistance = group.AlwaysVisible
                ? 0f
                : hasViewPosition
                    ? (viewPosition - group.AnchorPosition).sqrMagnitude
                    : float.PositiveInfinity;
            state.LastSquaredDistance = squaredDistance;
            int current = state.IsTransitioning ? state.TargetLod : state.CurrentLod;
            int requested = group.SelectLod(squaredDistance, current);
            if (forceImmediate)
                state.PendingDowngradeLod = NoPendingDowngrade;
            else if (!ShouldApplyRequest(state, current, requested, now))
                continue;

            if (!state.IsTransitioning && requested != state.CurrentLod)
            {
                BeginTransition(group, state, requested);
                playerState.HasTransitions = true;
            }
            else if (state.IsTransitioning)
                state.RequestedLod = requested;
        }

        playerState.StaleGroups.Clear();
        foreach (KeyValuePair<CullGroup, ViewState> pair in playerState.Views)
            if (!scanGroups.Contains(pair.Key) && !pair.Value.IsTransitioning && pair.Value.CurrentLod < 0)
                playerState.StaleGroups.Add(pair.Key);
        foreach (CullGroup stale in playerState.StaleGroups)
            playerState.Views.Remove(stale);
        playerState.StaleGroups.Clear();
    }

    private static bool TryGetViewPosition(Player player, out Vector3 position)
    {
        position = default;
        try
        {
            Player? spectated = player.CurrentlySpectating;
            if (spectated?.ReferenceHub != null)
            {
                position = spectated.Position;
                return true;
            }

            // A spectator has no first-person position of their own. Until a valid target is
            // selected, keep only always-visible groups instead of treating Vector3.zero as the
            // camera and streaming an unrelated part of the map.
            if (player.Role is RoleTypeId.Spectator or RoleTypeId.Overwatch)
                return false;

            position = player.Position;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int CompareTransitions(TransitionWork left, TransitionWork right)
    {
        bool leftShowing = left.State.TargetLod >= 0;
        bool rightShowing = right.State.TargetLod >= 0;
        bool leftPrimitiveHide = left.Group.IsPrimitiveGroup && !leftShowing;
        bool rightPrimitiveHide = right.Group.IsPrimitiveGroup && !rightShowing;
        if (leftPrimitiveHide != rightPrimitiveHide)
            return leftPrimitiveHide ? -1 : 1;
        if (leftShowing != rightShowing)
            return leftShowing ? -1 : 1;
        if (leftShowing && left.Group.IsPrimitiveGroup != right.Group.IsPrimitiveGroup)
            return left.Group.IsPrimitiveGroup ? -1 : 1;
        if (leftShowing && left.Group.IsPrimitiveGroup)
        {
            if (left.Group.HasCollidablePrimitive != right.Group.HasCollidablePrimitive)
                return left.Group.HasCollidablePrimitive ? -1 : 1;
            int priority = right.Group.DrawPriority.CompareTo(left.Group.DrawPriority);
            if (priority != 0)
                return priority;
        }
        return left.State.LastSquaredDistance.CompareTo(right.State.LastSquaredDistance);
    }

    private static bool ShouldApplyRequest(ViewState state, int current, int requested, float now)
    {
        if (!IsWorse(requested, current))
        {
            state.PendingDowngradeLod = NoPendingDowngrade;
            return true;
        }
        if (_downgradeDelay <= 0f)
            return true;
        if (state.PendingDowngradeLod != requested)
        {
            state.PendingDowngradeLod = requested;
            state.PendingDowngradeSince = now;
            return false;
        }
        if (now - state.PendingDowngradeSince < _downgradeDelay)
            return false;
        state.PendingDowngradeLod = NoPendingDowngrade;
        return true;
    }

    private static bool IsWorse(int requested, int current)
    {
        if (requested == current || current < 0)
            return false;
        if (requested < 0)
            return true;
        return requested > current;
    }

    private static void BeginTransition(CullGroup group, ViewState state, int targetLod)
    {
        state.TargetLod = targetLod;
        state.RequestedLod = targetLod;
        state.Showing = group.GetLod(targetLod);
        state.Hiding = group.GetLod(state.CurrentLod);
        state.ShowIndex = 0;
        state.HideIndex = 0;
        state.IsTransitioning = true;
    }

    private static SendUsage ProcessTransition(
        CullGroup group,
        ViewState state,
        NetworkConnectionToClient connection,
        int costBudget,
        int byteBudget,
        int transitionBurst)
    {
        int attempts = 0;
        int maxAttempts = Math.Max(TransitionAttemptMultiplier, costBudget * TransitionAttemptMultiplier);
        int costUnits = 0;
        int bytesUsed = 0;
        int operations = 0;
        int burstLimit = Math.Max(1, Math.Min(costBudget, transitionBurst));
        while (attempts++ < maxAttempts)
        {
            bool showing = state.ShowIndex < state.Showing.Count;
            bool hiding = !showing && state.HideIndex < state.Hiding.Count;
            if (!showing && !hiding)
            {
                state.CurrentLod = state.TargetLod;
                state.IsTransitioning = false;
                if (state.RequestedLod != state.CurrentLod)
                {
                    BeginTransition(group, state, state.RequestedLod);
                    continue;
                }
                return new SendUsage(operations, costUnits, bytesUsed);
            }

            CullEntry entry = showing ? state.Showing[state.ShowIndex] : state.Hiding[state.HideIndex];
            int units = GetEntryCostUnits(entry);
            int bytes = GetEntryBytes(entry, showing);
            // A collidable costs two units, but a valid emergency ceiling of one must still make
            // progress. Permit one weighted operation to overdraw and repay it on later ticks.
            if ((operations > 0 && costUnits + units > burstLimit) || bytes > byteBudget - bytesUsed)
                return new SendUsage(operations, costUnits, bytesUsed);

            EntryApplyResult result = showing
                ? TryShow(entry, connection)
                : TryHide(entry, connection);
            if (result == EntryApplyResult.RetryLater)
                return new SendUsage(operations, costUnits, bytesUsed);

            if (showing)
                state.ShowIndex++;
            else
                state.HideIndex++;
            if (result == EntryApplyResult.Sent)
            {
                operations++;
                costUnits += units;
                bytesUsed += bytes;
                if (costUnits >= burstLimit)
                    return new SendUsage(operations, costUnits, bytesUsed);
            }
        }

        return new SendUsage(operations, costUnits, bytesUsed);
    }

    private static int GetEntryCostUnits(CullEntry entry) =>
        entry.ClientPrimitive is { IsCollidable: true } ? 2 : 1;

    private static int GetEntryBytes(CullEntry entry, bool showing)
    {
        if (entry.ClientPrimitive == null)
            return 0;
        int packed = showing
            ? entry.ClientPrimitive.SpawnMessageSize
            : entry.ClientPrimitive.DestroyMessageSize;
        // Mirror's Batcher adds a varuint length prefix; five bytes is a conservative upper bound
        // for the small primitive messages accepted by this optimizer.
        return packed + 5;
    }

    private static EntryApplyResult TryShow(CullEntry entry, NetworkConnectionToClient connection)
    {
        if (entry.ClientPrimitive != null)
        {
            if (entry.ClientPrimitive.IsDestroyed || entry.ClientPrimitive.IsVisibleTo(connection))
                return EntryApplyResult.Complete;
            return entry.ClientPrimitive.Show(connection)
                ? EntryApplyResult.Sent
                : EntryApplyResult.RetryLater;
        }

        NetworkIdentity? identity = entry.Identity;
        if (identity == null || !identity.isServer)
            return EntryApplyResult.Complete;
        if (identity.observers.ContainsKey(connection.connectionId))
            return EntryApplyResult.Complete;
        try
        {
            identity.AddObserver(connection);
            return EntryApplyResult.Sent;
        }
        catch
        {
            return EntryApplyResult.RetryLater;
        }
    }

    private static EntryApplyResult TryHide(CullEntry entry, NetworkConnectionToClient connection)
    {
        if (entry.ClientPrimitive != null)
        {
            if (entry.ClientPrimitive.IsDestroyed || !entry.ClientPrimitive.IsVisibleTo(connection))
                return EntryApplyResult.Complete;
            return entry.ClientPrimitive.Hide(connection)
                ? EntryApplyResult.Sent
                : EntryApplyResult.RetryLater;
        }

        NetworkIdentity? identity = entry.Identity;
        if (identity == null || !identity.isServer)
            return EntryApplyResult.Complete;
        if (!identity.observers.ContainsKey(connection.connectionId))
            return EntryApplyResult.Complete;
        try
        {
            connection.RemoveFromObserving(identity, false);
            identity.RemoveObserver(connection);
            return EntryApplyResult.Sent;
        }
        catch
        {
            return EntryApplyResult.RetryLater;
        }
    }

    private static bool TryGetReadyConnection(Player player, out NetworkConnectionToClient? connection)
    {
        connection = null;
        try
        {
            ReferenceHub? hub = player.ReferenceHub;
            if (hub == null || hub.Mode != ClientInstanceMode.ReadyClient || hub.netId == 0 ||
                player.Connection is not NetworkConnectionToClient ready || !ready.isReady)
                return false;
            connection = ready;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void RestoreAndClear(bool reconcileClientVisibility)
    {
		if (reconcileClientVisibility)
		{
			foreach (NetworkIdentity identity in IdentityGroups.Keys)
			{
				if (identity == null)
					continue;
				identity.visible = Visibility.Default;
				if (NetworkServer.active && identity.isServer)
					NetworkServer.RebuildObservers(identity, true);
			}

			foreach (ClientPrimitive primitive in ClientPrimitiveGroups.Keys)
				foreach (NetworkConnectionToClient connection in PlayerStates.Keys)
				{
					primitive.Hide(connection);
					primitive.ForgetViewer(connection);
				}
		}

        Groups.Clear();
        IdentityGroups.Clear();
        ClientPrimitiveGroups.Clear();
        PlayerStates.Clear();
        SpatialBuckets.Clear();
        OwnerIndexes.Clear();
        DynamicGroups.Clear();
        AlwaysVisibleGroups.Clear();
        ReadyPlayers.Clear();
        AliveConnections.Clear();
        DisconnectedConnections.Clear();
		GroupScratch.Clear();
		OwnerScratch.Clear();
		PrimitiveSchematicDistances.Clear();
		_maxSpatialDistance = 0f;
        _spatialDistanceDirty = false;
        _nextErrorLogTime = 0f;
        _playerCursor = 0;
        _nextPrimitiveGroupId = 0;
        _globalPrimitiveTokens = 0f;
        _globalPrimitiveRate = 0f;
        _globalPrimitiveByteTokens = 0f;
        _lastGlobalTokenUpdate = 0f;
        _nextGlobalPressureSample = 0f;
        _initialPrimitiveRate = 0f;
        _maximumPrimitiveRate = 0f;
        _initialGlobalPrimitiveRate = 0f;
        _maximumGlobalPrimitiveRate = 0f;
        _mirrorBatchSoftLimitBytes = 0;
        _mirrorBatchHardLimitBytes = 0;
        _primitiveByteBurst = 0;
        _globalPrimitiveByteBurst = 0;
        _primitiveTransitionBurst = 0;
        _maximumPrimitiveBytesPerSecond = 0;
        _maximumGlobalPrimitiveBytesPerSecond = 0;
        _reliableQueueSoftLimit = 0;
        _reliableQueueHardLimit = 0;
        _primitiveInitialBurstObjects = 0;
        _diagnosticsEnabled = false;
        _nextDiagnosticsLog = 0f;
        _diagnosticSentObjects = 0;
        _diagnosticSentBytes = 0;
        _diagnosticPressureSamples = 0;
    }

    private static string GetString(Dictionary<string, object> properties, string key) =>
        properties.TryGetValue(key, out object? value) ? Convert.ToString(value) ?? string.Empty : string.Empty;

    private static int GetInt(Dictionary<string, object> properties, string key, int fallback) =>
        properties.TryGetValue(key, out object? value) ? Convert.ToInt32(value) : fallback;

    private static float GetFloat(Dictionary<string, object> properties, string key, float fallback) =>
        properties.TryGetValue(key, out object? value) ? Convert.ToSingle(value) : fallback;
}
