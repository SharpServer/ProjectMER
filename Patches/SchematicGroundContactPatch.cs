using System.Runtime.CompilerServices;
using HarmonyLib;
using PlayerRoles.FirstPersonControl;
using ProjectMER.Features.Objects;
using UnityEngine;

namespace ProjectMER.Patches;

internal sealed class SchematicFallTracker
{
    public bool Initialized;
    public float LastY;
    public float PeakY;
    public float LastSchematicSupportTime = -100f;
    public float MaxObservedDownSpeed;
}

internal static class SchematicFallTracking
{
    private const float SchematicSupportGraceSeconds = 2.0f;
    private const float MinRealFallDropMeters = 3.2f;
    private const float WalkingStepReachExtra = 0.24f;
    private const float WalkingMaxDownSpeed = 6.5f;
    private const float PhysicalSpeedMargin = 1.5f;
    private const float TeleportJumpThreshold = 5.0f;

    private static readonly ConditionalWeakTable<FpcMotor, SchematicFallTracker> Trackers = new();

    internal static SchematicFallTracker Get(FpcMotor motor) => Trackers.GetOrCreateValue(motor);

    internal static bool TryFindSchematicBelow(CharacterController controller, float extraReach, out SchematicObject? schematic)
    {
        schematic = null;
        if (controller == null || !controller.enabled)
            return false;

        Bounds bounds = controller.bounds;
        float radius = Mathf.Min(bounds.extents.x, bounds.extents.z) * 0.85f;
        if (radius <= 0f)
            return false;

        float reach = bounds.extents.y - radius + Mathf.Max(controller.skinWidth, 0.08f) + extraReach;
        if (Physics.SphereCast(bounds.center, radius, Vector3.down, out var hit,
                reach, FpcStateProcessor.Mask, QueryTriggerInteraction.Ignore) &&
            hit.normal.y >= 0.65f &&
            hit.collider.GetComponentInParent<SchematicObject>() is { } found)
        {
            schematic = found;
            return true;
        }

        return false;
    }

    internal static void RecordGrounded(FpcMotor motor)
    {
        if (motor.ViewMode != FpcMotor.FpcViewMode.Server)
            return;

        SchematicFallTracker state = Get(motor);
        float y = motor.Position.y;
        state.Initialized = true;
        state.LastY = y;
        state.PeakY = y;
        state.MaxObservedDownSpeed = 0f;

        if (TryFindSchematicBelow(motor.MainModule.CharController, WalkingStepReachExtra, out _))
            state.LastSchematicSupportTime = Time.time;
    }

    internal static void HandleFloating(FpcMotor motor)
    {
        if (motor.ViewMode != FpcMotor.FpcViewMode.Server)
            return;

        SchematicFallTracker state = Get(motor);
        float y = motor.Position.y;
        if (!state.Initialized || Mathf.Abs(y - state.LastY) > TeleportJumpThreshold || motor.MainModule.Noclip.IsActive)
        {
            state.Initialized = true;
            state.LastY = y;
            state.PeakY = y;
            state.MaxObservedDownSpeed = 0f;
            return;
        }

        state.LastY = y;
        if (y > state.PeakY)
            state.PeakY = y;

        float actualDownSpeed = Mathf.Max(0f, -motor.Velocity.y);
        if (actualDownSpeed > state.MaxObservedDownSpeed)
            state.MaxObservedDownSpeed = actualDownSpeed;

        if (motor.GravityController.Gravity.y >= 0f)
            return;

        var controller = motor.MainModule.CharController;
        if (controller == null || controller.isGrounded || !controller.enabled)
            return;

        // Schematic の床の継ぎ目・微小段差・階段を下りている最中は CharController.isGrounded が
        // 抜けて MoveDirection.y と _maxFallSpeed が際限なく蓄積しやすい。
        // 足元すぐ下に歩ける Schematic 床があり、実降下速度も通常歩行/階段範囲なら疑似重力を止める。
        if (actualDownSpeed <= WalkingMaxDownSpeed &&
            TryFindSchematicBelow(controller, WalkingStepReachExtra, out _))
        {
            state.LastSchematicSupportTime = Time.time;
            state.PeakY = y;
            state.MaxObservedDownSpeed = actualDownSpeed;

            Vector3 motion = motor.MoveDirection;
            if (motion.y < -1.5f)
            {
                motion.y = -1.5f;
                motor.MoveDirection = motion;
            }

            float minVel = motor._fallDamageSettings != null ? motor._fallDamageSettings.MinVelocity : 0f;
            if (motor._maxFallSpeed > minVel)
                motor._maxFallSpeed = minVel;
        }
    }

