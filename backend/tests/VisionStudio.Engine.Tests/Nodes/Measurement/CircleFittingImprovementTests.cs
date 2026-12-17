using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 圆拟合改进回归测试：初始方法、稳健剔除、稳定性门限、质量状态分离、权重、
/// 不确定度、圆弧/多圆、固定半径专用指标、大坐标/小半径数值稳定性与可视化叠加层。
/// </summary>
public sealed class CircleFittingImprovementTests
{
    private static CircleFitting.CirclePoint[] ArcPoints(
        double cx, double cy, double radius, double startDeg, double sweepDeg, int count,
        double radialNoise = 0, int seed = 1)
    {
        var state = unchecked((uint)seed * 2654435761u + 1u);
        var points = new CircleFitting.CirclePoint[count];
        var fullCircle = Math.Abs(sweepDeg - 360) < 1e-9;
        for (var i = 0; i < count; i++)
        {
            var angleDeg = fullCircle
                ? startDeg + 360.0 * i / count
                : startDeg + sweepDeg * i / Math.Max(1, count - 1);
            var angle = angleDeg * Math.PI / 180;
            var r = radius + (radialNoise > 0 ? radialNoise * NextGaussian(ref state) : 0);
            points[i] = new CircleFitting.CirclePoint(cx + r * Math.Cos(angle), cy + r * Math.Sin(angle));
        }
        return points;
    }

    private static double NextUniform(ref uint state)
    {
        state = unchecked(state * 1664525u + 1013904223u);
        return (state >> 8) / (double)(1 << 24);
    }

