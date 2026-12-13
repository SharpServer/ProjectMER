using UnityEngine;

namespace ProjectMER.Features;

/// <summary>Dimensions along the object's own axes, in metres. A rotated rail's
/// world AABB can be as wide as a wall, so never classify by that AABB.</summary>
internal static class StructuralSurface
{
    private const float MinWidth = 0.60f;
    private const float MinLength = 0.90f;

    internal static Vector3 CompensateReflection(Matrix4x4 parent, Vector3 positiveSize)
    {
        Vector3 x = parent.MultiplyVector(Vector3.right);
        Vector3 y = parent.MultiplyVector(Vector3.up);
        Vector3 z = parent.MultiplyVector(Vector3.forward);
        if (Vector3.Dot(Vector3.Cross(x, y), z) < 0f)
            positiveSize.x = -positiveSize.x;
        return positiveSize;
    }

    internal static bool IsBroad(Vector3 size) =>
        IsBroadFace(size.x, size.y) || IsBroadFace(size.y, size.z) || IsBroadFace(size.z, size.x);

    private static bool IsBroadFace(float a, float b) =>
        a >= MinWidth && b >= MinWidth && (a >= MinLength || b >= MinLength);

    // The ray hit must be on the broad face itself, never on a narrow jamb.
    // A small inset tolerates contact at the corner when sliding past an opening.
    internal static bool IsWallHit(Vector3 size, Vector3 localNormal, Vector3 localPoint,
        Vector3 localUp, float beyond, bool prediction, float radius)
    {
        for (int axis = 0; axis < 3; axis++)
        {
            if (Mathf.Abs(localNormal[axis]) < 0.999f || Mathf.Abs(localUp[axis]) > 0.10f)
                continue;

            int a = (axis + 1) % 3, b = (axis + 2) % 3;
            float inset = prediction ? Mathf.Min(radius, 0.15f) : 0.015f;
            return beyond > (prediction ? size[axis] + 0.02f : 0.001f) &&
                   IsBroadFace(size[a], size[b]) &&
                   Mathf.Abs(localPoint[a]) + inset < size[a] * 0.5f &&
                   Mathf.Abs(localPoint[b]) + inset < size[b] * 0.5f;
        }
        return false;
    }
}
