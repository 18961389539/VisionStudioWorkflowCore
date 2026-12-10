using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 最佳拟合对齐与固定半径拟合的算法核心（2026-10-28）。
/// 两者都是纯 managed 二维闭式解：不迭代随机初值、不依赖 SVD，同样输入必得同样输出，
/// 这是计量节点能被复现的前提。
/// </summary>

public sealed class FixedRadiusCircleFitNode : IVisionNodeExecutor
{
    public string Type => "measure.fitCircleFixedRadius";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var points = context.Require<IReadOnlyList<VisionPoint2D>>("points");
        BestFitMath.ValidatePoints(points, Type, "points");

        var radius = node.GetDouble("radius", 50);
        if (!double.IsFinite(radius) || radius is <= 0 or > 10_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius radius must be finite within (0, 10000000].");

        var maxRms = node.GetDouble("maxRmsError", 0);
        if (!double.IsFinite(maxRms) || maxRms is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxRmsError must be within 0..1000000 (0 disables).");

        var maxIterations = node.GetInt("maxIterations", 100);
        if (maxIterations is < 1 or > 1000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxIterations must be within 1..1000.");

        // 新名字与实测输出 maxRadialError 解耦；旧参数名保留为别名。
        var maxRadial = node.GetDouble("maxAllowedRadialError", node.GetDouble("maxRadialError", 0));
        if (!double.IsFinite(maxRadial) || maxRadial is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxAllowedRadialError must be within 0..1000000 (0 disables).");
        var minArcCoverage = node.GetDouble("minArcCoverageDeg", 0);
        if (!double.IsFinite(minArcCoverage) || minArcCoverage is < 0 or > 359)
            throw new InvalidOperationException("measure.fitCircleFixedRadius minArcCoverageDeg must be within 0..359 (0 disables).");
        var maxCenterUncertainty = node.GetDouble("maxCenterUncertainty", 0);
        if (!double.IsFinite(maxCenterUncertainty) || maxCenterUncertainty is < 0 or > 1_000_000)
            throw new InvalidOperationException("measure.fitCircleFixedRadius maxCenterUncertainty must be within 0..1000000 (0 disables).");

        var tolerance = node.GetDouble("tolerancePx", 1e-6);
        if (!double.IsFinite(tolerance) || tolerance is <= 0 or > 1)
            throw new InvalidOperationException("measure.fitCircleFixedRadius tolerancePx must be within (0, 1].");

        if (points.Count < 3)
        {
            timer.Stop();
            return ValueTask.FromResult(Missing(
                $"fixed-radius fit needs at least 3 points, got {points.Count}", points.Count, radius, timer));
        }

        double cx = 0, cy = 0;
        foreach (var point in points) { cx += point.X; cy += point.Y; }
        cx /= points.Count; cy /= points.Count;

        double bestX = cx, bestY = cy, bestRms = ResidualRms(points, cx, cy, radius);
        var iterations = 0;
        var converged = false;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations = iteration;
            double sumX = 0, sumY = 0;
            var used = 0;
            for (var index = 0; index < points.Count; index++)
            {
                var dx = points[index].X - cx;
                var dy = points[index].Y - cy;
                var distance = Math.Sqrt(dx * dx + dy * dy);
                if (distance < 1e-12) continue;
                // Späth 定点迭代：把每个点沿径向外推 R 后取平均，等价于一步高斯-牛顿。
                sumX += points[index].X - radius * dx / distance;
                sumY += points[index].Y - radius * dy / distance;
                used++;
            }
            if (used < 3)
            {
                timer.Stop();
                return ValueTask.FromResult(Missing(
                    "fixed-radius fit degenerate: fewer than 3 distinct points around the centre",
                    points.Count, radius, timer));
            }

            var moved = Math.Sqrt((sumX / used - cx) * (sumX / used - cx) + (sumY / used - cy) * (sumY / used - cy));
            cx = sumX / used;
            cy = sumY / used;
            var rms = ResidualRms(points, cx, cy, radius);
            if (rms < bestRms) { bestRms = rms; bestX = cx; bestY = cy; }
            if (moved < tolerance) { converged = true; break; }
        }

        // 迭代可能振荡：始终交出历史最优圆心，而不是最后一次。
        cx = bestX; cy = bestY;
        var residuals = new double[points.Count];
        var angles = new double[points.Count];
        var maxError = 0d;
        var minSigned = 0d;
        var maxSigned = 0d;
        var tooCloseCount = 0;
        var tooFarCount = 0;
        for (var index = 0; index < points.Count; index++)
        {
            var dx = points[index].X - cx;
            var dy = points[index].Y - cy;
            var signed = Math.Sqrt(dx * dx + dy * dy) - radius;
            residuals[index] = signed;
            var error = Math.Abs(signed);
            if (error > maxError) maxError = error;
            if (signed < minSigned) minSigned = signed;
            if (signed > maxSigned) maxSigned = signed;
            // 正负分开计数：局部碰伤（偏近）与毛刺（偏远）修法不同，不能只报一个超差总数。
            if (maxRadial > 0)
            {
                if (signed < -maxRadial) tooCloseCount++;
                else if (signed > maxRadial) tooFarCount++;
            }
            angles[index] = Math.Atan2(dy, dx) * 180 / Math.PI;
        }
        var arcCoverageDeg = ArcCoverageDeg(angles);
        // 短弧的可观测性：圆心沿角平分线的约束随覆盖角减小而变弱，用与 arcFit 相同的杠杆倍率表述。
        var halfSweepRad = Math.Max(1e-9, arcCoverageDeg / 2 * Math.PI / 180);
        var lever = Math.Max(1e-9, 1 - Math.Cos(halfSweepRad));
        var centerUncertaintyPx = bestRms / lever;
        var arcCoverageOk = minArcCoverage <= 0 || arcCoverageDeg + 1e-9 >= minArcCoverage;
        var observabilityOk = maxCenterUncertainty <= 0 || centerUncertaintyPx <= maxCenterUncertainty;
        var rmsPassed = maxRms <= 0 || bestRms <= maxRms;
        var radialPassed = maxRadial <= 0 || tooCloseCount == 0 && tooFarCount == 0;
        var gatesEnabled = maxRms > 0 || maxRadial > 0 || minArcCoverage > 0 || maxCenterUncertainty > 0;
        var withinTolerance = rmsPassed && radialPassed && arcCoverageOk && observabilityOk;
        // 未收敛的圆心只是迭代历史最优，不能参与判定；收敛后才看公差。
        var found = converged && withinTolerance;
        var reason = !converged ? "not-converged"
            : !arcCoverageOk ? "arc-coverage-insufficient"
            : !observabilityOk ? "center-observability-weak"
            : !rmsPassed ? "rms-exceeded"
            : !radialPassed ? "radial-error-exceeded" : "ok";
        var evaluationState = !converged ? "fail" : !gatesEnabled ? "not-evaluated" : withinTolerance ? "pass" : "fail";
        timer.Stop();

        var diagnostics = CoordinateValidation.Diagnostics(
            Type,
            ("radius", radius), ("centerX", cx), ("centerY", cy),
            ("rmsError", bestRms), ("maxError", maxError), ("pointCount", points.Count),
            ("iterations", iterations), ("converged", converged), ("withinTolerance", withinTolerance),
            ("maxRmsError", maxRms), ("maxAllowedRadialError", maxRadial),
            ("tooCloseCount", tooCloseCount), ("tooFarCount", tooFarCount),
            ("minSignedError", minSigned), ("maxSignedError", maxSigned), ("arcCoverageDeg", arcCoverageDeg),
            ("minArcCoverageDeg", minArcCoverage), ("arcCoverageOk", arcCoverageOk),
            ("centerUncertaintyPx", centerUncertaintyPx), ("maxCenterUncertainty", maxCenterUncertainty),
            ("observabilityOk", observabilityOk), ("observabilityModel", "rms/(1-cos(coverage/2))"),
            ("found", found), ("reason", reason), ("evaluationState", evaluationState),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["circle"] = VisionValue.Circle(new VisionCircle(cx, cy, radius)),
                ["centerX"] = VisionValue.Double(cx),
                ["centerY"] = VisionValue.Double(cy),
                ["radius"] = VisionValue.Double(radius),
                ["rmsError"] = VisionValue.Double(bestRms),
                ["maxError"] = VisionValue.Double(maxError),
                ["maxRadialError"] = VisionValue.Double(maxError),
                ["pointCount"] = VisionValue.Integer(points.Count),
                ["iterations"] = VisionValue.Integer(iterations),
                ["converged"] = VisionValue.Boolean(converged),
                ["withinTolerance"] = VisionValue.Boolean(withinTolerance),
                ["tooCloseCount"] = VisionValue.Integer(tooCloseCount),
                ["tooFarCount"] = VisionValue.Integer(tooFarCount),
                ["minSignedError"] = VisionValue.Double(minSigned),
                ["maxSignedError"] = VisionValue.Double(maxSigned),
                ["arcCoverageDeg"] = VisionValue.Double(arcCoverageDeg),
                ["minArcCoverageDeg"] = VisionValue.Double(minArcCoverage),
                ["arcCoverageOk"] = VisionValue.Boolean(arcCoverageOk),
                ["centerUncertaintyPx"] = VisionValue.Double(centerUncertaintyPx),
                ["maxCenterUncertainty"] = VisionValue.Double(maxCenterUncertainty),
                ["observabilityOk"] = VisionValue.Boolean(observabilityOk),
                ["residualsJson"] = VisionValue.String(JsonSerializer.Serialize(residuals.Select(value => Math.Round(value, 6)).ToArray())),
                ["found"] = VisionValue.Boolean(found),
                ["reason"] = VisionValue.String(reason),
                ["evaluationState"] = VisionValue.String(evaluationState),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["radius"] = radius, ["centerX"] = cx, ["centerY"] = cy,
                ["rmsError"] = bestRms, ["maxError"] = maxError, ["pointCount"] = points.Count,
                ["iterations"] = iterations, ["converged"] = converged,
                ["withinTolerance"] = withinTolerance, ["maxRmsError"] = maxRms, ["maxAllowedRadialError"] = maxRadial,
                ["tooCloseCount"] = tooCloseCount, ["tooFarCount"] = tooFarCount,
                ["minSignedError"] = minSigned, ["maxSignedError"] = maxSigned, ["arcCoverageDeg"] = arcCoverageDeg,
                ["minArcCoverageDeg"] = minArcCoverage, ["arcCoverageOk"] = arcCoverageOk,
                ["centerUncertaintyPx"] = centerUncertaintyPx, ["observabilityOk"] = observabilityOk,
                ["found"] = found, ["reason"] = reason, ["evaluationState"] = evaluationState,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));
    }

    /// <summary>圆弧覆盖角：360° 减去相邻采样角之间的最大空隙。</summary>
    private static double ArcCoverageDeg(double[] angles)
    {
        if (angles.Length < 2) return 0;
        var sorted = angles.OrderBy(value => value).ToArray();
        var largestGap = sorted[0] + 360 - sorted[^1];
        for (var index = 1; index < sorted.Length; index++)
        {
            var gap = sorted[index] - sorted[index - 1];
            if (gap > largestGap) largestGap = gap;
        }
        return Math.Max(0, 360 - largestGap);
    }

    private static double ResidualRms(IReadOnlyList<VisionPoint2D> points, double cx, double cy, double radius)
    {
        var sum = 0d;
        foreach (var point in points)
        {
            var dx = point.X - cx;
            var dy = point.Y - cy;
            var error = Math.Sqrt(dx * dx + dy * dy) - radius;
            sum += error * error;
        }
        return Math.Sqrt(sum / points.Count);
    }

    private static NodeExecutorResult Missing(string reason, int count, double radius, Stopwatch timer)
    {
        var diagnostics = CoordinateValidation.Diagnostics(
            "measure.fitCircleFixedRadius", ("found", false), ("reason", reason), ("pointCount", count), ("radius", radius),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));
        return new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = VisionValue.Boolean(false),
                ["pointCount"] = VisionValue.Integer(count),
                ["iterations"] = VisionValue.Integer(0),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["found"] = false, ["reason"] = reason, ["pointCount"] = count, ["radius"] = radius,
                ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            });
    }
}
