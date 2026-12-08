using Mirror;
using UnityEngine;

namespace ProjectMER.Features;

/// <summary>Keep MER structures synced to their world pose when moved or parented under schematics.</summary>
public sealed class StructureTransformSync : MonoBehaviour
{
    private NetworkIdentity identity = null!;
    private Vector3 lastPosition;
    private Quaternion lastRotation;
    private Vector3 lastScale;

    public static void Attach(Component target)
    {
        if (!target.TryGetComponent(out NetworkIdentity networkIdentity))
            return;

        StructureTransformSync component = target.GetComponent<StructureTransformSync>() ??
            target.gameObject.AddComponent<StructureTransformSync>();
        component.identity = networkIdentity;
        component.RememberPose();
    }

    public static Quaternion ClientRotation(Quaternion rotation) => rotation;

    private void RememberPose()
    {
        lastPosition = transform.position;
        lastRotation = transform.rotation;
        lastScale = transform.lossyScale;
    }

    private void LateUpdate()
    {
        if (!NetworkServer.active || identity == null) return;
        if (transform.position == lastPosition && transform.rotation == lastRotation && transform.lossyScale == lastScale) return;
        RememberPose();
        // Send a fresh spawn when an already spawned structure is moved/scaled so clients apply the pose.
        if (identity.netId != 0)
        {
            NetworkServer.UnSpawn(gameObject);
            NetworkServer.Spawn(gameObject);
        }
    }
}
