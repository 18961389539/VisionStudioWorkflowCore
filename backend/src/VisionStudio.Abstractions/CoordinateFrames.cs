namespace VisionStudio.Abstractions;

public static class VisionTransform2DMath
{
    public static VisionTransform2D Rigid(
        string sourceFrame,
        string targetFrame,
        string unit,
        double x,
        double y,
        double angleDeg)
    {
        var rad = angleDeg * Math.PI / 180.0;
        var c = Math.Cos(rad);
        var s = Math.Sin(rad);
        return new VisionTransform2D(
            sourceFrame, targetFrame, unit,
            c, -s, x,
            s, c, y,
            0, 0, 1,
            unit);
    }

    /// <summary>A maps S->M, B maps M->T. Result maps S->T (B * A).</summary>
    public static VisionTransform2D Compose(VisionTransform2D a, VisionTransform2D b)
    {
        RequireFrameUnitMatch(a.TargetFrame, a.TargetUnit, b.SourceFrame, b.SourceUnit, "compose");
        var am = ToMatrix(a);
        var bm = ToMatrix(b);
        var m = Multiply(bm, am);
        return FromMatrix(a.SourceFrame, b.TargetFrame, a.SourceUnit, b.TargetUnit, m);
    }

    public static VisionTransform2D Inverse(VisionTransform2D t)
    {
        var inv = Invert3x3(ToMatrix(t));
        return FromMatrix(t.TargetFrame, t.SourceFrame, t.TargetUnit, t.SourceUnit, inv);
    }

    public static VisionCoordinatePoint2D Apply(VisionTransform2D transform, VisionCoordinatePoint2D point)
    {
        RequireFrameUnitMatch(point.Frame, point.Unit, transform.SourceFrame, transform.SourceUnit, "point transform");
        var q = transform.Apply(new VisionPoint2D(point.X, point.Y));
        var uncertainty = PropagateUncertainty(transform, point.X, point.Y, point.Uncertainty ?? default);
        // Timestamp/valid/z travel with the point: a transform changes frame/unit/position, not acquisition time.
        return new VisionCoordinatePoint2D(q.X, q.Y, transform.TargetFrame, transform.TargetUnit,
            point.Z, point.Timestamp, point.Valid, uncertainty);
    }

    public static VisionCoordinatePose2D Apply(VisionTransform2D transform, VisionCoordinatePose2D pose)
    {
        RequireFrameUnitMatch(pose.Frame, pose.Unit, transform.SourceFrame, transform.SourceUnit, "pose transform");
        var origin = new VisionPoint2D(pose.X, pose.Y);
        var q = transform.Apply(origin);
        var angle = transform.ApplyAngleDeg(origin, pose.ThetaDeg);
        var uncertainty = PropagateUncertainty(transform, pose.X, pose.Y, pose.Uncertainty ?? default);
        return new VisionCoordinatePose2D(q.X, q.Y, angle, transform.TargetFrame, transform.TargetUnit,
            pose.Z, pose.Timestamp, pose.Valid, uncertainty);
    }

    /// <summary>
    /// Propagate diagonal positional uncertainty through a 2D homography using its Jacobian at the source
    /// point: u=(h00*x+h01*y+h02)/w, v=(h10*x+h11*y+h12)/w, w=h20*x+h21*y+h22.
    /// sigmax/sigmay are transformed independently; sigmaZ (out-of-plane) is unchanged by a planar map.
    /// Correlation is intentionally not represented by the contract, so it is not silently invented here.
    /// </summary>
    public static VisionCoordinateUncertainty PropagateUncertainty(
        VisionTransform2D transform, double x, double y, VisionCoordinateUncertainty source)
    {
        if (!source.IsWellFormed)
            throw new InvalidOperationException("Cannot propagate a non-well-formed coordinate uncertainty.");
        if (source.MaxSigma == 0) return source;

        var w = transform.H20 * x + transform.H21 * y + transform.H22;
        if (!double.IsFinite(w) || Math.Abs(w) < 1e-12)
            throw new InvalidOperationException("Cannot propagate uncertainty at a projective pole (w is zero).");
        var u = transform.Apply(new VisionPoint2D(x, y));
        var dux = (transform.H00 - u.X * transform.H20) / w;
        var duy = (transform.H01 - u.X * transform.H21) / w;
        var dvx = (transform.H10 - u.Y * transform.H20) / w;
        var dvy = (transform.H11 - u.Y * transform.H21) / w;
        if (!new[] { dux, duy, dvx, dvy }.All(double.IsFinite))
            throw new InvalidOperationException("Transform Jacobian produced non-finite uncertainty derivatives.");

        var sx2 = source.SigmaX * source.SigmaX;
        var sy2 = source.SigmaY * source.SigmaY;
        var sigmaX = Math.Sqrt(Math.Max(0, dux * dux * sx2 + duy * duy * sy2));
        var sigmaY = Math.Sqrt(Math.Max(0, dvx * dvx * sx2 + dvy * dvy * sy2));
        if (!double.IsFinite(sigmaX) || !double.IsFinite(sigmaY))
            throw new InvalidOperationException("Transform produced a non-finite propagated uncertainty.");
        return new VisionCoordinateUncertainty(sigmaX, sigmaY, source.SigmaZ, source.Confidence);
    }

