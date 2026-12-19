using System;
using System.Collections.Generic;
using CentralAuth;
using HarmonyLib;
using LabApi.Features.Wrappers;
using PlayerRoles.FirstPersonControl;
using UnityEngine;

namespace ProjectMER.Features.Objects;

/// <summary>
/// Shared logic for teleporters. Detection is polling-based (per-frame OBB containment test)
/// instead of physics triggers: SCP:SL players move with a <see cref="CharacterController"/>
/// which tunnels through thin triggers while grounded and only reliably fires them while airborne,
/// which is why entering used to require a jump.
/// </summary>
internal static class TeleportHelper
{
	private static readonly AccessTools.FieldRef<FpcMotor, float> PeakFallSpeed =
		AccessTools.FieldRefAccess<FpcMotor, float>("_maxFallSpeed");

	private const float MinimumPlayerCooldown = 0.35f;
	private const float ExitMargin = 0.6f;
	private const double ArrivalSlotWindow = 0.25;
	private const float ArrivalSlotSpacing = 0.8f;
	private const double MaxMotionSampleGap = 0.5;
	private const float DefaultPlayerRadius = 0.5f;
	private const float PlayerRadiusPadding = 0.05f;
	private const float MinimumSweepStep = 0.2f;
	private const int MaxSweepSamples = 8;
	// Discontinuous moves (shaft transfers, position overrides) never traversed the intermediate pads.
	private const float MaxSweepDistance = 2f;
	private static readonly float[] VerticalSampleHeights = [0f, 0.9f, 1.7f];

	// Unity instance IDs avoid Mirror netId reuse; life IDs distinguish role changes and guard
	// against stale entries if an instance ID is later reused. Round/leave cleanup bounds lifetime.
	private static readonly Dictionary<int, CooldownEntry> PlayerNextUseTimes = [];
	private static readonly Dictionary<int, ArrivalReservation> ArrivalReservations = [];
	private static readonly Dictionary<int, PlayerMotionSample> PlayerMotionSamples = [];
	private static readonly HashSet<ITeleporter> ActiveTeleporters = [];
	private static double _nextErrorLog;

	internal static void Register(ITeleporter teleporter) => ActiveTeleporters.Add(teleporter);

	internal static void Unregister(ITeleporter teleporter) => ActiveTeleporters.Remove(teleporter);

	internal static void ForgetPlayer(ReferenceHub? hub)
	{
		if (ReferenceEquals(hub, null))
			return;

		int hubInstanceId = hub.GetInstanceID();
		PlayerNextUseTimes.Remove(hubInstanceId);
		PlayerMotionSamples.Remove(hubInstanceId);

		foreach (ITeleporter teleporter in ActiveTeleporters)
			teleporter.IgnoredPlayers.Remove(hubInstanceId);
	}

	internal static void ResetRoundState()
	{
		PlayerNextUseTimes.Clear();
		ArrivalReservations.Clear();
		PlayerMotionSamples.Clear();
		_nextErrorLog = 0.0;

		foreach (ITeleporter teleporter in ActiveTeleporters)
			teleporter.IgnoredPlayers.Clear();

		ActiveTeleporters.RemoveWhere(tp => tp is UnityEngine.Object unityObj && unityObj == null);
	}

	public static void ConfigureTrigger(BoxCollider boxCollider, Vector3 size)
	{
		// Kept as a trigger so it never blocks movement; detection no longer relies on physics events.
		boxCollider.isTrigger = true;
		boxCollider.size = size;
	}

	internal static bool IsTriggerEnabled(BoxCollider? trigger) => trigger != null && trigger.enabled;

