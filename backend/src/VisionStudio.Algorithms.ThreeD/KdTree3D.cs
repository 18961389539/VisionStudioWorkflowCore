namespace VisionStudio.Algorithms.ThreeD;

/// <summary>
/// Pure-managed 3D KD-Tree for nearest-neighbor, k-NN, and radius searches,
/// plus a bounding-box hierarchy for fast point-to-mesh closest-point queries.
/// </summary>
public sealed class KdTree3D
{
    private readonly struct Node
    {
        public readonly int PointIndex;
        public readonly byte Axis;
        public readonly double SplitValue;
        public readonly int Left;
        public readonly int Right;

        public Node(int pointIndex, byte axis, double splitValue, int left, int right)
        {
            PointIndex = pointIndex;
            Axis = axis;
            SplitValue = splitValue;
            Left = left;
            Right = right;
        }
    }

    private readonly Vec3d[] _points;
    private readonly int[] _indices;
    private readonly Node[] _nodes;
    private readonly int _root;

    public KdTree3D(PointCloud3D cloud) : this(cloud?.RawPoints ?? throw new ArgumentNullException(nameof(cloud)))
    {
    }

    public KdTree3D(IReadOnlyList<Vec3d> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        _points = points is Vec3d[] arr ? arr : [.. points];
        _indices = new int[_points.Length];
        for (var i = 0; i < _points.Length; i++) _indices[i] = i;

        if (_points.Length == 0)
        {
            _nodes = [];
            _root = -1;
            return;
        }

        _nodes = new Node[_points.Length];
        var nextNode = 0;
        _root = Build(0, _points.Length, 0, ref nextNode);
    }

    public int Count => _points.Length;

    public Vec3d GetPoint(int index) => _points[index];

    private int Build(int start, int end, int depth, ref int nextNode)
    {
        if (start >= end) return -1;

        var axis = (byte)(depth % 3);
        var mid = start + (end - start) / 2;
        NthElement(start, end - 1, mid, axis);

        var pointIdx = _indices[mid];
        var splitVal = _points[pointIdx].Component(axis);
        var nodeIdx = nextNode++;
        var left = Build(start, mid, depth + 1, ref nextNode);
        var right = Build(mid + 1, end, depth + 1, ref nextNode);
        _nodes[nodeIdx] = new Node(pointIdx, axis, splitVal, left, right);
        return nodeIdx;
    }

    private void NthElement(int left, int right, int nth, byte axis)
    {
        while (left < right)
        {
            var pivotIdx = left + (right - left) / 2;
            var pivotVal = _points[_indices[pivotIdx]].Component(axis);
            (_indices[pivotIdx], _indices[right]) = (_indices[right], _indices[pivotIdx]);

            var store = left;
            for (var i = left; i < right; i++)
            {
                if (_points[_indices[i]].Component(axis) < pivotVal)
                {
                    (_indices[store], _indices[i]) = (_indices[i], _indices[store]);
                    store++;
                }
            }
            (_indices[store], _indices[right]) = (_indices[right], _indices[store]);

            if (store == nth) return;
            if (store < nth) left = store + 1;
            else right = store - 1;
        }
    }

    public (int Index, double DistanceSquared) NearestNeighbor(Vec3d query)
    {
        if (_root < 0) return (-1, double.PositiveInfinity);
        var bestIdx = -1;
        var bestDistSq = double.PositiveInfinity;
        SearchNearest(_root, query, ref bestIdx, ref bestDistSq);
        return (bestIdx, bestDistSq);
    }

    private void SearchNearest(int nodeIdx, Vec3d query, ref int bestIdx, ref double bestDistSq)
    {
        if (nodeIdx < 0) return;
        ref readonly var node = ref _nodes[nodeIdx];
        var distSq = Vec3d.DistanceSquared(query, _points[node.PointIndex]);
        if (distSq < bestDistSq)
        {
            bestDistSq = distSq;
            bestIdx = node.PointIndex;
        }

        var diff = query.Component(node.Axis) - node.SplitValue;
        var first = diff <= 0 ? node.Left : node.Right;
        var second = diff <= 0 ? node.Right : node.Left;

        SearchNearest(first, query, ref bestIdx, ref bestDistSq);
        if (diff * diff < bestDistSq)
            SearchNearest(second, query, ref bestIdx, ref bestDistSq);
    }

    public IReadOnlyList<(int Index, double DistanceSquared)> KNearestNeighbors(Vec3d query, int k)
    {
        if (_root < 0 || k <= 0) return [];
        var maxK = Math.Min(k, _points.Length);
        var best = new List<(int Index, double DistanceSquared)>(maxK);
        var worstDistSq = double.PositiveInfinity;
        SearchKnn(_root, query, maxK, best, ref worstDistSq);
        best.Sort((a, b) => a.DistanceSquared.CompareTo(b.DistanceSquared));
        return best;
    }

    private void SearchKnn(int nodeIdx, Vec3d query, int k, List<(int Index, double DistanceSquared)> best, ref double worstDistSq)
    {
        if (nodeIdx < 0) return;
        ref readonly var node = ref _nodes[nodeIdx];
        var distSq = Vec3d.DistanceSquared(query, _points[node.PointIndex]);

        if (best.Count < k)
        {
            best.Add((node.PointIndex, distSq));
            if (best.Count == k)
            {
                worstDistSq = 0;
                for (var i = 0; i < best.Count; i++)
                    if (best[i].DistanceSquared > worstDistSq) worstDistSq = best[i].DistanceSquared;
            }
        }
        else if (distSq < worstDistSq)
        {
            var maxIdx = 0;
            for (var i = 1; i < best.Count; i++)
                if (best[i].DistanceSquared > best[maxIdx].DistanceSquared) maxIdx = i;
            best[maxIdx] = (node.PointIndex, distSq);
            worstDistSq = 0;
            for (var i = 0; i < best.Count; i++)
                if (best[i].DistanceSquared > worstDistSq) worstDistSq = best[i].DistanceSquared;
        }

        var diff = query.Component(node.Axis) - node.SplitValue;
        var first = diff <= 0 ? node.Left : node.Right;
        var second = diff <= 0 ? node.Right : node.Left;

        SearchKnn(first, query, k, best, ref worstDistSq);
        if (best.Count < k || diff * diff < worstDistSq)
            SearchKnn(second, query, k, best, ref worstDistSq);
    }

