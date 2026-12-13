using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AdminToys;
using MEC;
using Mirror;
using ProjectMER.Events.Handlers;
using ProjectMER.Features;
using ProjectMER.Features.Enums;
using ProjectMER.Features.Extensions;
using ProjectMER.Features.Serializable;
using ProjectMER.Features.Serializable.Schematics;
using UnityEngine;
using Utf8Json;
using Utils.NonAllocLINQ;
using Object = UnityEngine.Object;

namespace ProjectMER.Features.Objects;

public class SchematicObject : MonoBehaviour
{
    private readonly struct OriginalPrimitiveState
    {
        public OriginalPrimitiveState(Color color, PrimitiveFlags flags)
        {
            Color = color;
            Flags = flags;
        }

        public Color Color { get; }
        public PrimitiveFlags Flags { get; }
    }

    /// <summary>
    /// Gets the schematic name.
    /// </summary>
    public string Name { get; private set; }

    /// <summary>
    /// Gets a schematic directory path.
    /// </summary>
    public string DirectoryPath { get; private set; }

    /// <summary>
    /// Gets or sets the global position of the object.
    /// </summary>
    public Vector3 Position
    {
        get => transform.position;
        set => transform.position = value;
    }

    /// <summary>
    /// Gets or sets the global rotation of the object.
    /// </summary>
    public Quaternion Rotation
    {
        get => transform.rotation;
        set => transform.rotation = value;
    }

    /// <summary>
    /// Gets or sets the global euler angles of the object.
    /// </summary>
    public Vector3 EulerAngles
    {
        get => Rotation.eulerAngles;
        set => Rotation = Quaternion.Euler(value);
    }

    /// <summary>
    /// Gets or sets the scale of the object.
    /// </summary>
    public Vector3 Scale
    {
        get => transform.localScale;
        set => transform.localScale = value;
    }

    public IReadOnlyList<GameObject> AttachedBlocks
    {
        get
        {
            if (_attachedBlocks.Count != 0 && _attachedBlocks.All(x => x != null))
                return _attachedBlocks;

            _attachedBlocks.Clear();
            foreach (Transform tf in GetComponentsInChildren<Transform>(includeInactive: true))
            {
                if (tf == transform)
                    continue;

                _attachedBlocks.Add(tf.gameObject);
            }

            return _attachedBlocks;
        }
    }

    public IReadOnlyList<NetworkIdentity> NetworkIdentities
    {
        get
        {
            if (_networkIdentities.Count > 0 && _networkIdentities.All(x => x != null))
                return _networkIdentities;

            _networkIdentities.Clear();
            foreach (GameObject block in AttachedBlocks)
            {
                if (block.TryGetComponent(out NetworkIdentity networkIdentity))
                    _networkIdentities.Add(networkIdentity);
            }

            return _networkIdentities;
        }
    }

    public IReadOnlyList<AdminToyBase> AdminToyBases
    {
        get
        {
            if (_adminToyBases.Count > 0 && _adminToyBases.All(x => x != null))
                return _adminToyBases;

            _adminToyBases.Clear();
            foreach (NetworkIdentity netId in NetworkIdentities)
            {
                if (netId.TryGetComponent(out AdminToyBase adminToyBase))
                    _adminToyBases.Add(adminToyBase);
            }

            return _adminToyBases;
        }
    }

    public AnimationController AnimationController => AnimationController.Get(this);

    /// <summary>
    /// Gets whether the integrated MEROptimizer backend may convert this schematic's
    /// static primitive leaves to client-side objects.
    /// </summary>
    public bool AllowPrimitiveOptimization { get; private set; } = true;

    /// <summary>
    /// Changes every primitive in this schematic to the specified color.
    /// The first runtime state change promotes optimized primitives back to native
    /// network objects so subsequent changes are synchronized reliably.
    /// </summary>
    public void SetColor(Color color)
    {
        PrepareForDynamicPrimitiveState();
        ForEachPrimitive(primitive => primitive.NetworkMaterialColor = color);
    }

