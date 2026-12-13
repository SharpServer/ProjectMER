using UnityEngine;

namespace ProjectMER.Features;

/// <summary>
/// Geometry test for dense relief on a solid panel. All bounds are in the
/// panel parent's coordinates so far-away world translations never enter them.
/// </summary>
internal sealed class DetailPanel
{
    private readonly Vector3 _scale;
    private readonly List<Bounds> _plates = [];
    private Bounds _bounds;
    private int _count;
    private int _small;

    internal DetailPanel(Vector3 scale) => _scale = scale;

    internal bool Add(Matrix4x4 local, Vector3 halfSize, bool alignedBox)
    {
        // Project all three half axes. This includes rotated and nested parts
        // under nonuniform scale without flattening or moving their transforms.
        Vector3 extent = Abs(local.MultiplyVector(Vector3.right * halfSize.x)) +
                         Abs(local.MultiplyVector(Vector3.up * halfSize.y)) +
                         Abs(local.MultiplyVector(Vector3.forward * halfSize.z));
        Bounds part = new(local.MultiplyPoint3x4(Vector3.zero), extent * 2f);
        if (!(part.center.sqrMagnitude < float.PositiveInfinity &&
              part.size.sqrMagnitude < float.PositiveInfinity))
            return false;

        if (_count++ == 0)
            _bounds = part;
        else
            _bounds.Encapsulate(part);

        Vector3 size = Vector3.Scale(_bounds.size, _scale);
        if (!(size.x <= 0.7f && size.y <= 0.7f && size.z <= 0.7f))
            return false;

        Vector3 dimensions = Vector3.Scale(part.size, _scale);
        if (dimensions.x <= 0.08f && dimensions.y <= 0.08f && dimensions.z <= 0.08f)
            _small++;
        else if (alignedBox)
            _plates.Add(part);
        return true;
    }

    internal bool TryGetBounds(Vector3 upInParentAxes, out Bounds bounds)
    {
        bounds = _bounds;
        if (_count < 24 || _small * 2 < _count)
            return false;

        Vector3 size = Vector3.Scale(_bounds.size, _scale);
        for (int depth = 0; depth < 3; depth++)
        {
            int a = (depth + 1) % 3, b = (depth + 2) % 3;
            // Never replace a walkable surface or a free-standing lattice.
            if (Mathf.Abs(upInParentAxes[depth]) > 0.15f ||
                size[depth] < 0.01f || size[depth] > 0.09f ||
                size[a] < 0.15f || size[b] < 0.15f)
                continue;

            foreach (Bounds plate in _plates)
            {
                Vector3 span = Vector3.Scale(plate.size, _scale);
                Vector3 offset = Vector3.Scale(Abs(plate.center - bounds.center), _scale);
                // A centered backing must already cover most of the face.
                // Limit new collision to 4 cm beyond each edge and 3 cm in depth.
                if (span[depth] >= 0.01f &&
                    span[a] >= size[a] * 0.8f && span[b] >= size[b] * 0.8f &&
                    offset[a] + (size[a] - span[a]) * 0.5f <= 0.04f &&
                    offset[b] + (size[b] - span[b]) * 0.5f <= 0.04f &&
                    offset[depth] + (size[depth] - span[depth]) * 0.5f <= 0.03f)
                    return true;
            }
        }
        return false;
    }

    private static Vector3 Abs(Vector3 v) => new(Mathf.Abs(v.x), Mathf.Abs(v.y), Mathf.Abs(v.z));
}