    public static void RequireFrameUnitMatch(string frameA, string unitA, string frameB, string unitB, string operation)
    {
        if (!string.Equals(frameA, frameB, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Frame mismatch during {operation}: '{frameA}' != '{frameB}'.");
        if (!string.Equals(unitA, unitB, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Unit mismatch during {operation}: '{unitA}' != '{unitB}'.");
    }

    private static double[,] ToMatrix(VisionTransform2D t) => new[,]
    {
        { t.H00, t.H01, t.H02 },
        { t.H10, t.H11, t.H12 },
        { t.H20, t.H21, t.H22 }
    };

    private static VisionTransform2D FromMatrix(string sourceFrame, string targetFrame, string sourceUnit, string targetUnit, double[,] m) =>
        new(sourceFrame, targetFrame, targetUnit,
            m[0,0], m[0,1], m[0,2],
            m[1,0], m[1,1], m[1,2],
            m[2,0], m[2,1], m[2,2],
            sourceUnit);

    private static double[,] Multiply(double[,] a, double[,] b)
    {
        var r = new double[3,3];
        for (var i = 0; i < 3; i++)
            for (var j = 0; j < 3; j++)
                for (var k = 0; k < 3; k++)
                    r[i,j] += a[i,k] * b[k,j];
        return r;
    }

    private static double[,] Invert3x3(double[,] m)
    {
        var a=m[0,0]; var b=m[0,1]; var c=m[0,2];
        var d=m[1,0]; var e=m[1,1]; var f=m[1,2];
        var g=m[2,0]; var h=m[2,1]; var i=m[2,2];
        var det = a*(e*i-f*h)-b*(d*i-f*g)+c*(d*h-e*g);
        if (Math.Abs(det) < 1e-12) throw new InvalidOperationException("Transform2D matrix is singular and cannot be inverted.");
        var invDet=1.0/det;
        return new[,]
        {
            { (e*i-f*h)*invDet, (c*h-b*i)*invDet, (b*f-c*e)*invDet },
            { (f*g-d*i)*invDet, (a*i-c*g)*invDet, (c*d-a*f)*invDet },
            { (d*h-e*g)*invDet, (b*g-a*h)*invDet, (a*e-b*d)*invDet }
        };
    }
}

public sealed record VisionFrameResolveResult(VisionTransform2D Transform, IReadOnlyList<string> Path)
{
    public IReadOnlyList<string> CandidatePaths { get; init; } = [];
}

public sealed class VisionFrameTree2D
{
    public VisionFrameTree2D(IEnumerable<VisionTransform2D> transforms)
    {
        Transforms = transforms.ToArray();
        if (Transforms.Count == 0) throw new InvalidOperationException("FrameTree2D requires at least one transform.");
    }

    public IReadOnlyList<VisionTransform2D> Transforms { get; }

    public VisionFrameResolveResult Resolve(string sourceFrame, string targetFrame)
    {
        if (sourceFrame.Equals(targetFrame, StringComparison.OrdinalIgnoreCase))
        {
            // 同帧恒等变换不能从第一条相关边“随便”取单位：混合单位图里 sourceUnit 会随输入顺序变化。
            var related = Transforms
                .Where(x => x.SourceFrame.Equals(sourceFrame, StringComparison.OrdinalIgnoreCase) ||
                            x.TargetFrame.Equals(sourceFrame, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var units = related
                .SelectMany(x => new[] { x.SourceUnit, x.TargetUnit })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (units.Length > 1)
                throw new InvalidOperationException(
                    $"Frame '{sourceFrame}' identity resolution has ambiguous units: {string.Join(", ", units)}. " +
                    $"Edges: {string.Join("; ", related.Select(x => $"{x.SourceFrame}({x.SourceUnit})->{x.TargetFrame}({x.TargetUnit})"))}. " +
                    "Split the graph per unit or resolve through a frame with a single unit.");
            var unit = units.FirstOrDefault() ?? "mm";
            return new VisionFrameResolveResult(VisionTransform2DMath.Rigid(sourceFrame, targetFrame, unit, 0, 0, 0), [sourceFrame]);
        }

        var edges = new List<VisionTransform2D>();
        foreach (var t in Transforms)
        {
            edges.Add(t);
            edges.Add(VisionTransform2DMath.Inverse(t));
        }
        edges = edges.OrderBy(x => x.SourceFrame, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.TargetFrame, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => string.Join(",", x.Matrix), StringComparer.Ordinal).ToList();

        var queue = new Queue<(string Frame, VisionTransform2D? Acc, List<string> Path)>();
        queue.Enqueue((sourceFrame, null, [sourceFrame]));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { sourceFrame };
        var candidates = new List<(VisionTransform2D Transform, List<string> Path)>();

        while (queue.Count > 0)
        {
            var levelSize = queue.Count;
            for (var level = 0; level < levelSize; level++)
            {
                var current = queue.Dequeue();
                foreach (var edge in edges.Where(x => x.SourceFrame.Equals(current.Frame, StringComparison.OrdinalIgnoreCase)))
                {
                    if (!visited.Add(edge.TargetFrame)) continue;
                    var acc = current.Acc is null ? edge : VisionTransform2DMath.Compose(current.Acc, edge);
                    var path = new List<string>(current.Path) { edge.TargetFrame };
                    if (edge.TargetFrame.Equals(targetFrame, StringComparison.OrdinalIgnoreCase))
                        candidates.Add((acc, path));
                    else
                        queue.Enqueue((edge.TargetFrame, acc, path));
                }
            }
            if (candidates.Count > 0) break;
        }

        if (candidates.Count > 0)
        {
            var selected = candidates.OrderBy(x => string.Join("->", x.Path), StringComparer.Ordinal).First();
            return new VisionFrameResolveResult(selected.Transform, selected.Path)
            {
                CandidatePaths = candidates.Select(x => string.Join("->", x.Path)).OrderBy(x => x, StringComparer.Ordinal).ToArray()
            };
        }

        throw new InvalidOperationException($"No transform path exists from '{sourceFrame}' to '{targetFrame}'.");
    }
}
