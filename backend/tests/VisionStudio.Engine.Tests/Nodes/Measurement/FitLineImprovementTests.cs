using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.fitLine 改进后的回归契约：多种拟合方法、单位无关阈值、几何门、
/// 加权点、不确定度、PointList 输入和诊断叠加层。
/// </summary>
public sealed class FitLineImprovementTests
{
    [Theory]
    [InlineData("tls")]
    [InlineData("huber")]
    [InlineData("tukey")]
    [InlineData("ransac")]
    [InlineData("theilSen")]
    public async Task FitMethods_RecoverHorizontalVerticalAndNegativeSlopeLines(string method)
    {
        var horizontal = await Run(Points([new(0, 5), new(10, 5), new(20, 5), new(30, 5)]), new { fitMethod = method });
        Assert.Equal(0, horizontal.Outputs["angleMod180"].Require<double>("angleMod180"), 4);
        Assert.InRange(horizontal.Outputs["supportSpan"].Require<double>("supportSpan"), 29.9, 30.1);

        var vertical = await Run(Points([new(5, 0), new(5, 10), new(5, 20), new(5, 30)]), new { fitMethod = method });
        Assert.Equal(90, vertical.Outputs["angleMod180"].Require<double>("angleMod180"), 4);
        Assert.InRange(vertical.Outputs["supportSpan"].Require<double>("supportSpan"), 29.9, 30.1);

        var negative = await Run(Points([new(0, 10), new(10, 0), new(20, -10), new(30, -20)]), new { fitMethod = method });
        Assert.Equal(135, negative.Outputs["angleMod180"].Require<double>("angleMod180"), 3);
        Assert.Equal(method == "theilSen" ? "theilSen" : method, negative.Outputs["fitMethod"].Require<string>("fitMethod"));
    }

    [Fact]
    public async Task ReversedInputKeepsGeometryAndFlipsPolarity()
    {
        var forward = Points([new(0, 0), new(10, 2), new(20, 4), new(30, 6)]);
        var reversed = Points([new(30, 6), new(20, 4), new(10, 2), new(0, 0)]);
        var a = await Run(forward, new { fitMethod = "huber" });
        var b = await Run(reversed, new { fitMethod = "huber" });
        Assert.Equal(a.Outputs["length"].Require<double>("length"), b.Outputs["length"].Require<double>("length"), 6);
        Assert.Equal(a.Outputs["angleMod180"].Require<double>("angleMod180"), b.Outputs["angleMod180"].Require<double>("angleMod180"), 6);
        Assert.Equal(-a.Outputs["directionSign"].Require<long>("directionSign"), b.Outputs["directionSign"].Require<long>("directionSign"));
    }

    [Fact]
    public async Task TranslateRotateScaleKeepsLineGeometryConsistent()
    {
        var basePoints = Enumerable.Range(0, 8).Select(i => new VisionPoint2D(i * 10, 2 * i)).ToArray();
        var theta = Math.PI / 6;
        var transformed = basePoints.Select(p =>
        {
            var x = 1.5 * (p.X * Math.Cos(theta) - p.Y * Math.Sin(theta)) + 100;
            var y = 1.5 * (p.X * Math.Sin(theta) + p.Y * Math.Cos(theta)) - 40;
            return new VisionPoint2D(x, y);
        }).ToArray();
        var original = await Run(Points(basePoints), new { fitMethod = "tls" });
        var moved = await Run(Points(transformed), new { fitMethod = "tls" });
        Assert.InRange(Math.Abs(moved.Outputs["rmsError"].Require<double>("rmsError") -
            original.Outputs["rmsError"].Require<double>("rmsError") * 1.5), 0, 1e-6);
        var originalSpan = original.Outputs["supportSpan"].Require<double>("supportSpan");
        var movedSpan = moved.Outputs["supportSpan"].Require<double>("supportSpan");
        Assert.True(movedSpan / originalSpan is > 1.499 and < 1.501,
            $"originalSpan={originalSpan}, movedSpan={movedSpan}, ratio={movedSpan / originalSpan}");
    }

    [Fact]
    public async Task RobustMethodsIgnoreSingleHighLeverageOutlier()
    {
        var points = Enumerable.Range(0, 10).Select(i => new VisionPoint2D(i * 10, 0.1 * Math.Sin(i))).ToList();
        points.Add(new(50, 500));
        foreach (var method in new[] { "huber", "tukey", "ransac", "theilSen" })
        {
            var result = await Run(Points(points.ToArray()), new { fitMethod = method, seedInlierThreshold = 2 });
            Assert.InRange(result.Outputs["angleMod180"].Require<double>("angleMod180"), -0.5, 0.5);
            Assert.True(result.Outputs["rmsError"].Require<double>("rmsError") < 0.2, method);
            Assert.True(result.Outputs["inlierCount"].Require<long>("inlierCount") >= 9, method);
        }
    }