    /// <summary>Makes every primitive white and translucent for placement previews.</summary>
    public void SetPreviewAppearance(float opacity = 0.35f) =>
        SetColor(new Color(1f, 1f, 1f, Mathf.Clamp01(opacity)));

    /// <summary>Changes only the opacity of every primitive while preserving its current RGB color.</summary>
    public void SetOpacity(float opacity)
    {
        PrepareForDynamicPrimitiveState();
        float clampedOpacity = Mathf.Clamp01(opacity);
        ForEachPrimitive(primitive =>
        {
            Color color = primitive.NetworkMaterialColor;
            color.a = clampedOpacity;
            primitive.NetworkMaterialColor = color;
        });
    }

    /// <summary>Enables or disables rendering for every primitive in this schematic.</summary>
    public void SetVisible(bool visible)
    {
        PrepareForDynamicPrimitiveState();
        SetPrimitiveFlag(PrimitiveFlags.Visible, visible);
    }

    /// <summary>Enables or disables collision for every primitive in this schematic.</summary>
    public void SetCollidable(bool collidable)
    {
        PrepareForDynamicPrimitiveState();
        SetPrimitiveFlag(PrimitiveFlags.Collidable, collidable);
    }

    /// <summary>
    /// Restores the exported color, visibility and collision flags of every primitive.
    /// This also restores schematics initially spawned with a preview color override.
    /// </summary>
    public void RestoreOriginalState()
    {
        PrepareForDynamicPrimitiveState();
        foreach (KeyValuePair<PrimitiveObjectToy, OriginalPrimitiveState> pair in _originalPrimitiveStates)
        {
            if (pair.Key == null)
                continue;

            pair.Key.NetworkMaterialColor = pair.Value.Color;
            pair.Key.NetworkPrimitiveFlags = pair.Value.Flags;
        }
    }

    /// <summary>
    /// このスキマティックを構成する全ブロック（SchematicBlockData 由来）。
    /// </summary>
    public IReadOnlyList<SchematicBlock> Blocks
    {
        get
        {
            _blocks.RemoveAll(block => block == null);
            return _blocks;
        }
    }

    /// <summary>
    /// 名前でブロックを 1 つ検索する。完全一致（大文字小文字無視）を優先し、
    /// <paramref name="allowPartial"/> が true なら部分一致にもフォールバックする。
    /// </summary>
    public SchematicBlock? FindBlock(string name, bool allowPartial = true)
    {
        SchematicBlock? exact = null;
        SchematicBlock? partial = null;

        foreach (SchematicBlock block in Blocks)
        {
            if (string.Equals(block.BlockName, name, StringComparison.OrdinalIgnoreCase))
            {
                exact = block;
                break;
            }

            if (allowPartial && partial == null &&
                block.BlockName?.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                partial = block;
            }
        }

        return exact ?? partial;
    }