    private static double NextGaussian(ref uint state)
    {
        var u1 = Math.Max(1e-12, NextUniform(ref state));
        var u2 = NextUniform(ref state);
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    [Fact]
    public void ThreePointCircle_IsRecoveredExactly()
    {
        var fit = CircleFitting.Fit([
            new CircleFitting.CirclePoint(0, 0),
            new CircleFitting.CirclePoint(10, 0),
            new CircleFitting.CirclePoint(0, 10)
        ]);
        Assert.True(fit.FitFound);
        Assert.Equal(3, fit.InlierCount);
        Assert.Equal(5, fit.Circle.X, 9);
        Assert.Equal(5, fit.Circle.Y, 9);
        Assert.Equal(Math.Sqrt(50), fit.Circle.Radius, 9);
        Assert.Equal(0, fit.OutlierCount);
    }

    [Theory]
    [InlineData(0, 90)]
    [InlineData(90, 90)]
    [InlineData(45, 90)]
    public void HorizontalVerticalAndTiltedArcs_AreRecovered(double startDeg, double sweepDeg)
    {
        var points = ArcPoints(120, -40, 35, startDeg, sweepDeg, 31);
        var fit = CircleFitting.Fit(points);
        Assert.InRange(fit.Circle.X, 120 - 1e-5, 120 + 1e-5);
        Assert.InRange(fit.Circle.Y, -40 - 1e-5, -40 + 1e-5);
        Assert.InRange(fit.Circle.Radius, 35 - 1e-5, 35 + 1e-5);
        Assert.InRange(fit.AngleCoverageDeg, sweepDeg - 1e-3, sweepDeg + 1e-3);
    }

    [Theory]
    [InlineData(360, 36, true)]
    [InlineData(180, 37, false)]
    [InlineData(90, 31, false)]
    [InlineData(45, 21, false)]
    public void ArcSweeps_ReportCoverageAndFitAccurately(double sweepDeg, int count, bool fullCircle)
    {
        var points = ArcPoints(100, 100, 40, 0, sweepDeg, count);
        var fit = CircleFitting.Fit(points);
        Assert.InRange(fit.Circle.X, 100 - 1e-4, 100 + 1e-4);
        Assert.InRange(fit.Circle.Y, 100 - 1e-4, 100 + 1e-4);
        Assert.InRange(fit.Circle.Radius, 40 - 1e-4, 40 + 1e-4);
        Assert.InRange(fit.AngleCoverageDeg, sweepDeg - 1e-3, sweepDeg + 1e-3);
        Assert.Equal(fullCircle, fit.IsFullCircle);
        if (fullCircle)
        {
            Assert.InRange(fit.MaxAngularGapDeg, 0, 360.0 / count + 1e-3);
        }
    }

    [Fact]
    public void ReversedArcPointOrder_KeepsCircleAndFlipsDirection()
    {
        var forwardPoints = ArcPoints(50, 60, 25, 10, 120, 25);
        var reversePoints = forwardPoints.Reverse().ToArray();
        var forward = CircleFitting.Fit(forwardPoints);
        var reverse = CircleFitting.Fit(reversePoints);
        Assert.Equal(forward.Circle.X, reverse.Circle.X, 6);
        Assert.Equal(forward.Circle.Y, reverse.Circle.Y, 6);
        Assert.Equal(forward.Circle.Radius, reverse.Circle.Radius, 6);
        Assert.Equal("ccw", forward.ArcDirection);
        Assert.Equal("cw", reverse.ArcDirection);
    }

    [Fact]
    public void SingleHighErrorPoint_IsRejected()
    {
        var points = ArcPoints(100, 100, 50, 0, 360, 40).ToList();
        points.Add(new CircleFitting.CirclePoint(250, 100));
        var fit = CircleFitting.Fit(points.ToArray());
        Assert.Equal(40, fit.InlierCount);
        Assert.Equal(1, fit.OutlierCount);
        Assert.InRange(fit.Circle.X, 99.9, 100.1);
        Assert.InRange(fit.Circle.Y, 99.9, 100.1);
        Assert.InRange(fit.Circle.Radius, 49.9, 50.1);
    }

    [Fact]
    public void MultipleConsecutiveOutliers_AreRejected()
    {
        var points = ArcPoints(80, 90, 30, 0, 270, 30).ToList();
        for (var i = 0; i < 5; i++)
            points.Add(new CircleFitting.CirclePoint(200 + i * 7, -100 - i * 5));
        var fit = CircleFitting.Fit(points.ToArray());
        Assert.Equal(30, fit.InlierCount);
        Assert.Equal(5, fit.OutlierCount);
        Assert.InRange(fit.Circle.X, 79.9, 80.1);
        Assert.InRange(fit.Circle.Y, 89.9, 90.1);
        Assert.InRange(fit.Circle.Radius, 29.9, 30.1);
    }

    [Fact]
    public async Task OneSidedArc_FitsMathematicallyButFailsStabilityGate()
    {
        var points = ArcPoints(100, 100, 40, 0, 40, 30).Select(point => new VisionPoint2D(point.X, point.Y)).ToArray();
        var result = await RunFitCircle(points, new { maxAngularGapDeg = 60 });
        Assert.True(result.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("angular-gap-exceeded", result.Outputs["reason"].Require<string>("reason"));
        Assert.True(result.Outputs["maxAngularGapDeg"].Require<double>("maxAngularGapDeg") > 300);
    }

    [Fact]
    public void NonUniformSampling_StillFitsAccurately()
    {
        var points = new List<CircleFitting.CirclePoint>();
        for (var i = 0; i < 50; i++)
        {
            var angle = (i * 0.6) * Math.PI / 180;
            points.Add(new CircleFitting.CirclePoint(20 + 15 * Math.Cos(angle), 30 + 15 * Math.Sin(angle)));
        }
        for (var i = 0; i < 50; i++)
        {
            var angle = (30 + i * 330.0 / 49) * Math.PI / 180;
            points.Add(new CircleFitting.CirclePoint(20 + 15 * Math.Cos(angle), 30 + 15 * Math.Sin(angle)));
        }
        var fit = CircleFitting.Fit(points.ToArray());
        Assert.InRange(fit.Circle.X, 19.999, 20.001);
        Assert.InRange(fit.Circle.Y, 29.999, 30.001);
        Assert.InRange(fit.Circle.Radius, 14.999, 15.001);
    }

    [Fact]
    public void DuplicatePoints_AreTolerated_CoincidentPointsAreRejected()
    {
        var points = ArcPoints(10, 20, 5, 0, 360, 8).ToList();
        points.Add(points[0]);
        points.Add(points[0]);
        points.Add(points[3]);
        var fit = CircleFitting.Fit(points.ToArray());
        Assert.InRange(fit.Circle.X, 9.999, 10.001);
        Assert.InRange(fit.Circle.Y, 19.999, 20.001);
        Assert.InRange(fit.Circle.Radius, 4.999, 5.001);

        Assert.Throws<InvalidOperationException>(() => CircleFitting.Fit([
            new CircleFitting.CirclePoint(3, 3),
            new CircleFitting.CirclePoint(3, 3),
            new CircleFitting.CirclePoint(3, 3)
        ]));
    }

    [Fact]
    public async Task NearCollinearPoints_AreRejectedByRadiusOrConditionGate()
    {
        // 半径 1e6 的极大圆弧在局部近似共线：数学上仍能拟合，但不应被当作可信测量。
        var points = new List<VisionPoint2D>();
        for (var i = 0; i < 21; i++)
        {
            var x = i * 5.0;
            var y = 1_000_000 - Math.Sqrt(1_000_000.0 * 1_000_000.0 - x * x);
            points.Add(new VisionPoint2D(x, y));
        }
        var result = await RunFitCircle(points.ToArray(), new { maxRadius = 1000, maxConditionNumber = 1e6 });
        Assert.True(result.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Contains(result.Outputs["reason"].Require<string>("reason"), new[] { "radius-above-max", "condition-number-exceeded" });
    }

    [Fact]
    public void LargeCoordinates_AreNumericallyStable()
    {
        var points = ArcPoints(1e8, -2e8, 50, 0, 360, 72);
        var fit = CircleFitting.Fit(points);
        Assert.InRange(fit.Circle.X, 1e8 - 0.01, 1e8 + 0.01);
        Assert.InRange(fit.Circle.Y, -2e8 - 0.01, -2e8 + 0.01);
        Assert.InRange(fit.Circle.Radius, 49.99, 50.01);
    }

    [Fact]
    public void SmallRadius_IsNumericallyStable()
    {
        var points = ArcPoints(1000, -500, 1e-3, 0, 360, 72);
        var fit = CircleFitting.Fit(points);
        Assert.InRange(fit.Circle.X, 1000 - 1e-6, 1000 + 1e-6);
        Assert.InRange(fit.Circle.Y, -500 - 1e-6, -500 + 1e-6);
        Assert.InRange(fit.Circle.Radius, 1e-3 * 0.999, 1e-3 * 1.001);
    }

    [Fact]
    public async Task NearZeroRadius_IsRecoveredAndGatedByMinRadius()
    {
        var points = ArcPoints(10, 20, 1e-6, 0, 360, 36);
        var fit = CircleFitting.Fit(points);
        Assert.InRange(fit.Circle.Radius, 1e-6 * 0.999, 1e-6 * 1.001);
        var result = await RunFitCircle(points.Select(point => new VisionPoint2D(point.X, point.Y)).ToArray(), new { minRadius = 1e-3 });
        Assert.True(result.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("radius-below-min", result.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task NodeMaxCenterShiftGateRejectsOutlierDrivenCentreShift()
    {
        var points = ArcPoints(100, 100, 50, 0, 360, 40)
            .Select(point => new VisionPoint2D(point.X, point.Y))
            .Append(new VisionPoint2D(250, 100))
            .ToArray();
        var result = await RunFitCircle(points, new { maxCenterShift = 1 });
        Assert.True(result.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("center-shift-exceeded", result.Outputs["reason"].Require<string>("reason"));
        Assert.True(result.Outputs["centerShift"].Require<double>("centerShift") > 1);
    }

    [Fact]
    public async Task NodeStabilityGates_ReportAllViolationsAndStablePrimaryReason()
    {
        var points = ArcPoints(100, 100, 40, 0, 45, 21)
            .Select(point => new VisionPoint2D(point.X, point.Y))
            .ToArray();
        var result = await RunFitCircle(points, new { minPointSpan = 200, maxConditionNumber = 1000 });
        Assert.True(result.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("point-span-too-small", result.Outputs["reason"].Require<string>("reason"));
        var violations = result.Outputs["qualityViolationsJson"].Require<string>("qualityViolationsJson");
        Assert.Contains("point-span-too-small", violations);
        Assert.Contains("condition-number-exceeded", violations);
        Assert.True(result.Outputs["conditionNumber"].Require<double>("conditionNumber") > 1000);
        Assert.True(result.Outputs["pointSpan"].Require<double>("pointSpan") < 200);
    }

    [Fact]
    public void CalibratedMillimetreCoordinates_FitAccurately()
    {
        var points = ArcPoints(12.5, -3.25, 2.5, 0, 360, 60, radialNoise: 0.002, seed: 7);
        var fit = CircleFitting.Fit(points);
        Assert.InRange(fit.Circle.X, 12.5 - 0.02, 12.5 + 0.02);
        Assert.InRange(fit.Circle.Y, -3.25 - 0.02, -3.25 + 0.02);
        Assert.InRange(fit.Circle.Radius, 2.5 - 0.02, 2.5 + 0.02);
        Assert.True(fit.CenterStdDevX > 0 && fit.CenterStdDevY > 0 && fit.RadiusStdDev > 0);
    }

    [Fact]
    public void ShuffledPointOrder_ProducesDeterministicCircle()
    {
        var points = ArcPoints(100, 100, 40, 0, 360, 24).ToList();
        points.Add(new CircleFitting.CirclePoint(10, 10));
        points.Add(new CircleFitting.CirclePoint(200, 30));
        points.Add(new CircleFitting.CirclePoint(15, 190));
        var order = new[] { 5, 11, 0, 8, 3, 10, 1, 7, 4, 2, 9, 6, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26 };
        var shuffled = new CircleFitting.CirclePoint[points.Count];
        for (var i = 0; i < points.Count; i++) shuffled[i] = points[order[i % order.Length]];
        var a = CircleFitting.Fit(points.ToArray());
        var b = CircleFitting.Fit(shuffled);
        Assert.Equal(a.Circle.X, b.Circle.X, 6);
        Assert.Equal(a.Circle.Y, b.Circle.Y, 6);
        Assert.Equal(a.Circle.Radius, b.Circle.Radius, 6);
    }

    [Theory]
    [InlineData("geometric")]
    [InlineData("pratt")]
    [InlineData("taubin")]
    [InlineData("levenbergMarquardt")]
    [InlineData("ransacGeometric")]
    public void AllFitMethods_RecoverCleanArc(string method)
    {
        var points = ArcPoints(50, -20, 30, 15, 70, 30);
        var fit = CircleFitting.Fit(points, new CircleFitting.CircleFitOptions { FitMethod = method });
        Assert.InRange(fit.Circle.X, 50 - 1e-3, 50 + 1e-3);
        Assert.InRange(fit.Circle.Y, -20 - 1e-3, -20 + 1e-3);
        Assert.InRange(fit.Circle.Radius, 30 - 1e-3, 30 + 1e-3);
    }

    [Fact]
    public async Task WeightedFit_UsesPointWeightsAndIgnoresZeroWeight()
    {
        var basePoints = ArcPoints(0, 0, 40, 0, 360, 20);
        var unweighted = new CircleFitting.CirclePoint[basePoints.Length + 1];
        Array.Copy(basePoints, unweighted, basePoints.Length);
        unweighted[^1] = new CircleFitting.CirclePoint(100, 0, 1);
        var weighted = new CircleFitting.CirclePoint[basePoints.Length + 1];
        Array.Copy(basePoints, weighted, basePoints.Length);
        weighted[^1] = new CircleFitting.CirclePoint(100, 0, 100);
        var unweightedFit = CircleFitting.Fit(unweighted, new CircleFitting.CircleFitOptions { OutlierMethod = "none" });
        var weightedFit = CircleFitting.Fit(weighted, new CircleFitting.CircleFitOptions { OutlierMethod = "none" });
        Assert.Equal(21, weightedFit.WeightedPointCount);
        Assert.True(weightedFit.WeightedFit);
        Assert.True(unweightedFit.Circle.X > 0);
        Assert.True(weightedFit.Circle.X > unweightedFit.Circle.X);

        var zeroWeight = new CircleFitting.CirclePoint[basePoints.Length + 1];
        Array.Copy(basePoints, zeroWeight, basePoints.Length);
        zeroWeight[^1] = new CircleFitting.CirclePoint(100, 0, 0);
        var ignored = CircleFitting.Fit(zeroWeight, new CircleFitting.CircleFitOptions { OutlierMethod = "none" });
        Assert.Equal(basePoints.Length, ignored.InlierCount);
        Assert.InRange(ignored.Circle.X, -1e-3, 1e-3);
        Assert.InRange(ignored.Circle.Radius, 39.999, 40.001);

        var nodeResult = await RunFitCircle(
            basePoints.Select(point => new VisionPoint2D(point.X, point.Y)).ToArray(),
            new { outlierMethod = "none" },
            basePoints.Select(_ => 1.0).Append(0.0).ToArray(),
            extraPoint: new VisionPoint2D(100, 0));
        Assert.Equal(basePoints.Length, nodeResult.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.False(nodeResult.Outputs["weightedFit"].Require<bool>("weightedFit"));
    }

    [Theory]
    [InlineData("huber")]
    [InlineData("tukey")]
    [InlineData("ransac")]
    public void IorRansacOutlierMethods_RejectOutlier(string method)
    {
        var points = ArcPoints(30, 40, 25, 0, 360, 30).ToList();
        points.Add(new CircleFitting.CirclePoint(130, 40));
        var fit = CircleFitting.Fit(points.ToArray(), new CircleFitting.CircleFitOptions { OutlierMethod = method });
        Assert.Equal(30, fit.InlierCount);
        Assert.Equal(1, fit.OutlierCount);
        Assert.InRange(fit.Circle.X, 29.9, 30.1);
        Assert.InRange(fit.Circle.Y, 39.9, 40.1);
        Assert.InRange(fit.Circle.Radius, 24.9, 25.1);
    }

    [Fact]
    public void MultiCircle_ExtractsAndSortsCandidates()
    {
        var first = ArcPoints(0, 0, 30, 0, 360, 40);
        var second = ArcPoints(120, 0, 20, 0, 360, 25);
        var all = first.Concat(second).ToArray();
        var fit = CircleFitting.Fit(all, new CircleFitting.CircleFitOptions { MaxCircles = 2, CircleSelection = "maxSupport" });
        Assert.Equal(2, fit.Candidates.Count);
        Assert.Equal(40, fit.Candidates[0].InlierCount);
        Assert.InRange(fit.Candidates[0].Circle.X, -1, 1);
        Assert.InRange(fit.Candidates[0].Circle.Radius, 29, 31);
        Assert.Equal(25, fit.Candidates[1].InlierCount);
        Assert.InRange(fit.Candidates[1].Circle.X, 119, 121);
        Assert.InRange(fit.Candidates[1].Circle.Radius, 19, 21);

        var smallest = CircleFitting.Fit(all, new CircleFitting.CircleFitOptions { MaxCircles = 2, CircleSelection = "smallestRadius" });
        Assert.InRange(smallest.Circle.Radius, 19, 21);
        Assert.InRange(smallest.Circle.X, 119, 121);
    }

    [Fact]
    public async Task NodeReportsQualityStateSeparationAndStableReason()
    {
        var points = ArcPoints(100, 100, 40, 0, 30, 25).Select(point => new VisionPoint2D(point.X, point.Y)).ToArray();
        var result = await RunFitCircle(points, new { minInlierAngleCoverageDeg = 60 });
        Assert.True(result.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("inlier-angle-coverage-insufficient", result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("fail", result.Outputs["evaluationState"].Require<string>("evaluationState"));
        Assert.True(result.Outputs.ContainsKey("circle"));
    }

    [Fact]
    public async Task NodeMaxAngularGapRejectsArcWithLargeMiddleHole()
    {
        // 覆盖约 270°，但 90° 与 180° 之间有 90° 空缺；总覆盖角看似够用，最大角间隙必须拦住。
        var points = new List<VisionPoint2D>();
        for (var i = 0; i <= 18; i++)
        {
            var a = i * 5 * Math.PI / 180;
            points.Add(new VisionPoint2D(100 + 30 * Math.Cos(a), 100 + 30 * Math.Sin(a)));
        }
        for (var i = 0; i <= 18; i++)
        {
            var a = (180 + i * 5) * Math.PI / 180;
            points.Add(new VisionPoint2D(100 + 30 * Math.Cos(a), 100 + 30 * Math.Sin(a)));
        }
        var result = await RunFitCircle(points.ToArray(), new { maxAngularGapDeg = 60 });
        Assert.True(result.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("angular-gap-exceeded", result.Outputs["reason"].Require<string>("reason"));
        Assert.InRange(result.Outputs["maxAngularGapDeg"].Require<double>("maxAngularGapDeg"), 80, 100);
    }

    [Fact]
    public void CenterUncertainty_MatchesMonteCarlo()
    {
        const int pointCount = 120;
        const double sigma = 0.05;
        var nominal = ArcPoints(0, 0, 100, 0, 360, pointCount);
        var sample = CircleFitting.Fit(ArcPoints(0, 0, 100, 0, 360, pointCount, sigma, seed: 123));
        var linearX = sample.CenterStdDevX;
        var linearY = sample.CenterStdDevY;
        Assert.True(linearX > 0 && linearY > 0);

        const int trials = 160;
        var xs = new double[trials];
        var ys = new double[trials];
        for (var trial = 0; trial < trials; trial++)
        {
            var fit = CircleFitting.Fit(ArcPoints(0, 0, 100, 0, 360, pointCount, sigma, seed: 1000 + trial));
            xs[trial] = fit.Circle.X;
            ys[trial] = fit.Circle.Y;
        }
        var empiricalX = StdDev(xs);
        var empiricalY = StdDev(ys);
        Assert.InRange(linearX / empiricalX, 0.5, 2.0);
        Assert.InRange(linearY / empiricalY, 0.5, 2.0);
        _ = nominal;
    }

    [Fact]
    public void FixedRadius_DedicatedMetricsReportSystematicRadiusError()
    {
        var points = ArcPoints(10, 20, 50.2, 0, 360, 60)
            .Select(point => new CircleFitting.CirclePoint(point.X, point.Y, 1))
            .ToArray();
        var result = CircleFitting.FitFixedRadius(points, 50);
        Assert.True(result.Converged);
        Assert.InRange(result.Circle.X, 9.99, 10.01);
        Assert.InRange(result.Circle.Y, 19.99, 20.01);
        Assert.Equal(50, result.Circle.Radius, 9);
        Assert.InRange(result.RmsError, 0.15, 0.25);
        Assert.InRange(result.MeanSignedError, 0.15, 0.25);
        Assert.True(result.RadiusSystematicError);
        Assert.True(result.FittedFreeRadius.HasValue);
        Assert.InRange(result.FittedFreeRadius!.Value, 50.15, 50.25);
        Assert.InRange(result.FixedRadiusDeviation!.Value, 0.15, 0.25);
        Assert.InRange(result.RadiusConsistency!.Value, 0.99, 1.0);
        Assert.True(result.CenterStdDevX >= 0 && result.CenterStdDevY >= 0);
        Assert.True(result.ConditionNumber >= 1);
        Assert.InRange(result.AngleCoverageDeg, 359, 361);
        Assert.InRange(result.MaxAngularGapDeg, 5, 7);
    }

    [Fact]
    public async Task FixedRadius_MaxAngularGapGateRejectsHole()
    {
        var points = new List<VisionPoint2D>();
        for (var i = 0; i <= 54; i++)
        {
            var a = i * 5 * Math.PI / 180;
            points.Add(new VisionPoint2D(100 + 40 * Math.Cos(a), 100 + 40 * Math.Sin(a)));
        }
        // 0..270°：覆盖 270°，最大空缺 90°
        var result = await RunFixedRadius(points.ToArray(), 40, new { maxAngularGapDeg = 60 });
        Assert.True(result.Outputs["fitFound"].Require<bool>("fitFound"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("angular-gap-exceeded", result.Outputs["reason"].Require<string>("reason"));
        Assert.InRange(result.Outputs["maxAngularGapDeg"].Require<double>("maxAngularGapDeg"), 80, 100);
    }

    [Fact]
    public async Task FitCircleNode_EmitsVisualizationOverlays()
    {
        var points = new List<VisionPoint2D>();
        for (var i = 0; i <= 18; i++)
        {
            var a = i * 10 * Math.PI / 180;
            var r = i == 9 ? 31.2 : 30; // 一个可见残差点，保证 RMS 误差带与最大残差标记存在
            points.Add(new VisionPoint2D(100 + r * Math.Cos(a), 100 + r * Math.Sin(a)));
        }
        points.Add(new VisionPoint2D(180, 180)); // 异常点
        var result = await RunFitCircle(points.ToArray(), new { });
        var overlays = result.Overlays ?? [];
        Assert.Contains(overlays, overlay => overlay.Id == "fit-circle" && overlay.Type == VisionOverlayType.Circle);
        Assert.Contains(overlays, overlay => overlay.Id == "fit-center" && overlay.Type == VisionOverlayType.Point);
        Assert.Contains(overlays, overlay => overlay.Id == "fit-arc-coverage" && overlay.Type == VisionOverlayType.Polyline);
        Assert.Contains(overlays, overlay => overlay.Id == "fit-max-gap" && overlay.Type == VisionOverlayType.Polyline);
        Assert.Contains(overlays, overlay => overlay.Id.StartsWith("fit-inlier-", StringComparison.Ordinal));
        Assert.Contains(overlays, overlay => overlay.Id.StartsWith("fit-outlier-", StringComparison.Ordinal));
        Assert.Contains(overlays, overlay => overlay.Id == "fit-max-residual");
        Assert.Contains(overlays, overlay => overlay.Id == "fit-error-band-outer");
        Assert.True(result.Outputs.ContainsKey("inlierSourceIndicesJson"));
        Assert.True(result.Outputs.ContainsKey("pointResidualsJson"));
        Assert.True(result.Outputs.ContainsKey("circleCandidatesJson"));
    }

    [Fact]
    public async Task FitCircleNode_ExposesUncertaintyAndArcOutputs()
    {
        var points = ArcPoints(100, 80, 40, 20, 200, 50, radialNoise: 0.03, seed: 5)
            .Select(point => new VisionPoint2D(point.X, point.Y)).ToArray();
        var result = await RunFitCircle(points, new { });
        Assert.True(result.Outputs["centerStdDevX"].Require<double>("centerStdDevX") > 0);
        Assert.True(result.Outputs["centerStdDevY"].Require<double>("centerStdDevY") > 0);
        Assert.True(result.Outputs["radiusStdDev"].Require<double>("radiusStdDev") > 0);
        Assert.InRange(result.Outputs["radiusConfidence"].Require<double>("radiusConfidence"), 0, 1);
        Assert.InRange(result.Outputs["centerStability"].Require<double>("centerStability"), 0, 1);
        Assert.InRange(result.Outputs["arcStartAngleDeg"].Require<double>("arcStartAngleDeg"), 0, 360);
        Assert.InRange(result.Outputs["arcEndAngleDeg"].Require<double>("arcEndAngleDeg"), 0, 360);
        Assert.InRange(result.Outputs["arcCoverageDeg"].Require<double>("arcCoverageDeg"), 199, 201);
        Assert.Equal("ccw", result.Outputs["arcDirection"].Require<string>("arcDirection"));
        var covariance = JsonDocument.Parse(result.Outputs["centerCovariance"].Require<string>("centerCovariance")).RootElement;
        Assert.True(covariance.GetProperty("xx").GetDouble() >= 0);
        Assert.True(covariance.GetProperty("yy").GetDouble() >= 0);
    }

    [Fact]
    public async Task FitCircleNode_WeightedInputShiftsFit()
    {
        var basePoints = ArcPoints(0, 0, 40, 0, 360, 20).Select(point => new VisionPoint2D(point.X, point.Y)).ToList();
        basePoints.Add(new VisionPoint2D(100, 0));
        var unweighted = await RunFitCircle(basePoints.ToArray(), new { outlierMethod = "none" }, basePoints.Select(_ => 1.0).ToArray());
        var weighted = await RunFitCircle(basePoints.ToArray(), new { outlierMethod = "none" }, basePoints.Select((_, i) => i == basePoints.Count - 1 ? 100.0 : 1.0).ToArray());
        Assert.True(unweighted.Outputs["weightedFit"].Require<bool>("weightedFit") == false);
        Assert.True(weighted.Outputs["weightedFit"].Require<bool>("weightedFit"));
        Assert.True(weighted.Outputs["center"].Require<VisionPoint2D>("center").X > unweighted.Outputs["center"].Require<VisionPoint2D>("center").X);
    }

    private static double StdDev(double[] values)
    {
        var mean = values.Average();
        var sum = 0d;
        foreach (var value in values) sum += (value - mean) * (value - mean);
        return Math.Sqrt(sum / Math.Max(1, values.Length - 1));
    }

    private static NodeExecutionContext Context(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static NodeDefinition Definition(string type, object parameters)
        => new("n1", type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)));

    private static async Task<NodeExecutorResult> RunFitCircle(
        VisionPoint2D[] points, object parameters, double[]? weights = null, VisionPoint2D? extraPoint = null)
    {
        var inputs = new Dictionary<string, VisionValue>();
        var all = extraPoint is null ? points : points.Append(extraPoint.Value).ToArray();
        inputs["points"] = VisionValue.PointList(all);
        if (weights is not null) inputs["weights"] = VisionValue.NumberList(weights);
        return await new FitCircleNode().ExecuteAsync(Context(inputs), Definition("measure.fitCircle", parameters), CancellationToken.None);
    }

    private static async Task<NodeExecutorResult> RunFixedRadius(
        VisionPoint2D[] points, double radius, object parameters)
    {
        var inputs = new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(points) };
        var fullParameters = JsonSerializer.SerializeToElement(parameters);
        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(fullParameters.GetRawText())!;
        dict["radius"] = JsonSerializer.SerializeToElement(radius);
        var definition = new NodeDefinition("n1", "measure.fitCircleFixedRadius", null, null, dict);
        return await new FixedRadiusCircleFitNode().ExecuteAsync(Context(inputs), definition, CancellationToken.None);
    }
}
