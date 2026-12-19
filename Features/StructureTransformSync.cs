using CentralAuth;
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

    /// <summary>
    /// Sends the current pose as an empty-payload SpawnMessage so ready clients move the existing object
    /// instead of destroying and respawning it. Structures use world space because they are not parented
    /// under the schematic on clients; other objects keep their local pose.
    /// </summary>
    private static void SendPose(NetworkIdentity identity)
    {
        if (identity == null || identity.netId == 0)
            return;

        Transform transform = identity.transform;
        bool isStructure = transform.GetComponent<StructureTransformSync>() != null;
        SpawnMessage message = new()
        {
            netId = identity.netId,
            sceneId = identity.sceneId,
            assetId = identity.assetId,
            position = isStructure ? transform.position : transform.localPosition,
            rotation = isStructure ? transform.rotation : transform.localRotation,
            scale = isStructure ? transform.lossyScale : transform.localScale,
            payload = default,
        };
        foreach (NetworkConnectionToClient connection in identity.observers.Values)
        {
            if (connection.isReady && ReferenceHub.TryGetHub(connection, out ReferenceHub hub) &&
                hub != null && hub.Mode == ClientInstanceMode.ReadyClient)
                connection.Send(message);
        }
    }

    /// <summary>Moves an existing networked object with a pose update, or spawns it if it is new.</summary>
    public static void SpawnOrSync(GameObject gameObject)
    {
        if (!gameObject.TryGetComponent(out NetworkIdentity identity))
            return;

        if (identity.netId == 0)
        {
            NetworkServer.Spawn(gameObject);
            return;
        }

        if (identity.TryGetComponent(out StructureTransformSync sync))
            sync.RememberPose();
        SendPose(identity);
    }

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
        SendPose(identity);
    }
}