    /// <summary>
    /// 名前でブロックを列挙する。<paramref name="allowPartial"/> が true なら部分一致も含む。
    /// </summary>
    public IEnumerable<SchematicBlock> FindBlocks(string name, bool allowPartial = true)
        => Blocks.Where(block =>
            allowPartial
                ? block.BlockName?.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0
                : string.Equals(block.BlockName, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// ブロック種別（Primitive / Light / Pickup / Interactable など）で列挙する。
    /// </summary>
    public IEnumerable<SchematicBlock> FindBlocks(BlockType blockType)
        => Blocks.Where(block => block.BlockType == blockType);

    /// <summary>
    /// 条件式でブロックを列挙する。
    /// </summary>
    public IEnumerable<SchematicBlock> FindBlocks(Func<SchematicBlock, bool> predicate)
        => Blocks.Where(predicate);

    /// <summary>
    /// 指定コンポーネントを持つブロックからコンポーネントを列挙する。
    /// <paramref name="blockName"/> を指定するとブロック名（部分一致）でも絞り込む。
    /// </summary>
    public IEnumerable<T> FindBlockComponents<T>(string? blockName = null) where T : Component
    {
        foreach (SchematicBlock block in Blocks)
        {
            if (blockName != null &&
                block.BlockName?.IndexOf(blockName, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            if (block.TryGetComponent(out T component))
                yield return component;
        }
    }

    /// <summary>
    /// ObjectPrefabSchematicInfo のキーでブロックを取得する（大文字小文字無視）。
    /// </summary>
    public SchematicBlock? FindBlockByKey(string key)
        => Blocks.FirstOrDefault(block =>
            string.Equals(block.ObjectPrefabKey, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// ObjectPrefabSchematicInfo のキーを持つ（= ObjectPrefab 管理対象の）ブロックを列挙する。
    /// </summary>
    public IEnumerable<SchematicBlock> GetPrefabManagedBlocks()
        => Blocks.Where(block => block.HasObjectPrefabKey);

    /// <summary>
    /// スキマティック内オブジェクト ID からブロックを取得する。
    /// </summary>
    public SchematicBlock? GetBlockById(int objectId)
        => Blocks.FirstOrDefault(block => block.ObjectId == objectId);

    /// <summary>
    /// スキマティック内オブジェクト ID から Transform を取得する
    /// （ブロック以外のマーカー類も対象）。
    /// </summary>
    public Transform? GetTransformById(int objectId)
        => ObjectFromId.TryGetValue(objectId, out Transform tf) ? tf : null;

    // Destroy 冪等化用
    private bool _isCleanedUp;
    internal bool IsCleanedUp => _isCleanedUp;

    public SchematicObject Init(SchematicObjectDataList data, SchematicSpawnOptions? options = null)
    {
        Name = Path.GetFileNameWithoutExtension(data.Path);
        DirectoryPath = data.Path;
        AllowPrimitiveOptimization = options?.OptimizePrimitives ?? true;

        ObjectFromId = new Dictionary<int, Transform>(data.Blocks.Count + 1)
        {
            { data.RootObjectId, transform },
        };

        List<SchematicTeleportData>? teleportDataList = LoadTeleportData();
        var parentBlockIds = new HashSet<int>(data.Blocks.Select(block => block.ParentId));
        AddTeleportParentIds(parentBlockIds, teleportDataList);
        CreateRecursiveFromID(data.RootObjectId, data.Blocks, transform, parentBlockIds, options);

        AddRigidbodies();
        AddTeleports(teleportDataList);
		AddTriggerPoints();
		AddEventInvokeMarkers();
		AddObjectPrefabs();
        AddDoors();
        AddAnimators();

        Schematic.OnSchematicSpawned(new(this, Name));
        PrimitiveOptimizationManager.FinalizeSchematic(this);

        return this;
    }

    /// <summary>
    /// Init の分散実行版。ブロック生成を複数フレームへ分散し、数千～数万ブロック規模の
    /// スキマティック（例: PersonnelOfficeZone は34080ブロック）が単一フレームで
    /// メインスレッドを長時間占有するのを避ける。
    /// </summary>
    public IEnumerator<float> InitStaggered(
        SchematicObjectDataList data,
        float frameBudgetMs,
        Action<SchematicObject>? onComplete = null,
        SchematicSpawnOptions? options = null)
    {
        Name = Path.GetFileNameWithoutExtension(data.Path);
        DirectoryPath = data.Path;
        AllowPrimitiveOptimization = options?.OptimizePrimitives ?? true;

        ObjectFromId = new Dictionary<int, Transform>(data.Blocks.Count + 1)
        {
            { data.RootObjectId, transform },
        };

        // GameObject を作らず、親→子の生成順序だけを先に決定する（O(n)）。
        // 元の CreateRecursiveFromID は List.Find/FindAll を各ノードで呼ぶ O(n^2) 構造だったため、
        // ここで辞書ベースの走査に置き換え、大規模スキマティックでのアルゴリズム的な遅さも解消する。
        List<SchematicBlockData> creationOrder = BuildCreationOrder(data.RootObjectId, data.Blocks);
        List<SchematicTeleportData>? teleportDataList = LoadTeleportData();
        var parentBlockIds = new HashSet<int>(data.Blocks.Select(block => block.ParentId));
        AddTeleportParentIds(parentBlockIds, teleportDataList);

        Stopwatch stopwatch = Stopwatch.StartNew();

        foreach (SchematicBlockData block in creationOrder)
        {
            Transform parentTransform = ObjectFromId.TryGetValue(block.ParentId, out Transform parentTf) ? parentTf : transform;
            CreateObject(block, parentTransform, !parentBlockIds.Contains(block.ObjectId), options);

            if (stopwatch.Elapsed.TotalMilliseconds >= frameBudgetMs)
            {
                yield return Timing.WaitForOneFrame;
                stopwatch.Restart();
            }
        }

        AddRigidbodies();
        AddTeleports(teleportDataList);
        AddTriggerPoints();
        AddEventInvokeMarkers();
        AddObjectPrefabs();
        AddDoors();
        AddAnimators();

        Schematic.OnSchematicSpawned(new(this, Name));
        PrimitiveOptimizationManager.FinalizeSchematic(this);

        onComplete?.Invoke(this);
    }

    private void CreateRecursiveFromID(
        int id,
        List<SchematicBlockData> blocks,
        Transform parentGameObject,
        HashSet<int> parentBlockIds,
        SchematicSpawnOptions? options)
    {
        SchematicBlockData self = blocks.Find(c => c.ObjectId == id);
        Transform childGameObjectTransform = CreateObject(
            self,
            parentGameObject,
            self != null && !parentBlockIds.Contains(self.ObjectId),
            options) ?? transform;
        int[] parentSchematics = blocks.Where(bl => bl.BlockType == BlockType.Schematic).Select(bl => bl.ObjectId).ToArray();

        foreach (SchematicBlockData block in blocks.FindAll(c => c.ParentId == id))
        {
            if (parentSchematics.Contains(block.ParentId))
                continue;

            CreateRecursiveFromID(block.ObjectId, blocks, childGameObjectTransform, parentBlockIds, options);
        }
    }

    /// <summary>
    /// <see cref="CreateRecursiveFromID"/> と同じ親→子の訪問順序を、GameObject を作らずに
    /// 辞書ベースの走査（O(n)）で求める。
    /// </summary>
    private static List<SchematicBlockData> BuildCreationOrder(int rootId, List<SchematicBlockData> blocks)
    {
        var byId = new Dictionary<int, SchematicBlockData>(blocks.Count);
        var childrenByParent = new Dictionary<int, List<SchematicBlockData>>(blocks.Count);

        foreach (SchematicBlockData block in blocks)
        {
            // List.Find は重複 ObjectId のうち最初の要素を返すため、辞書側も先勝ちにして挙動を一致させる。
            if (!byId.ContainsKey(block.ObjectId))
                byId[block.ObjectId] = block;

            if (!childrenByParent.TryGetValue(block.ParentId, out List<SchematicBlockData> siblings))
            {
                siblings = new List<SchematicBlockData>();
                childrenByParent[block.ParentId] = siblings;
            }

            siblings.Add(block);
        }

        var parentSchematics = new HashSet<int>(
            blocks.Where(bl => bl.BlockType == BlockType.Schematic).Select(bl => bl.ObjectId));

        var result = new List<SchematicBlockData>(blocks.Count);
        var pending = new Stack<int>();
        pending.Push(rootId);

        while (pending.Count > 0)
        {
            int id = pending.Pop();

            if (byId.TryGetValue(id, out SchematicBlockData self))
                result.Add(self);

            if (!childrenByParent.TryGetValue(id, out List<SchematicBlockData> children))
                continue;

            // Stack は LIFO なので、元の再帰と同じ左から右の訪問順序を保つには逆順に積む。
            for (int i = children.Count - 1; i >= 0; i--)
            {
                SchematicBlockData child = children[i];
                if (parentSchematics.Contains(child.ParentId))
                    continue;

                pending.Push(child.ObjectId);
            }
        }

        return result;
    }

    private Transform? CreateObject(
        SchematicBlockData block,
        Transform parentTransform,
        bool isLeaf,
        SchematicSpawnOptions? options)
    {
        if (block == null)
            return null;

        GameObject gameObject = block.Create(this, parentTransform, isLeaf, options?.PrimitiveColorOverride);

        if (block.BlockType == BlockType.Primitive &&
            gameObject.TryGetComponent(out PrimitiveObjectToy originalPrimitive))
        {
            Color originalColor = block.Properties != null &&
                block.Properties.TryGetValue("Color", out object colorValue)
                    ? colorValue.ToString().GetColorFromString()
                    : originalPrimitive.NetworkMaterialColor;
            _originalPrimitiveStates[originalPrimitive] = new OriginalPrimitiveState(
                originalColor,
                originalPrimitive.NetworkPrimitiveFlags);
        }

        // Attach metadata before primitive eligibility is checked. ObjectPrefab-managed blocks and
        // the precomputed leaf flag must be known before deciding to suppress native NetworkSpawn.
        SchematicBlock schematicBlock = gameObject.AddComponent<SchematicBlock>();
        schematicBlock.Init(this, block);

        // NetworkIdentity を持たない GO（確率外れ Pickup / 遅延スポーナー等）は Spawn しない
		if (gameObject.TryGetComponent(out NetworkIdentity identity))
		{
			if (block.BlockType == BlockType.Text)
				CullingManager.PrepareSchematicText(this, block, identity);

            bool deferPrimitiveSpawn = gameObject.TryGetComponent(out PrimitiveObjectToy primitive) &&
                PrimitiveOptimizationManager.TryDefer(this, primitive, isLeaf);

			// Pickup.Create 等で既に Spawn 済み (netId != 0) のものを再 Spawn すると
			// "already spawned" 警告が出るだけなのでスキップする
            if (!deferPrimitiveSpawn && identity.netId == 0)
				NetworkServer.Spawn(gameObject);
		}
        _blocks.Add(schematicBlock);

        // ObjectId が重複したデータでもマップロード全体を巻き込んで失敗させない
        // (RootObjectId と衝突するケースも含む。最初に登録された Transform を優先する)
        if (!ObjectFromId.ContainsKey(block.ObjectId))
            ObjectFromId.Add(block.ObjectId, gameObject.transform);
        else
            Logger.Warn($"Schematic \"{Name}\" contains a duplicate ObjectId {block.ObjectId} (block \"{block.Name}\"). Keeping the first registered block.");

        if (block.BlockType != BlockType.Light && TryGetAnimatorController(block.AnimatorName, out RuntimeAnimatorController animatorController))
            _animators.Add(gameObject, animatorController);

        return gameObject.transform;
    }

    private bool TryGetAnimatorController(string animatorName, out RuntimeAnimatorController animatorController)
    {
        animatorController = null!;

        if (string.IsNullOrEmpty(animatorName))
            return false;

        // Unity 5 以降のアセットバンドルビルドシステムで焼いたバンドルは mainAsset を持たない (null) ため、
        // かつては x.mainAsset.name で引き当てていたところを、中身を名前で直接探す方式に変更した。
        RuntimeAnimatorController? foundController = null;

        foreach (AssetBundle bundle in AssetBundle.GetAllLoadedAssetBundles())
        {
            foreach (RuntimeAnimatorController controller in bundle.LoadAllAssets<RuntimeAnimatorController>())
            {
                if (controller.name != animatorName)
                    continue;

                foundController = controller;
                break;
            }

            if (foundController is not null)
                break;
        }

        if (foundController is null)
        {
            string path = Path.Combine(DirectoryPath, animatorName);

            if (!File.Exists(path))
            {
                Logger.Warn($"{gameObject.name} block of schematic should have a {animatorName} animator attached, but the file does not exist!");
                return false;
            }

            foreach (RuntimeAnimatorController controller in AssetBundle.LoadFromFile(path).LoadAllAssets<RuntimeAnimatorController>())
            {
                // Override-controller bundles also contain their base controller.
                // Load the exact controller selected during schematic authoring.
                if (controller.name != animatorName)
                    continue;
                foundController = controller;
                break;
            }

            if (foundController is null)
            {
                Logger.Warn($"{gameObject.name} block of schematic references the {animatorName} animator, but the bundle contains no RuntimeAnimatorController with that name!");
                return false;
            }
        }

        animatorController = foundController;
        return true;
    }

    private bool AddAnimators()
    {
        bool isAnimated = false;
        if (!_animators.IsEmpty())
        {
            isAnimated = true;
            foreach (KeyValuePair<GameObject, RuntimeAnimatorController> pair in _animators)
                {
                pair.Key.AddComponent<Animator>().runtimeAnimatorController = pair.Value;
                pair.Key.AddComponent<AnimatedPropertySync>();
            }
        }

        _animators.Clear();
        AssetBundle.UnloadAllAssetBundles(false);
        return isAnimated;
    }

    private List<SchematicTeleportData>? LoadTeleportData()
    {
        string teleportPath = Path.Combine(DirectoryPath, $"{Name}-Teleports.json");
        if (!File.Exists(teleportPath))
            return null;

        return JsonSerializer.Deserialize<List<SchematicTeleportData>>(File.ReadAllBytes(teleportPath));
    }

    private static void AddTeleportParentIds(HashSet<int> parentBlockIds, List<SchematicTeleportData>? teleportDataList)
    {
        if (teleportDataList == null)
            return;

        // Prevent PrimitiveOptimizationManager from flushing and deactivating a parent primitive
        // before AddTeleports attaches SchematicTeleportObject children during staggered loads.
        foreach (SchematicTeleportData teleportData in teleportDataList)
            parentBlockIds.Add(teleportData.ParentId);
    }

    private void AddTeleports(List<SchematicTeleportData>? teleportDataList)
    {
        if (teleportDataList == null || teleportDataList.Count == 0)
            return;

        foreach (SchematicTeleportData teleportData in teleportDataList)
        {
            GameObject teleportGo = new GameObject(teleportData.Name);

            Transform parentTransform = ObjectFromId.TryGetValue(teleportData.ParentId, out Transform parentTf)
                ? parentTf
                : transform;

            teleportGo.transform.SetParent(parentTransform);
            teleportGo.transform.SetLocalPositionAndRotation(teleportData.Position, Quaternion.Euler(teleportData.Rotation));
            teleportGo.transform.localScale = teleportData.Scale;

            BoxCollider boxCollider = teleportGo.AddComponent<BoxCollider>();
            TeleportHelper.ConfigureTrigger(boxCollider, teleportData.TriggerScale);

            SchematicTeleportObject teleportComponent = teleportGo.AddComponent<SchematicTeleportObject>();
            teleportComponent.Owner = this;
            teleportComponent.Id = teleportData.Id;
            teleportComponent.Targets = teleportData.Targets;
            teleportComponent.Cooldown = teleportData.Cooldown;
            teleportComponent.ShareProximityVoice = teleportData.ShareProximityVoice;

            ObjectFromId[teleportData.ObjectId] = teleportGo.transform;
        }
    }

    private void AddTriggerPoints()
    {
        string triggerPointPath = Path.Combine(DirectoryPath, $"{Name}-TriggerPoints.json");
        if (!File.Exists(triggerPointPath))
            return;

        List<SchematicTriggerPointData> triggerPointDataList =
            JsonSerializer.Deserialize<List<SchematicTriggerPointData>>(File.ReadAllBytes(triggerPointPath));

        foreach (SchematicTriggerPointData triggerPointData in triggerPointDataList)
        {
            GameObject triggerPointGo = new GameObject(triggerPointData.Name);

            Transform parentTransform = ObjectFromId.TryGetValue(triggerPointData.ParentId, out Transform parentTf)
                ? parentTf
                : transform;

            triggerPointGo.transform.SetParent(parentTransform);
            triggerPointGo.transform.SetLocalPositionAndRotation(triggerPointData.Position, Quaternion.Euler(triggerPointData.Rotation));
            triggerPointGo.transform.localScale = triggerPointData.Scale;

            SchematicTriggerPointObject triggerPointComponent = triggerPointGo.AddComponent<SchematicTriggerPointObject>();
            triggerPointComponent.Id = triggerPointData.Id;
            triggerPointComponent.Tag = triggerPointData.Tag;
            triggerPointComponent.Schematic = this;

            ObjectFromId[triggerPointData.ObjectId] = triggerPointGo.transform;
        }
    }

    private void AddObjectPrefabs()
    {
        string objectPrefabPath = Path.Combine(DirectoryPath, $"{Name}-ObjectPrefabs.json");
        if (!File.Exists(objectPrefabPath))
            return;

        List<SchematicObjectPrefabData> objectPrefabDataList =
            JsonSerializer.Deserialize<List<SchematicObjectPrefabData>>(File.ReadAllBytes(objectPrefabPath));

        foreach (SchematicObjectPrefabData objectPrefabData in objectPrefabDataList)
        {
            // A component attached to an exported block controls that block itself.
            // Keep its children and ObjectFromId identity instead of making a duplicate root.
            if (ObjectFromId.TryGetValue(objectPrefabData.ObjectId, out Transform existing))
            {
                SchematicObjectPrefabObject attached = existing.gameObject.AddComponent<SchematicObjectPrefabObject>();
                attached.Init(objectPrefabData, this);
                continue;
            }

            GameObject objectPrefabGo = new GameObject(objectPrefabData.Name);

            Transform parentTransform = ObjectFromId.TryGetValue(objectPrefabData.ParentId, out Transform parentTf)
                ? parentTf
                : transform;

            objectPrefabGo.transform.SetParent(parentTransform);
            objectPrefabGo.transform.SetLocalPositionAndRotation(objectPrefabData.Position, Quaternion.Euler(objectPrefabData.Rotation));
            objectPrefabGo.transform.localScale = objectPrefabData.Scale;

            SchematicObjectPrefabObject objectPrefabComponent = objectPrefabGo.AddComponent<SchematicObjectPrefabObject>();
            objectPrefabComponent.Init(objectPrefabData, this);

            ObjectFromId[objectPrefabData.ObjectId] = objectPrefabGo.transform;
        }
    }

    private void AddDoors()
    {
        string doorPath = Path.Combine(DirectoryPath, $"{Name}-Doors.json");
        if (!File.Exists(doorPath))
            return;

        List<SchematicDoorJsonData> doorDataList =
            JsonSerializer.Deserialize<List<SchematicDoorJsonData>>(File.ReadAllBytes(doorPath));

        foreach (SchematicDoorJsonData jsonData in doorDataList)
        {
            SchematicDoorData doorData = jsonData.ToDoorData();
            GameObject doorMarkerGo = new GameObject(doorData.Name);

            Transform parentTransform = ObjectFromId.TryGetValue(doorData.ParentId, out Transform parentTf)
                ? parentTf
                : transform;

            doorMarkerGo.transform.SetParent(parentTransform);
            doorMarkerGo.transform.SetLocalPositionAndRotation(doorData.Position, Quaternion.Euler(doorData.Rotation));
            doorMarkerGo.transform.localScale = doorData.Scale;

            SchematicDoorObject doorComponent = doorMarkerGo.AddComponent<SchematicDoorObject>();
            doorComponent.Init(doorData, this);

            ObjectFromId[doorData.ObjectId] = doorMarkerGo.transform;
        }
    }

	private bool AddRigidbodies()
    {
        bool hasRigidbodies = false;
        string rigidbodyPath = Path.Combine(DirectoryPath, $"{Name}-Rigidbodies.json");
        if (!File.Exists(rigidbodyPath))
            return false;

        foreach (KeyValuePair<int, SerializableRigidbody> dict in
                 JsonSerializer.Deserialize<Dictionary<int, SerializableRigidbody>>(File.ReadAllBytes(rigidbodyPath)))
        {
            if (!ObjectFromId.TryGetValue(dict.Key, out Transform tf))
                continue;

            if (!tf.gameObject.TryGetComponent(out Rigidbody rigidbody))
                rigidbody = tf.gameObject.AddComponent<Rigidbody>();

            rigidbody.isKinematic = dict.Value.IsKinematic;
            rigidbody.useGravity = dict.Value.UseGravity;
            rigidbody.constraints = dict.Value.Constraints;
            rigidbody.mass = dict.Value.Mass;

            hasRigidbodies = true;
        }

		return hasRigidbodies;
	}

	private void AddEventInvokeMarkers()
	{
		string markerPath = Path.Combine(DirectoryPath, $"{Name}-EventInvokeMarkers.json");
		if (!File.Exists(markerPath))
			return;

		List<SchematicEventInvokeMarkerData> markers = JsonSerializer.Deserialize<List<SchematicEventInvokeMarkerData>>(File.ReadAllBytes(markerPath));
		foreach (SchematicEventInvokeMarkerData markerData in markers)
		{
			GameObject markerGo = new GameObject(markerData.Name);
			Transform parentTransform = ObjectFromId.TryGetValue(markerData.ParentId, out Transform parentTf) ? parentTf : transform;
			markerGo.transform.SetParent(parentTransform);
			markerGo.transform.SetLocalPositionAndRotation(markerData.Position, Quaternion.Euler(markerData.Rotation));
			markerGo.transform.localScale = markerData.Scale;

			EventInvokeMarkerObject marker = markerGo.AddComponent<EventInvokeMarkerObject>();
			marker.Id = markerData.Id;
			marker.Tag = markerData.Tag;
			marker.Distance = Mathf.Max(0.01f, markerData.Distance);
			marker.Schematic = this;
			ObjectFromId[markerData.ObjectId] = markerGo.transform;
		}
	}

	// 外部から呼ばれる Destroy。冪等。
	public void Destroy()
    {
        DestroyInternal();
    }

    private void DestroyInternal()
    {
        if (_isCleanedUp)
            return;

		_isCleanedUp = true;
        PrimitiveOptimizationManager.UnregisterSchematic(this);
		CullingManager.UnregisterSchematic(this);

        // AnimationController の辞書から削除
        AnimationController.Dictionary.Remove(this);

        // ネットワークオブジェクト破棄
        if (NetworkServer.active && gameObject != null)
        {
            var netId = gameObject.GetComponent<NetworkIdentity>();
            if (netId != null && netId.isServer)
            {
                NetworkServer.Destroy(gameObject);
            }
        }

        // イベント発火
        Schematic.OnSchematicDestroyed(new(this, Name));

        // GameObject 自体の Destroy 予約
        if (this != null && gameObject != null)
            Object.Destroy(gameObject);
    }

    private void OnDestroy()
    {
        // Unity が直接 Destroy したときにも Cleanup するが、二重実行は避ける
        if (!_isCleanedUp)
            DestroyInternal();
    }

    private void PrepareForDynamicPrimitiveState()
    {
        if (_usesDynamicPrimitiveState)
            return;

        PrimitiveOptimizationManager.PromoteSchematic(this);
        _usesDynamicPrimitiveState = true;
    }

    private void SetPrimitiveFlag(PrimitiveFlags flag, bool enabled)
    {
        ForEachPrimitive(primitive =>
        {
            PrimitiveFlags flags = primitive.NetworkPrimitiveFlags;
            primitive.NetworkPrimitiveFlags = enabled ? flags | flag : flags & ~flag;
        });
    }

    private void ForEachPrimitive(Action<PrimitiveObjectToy> action)
    {
        foreach (PrimitiveObjectToy primitive in _originalPrimitiveStates.Keys.ToArray())
        {
            if (primitive != null)
                action(primitive);
        }
    }

    internal Dictionary<int, Transform> ObjectFromId = [];

    private readonly List<SchematicBlock> _blocks = [];
    private readonly List<GameObject> _attachedBlocks = [];
    private readonly List<NetworkIdentity> _networkIdentities = [];
    private readonly List<AdminToyBase> _adminToyBases = [];
    private readonly Dictionary<GameObject, RuntimeAnimatorController> _animators = [];
    private readonly Dictionary<PrimitiveObjectToy, OriginalPrimitiveState> _originalPrimitiveStates = [];
    private bool _usesDynamicPrimitiveState;
}
