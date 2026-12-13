using AdminToys;
using Mirror;
using UnityEngine;

namespace ProjectMER.Features;

internal sealed class StaticCollisionGroup
{
    private readonly PrimitiveObjectToy? _proxy;
    internal readonly List<PrimitiveObjectToy> Members;

    private StaticCollisionGroup(PrimitiveObjectToy? proxy, List<PrimitiveObjectToy> members)
    {
        _proxy = proxy;
        Members = members;
    }

    internal static StaticCollisionGroup Share(PrimitiveObjectToy original, PrimitiveObjectToy duplicate)
    {
        DisableCollision(duplicate);
        return new StaticCollisionGroup(null, [original, duplicate]);
    }

    private static void DisableCollision(PrimitiveObjectToy member)
    {
        member.NetworkPrimitiveFlags &= ~PrimitiveFlags.Collidable;
        if (member._collider != null)
            member._collider.enabled = false;
    }

    internal static StaticCollisionGroup? Create(CollisionBox<PrimitiveObjectToy> box)
    {
        if (box.Members.Count < 2)
            return null;

        // Reject a union if encoding the new center or size would displace a face.
        for (int axis = 0; axis < 3; axis++)
        {
            double center = box.Center(axis), half = box.Size(axis) * 0.5;
            if (Math.Abs(center - half - box.Min[axis]) > 0.000001 ||
                Math.Abs(center + half - box.Max[axis]) > 0.000001)
                return null;
        }

        return Create(box.Members[0].transform.parent, box.Members, new Bounds(
            new Vector3(box.Center(0), box.Center(1), box.Center(2)),
            new Vector3(box.Size(0), box.Size(1), box.Size(2))));
    }

    internal static StaticCollisionGroup? Create(Transform parent, List<PrimitiveObjectToy> members, Bounds bounds)
    {
        var proxy = UnityEngine.Object.Instantiate(PrefabManager.PrimitiveObject);
        var group = new StaticCollisionGroup(proxy, members);
        try
        {
            proxy.transform.SetParent(parent, false);
            proxy.transform.SetLocalPositionAndRotation(bounds.center, Quaternion.identity);
            proxy.transform.localScale = bounds.size;
            proxy.NetworkPrimitiveType = PrimitiveToyType.Cube;
            proxy.NetworkPrimitiveFlags = PrimitiveFlags.Collidable;
            proxy.NetworkIsStatic = true;
            proxy.UpdatePositionServer();
            NetworkServer.Spawn(proxy.gameObject);
            if (proxy.netId == 0)
            {
                group.Release(false);
                return null;
            }

            foreach (var member in members)
                DisableCollision(member);
            return group;
        }
        catch (Exception exception)
        {
            group.Release(true);
            Logger.Warn($"Could not combine collision boxes: {exception.Message}");
            return null;
        }
    }

    internal void Release(bool restore)
    {
        if (restore)
        {
            foreach (var member in Members)
            {
                if (member == null)
                    continue;
                member.NetworkPrimitiveFlags |= PrimitiveFlags.Collidable;
                if (member._collider != null)
                    member._collider.enabled = true;
            }
        }

        if (_proxy == null)
            return;
        if (_proxy._collider != null)
            _proxy._collider.enabled = false;
        if (NetworkServer.active && _proxy.netId != 0)
            NetworkServer.Destroy(_proxy.gameObject);
        else
            UnityEngine.Object.Destroy(_proxy.gameObject);
    }
}
