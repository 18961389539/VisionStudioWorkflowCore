using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class RoundnessNode : IVisionNodeExecutor
{
    public string Type => "measure.roundness";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ExecuteCoreAsync(context, node, cancellationToken);
    }

    [System.Runtime.CompilerServices.MethodImpl(
        System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private ValueTask<NodeExecutorResult> ExecuteCoreAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
var coverageLimit = node.GetDouble("minCoverageDeg", 270);
        if (!double.IsFinite(coverageLimit) || coverageLimit is < 0 or > 360) throw new InvalidOperationException("Minimum angular coverage must be 0..360 degrees.");
        var maxDeviation = node.GetDouble("maxDeviation", 0);
        if (!double.IsFinite(maxDeviation) || maxDeviation < 0)
            throw new InvalidOperationException("measure.roundness maxDeviation must be finite and >= 0 (0 disables the tolerance).");
        var maxAngularGapDeg = node.GetDouble("maxAngularGapDeg", 0);
        var minPointsPerSector = node.GetInt("minPointsPerSector", 0);
        var maxRobustShift = node.GetDouble("maxRobustShift", 0);
        if (!double.IsFinite(maxAngularGapDeg) || maxAngularGapDeg is < 0 or > 360 ||
            minPointsPerSector is < 0 or > 100000 ||
            !double.IsFinite(maxRobustShift) || maxRobustShift < 0)
            throw new InvalidOperationException("measure.roundness sampling/robustness gates are invalid (0 disables each).");
        var points = ToleranceGeometry.Select(context, node);
        if (points.Distinct().Count() < 6) return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-points", nodeType: Type));
        var mx = points.Average(p => p.X); var my = points.Average(p => p.Y);
        var xx = points.Sum(p => (p.X - mx) * (p.X - mx)); var yy = points.Sum(p => (p.Y - my) * (p.Y - my)); var xy = points.Sum(p => (p.X - mx) * (p.Y - my));
        if (xx * yy - xy * xy <= (xx + yy) * (xx + yy) * 1e-12) throw new InvalidOperationException("Circle samples are collinear or ill-conditioned.");
        var circle = JLVisionPointFitting.Circle(points); ToleranceGeometry.Finite(circle.X, circle.Y, circle.Radius);
        var angles = points.Select(p => Math.Atan2(p.Y - circle.Y, p.X - circle.X) * 180 / Math.PI).Order().ToArray();
        var gap = angles[0] + 360 - angles[^1]; for (var i = 1; i < angles.Length; i++) gap = Math.Max(gap, angles[i] - angles[i - 1]);
        var coverage = 360 - gap;
        if (coverage + 1e-8 < coverageLimit)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "insufficient-angular-coverage", new() { ["coverageDeg"] = VisionValue.Double(coverage) }, nodeType: Type));

        // 总覆盖够不代表采样均匀：8 个 45° 扇区里只要出现空洞，径向残差就会被少数弧段支配。
        var sectorCounts = new int[8];
        foreach (var angle in angles)
        {
            var normalized = ((angle % 360) + 360) % 360;
            var sector = Math.Min(7, (int)Math.Floor(normalized / 45));
            sectorCounts[sector]++;
        }
        var minSectorPointCount = sectorCounts.Min();
        var emptySectorCount = sectorCounts.Count(count => count == 0);
        var meanAngularStepDeg = angles.Length > 1 ? coverage / (angles.Length - 1) : 0;
        var samplingUniformityOk =
            (maxAngularGapDeg <= 0 && minPointsPerSector <= 0) ||
            ((maxAngularGapDeg <= 0 || gap <= maxAngularGapDeg + 1e-9) &&
             (minPointsPerSector <= 0 || minSectorPointCount >= minPointsPerSector));
        if (!samplingUniformityOk)
            return ValueTask.FromResult(ToleranceGeometry.Missing(points.Length, "uneven-angular-sampling", new()
            {
                ["coverageDeg"] = VisionValue.Double(coverage),
                ["maxGapDeg"] = VisionValue.Double(gap),
                ["minSectorPointCount"] = VisionValue.Integer(minSectorPointCount),
                ["emptySectorCount"] = VisionValue.Integer(emptySectorCount)
            }, nodeType: Type));

        var radii = points.Select(p => MeasurementMath.Hypot(p.X - circle.X, p.Y - circle.Y)).ToArray();
        var minimum = radii.Min(); var maximum = radii.Max(); var rms = Math.Sqrt(radii.Average(v => (v - circle.Radius) * (v - circle.Radius)));
        cancellationToken.ThrowIfCancellationRequested();
        var deviation = maximum - minimum;
        var toleranceEnabled = maxDeviation > 0;
        var outOfRoundPct = circle.Radius > 1e-12 ? 100 * deviation / circle.Radius : 0;
        var relativeRms = circle.Radius > 1e-12 ? rms / circle.Radius : 0;
        if (circle.Radius < 1e-9)
            throw new InvalidOperationException("measure.roundness fitted circle radius is degenerate.");

        // 最小二乘圆对单个毛刺敏感：用 MAD 剔除离群点后再拟一次，两套结果的圆心/半径差就是放行风险。
        var robustCircle = RobustCircle(points, circle, out var robustSampleCount);
        var robustCenterShift = MeasurementMath.Hypot(robustCircle.X - circle.X, robustCircle.Y - circle.Y);
        var robustRadiusShift = Math.Abs(robustCircle.Radius - circle.Radius);
        var robustAgreement = maxRobustShift <= 0 || Math.Max(robustCenterShift, robustRadiusShift) <= maxRobustShift + 1e-9;
        var within = toleranceEnabled && deviation <= maxDeviation && robustAgreement;
        var resultReleasable = within && samplingUniformityOk && robustAgreement;
        var physicalCoverage = Math.Min(360, coverage + meanAngularStepDeg);
        var evaluationState = !toleranceEnabled ? "not-evaluated" : within ? "pass" : "fail";

        var peakOut = maximum - circle.Radius;
        var peakIn = circle.Radius - minimum;
        // 按角度排序的径向残差保留谐波形态（三瓣、偏心），避免只看到极差却无法复核。
        var radialResiduals = Enumerable.Range(0, points.Length)
            .Select(index =>
            {
                var radius = MeasurementMath.Hypot(points[index].X - circle.X, points[index].Y - circle.Y);
                var angleDeg = Math.Atan2(points[index].Y - circle.Y, points[index].X - circle.X) * 180 / Math.PI;
                return new
                {
                    Index = index,
                    AngleDeg = ((angleDeg % 360) + 360) % 360,
                    Radius = radius,
                    SignedResidual = radius - circle.Radius
                };
            })
            .OrderBy(item => item.AngleDeg)
            .ToArray();
        var radialResidualsJson = JsonSerializer.Serialize(radialResiduals.Select(item => new
        {
            index = item.Index,
            angleDeg = Math.Round(item.AngleDeg, 6),
            radius = Math.Round(item.Radius, 6),
            signedResidual = Math.Round(item.SignedResidual, 6)
        }));
        var diag = CoordinateValidation.Diagnostics(Type, ("found", true), ("sampleCount", points.Length), ("coverageDeg", coverage),
            ("radius", circle.Radius), ("minRadius", minimum), ("maxRadius", maximum), ("deviation", deviation), ("rms", rms),
            ("outOfRoundPct", outOfRoundPct), ("relativeRms", relativeRms),
            ("peakOutward", peakOut), ("peakInward", peakIn), ("maxGapDeg", gap),
            ("minSectorPointCount", minSectorPointCount), ("emptySectorCount", emptySectorCount),
            ("meanAngularStepDeg", meanAngularStepDeg), ("samplingUniformityOk", samplingUniformityOk),
            ("robustCenterShift", robustCenterShift), ("robustRadiusShift", robustRadiusShift),
            ("robustSampleCount", robustSampleCount), ("robustAgreement", robustAgreement),
            ("resultReleasable", resultReleasable), ("maxDeviation", maxDeviation), ("withinTolerance", within),
            ("toleranceEnabled", toleranceEnabled), ("evaluationState", evaluationState),
            ("sampleCoverageDeg", coverage), ("physicalCoverageDeg", physicalCoverage),
            ("coverageDefinition", "sample points: 360-maxGap; physical: sample coverage + one mean angular step"),
            ("measurementDefinition", "image-sampled radial range; not a certified roundness instrument"),
            ("fitMethod", "leastSquares"), ("unit", "px"), ("radialResidualCount", radialResiduals.Length));
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["sampleCount"] = VisionValue.Integer(points.Length), ["coverageDeg"] = VisionValue.Double(coverage),
                ["circle"] = VisionValue.Circle(circle), ["center"] = VisionValue.Point(new(circle.X, circle.Y)), ["radius"] = VisionValue.Double(circle.Radius),
                ["minRadius"] = VisionValue.Double(minimum), ["maxRadius"] = VisionValue.Double(maximum), ["deviation"] = VisionValue.Double(deviation),
                ["rms"] = VisionValue.Double(rms), ["outOfRoundPct"] = VisionValue.Double(outOfRoundPct), ["relativeRms"] = VisionValue.Double(relativeRms),
                ["maxGapDeg"] = VisionValue.Double(gap), ["minSectorPointCount"] = VisionValue.Integer(minSectorPointCount),
                ["emptySectorCount"] = VisionValue.Integer(emptySectorCount), ["meanAngularStepDeg"] = VisionValue.Double(meanAngularStepDeg),
                ["samplingUniformityOk"] = VisionValue.Boolean(samplingUniformityOk),
                ["robustCircle"] = VisionValue.Circle(robustCircle), ["robustCenterShift"] = VisionValue.Double(robustCenterShift),
                ["robustRadiusShift"] = VisionValue.Double(robustRadiusShift), ["robustSampleCount"] = VisionValue.Integer(robustSampleCount),
                ["robustAgreement"] = VisionValue.Boolean(robustAgreement), ["resultReleasable"] = VisionValue.Boolean(resultReleasable),
                ["fitMethod"] = VisionValue.String("leastSquares"), ["unit"] = VisionValue.String("px"),
                ["radialResidualsJson"] = VisionValue.String(radialResidualsJson),
                ["sampleCoverageDeg"] = VisionValue.Double(coverage), ["physicalCoverageDeg"] = VisionValue.Double(physicalCoverage),
                ["toleranceEnabled"] = VisionValue.Boolean(toleranceEnabled), ["evaluationState"] = VisionValue.String(evaluationState),
                ["withinTolerance"] = VisionValue.Boolean(within), ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["deviation"] = deviation, ["rms"] = rms, ["outOfRoundPct"] = outOfRoundPct, ["relativeRms"] = relativeRms,
                ["peakOutward"] = peakOut, ["peakInward"] = peakIn,
                ["radius"] = circle.Radius, ["sampleCount"] = points.Length, ["coverageDeg"] = coverage,
                ["maxGapDeg"] = gap, ["minSectorPointCount"] = minSectorPointCount, ["emptySectorCount"] = emptySectorCount,
                ["meanAngularStepDeg"] = meanAngularStepDeg, ["samplingUniformityOk"] = samplingUniformityOk,
                ["robustCenterShift"] = robustCenterShift, ["robustRadiusShift"] = robustRadiusShift,
                ["robustSampleCount"] = robustSampleCount, ["robustAgreement"] = robustAgreement,
                ["resultReleasable"] = resultReleasable,
                ["withinTolerance"] = within, ["maxDeviation"] = maxDeviation, ["unit"] = "px",
                ["algorithmBackend"] = "jlvision", ["diagnostics"] = diag
            },
            [new("roundness-fit", VisionOverlayType.Circle, X: circle.X, Y: circle.Y, Radius: circle.Radius, Label: $"radial range={deviation:0.###}"),
             new("roundness-robust", VisionOverlayType.Circle, X: robustCircle.X, Y: robustCircle.Y, Radius: robustCircle.Radius, Label: "robust")]));
    }

    /// <summary>MAD 剔除离群点后重拟的对照圆，用于判断 LS 结果是否被单个毛刺拉动。</summary>
    private static VisionCircle RobustCircle(VisionPoint2D[] points, VisionCircle seed, out int inlierCount)
    {
        var residuals = points.Select(p => Math.Abs(MeasurementMath.Hypot(p.X - seed.X, p.Y - seed.Y) - seed.Radius))
            .OrderBy(value => value).ToArray();
        var median = residuals[residuals.Length / 2];
        var mad = residuals.Select(value => Math.Abs(value - median)).OrderBy(value => value).ToArray()[residuals.Length / 2];
        var threshold = Math.Max(3 * 1.4826 * mad, 1e-9);
        var inliers = points.Where(p => Math.Abs(MeasurementMath.Hypot(p.X - seed.X, p.Y - seed.Y) - seed.Radius) <= threshold).ToArray();
        if (inliers.Length < 3 || inliers.Length == points.Length)
        {
            inlierCount = inliers.Length;
            return seed;
        }
        inlierCount = inliers.Length;
        return JLVisionPointFitting.Circle(inliers);
    }
}