    [Fact]
    public async Task RansacAndTheilSenSurviveLargeOutlierFractions()
    {
        var inliers = Enumerable.Range(0, 8).Select(i => new VisionPoint2D(i * 10, 0)).ToArray();
        var scattered = Enumerable.Range(0, 12).Select(i => new VisionPoint2D(i * 10 + 3, 100 + 40 * Math.Sin(i * 1.7))).ToArray();
        // RANSAC keeps the majority line even with >50% outliers; Theil-Sen has a lower breakdown point.
        var ransacPoints = inliers.Concat(scattered).ToArray();
        var theilSenPoints = inliers.Concat(scattered.Take(3)).ToArray();
        foreach (var (method, points) in new[] { ("ransac", ransacPoints), ("theilSen", theilSenPoints) })
        {
            var result = await Run(new() { ["points"] = VisionValue.PointList(points) },
                new { fitMethod = method, seedInlierThreshold = 1 });
            Assert.True(result.Outputs["found"].Require<bool>("found"), method);
            var angle = result.Outputs["angleMod180"].Require<double>("angleMod180");
            Assert.True(angle is > -0.5 and < 0.5, $"{method}: angle={angle}, diagnostics={result.Outputs["diagnostics"].Require<string>("diagnostics")}");
            Assert.True(result.Outputs["inlierCount"].Require<long>("inlierCount") >= 8, method);
        }
    }

