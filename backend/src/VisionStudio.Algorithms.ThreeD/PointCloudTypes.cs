namespace VisionStudio.Algorithms.ThreeD;

public readonly record struct Vec3d(double X, double Y, double Z)
{
    public static Vec3d Zero => new(0, 0, 0);

    public static Vec3d operator +(Vec3d a, Vec3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Vec3d operator -(Vec3d a, Vec3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static Vec3d operator -(Vec3d a) => new(-a.X, -a.Y, -a.Z);
    public static Vec3d operator *(Vec3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static Vec3d operator *(double s, Vec3d a) => new(a.X * s, a.Y * s, a.Z * s);
    public static Vec3d operator /(Vec3d a, double s) => new(a.X / s, a.Y / s, a.Z / s);

    public double LengthSquared() => X * X + Y * Y + Z * Z;
    public double Length() => Math.Sqrt(LengthSquared());

    public Vec3d Normalized()
    {
        var len = Length();
        return len > 1e-15 ? this / len : Zero;
    }

    public static double Dot(Vec3d a, Vec3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static Vec3d Cross(Vec3d a, Vec3d b) => new(
        a.Y * b.Z - a.Z * b.Y,
        a.Z * b.X - a.X * b.Z,
        a.X * b.Y - a.Y * b.X);

    public static double DistanceSquared(Vec3d a, Vec3d b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        var dz = a.Z - b.Z;
        return dx * dx + dy * dy + dz * dz;
    }

    public static double Distance(Vec3d a, Vec3d b) => Math.Sqrt(DistanceSquared(a, b));

    public static Vec3d Min(Vec3d a, Vec3d b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
    public static Vec3d Max(Vec3d a, Vec3d b) => new(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));

    public double Component(int axis) => axis switch
    {
        0 => X,
        1 => Y,
        2 => Z,
        _ => throw new ArgumentOutOfRangeException(nameof(axis))
    };

    public Vec3d TransformPoint(IReadOnlyList<double> m)
    {
        if (m.Count < 16) throw new ArgumentException("Transform matrix must have 16 elements.", nameof(m));
        return new Vec3d(
            m[0] * X + m[1] * Y + m[2] * Z + m[3],
            m[4] * X + m[5] * Y + m[6] * Z + m[7],
            m[8] * X + m[9] * Y + m[10] * Z + m[11]);
    }

    public Vec3d TransformDirection(IReadOnlyList<double> m)
    {
        if (m.Count < 16) throw new ArgumentException("Transform matrix must have 16 elements.", nameof(m));
        return new Vec3d(
            m[0] * X + m[1] * Y + m[2] * Z,
            m[4] * X + m[5] * Y + m[6] * Z,
            m[8] * X + m[9] * Y + m[10] * Z).Normalized();
    }

    public bool IsFinite() => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
}

public readonly record struct RgbColor(byte R, byte G, byte B);

public readonly record struct BoundingBox3D(Vec3d Min, Vec3d Max)
{
    public Vec3d Center => new((Min.X + Max.X) * 0.5, (Min.Y + Max.Y) * 0.5, (Min.Z + Max.Z) * 0.5);
    public Vec3d Size => Max - Min;
    public double Diagonal => Size.Length();

    public double Volume
    {
        get
        {
            var s = Size;
            return Math.Max(0, s.X) * Math.Max(0, s.Y) * Math.Max(0, s.Z);
        }
    }

    public bool Contains(Vec3d p) =>
        p.X >= Min.X && p.X <= Max.X &&
        p.Y >= Min.Y && p.Y <= Max.Y &&
        p.Z >= Min.Z && p.Z <= Max.Z;

    public double DistanceSquaredToPoint(Vec3d p)
    {
        var dx = p.X < Min.X ? Min.X - p.X : p.X > Max.X ? p.X - Max.X : 0.0;
        var dy = p.Y < Min.Y ? Min.Y - p.Y : p.Y > Max.Y ? p.Y - Max.Y : 0.0;
        var dz = p.Z < Min.Z ? Min.Z - p.Z : p.Z > Max.Z ? p.Z - Max.Z : 0.0;
        return dx * dx + dy * dy + dz * dz;
    }

    public BoundingBox3D Expand(double margin) =>
        new(new Vec3d(Min.X - margin, Min.Y - margin, Min.Z - margin),
            new Vec3d(Max.X + margin, Max.Y + margin, Max.Z + margin));

    public static BoundingBox3D FromPoints(IReadOnlyList<Vec3d> points)
    {
        if (points.Count == 0) return new BoundingBox3D(Vec3d.Zero, Vec3d.Zero);
        var min = points[0];
        var max = points[0];
        for (var i = 1; i < points.Count; i++)
        {
            min = Vec3d.Min(min, points[i]);
            max = Vec3d.Max(max, points[i]);
        }
        return new BoundingBox3D(min, max);
    }
}

public readonly record struct Triangle3D
{
    public Vec3d A { get; }
    public Vec3d B { get; }
    public Vec3d C { get; }
    public Vec3d Normal { get; }
    public double Area { get; }
    public Vec3d Centroid { get; }
    public BoundingBox3D Bounds { get; }

    public Triangle3D(Vec3d a, Vec3d b, Vec3d c, Vec3d? explicitNormal = null)
    {
        A = a;
        B = b;
        C = c;
        var cross = Vec3d.Cross(b - a, c - a);
        var crossLen = cross.Length();
        Area = 0.5 * crossLen;
        if (explicitNormal is { } n && n.LengthSquared() > 1e-18)
        {
            var normalizedExplicit = n.Normalized();
            Normal = crossLen > 1e-18 && Vec3d.Dot(cross, normalizedExplicit) < 0
                ? -normalizedExplicit
                : normalizedExplicit;
            if (crossLen > 1e-18)
                Normal = cross / crossLen;
            else
                Normal = normalizedExplicit;
        }
        else
        {
            Normal = crossLen > 1e-18 ? cross / crossLen : new Vec3d(0, 0, 1);
        }
        Centroid = new Vec3d((a.X + b.X + c.X) / 3.0, (a.Y + b.Y + c.Y) / 3.0, (a.Z + b.Z + c.Z) / 3.0);
        Bounds = new BoundingBox3D(Vec3d.Min(a, Vec3d.Min(b, c)), Vec3d.Max(a, Vec3d.Max(b, c)));
    }

    /// <summary>Exact closest point on triangle ABC to point P (Ericson Voronoi region algorithm).</summary>
    public Vec3d ClosestPoint(Vec3d p)
    {
        var ab = B - A;
        var ac = C - A;
        var ap = p - A;

        var d1 = Vec3d.Dot(ab, ap);
        var d2 = Vec3d.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return A;

        var bp = p - B;
        var d3 = Vec3d.Dot(ab, bp);
        var d4 = Vec3d.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return B;

        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            var v = d1 / (d1 - d3);
            return A + v * ab;
        }

        var cp = p - C;
        var d5 = Vec3d.Dot(ab, cp);
        var d6 = Vec3d.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return C;

        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            var w = d2 / (d2 - d6);
            return A + w * ac;
        }

        var va = d3 * d6 - d5 * d4;
        if (va <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0)
        {
            var w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            return B + w * (C - B);
        }

        var denom = 1.0 / (va + vb + vc);
        var vBary = vb * denom;
        var wBary = vc * denom;
        return A + ab * vBary + ac * wBary;
    }

    public double SignedDistance(Vec3d p)
    {
        var closest = ClosestPoint(p);
        var diff = p - closest;
        var dist = diff.Length();
        if (dist < 1e-15) return 0;
        var sign = Vec3d.Dot(diff, Normal) >= 0 ? 1.0 : -1.0;
        return sign * dist;
    }
}

public sealed class PointCloud3D
{
    private readonly Vec3d[] _points;
    private readonly Vec3d[]? _normals;
    private readonly RgbColor[]? _colors;

    public PointCloud3D(
        IReadOnlyList<Vec3d> points,
        IReadOnlyList<Vec3d>? normals = null,
        IReadOnlyList<RgbColor>? colors = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (normals is not null && normals.Count != points.Count)
            throw new ArgumentException("Normals count must match points count.", nameof(normals));
        if (colors is not null && colors.Count != points.Count)
            throw new ArgumentException("Colors count must match points count.", nameof(colors));

        _points = points is Vec3d[] arr ? (Vec3d[])arr.Clone() : [.. points];
        _normals = normals is not null ? (normals is Vec3d[] nArr ? (Vec3d[])nArr.Clone() : [.. normals]) : null;
        _colors = colors is not null ? (colors is RgbColor[] cArr ? (RgbColor[])cArr.Clone() : [.. colors]) : null;
        Bounds = BoundingBox3D.FromPoints(_points);
    }

    public static PointCloud3D Empty { get; } = new([]);

    public IReadOnlyList<Vec3d> Points => _points;
    public IReadOnlyList<Vec3d>? Normals => _normals;
    public IReadOnlyList<RgbColor>? Colors => _colors;
    public int Count => _points.Length;
    public bool IsEmpty => _points.Length == 0;
    public BoundingBox3D Bounds { get; }
    public bool HasNormals => _normals is not null;
    public bool HasColors => _colors is not null;

    internal Vec3d[] RawPoints => _points;

    public PointCloud3D Transform(IReadOnlyList<double> matrix4x4)
    {
        if (matrix4x4.Count < 16) throw new ArgumentException("Transform matrix must have 16 elements.", nameof(matrix4x4));
        var transformed = new Vec3d[_points.Length];
        for (var i = 0; i < _points.Length; i++)
            transformed[i] = _points[i].TransformPoint(matrix4x4);

        Vec3d[]? transformedNormals = null;
        if (_normals is not null)
        {
            transformedNormals = new Vec3d[_normals.Length];
            for (var i = 0; i < _normals.Length; i++)
                transformedNormals[i] = _normals[i].TransformDirection(matrix4x4);
        }

        return new PointCloud3D(transformed, transformedNormals, _colors);
    }

    public PointCloud3D VoxelDownsample(double voxelSize)
    {
        if (voxelSize <= 0 || _points.Length == 0) return this;
        var inv = 1.0 / voxelSize;
        var buckets = new Dictionary<(long, long, long), (Vec3d SumP, Vec3d SumN, long SumR, long SumG, long SumB, int Count)>();

        for (var i = 0; i < _points.Length; i++)
        {
            var p = _points[i];
            var key = (
                (long)Math.Floor(p.X * inv),
                (long)Math.Floor(p.Y * inv),
                (long)Math.Floor(p.Z * inv));

            if (!buckets.TryGetValue(key, out var acc))
                acc = default;

            acc.SumP += p;
            if (_normals is not null) acc.SumN += _normals[i];
            if (_colors is not null)
            {
                acc.SumR += _colors[i].R;
                acc.SumG += _colors[i].G;
                acc.SumB += _colors[i].B;
            }
            acc.Count++;
            buckets[key] = acc;
        }

        var outPoints = new Vec3d[buckets.Count];
        var outNormals = _normals is not null ? new Vec3d[buckets.Count] : null;
        var outColors = _colors is not null ? new RgbColor[buckets.Count] : null;
        var idx = 0;
        foreach (var acc in buckets.Values)
        {
            outPoints[idx] = acc.SumP / acc.Count;
            if (outNormals is not null) outNormals[idx] = acc.SumN.Normalized();
            if (outColors is not null)
                outColors[idx] = new RgbColor((byte)(acc.SumR / acc.Count), (byte)(acc.SumG / acc.Count), (byte)(acc.SumB / acc.Count));
            idx++;
        }

        return new PointCloud3D(outPoints, outNormals, outColors);
    }

    public PointCloud3D EstimateNormals(KdTree3D? tree = null, int k = 12)
    {
        if (_points.Length < 3) return this;
        tree ??= new KdTree3D(this);
        var neighborCount = Math.Clamp(k, 3, Math.Min(64, _points.Length));
        var normals = new Vec3d[_points.Length];
        var center = Bounds.Center;

        for (var i = 0; i < _points.Length; i++)
        {
            var knn = tree.KNearestNeighbors(_points[i], neighborCount);
            if (knn.Count < 3)
            {
                normals[i] = new Vec3d(0, 0, 1);
                continue;
            }

            var mean = Vec3d.Zero;
            for (var j = 0; j < knn.Count; j++) mean += _points[knn[j].Index];
            mean /= knn.Count;

            double cxx = 0, cxy = 0, cxz = 0, cyy = 0, cyz = 0, czz = 0;
            for (var j = 0; j < knn.Count; j++)
            {
                var d = _points[knn[j].Index] - mean;
                cxx += d.X * d.X;
                cxy += d.X * d.Y;
                cxz += d.X * d.Z;
                cyy += d.Y * d.Y;
                cyz += d.Y * d.Z;
                czz += d.Z * d.Z;
            }

            var n = SmallestEigenvector3x3(cxx, cxy, cxz, cyy, cyz, czz);
            // Orient consistently outward from cloud center when ambiguous
            if (Vec3d.Dot(n, _points[i] - center) < 0) n = -n;
            normals[i] = n;
        }

        return new PointCloud3D(_points, normals, _colors);
    }

    private static Vec3d SmallestEigenvector3x3(double a00, double a01, double a02, double a11, double a12, double a22)
    {
        var a = new double[3, 3]
        {
            { a00, a01, a02 },
            { a01, a11, a12 },
            { a02, a12, a22 }
        };
        var v = new double[3, 3]
        {
            { 1, 0, 0 },
            { 0, 1, 0 },
            { 0, 0, 1 }
        };

        for (var iter = 0; iter < 25; iter++)
        {
            var p = 0;
            var q = 1;
            var maxVal = Math.Abs(a[0, 1]);
            if (Math.Abs(a[0, 2]) > maxVal) { p = 0; q = 2; maxVal = Math.Abs(a[0, 2]); }
            if (Math.Abs(a[1, 2]) > maxVal) { p = 1; q = 2; maxVal = Math.Abs(a[1, 2]); }
            if (maxVal < 1e-15) break;

            var app = a[p, p];
            var aqq = a[q, q];
            var apq = a[p, q];
            var tau = (aqq - app) / (2.0 * apq);
            var t = tau >= 0
                ? 1.0 / (tau + Math.Sqrt(1.0 + tau * tau))
                : -1.0 / (-tau + Math.Sqrt(1.0 + tau * tau));
            var c = 1.0 / Math.Sqrt(1.0 + t * t);
            var s = t * c;

            a[p, p] = app - t * apq;
            a[q, q] = aqq + t * apq;
            a[p, q] = 0;
            a[q, p] = 0;

            for (var r = 0; r < 3; r++)
            {
                if (r == p || r == q) continue;
                var arp = a[r, p];
                var arq = a[r, q];
                a[r, p] = a[p, r] = c * arp - s * arq;
                a[r, q] = a[q, r] = s * arp + c * arq;
            }

            for (var r = 0; r < 3; r++)
            {
                var vrp = v[r, p];
                var vrq = v[r, q];
                v[r, p] = c * vrp - s * vrq;
                v[r, q] = s * vrp + c * vrq;
            }
        }

        var minCol = 0;
        if (a[1, 1] < a[minCol, minCol]) minCol = 1;
        if (a[2, 2] < a[minCol, minCol]) minCol = 2;

        return new Vec3d(v[0, minCol], v[1, minCol], v[2, minCol]).Normalized();
    }
}

public sealed class TriangleMesh3D
{
    private readonly Vec3d[] _vertices;
    private readonly (int I0, int I1, int I2)[] _faces;
    private readonly Triangle3D[] _triangles;

    public TriangleMesh3D(
        IReadOnlyList<Vec3d> vertices,
        IReadOnlyList<(int I0, int I1, int I2)> faces)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(faces);

        _vertices = vertices is Vec3d[] vArr ? (Vec3d[])vArr.Clone() : [.. vertices];
        _faces = faces is (int, int, int)[] fArr ? (ValueTuple<int, int, int>[])fArr.Clone() : [.. faces];
        _triangles = new Triangle3D[_faces.Length];
        double totalArea = 0;
        for (var i = 0; i < _faces.Length; i++)
        {
            var (i0, i1, i2) = _faces[i];
            if ((uint)i0 >= (uint)_vertices.Length || (uint)i1 >= (uint)_vertices.Length || (uint)i2 >= (uint)_vertices.Length)
                throw new ArgumentOutOfRangeException(nameof(faces), $"Face {i} references out-of-range vertex index.");
            _triangles[i] = new Triangle3D(_vertices[i0], _vertices[i1], _vertices[i2]);
            totalArea += _triangles[i].Area;
        }
        TotalArea = totalArea;
        Bounds = BoundingBox3D.FromPoints(_vertices);
    }

    public static TriangleMesh3D FromTriangles(IReadOnlyList<Triangle3D> triangles)
    {
        ArgumentNullException.ThrowIfNull(triangles);
        var vertices = new Vec3d[triangles.Count * 3];
        var faces = new (int, int, int)[triangles.Count];
        for (var i = 0; i < triangles.Count; i++)
        {
            vertices[i * 3] = triangles[i].A;
            vertices[i * 3 + 1] = triangles[i].B;
            vertices[i * 3 + 2] = triangles[i].C;
            faces[i] = (i * 3, i * 3 + 1, i * 3 + 2);
        }
        return new TriangleMesh3D(vertices, faces);
    }

    public IReadOnlyList<Vec3d> Vertices => _vertices;
    public IReadOnlyList<(int I0, int I1, int I2)> Faces => _faces;
    public IReadOnlyList<Triangle3D> Triangles => _triangles;
    public double TotalArea { get; }
    public BoundingBox3D Bounds { get; }
    public bool IsEmpty => _triangles.Length == 0;

    public PointCloud3D ToVertexPointCloud() => new(_vertices);

    public PointCloud3D SampleSurfacePoints(int targetCount, int seed = 42)
    {
        if (targetCount <= 0 || _triangles.Length == 0 || TotalArea <= 1e-15)
            return ToVertexPointCloud();

        var cdf = new double[_triangles.Length];
        double running = 0;
        for (var i = 0; i < _triangles.Length; i++)
        {
            running += _triangles[i].Area / TotalArea;
            cdf[i] = running;
        }
        cdf[^1] = 1.0;

        var rng = new Random(seed);
        var pts = new Vec3d[targetCount];
        var norms = new Vec3d[targetCount];
        for (var i = 0; i < targetCount; i++)
        {
            var u = rng.NextDouble();
            var triIdx = Array.BinarySearch(cdf, u);
            if (triIdx < 0) triIdx = ~triIdx;
            if (triIdx >= _triangles.Length) triIdx = _triangles.Length - 1;

            var tri = _triangles[triIdx];
            var r1 = Math.Sqrt(rng.NextDouble());
            var r2 = rng.NextDouble();
            var w0 = 1.0 - r1;
            var w1 = r1 * (1.0 - r2);
            var w2 = r1 * r2;
            pts[i] = tri.A * w0 + tri.B * w1 + tri.C * w2;
            norms[i] = tri.Normal;
        }

        return new PointCloud3D(pts, norms);
    }
}