	/// <summary>
	/// Runs one detection pass for a teleporter. Call from <c>FixedUpdate</c>.
	/// </summary>
	public static void Tick(ITeleporter source)
	{
		BoxCollider? trigger = source.Trigger;
		// The editor disables colliders on grabbed objects. The polling detector must honor that too.
		if (!IsTriggerEnabled(trigger))
			return;

		Dictionary<int, int> ignoredPlayers = source.IgnoredPlayers;

		// Iterate ReferenceHub.AllHubs directly (zero-allocation HashSet struct enumerator) instead of
		// LabAPI's Player.ReadyList, whose LINQ predicate dereferences ReferenceHub.authManager and
		// Connection.GetType() without null guards and can throw on a stale/disconnecting hub, aborting
		// detection for every remaining player in the dictionary.
		foreach (ReferenceHub hub in ReferenceHub.AllHubs)
		{
			if (!TryGetTeleportableFpc(hub, out int hubInstanceId, out IFpcRole? fpcRole, out int lifeId))
			{
				// Non-FPC roles (Spectator/Dead/SCP-079) cannot be motor-corrected back into a trigger;
				// release any arrival hold immediately so role transitions cannot leave them stuck ignored.
				if (hub != null)
					ignoredPlayers.Remove(hub.GetInstanceID());

				continue;
			}

			try
			{
				bool isIgnored = ignoredPlayers.TryGetValue(hubInstanceId, out int ignoredLifeId);
				if (isIgnored && ignoredLifeId != lifeId)
				{
					// Player respawned or changed role since arriving here; drop stale arrival hold.
					ignoredPlayers.Remove(hubInstanceId);
					isIgnored = false;
				}

				if (!IsInside(trigger!, hubInstanceId, lifeId, fpcRole!))
				{
					// Keep the arrival hold for the whole cooldown. The server-side motor can briefly
					// correct a freshly teleported player back into the destination trigger on a later
					// physics step; releasing the hold immediately on the first outside sample then
					// allows one delayed bounce as soon as the cooldown expires.
					if (isIgnored && !IsOnCooldown(hubInstanceId, lifeId))
						ignoredPlayers.Remove(hubInstanceId);

					continue;
				}

				// Player is inside. Skip if they just arrived here or are still cooling down.
				if (isIgnored || IsOnCooldown(hubInstanceId, lifeId))
					continue;

				ITeleporter? target = source.GetTarget();
				if (target == null || target.Transform == null)
				{
					// Misconfigured/unreachable teleporter (bad id, target in an unloaded room): rate-limit
					// retries so a player standing on a dead pad doesn't re-run target lookup every physics tick.
					SetCooldown(hubInstanceId, lifeId, MinimumPlayerCooldown);
					continue;
				}

				if (Teleport(hub, hubInstanceId, lifeId, fpcRole!, target.Transform, target.Trigger, source.TeleportCooldown))
				{
					// Prevent the destination from immediately bouncing the player back out, and also
					// re-ignore this pad for the player: if the destination's exit position still
					// overlaps this trigger (common for closely-placed/paired teleporters), the next
					// Tick would otherwise see them "freshly entering" here once only the cooldown
					// gate remains, causing a fast A<->B ping-pong.
					ignoredPlayers[hubInstanceId] = lifeId;
					target.IgnoredPlayers[hubInstanceId] = lifeId;
				}
			}
			catch (Exception ex)
			{
				double now = Time.unscaledTimeAsDouble;
				if (now >= _nextErrorLog)
				{
					_nextErrorLog = now + 5.0;
					Logger.Error($"[TeleportHelper] Tick error for hub {hubInstanceId}: {ex}");
				}
			}
		}
	}

	private static bool TryGetTeleportableFpc(
		ReferenceHub? hub,
		out int hubInstanceId,
		out IFpcRole? fpcRole,
		out int lifeId)
	{
		hubInstanceId = 0;
		fpcRole = null;
		lifeId = 0;

		if (hub == null || hub.isLocalPlayer)
			return false;

		var auth = hub.authManager;
		if (auth == null)
			return false;

		ClientInstanceMode mode = auth.InstanceMode;
		if (mode == ClientInstanceMode.ReadyClient)
		{
			if (hub.connectionToClient is not { isReady: true } || hub.nicknameSync == null || !hub.nicknameSync.NickSet)
				return false;
		}
		else if (mode != ClientInstanceMode.Dummy)
		{
			return false;
		}

		var roleManager = hub.roleManager;
		if (roleManager == null || roleManager.CurrentRole is not IFpcRole fpc)
			return false;

		if (fpc.FpcModule == null || fpc.FpcModule.Motor == null)
			return false;

		hubInstanceId = hub.GetInstanceID();
		fpcRole = fpc;
		lifeId = roleManager.CurrentRole.UniqueLifeIdentifier;
		return true;
	}