    public IReadOnlyList<(int Index, double DistanceSquared)> RadiusSearch(Vec3d query, double radius)
    {
        if (_root < 0 || radius < 0) return [];
        var radiusSq = radius * radius;
        var results = new List<(int Index, double DistanceSquared)>();
        SearchRadius(_root, query, radiusSq, results);
        return results;
    }

    private void SearchRadius(int nodeIdx, Vec3d query, double radiusSq, List<(int Index, double DistanceSquared)> results)
    {
        if (nodeIdx < 0) return;
        ref readonly var node = ref _nodes[nodeIdx];
        var distSq = Vec3d.DistanceSquared(query, _points[node.PointIndex]);
        if (distSq <= radiusSq)
            results.Add((node.PointIndex, distSq));

        var diff = query.Component(node.Axis) - node.SplitValue;
        var first = diff <= 0 ? node.Left : node.Right;
        var second = diff <= 0 ? node.Right : node.Left;

        SearchRadius(first, query, radiusSq, results);
        if (diff * diff <= radiusSq)
            SearchRadius(second, query, radiusSq, results);
    }
}

/// <summary>
/// Bounding Volume Hierarchy (BVH) over <see cref="Triangle3D"/> for fast point-to-mesh signed distance queries.
/// </summary>
public sealed class MeshBvh3D
{
    private sealed class BvhNode
    {
        public BoundingBox3D Bounds;
        public BvhNode? Left;
        public BvhNode? Right;
        public int Start;
        public int Count;
    }

    private readonly Triangle3D[] _triangles;
    private readonly int[] _indices;
    private readonly BvhNode? _root;

    public MeshBvh3D(TriangleMesh3D mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        _triangles = [.. mesh.Triangles];
        _indices = new int[_triangles.Length];
        for (var i = 0; i < _triangles.Length; i++) _indices[i] = i;
        _root = _triangles.Length == 0 ? null : Build(0, _triangles.Length);
    }

    private BvhNode Build(int start, int end)
    {
        var bounds = _triangles[_indices[start]].Bounds;
        for (var i = start + 1; i < end; i++)
        {
            var tb = _triangles[_indices[i]].Bounds;
            bounds = new BoundingBox3D(Vec3d.Min(bounds.Min, tb.Min), Vec3d.Max(bounds.Max, tb.Max));
        }

        var count = end - start;
        if (count <= 4)
            return new BvhNode { Bounds = bounds, Start = start, Count = count };

        var size = bounds.Size;
        var axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
        Array.Sort(_indices, start, count, Comparer<int>.Create((a, b) =>
            _triangles[a].Centroid.Component(axis).CompareTo(_triangles[b].Centroid.Component(axis))));

        var mid = start + count / 2;
        return new BvhNode
        {
            Bounds = bounds,
            Left = Build(start, mid),
            Right = Build(mid, end),
            Start = start,
            Count = 0
        };
    }

    public (int TriangleIndex, Vec3d ClosestPoint, double SignedDistance) ClosestPointAndSignedDistance(Vec3d query)
    {
        if (_root is null) return (-1, Vec3d.Zero, double.PositiveInfinity);

        var bestTri = -1;
        var bestClosest = Vec3d.Zero;
        var bestDistSq = double.PositiveInfinity;
        Search(_root, query, ref bestTri, ref bestClosest, ref bestDistSq);
        if (bestTri < 0) return (-1, Vec3d.Zero, double.PositiveInfinity);

        var diff = query - bestClosest;
        var dist = Math.Sqrt(bestDistSq);
        var sign = Vec3d.Dot(diff, _triangles[bestTri].Normal) >= 0 ? 1.0 : -1.0;
        return (bestTri, bestClosest, sign * dist);
    }

    private void Search(BvhNode node, Vec3d query, ref int bestTri, ref Vec3d bestClosest, ref double bestDistSq)
    {
        if (node.Bounds.DistanceSquaredToPoint(query) >= bestDistSq) return;

        if (node.Count > 0)
        {
            for (var i = node.Start; i < node.Start + node.Count; i++)
            {
                var triIdx = _indices[i];
                var cp = _triangles[triIdx].ClosestPoint(query);
                var d2 = Vec3d.DistanceSquared(query, cp);
                if (d2 < bestDistSq)
                {
                    bestDistSq = d2;
                    bestTri = triIdx;
                    bestClosest = cp;
                }
            }
            return;
        }

        var leftDist = node.Left!.Bounds.DistanceSquaredToPoint(query);
        var rightDist = node.Right!.Bounds.DistanceSquaredToPoint(query);
        if (leftDist < rightDist)
        {
            if (leftDist < bestDistSq) Search(node.Left, query, ref bestTri, ref bestClosest, ref bestDistSq);
            if (rightDist < bestDistSq) Search(node.Right, query, ref bestTri, ref bestClosest, ref bestDistSq);
        }
        else
        {
            if (rightDist < bestDistSq) Search(node.Right, query, ref bestTri, ref bestClosest, ref bestDistSq);
            if (leftDist < bestDistSq) Search(node.Left, query, ref bestTri, ref bestClosest, ref bestDistSq);
        }
    }
}
