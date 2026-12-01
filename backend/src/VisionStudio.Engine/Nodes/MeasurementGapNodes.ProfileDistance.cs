using System.Diagnostics;
using VisionStudio.Engine.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class ContourDistanceNode : IVisionNodeExecutor
{
    public string Type => "measure.contourDistance";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = node.GetString("mode", "gap").ToLowerInvariant();
        if (mode is not ("gap" or "deviation")) throw new InvalidOperationException($"measure.contourDistance mode '{mode}' is not supported (gap | deviation).");
        var step = node.GetDouble("sampleStep", 2);
        if (!double.IsFinite(step) || step is <= 0 or > 10000) throw new InvalidOperationException("measure.contourDistance sampleStep must be within 0.01..10000 px.");
        var budget = node.GetInt("maxSamples", 1500);
        if (budget is < 2 or > 4000) throw new InvalidOperationException("measure.contourDistance maxSamples must be within 2..4000.");
        var limit = node.GetDouble("limit", 0);
        if (!double.IsFinite(limit) || limit < 0) throw new InvalidOperationException("measure.contourDistance limit must be finite and >= 0 (0 disables the gate).");
        var closed = node.GetBool("closed", true);
        var direction = node.GetString("direction", "aToB").Trim().ToLowerInvariant();
        if (direction is not ("atob" or "btoa" or "symmetric"))
            throw new InvalidOperationException("measure.contourDistance direction must be aToB, bToA or symmetric.");

        var a = ProfileMath.SelectContour(context, node, closed);
        var b = ProfileMath.SelectContour(context, node, closed, "referenceContours", "referenceIndex");
        if (a.Length < 2 || b.Length < 2)
            return ValueTask.FromResult(ToleranceGeometry.Missing(0, "insufficient-points", nodeType: Type));

        var timer = Stopwatch.StartNew();
        var sa = ProfileMath.Resample(a, closed, step, budget);
        var sb = ProfileMath.Resample(b, closed, step, budget);
        var forward = Sweep(sa, b);
        // 单向模式不承担反向全量扫描；symmetric/bToA 才需要。
        var backward = direction == "atob" ? new SweepResult(0, 0, 0, default!, default!) : Sweep(sb, a);
        var targetSegments = closed ? b.Length : b.Length - 1;
        var reverseSegments = closed ? a.Length : a.Length - 1;
        var segmentComparisons = (long)sa.Length * targetSegments
            + (direction == "atob" ? 0 : (long)sb.Length * reverseSegments);

        var directedAToB = forward.Max;
        var directedBToA = backward.Max;
        var symmetricDistance = Math.Max(directedAToB, directedBToA);
        var symmetricGap = Math.Min(forward.Min, backward.Min);
        var reported = direction switch
        {
            "btoa" => mode == "gap" ? backward.Min : backward.Max,
            "symmetric" => mode == "gap" ? symmetricGap : symmetricDistance,
            _ => mode == "gap" ? forward.Min : forward.Max
        };
        var reportedMinimum = direction == "btoa" ? backward.Min : direction == "symmetric" ? symmetricGap : forward.Min;
        var reportedMaximum = direction == "btoa" ? backward.Max : direction == "symmetric" ? symmetricDistance : forward.Max;
        var reportedMean = direction == "btoa" ? backward.Mean : direction == "symmetric" ? (forward.Mean + backward.Mean) / 2 : forward.Mean;
        var closest = direction == "btoa" ? backward
            : direction == "symmetric" ? (forward.Min <= backward.Min ? forward : backward)
            : forward;
        var farthest = direction == "btoa" ? backward
            : direction == "symmetric" ? (forward.Max >= backward.Max ? forward : backward)
            : forward;

        // A source sample is at most half a grid step from any omitted source point.
        var minSamplingErrorBoundPx = step / 2;
        var maxSamplingErrorBoundPx = step;
        // 采样可能漏掉峰/窄间隙：阈值附近必须按保守上界评价，或明确要求加密复测。
        var conservativeDistance = reported + maxSamplingErrorBoundPx;
        var gateEnabled = limit > 0;
        var denseResampleRequired = gateEnabled && reported <= limit && conservativeDistance > limit;
        var within = gateEnabled && conservativeDistance <= limit;
        var reason = !gateEnabled ? "tolerance-disabled"
            : reported > limit ? "distance-exceeded"
            : denseResampleRequired ? "dense-resample-required"
            : "ok";
        timer.Stop();
        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true),
            ("sampleCount", sa.Length + sb.Length), ("mode", mode), ("direction", direction),
            ("conservativeDistance", conservativeDistance), ("gateEnabled", gateEnabled),
            ("denseResampleRequired", denseResampleRequired), ("reason", reason),
            ("segmentComparisons", segmentComparisons), ("elapsedMs", timer.Elapsed.TotalMilliseconds),
            ("directedAToB", directedAToB), ("directedBToA", directedBToA),
            ("symmetricDistance", symmetricDistance), ("symmetricGap", symmetricGap),
            ("minDistance", reportedMinimum), ("maxDistance", reportedMaximum), ("meanDistance", reportedMean),
            ("withinTolerance", within),
            ("minSamplingErrorBoundPx", minSamplingErrorBoundPx), ("maxSamplingErrorBoundPx", maxSamplingErrorBoundPx),
            ("closestReferenceSegmentIndex", closest.Closest.TargetSegment), ("closestProjectionT", closest.Closest.ProjectionT),
            ("closestArcLengthA", closest.Closest.SourceArcLength), ("closestArcLengthB", closest.Closest.TargetArcLength),
            ("farthestDistance", farthest.Farthest.Distance), ("farthestReferenceSegmentIndex", farthest.Farthest.TargetSegment),
            ("farthestProjectionT", farthest.Farthest.ProjectionT),
            ("distanceDefinition", "source-samples-to-reference-segment-projection"));
        var outputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(sa.Length + sb.Length),
                ["distance"] = VisionValue.Double(reported), ["minDistance"] = VisionValue.Double(reportedMinimum),
                ["maxDistance"] = VisionValue.Double(reportedMaximum), ["meanDistance"] = VisionValue.Double(reportedMean),
                ["direction"] = VisionValue.String(direction),
                ["directedAToB"] = VisionValue.Double(directedAToB), ["directedBToA"] = VisionValue.Double(directedBToA),
                ["symmetricDistance"] = VisionValue.Double(symmetricDistance), ["symmetricGap"] = VisionValue.Double(symmetricGap),
                ["closestPointA"] = VisionValue.Point(closest.Closest.SourcePoint), ["closestPointB"] = VisionValue.Point(closest.Closest.Projection),
                ["closestReferenceSegmentIndex"] = VisionValue.Integer(closest.Closest.TargetSegment),
                ["closestProjectionT"] = VisionValue.Double(closest.Closest.ProjectionT),
                ["closestArcLengthA"] = VisionValue.Double(closest.Closest.SourceArcLength),
                ["closestArcLengthB"] = VisionValue.Double(closest.Closest.TargetArcLength),
                ["farthestPointA"] = VisionValue.Point(farthest.Farthest.SourcePoint),
                ["farthestPointB"] = VisionValue.Point(farthest.Farthest.Projection),
                ["farthestDistance"] = VisionValue.Double(farthest.Farthest.Distance),
                ["farthestReferenceSegmentIndex"] = VisionValue.Integer(farthest.Farthest.TargetSegment),
                ["farthestProjectionT"] = VisionValue.Double(farthest.Farthest.ProjectionT),
                ["farthestArcLengthA"] = VisionValue.Double(farthest.Farthest.SourceArcLength),
                ["farthestArcLengthB"] = VisionValue.Double(farthest.Farthest.TargetArcLength),
                ["minSamplingErrorBoundPx"] = VisionValue.Double(minSamplingErrorBoundPx),
                ["maxSamplingErrorBoundPx"] = VisionValue.Double(maxSamplingErrorBoundPx),
                ["conservativeDistance"] = VisionValue.Double(conservativeDistance),
                ["denseResampleRequired"] = VisionValue.Boolean(denseResampleRequired),
                ["reason"] = VisionValue.String(reason),
                ["segmentComparisons"] = VisionValue.Integer(segmentComparisons),
                ["withinTolerance"] = VisionValue.Boolean(within), ["diagnostics"] = VisionValue.String(diagnostics)
            };
        return ValueTask.FromResult(new NodeExecutorResult(
            outputs,
            new Dictionary<string, object?>
            {
                ["found"] = true, ["distance"] = reported, ["minDistance"] = reportedMinimum, ["maxDistance"] = reportedMaximum,
                ["meanDistance"] = reportedMean, ["mode"] = mode, ["direction"] = direction,
                ["directedAToB"] = directedAToB, ["directedBToA"] = directedBToA,
                ["symmetricDistance"] = symmetricDistance, ["symmetricGap"] = symmetricGap,
                ["sampleCount"] = sa.Length + sb.Length,
                ["farthestDistance"] = farthest.Farthest.Distance,
                ["conservativeDistance"] = conservativeDistance, ["denseResampleRequired"] = denseResampleRequired,
                ["segmentComparisons"] = segmentComparisons, ["reason"] = reason,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["withinTolerance"] = within, ["limit"] = limit, ["unit"] = "px",
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            },
            [ToleranceGeometry.Segment("closest-gap", new VisionLine2D(closest.Closest.SourcePoint, closest.Closest.Projection), $"{reportedMinimum:0.###}"),
             ToleranceGeometry.Segment("farthest-gap", new VisionLine2D(farthest.Farthest.SourcePoint, farthest.Farthest.Projection), $"max {farthest.Farthest.Distance:0.###}")]));

        SweepResult Sweep(VisionPoint2D[] source, VisionPoint2D[] target)
        {
            var segments = closed ? target.Length : target.Length - 1;
            var targetCumulative = new double[target.Length + 1];
            for (var index = 0; index < segments; index++)
            {
                var start = target[index]; var end = target[(index + 1) % target.Length];
                targetCumulative[index + 1] = targetCumulative[index]
                    + MeasurementMath.Hypot(end.X - start.X, end.Y - start.Y);
            }
            var sourceCumulative = new double[source.Length];
            for (var index = 1; index < source.Length; index++)
                sourceCumulative[index] = sourceCumulative[index - 1]
                    + MeasurementMath.Hypot(source[index].X - source[index - 1].X, source[index].Y - source[index - 1].Y);
            var minimum = double.MaxValue; var maximum = 0.0; var total = 0.0;
            SweepHit? closestHit = null; SweepHit? farthestHit = null;
            // Distance is sample-to-segment projection, never sample-to-sample. Only the source
            // sampling introduces an approximation; the target retains every segment.
            for (var sourceIndex = 0; sourceIndex < source.Length; sourceIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var p = source[sourceIndex];
                var direct = double.MaxValue; VisionPoint2D best = default;
                var bestSegment = -1; var bestT = 0d;
                for (var j = 0; j < segments; j++)
                {
                    var q = target[j]; var end = target[(j + 1) % target.Length];
                    var ex = end.X - q.X; var ey = end.Y - q.Y;
                    var length2 = ex * ex + ey * ey;
                    var t = length2 > 0 ? Math.Clamp(((p.X - q.X) * ex + (p.Y - q.Y) * ey) / length2, 0, 1) : 0;
                    var projection = new VisionPoint2D(q.X + t * ex, q.Y + t * ey);
                    var distance = MeasurementMath.Hypot(p.X - projection.X, p.Y - projection.Y);
                    if (distance < direct) { direct = distance; best = projection; bestSegment = j; bestT = t; }
                }
                var targetArcLength = targetCumulative[bestSegment]
                    + bestT * (targetCumulative[bestSegment + 1] - targetCumulative[bestSegment]);
                var hit = new SweepHit(direct, sourceIndex, bestSegment, bestT, p, best, sourceCumulative[sourceIndex], targetArcLength);
                if (direct < minimum) { minimum = direct; closestHit = hit; }
                if (direct > maximum) { maximum = direct; farthestHit = hit; }
                total += direct;
            }
            return new SweepResult(minimum, maximum, total / source.Length, closestHit!, farthestHit!);
        }
    }

    private sealed record SweepHit(double Distance, int SourceIndex, int TargetSegment, double ProjectionT,
        VisionPoint2D SourcePoint, VisionPoint2D Projection, double SourceArcLength, double TargetArcLength);

    private sealed record SweepResult(double Min, double Max, double Mean, SweepHit Closest, SweepHit Farthest);
}