	public static bool IsOnCooldown(Player player)
	{
		ReferenceHub? hub = player?.ReferenceHub;
		if (hub == null || hub.roleManager == null || hub.roleManager.CurrentRole == null)
			return false;

		return IsOnCooldown(hub.GetInstanceID(), hub.roleManager.CurrentRole.UniqueLifeIdentifier);
	}

	private static bool IsOnCooldown(int hubInstanceId, int lifeId)
	{
		if (!PlayerNextUseTimes.TryGetValue(hubInstanceId, out CooldownEntry entry))
			return false;

		if (entry.LifeId != lifeId)
		{
			PlayerNextUseTimes.Remove(hubInstanceId);
			return false;
		}

		if (entry.NextUseTime > Time.timeAsDouble)
			return true;

		PlayerNextUseTimes.Remove(hubInstanceId);
		return false;
	}

	private static void SetCooldown(int hubInstanceId, int lifeId, float seconds)
	{
		PlayerNextUseTimes[hubInstanceId] = new CooldownEntry
		{
			NextUseTime = Time.timeAsDouble + seconds,
			LifeId = lifeId,
		};
	}

	public static void Teleport(Player player, Transform targetTransform, BoxCollider? targetCollider, float cooldown)
	{
		ReferenceHub? hub = player?.ReferenceHub;
		if (hub == null || hub.roleManager == null || hub.roleManager.CurrentRole is not IFpcRole fpcRole ||
		    fpcRole.FpcModule == null || fpcRole.FpcModule.Motor == null)
			return;

		Teleport(
			hub,
			hub.GetInstanceID(),
			hub.roleManager.CurrentRole.UniqueLifeIdentifier,
			fpcRole,
			targetTransform,
			targetCollider,
			cooldown);
	}

	private static bool Teleport(
		ReferenceHub hub,
		int hubInstanceId,
		int lifeId,
		IFpcRole fpcRole,
		Transform targetTransform,
		BoxCollider? targetCollider,
		float cooldown)
	{
		Vector3 exitPosition = GetExitPosition(targetTransform, targetCollider, GetPlayerRadius(fpcRole));
		if (!hub.TryOverridePosition(exitPosition))
			return false;

		SetMotionSample(hubInstanceId, lifeId, exitPosition);
		hub.TryOverrideRotation(targetTransform.eulerAngles);
		NeutralizeFallVelocity(fpcRole);
		SetCooldown(hubInstanceId, lifeId, Mathf.Max(MinimumPlayerCooldown, cooldown));
		return true;
	}

	public static void ClearArrivalReservation(Transform targetTransform)
	{
		if (targetTransform != null)
			ArrivalReservations.Remove(targetTransform.GetInstanceID());
	}

	/// <summary>
	/// Cancels the downward velocity carried by the player's motor across the teleport.
	/// <see cref="FirstPersonMovementModule.ServerOverridePosition"/> only moves the player; it leaves
	/// <see cref="FpcMotor.MoveDirection"/> untouched, so a falling player keeps their accumulated
	/// <c>MoveDirection.y</c> and gets punched through the destination floor on the next motor step.
	/// This is the same thing a manual jump did by overwriting <c>MoveDirection.y</c>.
	/// </summary>
	private static void NeutralizeFallVelocity(IFpcRole fpcRole)
	{
		FpcMotor motor = fpcRole.FpcModule.Motor;
		if (motor == null)
			return;

		Vector3 moveDirection = motor.MoveDirection;
		moveDirection.y = 0f;
		motor.MoveDirection = moveDirection;
		motor.Velocity = Vector3.zero;
		// UpdateGrounded uses the peak from the entire airborne interval, even
		// when the arrival takes longer than the fall immunity window.
		PeakFallSpeed(motor) = 0f;
		motor.ResetFallDamageCooldown();
	}

