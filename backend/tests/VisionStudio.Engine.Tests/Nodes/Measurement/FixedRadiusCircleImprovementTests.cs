using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.fitCircleFixedRadius 改进回归：非对称径向误差范围、圆心先验、RANSAC、
/// 半径偏差/不确定度、圆心残差与固定半径不合理告警。
/// </summary>
public sealed class FixedRadiusCircleImprovementTests
{
    private static NodeDefinition Def(string json)
        => new("n1", "measure.fitCircleFixedRadius", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static async Task<NodeExecutorResult> Run(
        VisionPoint2D[] points, string parameters, Dictionary<string, VisionValue>? extra = null)
    {
        var inputs = new Dictionary<string, VisionValue> { ["points"] = VisionValue.PointList(points) };
        if (extra is not null)
            foreach (var pair in extra) inputs[pair.Key] = pair.Value;
        return await new FixedRadiusCircleFitNode().ExecuteAsync(
            new NodeExecutionContext(inputs), Def(parameters), CancellationToken.None);
    }

    private static VisionPoint2D[] Circle(double cx, double cy, double radius, int count,
        Func<int, double>? radialOffset = null, double startDeg = 0, double sweepDeg = 360)
    {
        var points = new VisionPoint2D[count];
        for (var i = 0; i < count; i++)
        {
            var angle = (startDeg + (count == 1 ? 0 : sweepDeg * i / (count - 1))) * Math.PI / 180;
            var r = radius + (radialOffset?.Invoke(i) ?? 0);
            points[i] = new VisionPoint2D(cx + r * Math.Cos(angle), cy + r * Math.Sin(angle));
        }
        return points;
    }

    [Fact]
    public async Task AsymmetricRadialRange_SeparatesTooCloseAndTooFarLimits()
    {
        var points = Circle(100, 100, 50, 24, i => i == 5 ? -0.5 : i == 9 ? 0.8 : 0)
            .ToArray();

        // 内侧上限 0.2：-0.5 的过近点失败；外侧上限 2.0 允许 +0.8。
        var innerReject = await Run(points,
            """{"radius":50,"maxAllowedRadialError":2.0,"minAllowedRadialError":0.2}""");
        Assert.False(innerReject.Outputs["found"].Require<bool>("found"));
        Assert.Equal("radial-error-exceeded", innerReject.Outputs["reason"].Require<string>("reason"));
        Assert.True(innerReject.Outputs["tooCloseCount"].Require<long>("tooCloseCount") >= 1);
        Assert.Equal(0L, innerReject.Outputs["tooFarCount"].Require<long>("tooFarCount"));

        // 外侧上限 0.5：+0.8 的过远点失败；内侧上限 1.0 允许 -0.5。
        var outerReject = await Run(points,
            """{"radius":50,"maxAllowedRadialError":0.5,"minAllowedRadialError":1.0}""");
        Assert.False(outerReject.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0L, outerReject.Outputs["tooCloseCount"].Require<long>("tooCloseCount"));
        Assert.True(outerReject.Outputs["tooFarCount"].Require<long>("tooFarCount") >= 1);
    }

    [Fact]
    public async Task ReportsRadiusDeviationUncertaintyCenterResidualsAndFixedRadiusMode()
    {
        var points = Circle(100, 100, 50.2, 60, i => i % 2 == 0 ? 0.02 : -0.02);
        var result = await Run(points, """{"radius":50}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("centerOnly", result.Outputs["fitMode"].Require<string>("fitMode"));
        Assert.Equal(50d, result.Outputs["radius"].Require<double>("radius"), 9);
        Assert.InRange(result.Outputs["radiusDeviation"].Require<double>("radiusDeviation"), 0.15, 0.25);
        Assert.Equal("free-fit", result.Outputs["radiusDeviationSource"].Require<string>("radiusDeviationSource"));
        Assert.InRange(result.Outputs["radiusDeviationPct"].Require<double>("radiusDeviationPct"), 0.3, 0.5);
        Assert.True(result.Outputs["radiusUncertainty"].Require<double>("radiusUncertainty") > 0);
        Assert.Equal("free-fit-radius-stddev", result.Outputs["radiusUncertaintySource"].Require<string>("radiusUncertaintySource"));
        Assert.True(result.Outputs["freeRadiusStdDev"].Require<double>("freeRadiusStdDev") > 0);
        Assert.Equal(result.Outputs["rmsError"].Require<double>("rmsError"),
            result.Outputs["centerResidualRms"].Require<double>("centerResidualRms"), 12);
        Assert.Equal(result.Outputs["maxError"].Require<double>("maxError"),
            result.Outputs["centerResidualMax"].Require<double>("centerResidualMax"), 12);

        using var residuals = JsonDocument.Parse(
            result.Outputs["centerResidualsJson"].Require<string>("centerResidualsJson"));
        Assert.Equal(points.Length, residuals.RootElement.GetArrayLength());
        var first = residuals.RootElement[0];
        var radial = first.GetProperty("radial").GetDouble();
        var rx = first.GetProperty("residualX").GetDouble();
        var ry = first.GetProperty("residualY").GetDouble();
        Assert.InRange(Math.Abs(Math.Sqrt(rx * rx + ry * ry) - Math.Abs(radial)), 0, 1e-4);
        Assert.True(first.GetProperty("inlier").GetBoolean());
    }

    [Fact]
    public async Task CenterPriorRegularizesWeakArcAndRequiresPriorPort()
    {
        var points = Circle(100, 100, 40, 16, i => i % 2 == 0 ? 0.4 : -0.4, startDeg: 5, sweepDeg: 55);
        var extra = new Dictionary<string, VisionValue>
        {
            ["centerPrior"] = VisionValue.Point(new VisionPoint2D(100, 100))
        };
        var prior = await Run(points, """{"radius":40,"centerPriorWeight":1000}""", extra);
        Assert.True(prior.Outputs["found"].Require<bool>("found"));
        Assert.True(prior.Outputs["centerPriorApplied"].Require<bool>("centerPriorApplied"));
        Assert.Equal(1000d, prior.Outputs["centerPriorWeight"].Require<double>("centerPriorWeight"), 6);
        Assert.InRange(prior.Outputs["centerX"].Require<double>("centerX"), 99.99, 100.01);
        Assert.InRange(prior.Outputs["centerY"].Require<double>("centerY"), 99.99, 100.01);
        Assert.InRange(prior.Outputs["centerPriorPullPx"].Require<double>("centerPriorPullPx"), 0, 0.05);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(points, """{"radius":40,"centerPriorWeight":100}"""));
        Assert.Contains("centerPrior", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RansacRejectsOutliersAndReportsInlierOutlierCounts()
    {
        var inliers = Circle(100, 100, 50, 40, i => i % 2 == 0 ? 0.02 : -0.02).ToList();
        inliers.AddRange([
            new VisionPoint2D(200, 100),
            new VisionPoint2D(100, 200),
            new VisionPoint2D(0, 100),
            new VisionPoint2D(100, 0),
            new VisionPoint2D(130, 130)
        ]);
        var result = await Run(inliers.ToArray(),
            """{"radius":50,"outlierMethod":"ransac","ransacThresholdPx":0.5,"ransacIterations":500,"minInlierCount":20,"randomSeed":7}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("ransac", result.Outputs["outlierMethod"].Require<string>("outlierMethod"));
        Assert.Equal(40L, result.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.Equal(5L, result.Outputs["outlierCount"].Require<long>("outlierCount"));
        Assert.InRange(result.Outputs["ransacIterations"].Require<long>("ransacIterations"), 1, 500);
        Assert.InRange(result.Outputs["centerX"].Require<double>("centerX"), 99.9, 100.1);
        Assert.InRange(result.Outputs["centerY"].Require<double>("centerY"), 99.9, 100.1);
        Assert.True(result.Outputs["rmsError"].Require<double>("rmsError") < 0.1);

        using var residuals = JsonDocument.Parse(
            result.Outputs["centerResidualsJson"].Require<string>("centerResidualsJson"));
        var items = residuals.RootElement.EnumerateArray().ToArray();
        Assert.Equal(45, items.Length);
        Assert.Equal(5, items.Count(item => !item.GetProperty("inlier").GetBoolean()));
        Assert.Contains(items, item => Math.Abs(item.GetProperty("radial").GetDouble()) > 5);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(inliers.ToArray(), """{"radius":50,"outlierMethod":"bogus"}"""));
        Assert.Contains("outlierMethod", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnreasonableFixedRadiusEmitsWarningsWithoutSilentlyPassingAsClean()
    {
        var points = Circle(100, 100, 30, 36);
        var wrong = await Run(points, """{"radius":50}""");

        Assert.True(wrong.Outputs["found"].Require<bool>("found"));
        Assert.True(wrong.Outputs["radiusWarning"].Require<bool>("radiusWarning"));
        Assert.True(wrong.Outputs["warningCount"].Require<long>("warningCount") >= 1);
        using var warnings = JsonDocument.Parse(wrong.Outputs["warningsJson"].Require<string>("warningsJson"));
        var codes = warnings.RootElement.EnumerateArray().Select(item => item.GetProperty("code").GetString()).ToArray();
        Assert.Contains("fixed-radius-deviates-from-fit", codes);
        Assert.Contains("radius-systematic-bias", codes);

        var right = await Run(Circle(100, 100, 50, 36), """{"radius":50}""");
        Assert.False(right.Outputs["radiusWarning"].Require<bool>("radiusWarning"));
        Assert.Equal(0L, right.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Equal("[]", right.Outputs["warningsJson"].Require<string>("warningsJson"));
    }
}
