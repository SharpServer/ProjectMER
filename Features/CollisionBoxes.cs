namespace ProjectMER.Features;

// Parent-local bounds. Double intermediates keep small positive gaps distinct even
// when a schematic is placed far from the world origin.
internal sealed class CollisionBox<T>
{
    internal readonly double[] Min = new double[3];
    internal readonly double[] Max = new double[3];
    internal readonly List<T> Members = [];

    internal CollisionBox(T item, float x, float y, float z, float sx, float sy, float sz)
    {
        Members.Add(item);
        Set(0, x, sx);
        Set(1, y, sy);
        Set(2, z, sz);
    }

    private void Set(int axis, double center, double size)
    {
        Min[axis] = center - size / 2;
        Max[axis] = center + size / 2;
    }

    internal float Center(int axis) => (float)((Min[axis] + Max[axis]) / 2);
    internal float Size(int axis) => (float)(Max[axis] - Min[axis]);

    internal static List<CollisionBox<T>> Merge(List<CollisionBox<T>> boxes)
    {
        // Only runs with identical cross sections can form a solid cuboid.
        for (int axis = 0; axis < 3; axis++)
        {
            int a = (axis + 1) % 3, b = (axis + 2) % 3;
            List<CollisionBox<T>> result = [];
            foreach (var row in boxes.GroupBy(box => (box.Min[a], box.Max[a], box.Min[b], box.Max[b])))
            {
                CollisionBox<T>? run = null;
                foreach (var box in row.OrderBy(box => box.Min[axis]))
                {
                    if (run == null || box.Min[axis] > run.Max[axis])
                    {
                        result.Add(run = box);
                        continue;
                    }

                    run.Max[axis] = Math.Max(run.Max[axis], box.Max[axis]);
                    run.Members.AddRange(box.Members);
                }
            }
            boxes = result;
        }
        return boxes;
    }
}
