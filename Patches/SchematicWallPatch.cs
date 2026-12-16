using AdminToys;
using CentralAuth;
using HarmonyLib;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.PlayableScps.Scp106;
using ProjectMER.Features;
using ProjectMER.Features.Objects;
using UnityEngine;

namespace ProjectMER.Patches;

/// <summary>
/// Check just the controller's movement step. A teleport between steps is
/// never swept, and the controller remains responsible for stairs and sliding.
/// </summary>
[HarmonyPatch(typeof(FpcMotor), nameof(FpcMotor.Move))]
internal static class SchematicWallPatch
{
    private static readonly RaycastHit[] Hits = new RaycastHit[32];

    [HarmonyPrefix]
    private static void Prefix(FpcMotor __instance, out Vector3 __state) => __state = __instance.Position;

    [HarmonyPostfix]
    private static void Postfix(FpcMotor __instance, Vector3 __state, System.Diagnostics.Stopwatch ____lastOverrideTime)
    {
        var motor = __instance;
        var module = motor.MainModule;
        if (motor.ViewMode != FpcMotor.FpcViewMode.Server || module.Noclip.IsActive ||
            module.Noclip.RecentlyActive || motor.Hub == null ||
            motor.Hub.roleManager.CurrentRole is Scp106Role { IsStalking: true })
            return;

        CharacterController controller = module.CharController;
        if (controller == null || !controller.enabled || !controller.detectCollisions)
            return;

        Vector3 step = motor.Position - __state;
        bool crossed = step.x * step.x + step.z * step.z >= 0.000025f &&
                       CrossesWall(controller, controller.bounds.center - step, step, false);
        if (crossed)
        {
            motor.Position = __state;
            motor.Velocity = Vector3.zero;
            motor.MovementDetected = false;
        }

        if (motor.Hub.Mode != ClientInstanceMode.ReadyClient ||
            motor.Hub.connectionToClient is not { isReady: true } ||
            ____lastOverrideTime.Elapsed.TotalSeconds < FpcMotor.PositionOverrideCooldown)
            return;

        // The server can stop at a wall while client prediction continues
        // through it. Correct a confirmed separation, not ordinary input lag.
        if (!crossed)
        {
            if (motor.ReceivedPosition.OutOfRange || motor.ReceivedPosition.WaypointId == 0)
                return;
            Vector3 error = motor.ReceivedPosition.Position - motor.Position;
            if (Mathf.Abs(error.y) > 0.5f || error.sqrMagnitude > 16f ||
                error.x * error.x + error.z * error.z < 0.25f ||
                !CrossesWall(controller, controller.bounds.center, error, true))
                return;
        }

        module.ServerOverridePosition(motor.Position);
    }

    private static bool CrossesWall(CharacterController controller, Vector3 start, Vector3 delta, bool prediction)
    {
        float distance = delta.magnitude;
        Vector3 direction = delta / distance;
        int count = Physics.RaycastNonAlloc(start, direction, Hits, distance,
            FpcStateProcessor.Mask, QueryTriggerInteraction.Ignore);
        // A saturated non-alloc query has no ordering guarantee. A dense
        // decoration must not hide the structural wall from this test.
        var hits = count < Hits.Length ? Hits : Physics.RaycastAll(start, direction, distance,
            FpcStateProcessor.Mask, QueryTriggerInteraction.Ignore);
        if (hits != Hits)
            count = hits.Length;

        for (int i = 0; i < count; i++)
        {
            var hit = hits[i];
            if (Mathf.Abs(hit.normal.y) > 0.10f || hit.collider is not BoxCollider box ||
                box.attachedRigidbody != null || Physics.GetIgnoreCollision(controller, box) ||
                Physics.GetIgnoreLayerCollision(controller.gameObject.layer, box.gameObject.layer) ||
                !box.TryGetComponent(out PrimitiveObjectToy toy) || toy._collider != box ||
                (toy.PrimitiveFlags & PrimitiveFlags.Collidable) == 0 ||
                box.GetComponentInParent<SchematicObject>() is not { } owner || owner.transform.parent != null ||
                box.GetComponentInParent<Animator>() != null ||
                (owner.TryGetBlockEntry(toy.gameObject, out var block) && block.HasObjectPrefabKey))
                continue;

            Transform t = box.transform;
            Vector3 scale = t.lossyScale;
            Vector3 size = Vector3.Scale(box.size, new Vector3(Mathf.Abs(scale.x), Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
            Quaternion inverse = Quaternion.Inverse(t.rotation);
            // Require the predicted center to clear the entire box. Ordinary
            // controller contact and sliding remain untouched.
            float beyond = Vector3.Dot(hit.point - (start + delta), hit.normal);
            Vector3 localPoint = inverse * (hit.point - t.TransformPoint(box.center));
            if (!StructuralSurface.IsWallHit(size, inverse * hit.normal, localPoint,
                    inverse * Vector3.up, beyond, prediction, controller.radius))
                continue;

            if (ProjectMER.Singleton?.Config?.PrimitiveDiagnosticsEnabled == true)
                Logger.Info($"[Collision] Wall correction on {owner.Name}/{toy.name} " +
                            $"at {hit.point:F3}, prediction={prediction}, penetration={beyond:F3} m.");
            return true;
        }
        return false;
    }
}
