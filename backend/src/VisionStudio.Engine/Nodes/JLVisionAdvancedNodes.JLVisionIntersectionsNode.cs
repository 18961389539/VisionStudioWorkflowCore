using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionIntersectionsNode : IVisionNodeExecutor
{
    public string Type => "geometry.intersections";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "lineCircle", "lineCircle", "circles", "segments", "line");
        if (operation == "line") return ExecuteLine(node, context);
        JlTuple? rows = null; JlTuple? columns = null; JlTuple? overlapping = null;
        try
        {
            using var start = new JlTuple(0d); using var extent = new JlTuple(2 * Math.PI); using var order = new JlTuple("positive");
            if (operation == "circles")
            {
                var a = context.Require<VisionCircle>("circle"); var b = context.Require<VisionCircle>("circle2");
                Validate(a); Validate(b);
                using var ar = new JlTuple(a.Y); using var ac = new JlTuple(a.X); using var radiusA = new JlTuple(a.Radius);
                using var br = new JlTuple(b.Y); using var bc = new JlTuple(b.X); using var radiusB = new JlTuple(b.Radius);
                JlOperatorSet.IntersectionCircles(ar, ac, radiusA, start, extent, order, br, bc, radiusB, start, extent, order, out rows, out columns, out overlapping);
            }
            else
            {
                var a = context.Require<VisionLine2D>("line"); Validate(a);
                using var r1 = new JlTuple(a.Start.Y); using var c1 = new JlTuple(a.Start.X); using var r2 = new JlTuple(a.End.Y); using var c2 = new JlTuple(a.End.X);
                if (operation == "lineCircle")
                {
                    var b = context.Require<VisionCircle>("circle"); Validate(b);
                    using var br = new JlTuple(b.Y); using var bc = new JlTuple(b.X); using var radius = new JlTuple(b.Radius);
                    JlOperatorSet.IntersectionLineCircle(r1, c1, r2, c2, br, bc, radius, start, extent, order, out rows, out columns);
                }
                else
                {
                    var b = context.Require<VisionLine2D>("line2"); Validate(b);
                    using var r3 = new JlTuple(b.Start.Y); using var c3 = new JlTuple(b.Start.X); using var r4 = new JlTuple(b.End.Y); using var c4 = new JlTuple(b.End.X);
                    JlOperatorSet.IntersectionSegments(r1, c1, r2, c2, r3, c3, r4, c4, out rows, out columns, out overlapping);
                }
            }
            var points = AdvancedJl.Points(rows!, columns!).OrderBy(p => p.X).ThenBy(p => p.Y).ToArray();
            var selected = AdvancedJl.Integer(node, "index", 0);
            if (selected < 0)
                throw new InvalidOperationException($"geometry.intersections.indexOutOfRange: index {selected} must be >= 0.");
            // 零交点是合法结果（分离/相离），不能当作越界失败；只有存在交点时 index 才需要落在范围内。
            if (points.Length > 0 && selected >= points.Length)
                throw new InvalidOperationException($"geometry.intersections.indexOutOfRange: index {selected} is outside intersection count {points.Length}.");
            var isOverlapping = overlapping is { Length: > 0 } && overlapping[0].D != 0;
            var parallelSegments = false;
            if (operation == "segments")
            {
                var first = context.Require<VisionLine2D>("line"); var second = context.Require<VisionLine2D>("line2");
                var a1 = first.End.X - first.Start.X; var a2 = first.End.Y - first.Start.Y;
                var b1 = second.End.X - second.Start.X; var b2 = second.End.Y - second.Start.Y;
                parallelSegments = Math.Abs(a1 * b2 - a2 * b1) <= 1e-12 * Math.Max(1, Math.Sqrt((a1 * a1 + a2 * a2) * (b1 * b1 + b2 * b2)));
            }
            var intersectionType = ClassifyIntersection(operation, points, isOverlapping, parallelSegments);
            var outputs = new Dictionary<string, VisionValue> { ["points"] = VisionValue.String(AdvancedJl.Json(points)), ["count"] = VisionValue.Integer(points.Length),
                ["found"] = VisionValue.Boolean(points.Length > 0), ["overlapping"] = VisionValue.Boolean(isOverlapping),
                ["intersectionType"] = VisionValue.String(intersectionType) };
            if (selected < points.Length) outputs["point"] = VisionValue.Point(points[selected]);
            var result = AdvancedJl.Result(node, operation, outputs);
            var diagnostics = CoordinateValidation.Diagnostics(Type, ("operator", operation), ("intersectionType", intersectionType),
                ("count", points.Length), ("found", points.Length > 0), ("overlapping", isOverlapping), ("selectedIndex", selected),
                ("pointOrder", "x-ascending-then-y-ascending"));
            outputs["diagnostics"] = VisionValue.String(diagnostics);
            var summary = new Dictionary<string, object?>(result.Summary)
            {
                ["intersectionType"] = intersectionType,
                ["diagnostics"] = diagnostics
            };
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary, result.Overlays));
        }
        finally { rows?.Dispose(); columns?.Dispose(); overlapping?.Dispose(); }
    }
    /// <summary>
    /// 直线-直线模式：吸收原 geometry.intersection 的尺度无关无限直线求交语义（端点参数、有限线段判定、
    /// 平行/重合显式失败）。错误码保持旧值，迁移后的历史流程失败归因不变。
    /// </summary>
    private static ValueTask<NodeExecutorResult> ExecuteLine(NodeDefinition node, NodeExecutionContext context)
    {
        var a = context.Require<VisionLine2D>("line");
        var b = context.Require<VisionLine2D>("line2");
        var lenA = CoordinateValidation.RequireLine(a, "line");
        var lenB = CoordinateValidation.RequireLine(b, "line2");
        var tolerance = node.GetDouble("parallelTolerance", 0.000001);
        if (!double.IsFinite(tolerance) || tolerance < 0 || tolerance > 0.1)
            throw new InvalidOperationException("geometry.intersections parallelTolerance must be a finite angle in degrees within [0, 0.1].");
        var endpointTolerance = node.GetDouble("endpointTolerance", 1e-6);
        if (!double.IsFinite(endpointTolerance) || endpointTolerance < 0 || endpointTolerance > 1e6)
            throw new InvalidOperationException("geometry.intersections endpointTolerance must be finite and non-negative.");
        var requireWithin = node.GetBool("requireWithinSegments", false);
        var ux = (a.End.X - a.Start.X) / lenA; var uy = (a.End.Y - a.Start.Y) / lenA;
        var vx = (b.End.X - b.Start.X) / lenB; var vy = (b.End.Y - b.Start.Y) / lenB;
        var denominator = ux * vy - uy * vx;
        // parallelTolerance is an angular tolerance. Comparing sin(angle) keeps the decision
        // invariant when either segment is scaled, unlike a raw determinant threshold.
        var parallelThreshold = Math.Sin(tolerance * Math.PI / 180d);
        var offsetX = CoordinateValidation.RequireFinite(b.Start.X - a.Start.X, "intersection.offsetX");
        var offsetY = CoordinateValidation.RequireFinite(b.Start.Y - a.Start.Y, "intersection.offsetY");
        if (Math.Abs(denominator) <= parallelThreshold)
        {
            var perpendicularDistance = Math.Abs(offsetX * -uy + offsetY * ux);
            if (perpendicularDistance <= endpointTolerance)
                throw new InvalidOperationException("geometry.intersection.coincident: lines are coincident; no unique intersection point exists.");
            throw new InvalidOperationException($"geometry.intersection.parallel: lines are parallel (angleDeg={Math.Abs(denominator) * 180 / Math.PI:0.######}, toleranceDeg={tolerance:0.######}).");
        }
        var alongA = CoordinateValidation.RequireFinite((offsetX * vy - offsetY * vx) / denominator, "intersection.alongA");
        var alongB = CoordinateValidation.RequireFinite((offsetX * uy - offsetY * ux) / denominator, "intersection.alongB");
        var x = CoordinateValidation.RequireFinite(double.FusedMultiplyAdd(alongA, ux, a.Start.X), "intersection.x");
        var y = CoordinateValidation.RequireFinite(double.FusedMultiplyAdd(alongA, uy, a.Start.Y), "intersection.y");
        var tA = CoordinateValidation.RequireFinite(alongA / lenA, "intersection.tA");
        var tB = CoordinateValidation.RequireFinite(alongB / lenB, "intersection.tB");
        var endpointDistanceA = Math.Min(
            double.Hypot(x - a.Start.X, y - a.Start.Y), double.Hypot(x - a.End.X, y - a.End.Y));
        var endpointDistanceB = Math.Min(
            double.Hypot(x - b.Start.X, y - b.Start.Y), double.Hypot(x - b.End.X, y - b.End.Y));
        var endpointDistance = Math.Min(endpointDistanceA, endpointDistanceB);
        var withinA = tA >= -endpointTolerance / lenA && tA <= 1 + endpointTolerance / lenA;
        var withinB = tB >= -endpointTolerance / lenB && tB <= 1 + endpointTolerance / lenB;
        var within = withinA && withinB;
        if (requireWithin && !within)
            throw new InvalidOperationException($"geometry.intersection.outsideSegments: intersection lies outside the finite segments (tA={tA:0.###}, tB={tB:0.###}, endpointTolerance={endpointTolerance:0.######}); disable requireWithinSegments for infinite lines.");
        var angle = VisionGeometryHelpers.NormalizeAngleDifference(a.AngleDeg, b.AngleDeg);
        var point = new VisionPoint2D(x, y);
        var intersectionType = endpointDistance <= endpointTolerance ? "endpoint" : within ? "withinSegments" : "infiniteLines";
        var selected = AdvancedJl.Integer(node, "index", 0);
        if (selected < 0)
            throw new InvalidOperationException($"geometry.intersections.indexOutOfRange: index {selected} must be >= 0.");
        if (selected > 0)
            throw new InvalidOperationException($"geometry.intersections.indexOutOfRange: index {selected} is outside intersection count 1.");
        var diag = CoordinateValidation.Diagnostics("geometry.intersections",
            ("operator", "line"), ("x", x), ("y", y), ("tA", tA), ("tB", tB), ("withinSegments", within),
            ("intersectionType", intersectionType), ("endpointDistanceA", endpointDistanceA),
            ("endpointDistanceB", endpointDistanceB), ("endpointDistance", endpointDistance),
            ("endpointTolerance", endpointTolerance), ("parallelToleranceDeg", tolerance), ("angleDeg", angle),
            ("lineALength", lenA), ("lineBLength", lenB));
        var points = new[] { point };
        var outputs = new Dictionary<string, VisionValue>
        {
            ["point"] = VisionValue.Point(point),
            ["points"] = VisionValue.String(AdvancedJl.Json(points)),
            ["count"] = VisionValue.Integer(1),
            ["found"] = VisionValue.Boolean(true),
            ["overlapping"] = VisionValue.Boolean(false),
            ["x"] = VisionValue.Double(x),
            ["y"] = VisionValue.Double(y),
            ["tA"] = VisionValue.Double(tA),
            ["tB"] = VisionValue.Double(tB),
            ["withinSegments"] = VisionValue.Boolean(within),
            ["intersectionType"] = VisionValue.String(intersectionType),
            ["endpointDistanceA"] = VisionValue.Double(endpointDistanceA),
            ["endpointDistanceB"] = VisionValue.Double(endpointDistanceB),
            ["endpointDistance"] = VisionValue.Double(endpointDistance),
            ["angleDeg"] = VisionValue.Double(angle),
            ["diagnostics"] = VisionValue.String(diag)
        };
        var result = AdvancedJl.Result(node, "line", outputs);
        var summary = new Dictionary<string, object?>(result.Summary)
        {
            ["x"] = Math.Round(x, 3), ["y"] = Math.Round(y, 3), ["tA"] = tA, ["tB"] = tB,
            ["withinSegments"] = within, ["intersectionType"] = intersectionType,
            ["endpointDistanceA"] = endpointDistanceA, ["endpointDistanceB"] = endpointDistanceB,
            ["endpointDistance"] = endpointDistance, ["diagnostics"] = diag
        };
        return ValueTask.FromResult(new NodeExecutorResult(outputs, summary,
            [new VisionOverlay("intersection", VisionOverlayType.Point, X: x, Y: y, Stroke: "#eb2f96", StrokeWidth: 3)]));
    }

    private static string ClassifyIntersection(string operation, IReadOnlyList<VisionPoint2D> points, bool overlapping, bool parallelSegments)
    {
        if (overlapping) return operation == "circles" ? "coincident" : "collinearOverlap";
        return operation switch
        {
            "lineCircle" => points.Count switch { 0 => "separated", 1 => "tangent", _ => "intersecting" },
            "circles" => points.Count switch { 0 => "separated", 1 => "tangent", _ => "intersecting" },
            "segments" when points.Count == 0 => parallelSegments ? "parallel" : "disjoint",
            "segments" when points.Count == 1 => "endpointTouch",
            "segments" => "crossing",
            _ => "unknown"
        };
    }

    private static void Validate(VisionCircle circle)
    {
        if (!double.IsFinite(circle.X) || !double.IsFinite(circle.Y) || !double.IsFinite(circle.Radius) || circle.Radius <= 0) throw new InvalidOperationException("圆心必须有限，半径必须为正。");
    }
    private static void Validate(VisionLine2D line)
    {
        if (!double.IsFinite(line.Start.X) || !double.IsFinite(line.Start.Y) || !double.IsFinite(line.End.X) || !double.IsFinite(line.End.Y) || line.Length < 1e-9) throw new InvalidOperationException("线段需要两个不同的有限坐标点。");
    }
}