    [Fact]
    public async Task DuplicatePolicyReportsOrDeduplicatesWithoutChangingLine()
    {
        var points = new[] { new VisionPoint2D(0, 0), new(0, 0), new(10, 0), new(20, 0), new(30, 0) };
        var reported = await Run(Points(points), new { fitMethod = "tls" });
        Assert.Equal(5L, reported.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.Equal(1L, reported.Outputs["duplicatePointCount"].Require<long>("duplicatePointCount"));

        var deduped = await Run(Points(points), new { fitMethod = "tls", duplicatePointPolicy = "dedupe" });
        Assert.Equal(5L, deduped.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.Equal(4L, deduped.Outputs["fitPointCount"].Require<long>("fitPointCount"));
        Assert.Equal(reported.Outputs["length"].Require<double>("length"), deduped.Outputs["length"].Require<double>("length"), 6);
    }

    [Fact]
    public async Task TwoPointsFitButEmptyNonFiniteAndMixedSourcesAreRejected()
    {
        var two = await Run(Points([new(0, 0), new(10, 5)]), new { fitMethod = "tls" });
        Assert.True(two.Outputs["found"].Require<bool>("found"));
        Assert.InRange(two.Outputs["supportSpan"].Require<double>("supportSpan"), 11.17, 11.19);

        var emptyResult = await Run(new(), new { fitMethod = "tls" });
        Assert.False(emptyResult.Outputs["found"].Require<bool>("found"));
        Assert.Equal("insufficient-points", emptyResult.Outputs["failureReason"].Require<string>("failureReason"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(Points([new(0, 0), new(double.NaN, 5)]), new { fitMethod = "tls" }));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(Points([new(0, 0), new(double.PositiveInfinity, 5)]), new { fitMethod = "tls" }));
        var mixed = Points([new(0, 0), new(10, 0)]);
        mixed["points"] = VisionValue.PointList([new(0, 0), new(10, 0), new(20, 0)]);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(mixed, new { fitMethod = "tls" }));
    }

    [Fact]
    public async Task ExtremeCoordinateScalesStillProduceFiniteGeometry()
    {
        var large = await Run(Points([new(1e8, 1e8), new(1e8 + 100, 1e8), new(1e8 + 200, 1e8)]),
            new { fitMethod = "tls", seedInlierThreshold = 0.5 });
        Assert.True(double.IsFinite(large.Outputs["rmsError"].Require<double>("rmsError")));
        Assert.InRange(large.Outputs["angleMod180"].Require<double>("angleMod180"), 0, 0.001);

        var small = await Run(Points([new(0, 0), new(1e-5, 0), new(2e-5, 0)]),
            new { fitMethod = "tls", seedInlierThreshold = 1e-6, residualUnit = "mm" });
        Assert.True(double.IsFinite(small.Outputs["rmsError"].Require<double>("rmsError")));
        Assert.Equal("mm", small.Outputs["residualUnit"].Require<string>("residualUnit"));
    }

    [Fact]
    public async Task MinSpanGateRejectsPointsClusteredInsideOnePixel()
    {
        var points = new[] { new VisionPoint2D(0, 0), new(0.1, 0), new(0.2, 0), new(0.3, 0), new(0.4, 0) };
        var result = await Run(Points(points), new { fitMethod = "tls", minSpan = 1 });
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("span-insufficient", result.Outputs["reason"].Require<string>("reason"));
        Assert.True(result.Outputs.ContainsKey("line"));
        Assert.True(result.Outputs["supportSpan"].Require<double>("supportSpan") < 1);
    }

    [Fact]
    public async Task ResidualUnitAndAutoThresholdWorkInMillimetreCoordinates()
    {
        var points = Points([new(0, 0), new(10, 0.01), new(20, -0.01), new(30, 0)]);
        var result = await Run(points, new { fitMethod = "huber", residualUnit = "mm" });
        Assert.Equal("mm", result.Outputs["residualUnit"].Require<string>("residualUnit"));
        var threshold = result.Outputs["seedInlierThreshold"].Require<double>("seedInlierThreshold");
        Assert.True(threshold > 0 && threshold < 1, $"auto threshold {threshold}");
        Assert.Contains("\"seedThresholdSource\":\"auto\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Contains("\"residualUnit\":\"mm\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task SameRandomSeedProducesSameRansacResult()
    {
        var points = Points(Enumerable.Range(0, 12).Select(i => new VisionPoint2D(i * 10, i % 3 == 0 ? 3 : 0)).ToArray());
        var a = await Run(points, new { fitMethod = "ransac", seedInlierThreshold = 1, randomSeed = 1234 });
        var b = await Run(points, new { fitMethod = "ransac", seedInlierThreshold = 1, randomSeed = 1234 });
        Assert.Equal(a.Outputs["line"].Require<VisionLine2D>("line"), b.Outputs["line"].Require<VisionLine2D>("line"));
        Assert.Equal(a.Outputs["rmsError"].Require<double>("rmsError"), b.Outputs["rmsError"].Require<double>("rmsError"), 12);
        Assert.True(a.Outputs["fitIterations"].Require<long>("fitIterations") > 0);
        Assert.True(a.Outputs["fitElapsedMs"].Require<double>("fitElapsedMs") >= 0);
    }

    [Theory]
    [InlineData("""{"maxError":0.1}""", "max-error-exceeded")]
    [InlineData("""{"maxOutlierRatio":0.1}""", "outlier-ratio-exceeded")]
    [InlineData("""{"maxConditionNumber":1.1}""", "condition-number-exceeded")]
    [InlineData("""{"minDirectionConfidence":0.99}""", "direction-confidence-insufficient")]
    public async Task NewGatesReturnStableReasonButKeepTheFit(string parameters, string reason)
    {
        VisionPoint2D[] points = parameters.Contains("max-error", StringComparison.Ordinal)
            ? [new(0, 0), new(10, 0), new(20, 0), new(30, 3)]
            : parameters.Contains("maxOutlierRatio", StringComparison.Ordinal)
                ? [new(0, 0), new(1, 0.2), new(2, -0.2), new(3, 0.2), new(40, 30)]
                : [new(0, 0), new(1, 0.2), new(2, -0.2), new(3, 0.2), new(40, 0)];
        var method = parameters.Contains("maxOutlierRatio", StringComparison.Ordinal) ? "ransac" : "tls";
        var serialized = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parameters)!;
        serialized["fitMethod"] = JsonSerializer.SerializeToElement(method);
        serialized["seedInlierThreshold"] = JsonSerializer.SerializeToElement(1.0);
        var result = await Run(Points(points), serialized, null);
        Assert.False(result.Outputs["found"].Require<bool>("found"),
            parameters + " diagnostics=" + result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(reason, result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("fail", result.Outputs["evaluationState"].Require<string>("evaluationState"));
        Assert.True(result.Outputs.ContainsKey("line"));
        Assert.True(result.Outputs.ContainsKey("rmsError"));
    }

    [Fact]
    public async Task WeightedFitLetsHighQualityPointsDominate()
    {
        var points = new[] { new VisionPoint2D(0, 0), new(10, 0), new(20, 0), new(30, 0), new(40, 5) };
        var lowWeight = await Run(Weights(Points(points), [1, 1, 1, 1, 0.001]), new { fitMethod = "tls" });
        var highWeight = await Run(Weights(Points(points), [1, 1, 1, 1, 500]), new { fitMethod = "tls" });
        Assert.InRange(lowWeight.Outputs["angleMod180"].Require<double>("angleMod180"), -0.5, 0.5);
        Assert.True(highWeight.Outputs["angleMod180"].Require<double>("angleMod180") > 2);
    }

    [Fact]
    public async Task UncertaintyOutputsDescribeAnglePositionAndSupport()
    {
        var points = Points(Enumerable.Range(0, 10).Select(i => new VisionPoint2D(i * 10, 0.1 * Math.Sin(i))).ToArray());
        var result = await Run(points, new { fitMethod = "huber", seedInlierThreshold = 1 });
        Assert.True(result.Outputs["angleStdDev"].Require<double>("angleStdDev") >= 0);
        Assert.True(result.Outputs["directionStdDev"].Require<double>("directionStdDev") >= 0);
        Assert.True(result.Outputs["lineOffsetStdDev"].Require<double>("lineOffsetStdDev") >= 0);
        Assert.True(result.Outputs["positionStdDev"].Require<double>("positionStdDev") >= 0);
        Assert.InRange(result.Outputs["confidence"].Require<double>("confidence"), 0, 1);
        Assert.InRange(result.Outputs["effectivePointCount"].Require<double>("effectivePointCount"), 8, 10);
        Assert.InRange(result.Outputs["supportSpan"].Require<double>("supportSpan"), 89.9, 90.1);
        using var covariance = JsonDocument.Parse(result.Outputs["covarianceJson"].Require<string>("covarianceJson"));
        Assert.Equal(1, covariance.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(2, covariance.RootElement.GetProperty("covariance").GetArrayLength());
        Assert.True(covariance.RootElement.TryGetProperty("slopeVariance", out _));
    }

    [Fact]
    public async Task PointListInputWorksAndWeightCountIsValidated()
    {
        var points = Enumerable.Range(0, 6).Select(i => new VisionPoint2D(i * 10, 0)).ToArray();
        var result = await Run(new() { ["points"] = VisionValue.PointList(points) }, new { fitMethod = "tls" });
        Assert.Equal(6L, result.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.True(result.Outputs["found"].Require<bool>("found"));

        var badWeights = new Dictionary<string, VisionValue>
        {
            ["points"] = VisionValue.PointList(points),
            ["weights"] = VisionValue.NumberList([1, 2])
        };
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(badWeights, new { fitMethod = "tls" }));
    }

    [Fact]
    public async Task OverlaysDistinguishInliersOutliersLineBandAndWorstPoint()
    {
        var points = Points([new(0, 0), new(10, 0), new(20, 0), new(30, 0), new(40, 100)]);
        var result = await Run(points, new { fitMethod = "tukey", seedInlierThreshold = 1 });
        var overlays = result.Overlays ?? [];
        Assert.Contains(overlays, o => o.Id == "fitline-fit" && o.Type == VisionOverlayType.Line);
        Assert.Contains(overlays, o => o.Id == "fitline-support-span");
        Assert.Contains(overlays, o => o.Id == "fitline-error-band" && o.Type == VisionOverlayType.Polygon);
        Assert.Contains(overlays, o => o.Id == "fitline-confidence-band" && o.Type == VisionOverlayType.Polygon);
        Assert.Contains(overlays, o => o.Id == "fitline-max-residual");
        Assert.Contains(overlays, o => o.Id == "fitline-inlier-1" && o.Stroke == "#52c41a");
        Assert.Contains(overlays, o => o.Id == "fitline-outlier-5" && o.Stroke == "#f5222d");
    }

    private static Dictionary<string, VisionValue> Points(VisionPoint2D[] points)
        => points.Select((point, index) => ($"point{index + 1}", VisionValue.Point(point)))
            .ToDictionary(pair => pair.Item1, pair => pair.Item2);

    private static Dictionary<string, VisionValue> Weights(Dictionary<string, VisionValue> inputs, double[] weights)
    {
        inputs["weights"] = VisionValue.NumberList(weights);
        return inputs;
    }

    private static ValueTask<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, object? parameters)
        => Run(inputs, parameters is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)), null);

    private static ValueTask<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs,
        Dictionary<string, JsonElement>? serialized, object? unused)
        => new FitLineNode().ExecuteAsync(new NodeExecutionContext(inputs),
            new NodeDefinition("fit-line", "measure.fitLine", null, null, serialized), CancellationToken.None);
}