	private static bool IsInside(BoxCollider box, int hubInstanceId, int lifeId, IFpcRole fpcRole)
	{
		PlayerMotionSample motionSample = GetMotionSample(hubInstanceId, lifeId, fpcRole.FpcModule.Position);
		float playerRadius = GetPlayerRadius(fpcRole);
		Vector3 delta = motionSample.CurrentPosition - motionSample.PreviousPosition;
		float distance = delta.magnitude;
		int sweepSamples = distance <= 0f
			? 1
			: Mathf.Clamp(Mathf.CeilToInt(distance / Mathf.Max(MinimumSweepStep, playerRadius * 0.5f)) + 1, 2, MaxSweepSamples);

		// Sample several points up the player's body and across the previous/current movement span.
		// The radius check restores capsule-like contact for very thin trigger boxes: the center line no
		// longer has to pass through the box exactly.
		for (int i = 0; i < sweepSamples; i++)
		{
			float t = sweepSamples == 1 ? 1f : i / (float)(sweepSamples - 1);
			Vector3 foot = Vector3.Lerp(motionSample.PreviousPosition, motionSample.CurrentPosition, t);

			if (IsBodySliceInside(box, foot, playerRadius))
				return true;
		}

		return false;
	}

	private static bool IsBodySliceInside(BoxCollider box, Vector3 foot, float playerRadius)
	{
		foreach (float height in VerticalSampleHeights)
		{
			if (Contains(box, foot + Vector3.up * height, playerRadius))
				return true;
		}

		return false;
	}

