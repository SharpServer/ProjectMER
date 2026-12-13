using System.Collections.Generic;
using UnityEngine;

namespace ProjectMER.Features.Objects;

/// <summary>
/// Teleport object used within schematics.
/// Unlike <see cref="TeleportObject"/> which depends on <see cref="MapEditorObject"/>,
/// this stores teleport data directly for use in compiled schematics.
/// </summary>
public class SchematicTeleportObject : MonoBehaviour, ITeleporter
{
    private static readonly HashSet<SchematicTeleportObject> Instances = [];

    public string Id = string.Empty;

    public List<string> Targets = [];

    public float Cooldown = 5f;

    public bool ShareProximityVoice = true;

    internal SchematicObject? Owner;

    private BoxCollider? _trigger;
    private readonly Dictionary<int, int> _ignoredPlayers = [];

    private bool IsLive => this != null && isActiveAndEnabled && (Owner == null || !Owner.IsCleanedUp);

    Transform ITeleporter.Transform => transform;
    BoxCollider? ITeleporter.Trigger => EnsureTrigger();
    float ITeleporter.TeleportCooldown => Cooldown;
    Dictionary<int, int> ITeleporter.IgnoredPlayers => _ignoredPlayers;
    ITeleporter? ITeleporter.GetTarget() => GetRandomTarget();

    bool ITeleporter.SharesProximityVoice => IsLive && ShareProximityVoice;

    bool ITeleporter.LinksTo(ITeleporter other) =>
        other is SchematicTeleportObject target && target.IsLive && Targets?.Contains(target.Id) == true;

    internal static void PruneDestroyedInstances() => Instances.RemoveWhere(tp => tp == null);

    private void Awake()
    {
        TryGetComponent(out _trigger);
    }

    private void OnEnable()
    {
        Instances.Add(this);
        TeleportHelper.Register(this);
        TeleporterVoice.Register(this);
    }

    private void OnDisable()
    {
        Instances.Remove(this);
        _ignoredPlayers.Clear();
        TeleportHelper.Unregister(this);
        TeleporterVoice.Unregister(this);
    }

    private void FixedUpdate()
    {
        if (Owner != null && Owner.IsCleanedUp)
            return;

        EnsureTrigger();
        TeleportHelper.Tick(this);
    }

    public SchematicTeleportObject? GetRandomTarget()
    {
        if (!IsLive || Targets is not { Count: > 0 } targets)
            return null;

        int startIndex = UnityEngine.Random.Range(0, targets.Count);

        for (int i = 0; i < targets.Count; i++)
        {
            string targetId = targets[(startIndex + i) % targets.Count];
            SchematicTeleportObject? crossSchematicFallback = null;

            foreach (SchematicTeleportObject teleportObject in Instances)
            {
                if (teleportObject == null || teleportObject == this || !teleportObject.IsLive ||
                    teleportObject.Id != targetId || !TeleportHelper.IsTriggerEnabled(teleportObject.EnsureTrigger()))
                    continue;

                // Prefer a matching teleporter inside the same schematic instance when duplicate
                // schematics are spawned, while preserving cross-schematic links as fallback.
                if (Owner != null && teleportObject.Owner == Owner)
                    return teleportObject;

                crossSchematicFallback ??= teleportObject;
            }

            if (crossSchematicFallback != null)
                return crossSchematicFallback;
        }

        return null;
    }

    private void OnDestroy()
    {
        Instances.Remove(this);
        _ignoredPlayers.Clear();
        TeleportHelper.Unregister(this);
        TeleporterVoice.Unregister(this);
        TeleportHelper.ClearArrivalReservation(transform);
    }

    private BoxCollider? EnsureTrigger()
    {
        if (_trigger == null)
            TryGetComponent(out _trigger);

        return _trigger;
    }
}
