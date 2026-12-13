using HarmonyLib;
using PlayerRoles.FirstPersonControl;
using ProjectMER.Features.Objects;
using UnityEngine;

namespace ProjectMER.Patches;

/// <summary>
/// At a seam the controller can report airborne while a floor is blocking
/// downward movement. Stop gravity accumulating there, without cancelling
/// any peak speed already recorded during a real fall.
/// </summary>
[HarmonyPatch(typeof(FpcMotor), nameof(FpcMotor.UpdateFloating))]
internal static class SchematicGroundContactPatch
{
    [HarmonyPostfix]
    private static void Postfix(FpcMotor __instance)
    {
        var motor = __instance;
        Vector3 motion = motor.MoveDirection;
        if (motor.ViewMode != FpcMotor.FpcViewMode.Server || motion.y > -2f ||
            Mathf.Abs(motor.Velocity.y) > 0.25f || motor.GravityController.Gravity.y >= 0f)
            return;

        var controller = motor.MainModule.CharController;
        if (controller == null || controller.isGrounded || !controller.enabled)
            return;

        Bounds bounds = controller.bounds;
        float radius = Mathf.Min(bounds.extents.x, bounds.extents.z) * 0.8f;
        float reach = bounds.extents.y - radius + Mathf.Min(controller.skinWidth, 0.08f);
        if (radius <= 0f || !Physics.SphereCast(bounds.center, radius, Vector3.down, out var hit,
                reach, FpcStateProcessor.Mask, QueryTriggerInteraction.Ignore) ||
            hit.normal.y < 0.7f || hit.collider.GetComponentInParent<SchematicObject>() == null)
            return;

        motion.y = -1f;
        motor.MoveDirection = motion;
    }
}

[HarmonyPatch(typeof(FpcMotor), nameof(FpcMotor.ServerProcessFall))]
internal static class SchematicFallDiagnosticsPatch
{
    [HarmonyPrefix]
    private static void Prefix(FpcMotor __instance, float __0)
    {
        if (ProjectMER.Singleton?.Config?.PrimitiveDiagnosticsEnabled != true)
            return;

        Vector3 position = __instance.Position;
        if (Physics.Raycast(position, Vector3.down, out var hit, 3f, FpcStateProcessor.Mask,
                QueryTriggerInteraction.Ignore) &&
            hit.collider.GetComponentInParent<SchematicObject>() is { } schematic)
        {
            Logger.Info($"[Collision] Fall check on {schematic.Name} at {position:F3}, " +
                        $"excess speed={__0:F2}, vertical velocity={__instance.Velocity.y:F2}, " +
                        $"waypoint={__instance.ReceivedPosition.WaypointId}");
        }
    }
}
