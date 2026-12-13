using System.Collections.Generic;
using ProjectMER.Features.Serializable;
using UnityEngine;

namespace ProjectMER.Features.Objects;

public class TeleportObject : MonoBehaviour, ITeleporter
{
	private static readonly HashSet<TeleportObject> Instances = [];

	public SerializableTeleport Base = null!;
	private MapEditorObject _mapEditorObject = null!;
	private BoxCollider? _trigger;
	private readonly Dictionary<int, int> _ignoredPlayers = [];

	Transform ITeleporter.Transform => transform;
	BoxCollider? ITeleporter.Trigger => _trigger;
	float ITeleporter.TeleportCooldown => TryInitialize() ? Base.Cooldown : 0f;
	Dictionary<int, int> ITeleporter.IgnoredPlayers => _ignoredPlayers;
	ITeleporter? ITeleporter.GetTarget() => GetRandomTarget();

	bool ITeleporter.SharesProximityVoice => TryInitialize() && Base.ShareProximityVoice;

	bool ITeleporter.LinksTo(ITeleporter other) =>
		TryInitialize() && other is TeleportObject target && target != null && target.TryInitialize() &&
		Base.Targets?.Contains(target._mapEditorObject.Id) == true;

	internal static void PruneDestroyedInstances() => Instances.RemoveWhere(tp => tp == null);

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

	private void Start()
	{
		TryInitialize();
	}

	private void FixedUpdate()
	{
		if (TryInitialize())
			TeleportHelper.Tick(this);
	}

	public TeleportObject? GetRandomTarget()
	{
		if (!TryInitialize() || Base.Targets is not { Count: > 0 } targets)
			return null;

		int startIndex = UnityEngine.Random.Range(0, targets.Count);

		for (int i = 0; i < targets.Count; i++)
		{
			string targetId = targets[(startIndex + i) % targets.Count];

			foreach (TeleportObject teleportObject in Instances)
			{
				if (teleportObject == null || teleportObject == this || !teleportObject.isActiveAndEnabled ||
				    !teleportObject.TryInitialize() || teleportObject._mapEditorObject.Id != targetId ||
				    !TeleportHelper.IsTriggerEnabled(teleportObject._trigger))
					continue;

				return teleportObject;
			}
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

	private bool TryInitialize()
	{
		if (_mapEditorObject == null && !TryGetComponent(out _mapEditorObject))
			return false;

		if (_mapEditorObject.Base is not SerializableTeleport serializableTeleport)
			return false;

		Base = serializableTeleport;

		if (_trigger == null)
			TryGetComponent(out _trigger);

		return true;
	}
}