	private static Vector3 HalfSize(BoxCollider box)
	{
		Vector3 size = box.size;
		return new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z)) * 0.5f;
	}

	private static bool Contains(BoxCollider box, Vector3 worldPoint, float playerRadius)
	{
		// Use the live transform for both containment and radius. Physics may still hold the
		// previous pose until its next sync, particularly after moving a schematic.
		Transform transform = box.transform;
		Vector3 local = transform.InverseTransformPoint(worldPoint) - box.center;
		Vector3 half = HalfSize(box);
		Vector3 nearest = new(
			Mathf.Clamp(local.x, -half.x, half.x),
			Mathf.Clamp(local.y, -half.y, half.y),
			Mathf.Clamp(local.z, -half.z, half.z));
		return (transform.TransformPoint(box.center + nearest) - worldPoint).sqrMagnitude <= playerRadius * playerRadius;
	}

	private static float GetPlayerRadius(IFpcRole fpcRole)
	{
		FirstPersonMovementModule module = fpcRole.FpcModule;
		if (module.CharController != null)
			return module.CharController.radius + module.CharController.skinWidth + PlayerRadiusPadding;

		return DefaultPlayerRadius + PlayerRadiusPadding;
	}

	private static PlayerMotionSample GetMotionSample(int hubInstanceId, int lifeId, Vector3 currentPosition)
	{
		double fixedTime = Time.fixedTimeAsDouble;

		if (!PlayerMotionSamples.TryGetValue(hubInstanceId, out PlayerMotionSample motionSample) ||
		    motionSample.LifeId != lifeId ||
		    fixedTime < motionSample.FixedTime ||
		    fixedTime - motionSample.FixedTime > MaxMotionSampleGap)
		{
			motionSample = new PlayerMotionSample
			{
				FixedTime = fixedTime,
				LifeId = lifeId,
				PreviousPosition = currentPosition,
				CurrentPosition = currentPosition,
			};

			PlayerMotionSamples[hubInstanceId] = motionSample;
			return motionSample;
		}

		// Exact double comparison: within one FixedUpdate step Unity returns the exact same fixedTimeAsDouble.
		// Using float Time.fixedTime + Mathf.Approximately freezes once uptime exceeds ~5.55 hours (20,000s)
		// because 1e-6 * 20000 == 0.02 == Time.fixedDeltaTime.
		if (motionSample.FixedTime == fixedTime)
			return motionSample;

		motionSample.PreviousPosition = (currentPosition - motionSample.CurrentPosition).sqrMagnitude > MaxSweepDistance * MaxSweepDistance
			? currentPosition
			: motionSample.CurrentPosition;
		motionSample.CurrentPosition = currentPosition;
		motionSample.FixedTime = fixedTime;
		PlayerMotionSamples[hubInstanceId] = motionSample;
		return motionSample;
	}

	private static void SetMotionSample(int hubInstanceId, int lifeId, Vector3 position)
	{
		PlayerMotionSamples[hubInstanceId] = new PlayerMotionSample
		{
			FixedTime = Time.fixedTimeAsDouble,
			LifeId = lifeId,
			PreviousPosition = position,
			CurrentPosition = position,
		};
	}

	private static Vector3 GetExitPosition(Transform targetTransform, BoxCollider? targetCollider, float radius)
	{
		Quaternion yaw = Quaternion.Euler(0f, targetTransform.eulerAngles.y, 0f);
		Vector3 forward = yaw * Vector3.forward;
		Vector3 right = yaw * Vector3.right;
		if (targetCollider == null)
			return targetTransform.position + forward * ExitMargin;

		Transform frame = targetCollider.transform;
		Vector3 origin = frame.TransformPoint(targetCollider.center);
		Vector3 half = HalfSize(targetCollider);
		float depth = GetProjectedExtent(frame, half, forward);
		float lateralRoom = Mathf.Max(0f, GetProjectedExtent(frame, half, right) - radius);
		float offset = Mathf.Clamp(GetArrivalSideOffset(targetTransform.GetInstanceID()), -lateralRoom, lateralRoom);
		return origin + forward * (depth + Mathf.Max(ExitMargin, radius)) + right * offset;
	}

	private static float GetProjectedExtent(Transform frame, Vector3 half, Vector3 direction)
	{
		return Mathf.Abs(Vector3.Dot(frame.TransformVector(Vector3.right), direction)) * half.x +
		       Mathf.Abs(Vector3.Dot(frame.TransformVector(Vector3.up), direction)) * half.y +
		       Mathf.Abs(Vector3.Dot(frame.TransformVector(Vector3.forward), direction)) * half.z;
	}

	private static float GetArrivalSideOffset(int targetId)
	{
		double now = Time.timeAsDouble;

		if (!ArrivalReservations.TryGetValue(targetId, out ArrivalReservation reservation) ||
		    now - reservation.LastUseTime > ArrivalSlotWindow)
		{
			reservation = new ArrivalReservation();
		}

		int slot = reservation.NextSlot++;
		reservation.LastUseTime = now;
		ArrivalReservations[targetId] = reservation;

		if (slot == 0)
			return 0f;

		int direction = (slot & 1) == 1 ? 1 : -1;
		int distanceStep = (slot + 1) / 2;
		return direction * distanceStep * ArrivalSlotSpacing;
	}

	private struct CooldownEntry
	{
		public double NextUseTime;
		public int LifeId;
	}

	private struct ArrivalReservation
	{
		public double LastUseTime;
		public int NextSlot;
	}

	private struct PlayerMotionSample
	{
		public double FixedTime;
		public int LifeId;
		public Vector3 PreviousPosition;
		public Vector3 CurrentPosition;
	}
}

/// <summary>
/// Abstraction over the two teleporter components (<see cref="TeleportObject"/> for the map editor and
/// <see cref="SchematicTeleportObject"/> for compiled schematics) so <see cref="TeleportHelper.Tick"/>
/// can drive both.
/// </summary>
internal interface ITeleporter
{
	Transform Transform { get; }

	BoxCollider? Trigger { get; }

	float TeleportCooldown { get; }

	Dictionary<int, int> IgnoredPlayers { get; }

	ITeleporter? GetTarget();

	bool SharesProximityVoice { get; }

	bool LinksTo(ITeleporter other);
}