    internal static bool FilterFallDamage(FpcMotor motor, ref float excessSpeed)
    {
        if (motor.ViewMode != FpcMotor.FpcViewMode.Server)
            return true;

        var controller = motor.MainModule.CharController;
        SchematicFallTracker state = Get(motor);
        bool onSchematicNow = TryFindSchematicBelow(controller, 1.5f, out SchematicObject? schematic);
        bool recentlyOnSchematic = Time.time - state.LastSchematicSupportTime <= SchematicSupportGraceSeconds;

        if (ProjectMER.Singleton?.Config?.PrimitiveDiagnosticsEnabled == true && schematic != null)
        {
            float diagDrop = state.Initialized ? Mathf.Max(0f, state.PeakY - motor.Position.y) : -1f;
            Logger.Info($"[Collision] Fall check on {schematic.Name} at {motor.Position:F3}, " +
                        $"excess speed={excessSpeed:F2}, vertical velocity={motor.Velocity.y:F2}, " +
                        $"drop={diagDrop:F2}m, waypoint={motor.ReceivedPosition.WaypointId}");
        }

        if (!onSchematicNow && !recentlyOnSchematic)
            return true;

        if (!state.Initialized)
            return true;

        float minVel = motor._fallDamageSettings != null ? motor._fallDamageSettings.MinVelocity : 0f;
        float actualDrop = Mathf.Max(0f, state.PeakY - motor.Position.y);

        // 実際の高低差が十分小さい（平地・キャットウォーク継ぎ目・階段下り等）のに
        // 疑似重力の蓄積で落下死しようとしている場合は完全に遮断する。
        if (actualDrop < MinRealFallDropMeters)
        {
            motor._maxFallSpeed = minVel;
            state.PeakY = motor.Position.y;
            state.MaxObservedDownSpeed = 0f;
            if (ProjectMER.Singleton?.Config?.PrimitiveDiagnosticsEnabled == true)
            {
                Logger.Info($"[Collision] Blocked phantom fall damage on {schematic?.Name ?? "Schematic"}: " +
                            $"drop={actualDrop:F2}m, excess={excessSpeed:F2}");
            }
            return false;
        }

        // 実際に高所から落ちた場合でも、直前の継ぎ目蓄積で物理的にあり得ない過剰速度になっていればクランプする。
        float gravity = Mathf.Max(1f, Mathf.Abs(motor.GravityController.Gravity.y));
        float physicalPeakSpeed = Mathf.Sqrt(2f * gravity * actualDrop) + PhysicalSpeedMargin;
        float maxAllowedExcess = Mathf.Max(0f, physicalPeakSpeed - minVel);
        if (maxAllowedExcess <= 0.01f)
        {
            motor._maxFallSpeed = minVel;
            state.PeakY = motor.Position.y;
            state.MaxObservedDownSpeed = 0f;
            return false;
        }

        if (excessSpeed > maxAllowedExcess)
            excessSpeed = maxAllowedExcess;

        return true;
    }
}

[HarmonyPatch(typeof(FpcMotor), nameof(FpcMotor.UpdateGrounded))]
internal static class SchematicGroundedTrackPatch
{
    [HarmonyPostfix]
    private static void Postfix(FpcMotor __instance) => SchematicFallTracking.RecordGrounded(__instance);
}

/// <summary>
/// At a seam or schematic stair the controller can report airborne while a floor is blocking
/// downward movement. Stop phantom gravity and peak fall speed accumulating there, without
/// cancelling real falls from height.
/// </summary>
[HarmonyPatch(typeof(FpcMotor), nameof(FpcMotor.UpdateFloating))]
internal static class SchematicGroundContactPatch
{
    [HarmonyPostfix]
    private static void Postfix(FpcMotor __instance) => SchematicFallTracking.HandleFloating(__instance);
}

[HarmonyPatch(typeof(FpcMotor), nameof(FpcMotor.ServerProcessFall))]
internal static class SchematicFallDiagnosticsPatch
{
    [HarmonyPrefix]
    private static bool Prefix(FpcMotor __instance, ref float __0) =>
        SchematicFallTracking.FilterFallDamage(__instance, ref __0);
}
