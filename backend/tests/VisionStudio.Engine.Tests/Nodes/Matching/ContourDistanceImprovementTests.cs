using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// match.contourDistance 改进验证（2026-12-18）：双向距离、平均/P95/P99/最大/鲁棒分位数、
/// Chamfer/Hausdorff、点间距自动归一化、轮廓方向自动判断、缺口/遮挡比例、额外轮廓惩罚、
/// 最大偏差点与偏差方向、距离热图输出。
/// </summary>
public sealed class ContourDistanceImprovementTests
{
    [Fact]
    public async Task ContourDistance_ReportsRobustMetricsMaxDeviationAndHeatmap()
    {
        var reference = Line(11, 10);
        var points = reference.Select(point => new VisionPoint2D(point.X, 2)).ToArray();

        var result = await Run(points, reference, """{"tolerance":3,"maxDistance":30,"direction":"forward"}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("ok", result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(2d, result.Outputs["meanDistance"].Require<double>("meanDistance"), 9);
        Assert.Equal(2d, result.Outputs["p95Distance"].Require<double>("p95Distance"), 9);
        Assert.Equal(2d, result.Outputs["p99Distance"].Require<double>("p99Distance"), 9);
        Assert.Equal(2d, result.Outputs["maxDistance"].Require<double>("maxDistance"), 9);
        Assert.Equal(2d, result.Outputs["maxError"].Require<double>("maxError"), 9);
        Assert.Equal(2d, result.Outputs["chamferDistance"].Require<double>("chamferDistance"), 9);
        Assert.Equal(2d, result.Outputs["hausdorffDistance"].Require<double>("hausdorffDistance"), 9);
        Assert.Equal(2d, result.Outputs["robustDistance"].Require<double>("robustDistance"), 9);
        Assert.Equal(2d, result.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(0d, result.Outputs["missingPointRatio"].Require<double>("missingPointRatio"), 9);
        Assert.Equal(0d, result.Outputs["extraPointRatio"].Require<double>("extraPointRatio"), 9);
        Assert.Equal(0d, result.Outputs["extraContourPenalty"].Require<double>("extraContourPenalty"), 9);
        Assert.Equal(10d, result.Outputs["pointSpacing"].Require<double>("pointSpacing"), 9);
        Assert.False(result.Outputs["normalizedBySpacing"].Require<bool>("normalizedBySpacing"));
        Assert.Equal("px", result.Outputs["unit"].Require<string>("unit"));
        var forward = result.Outputs["distances"].Require<IReadOnlyList<double>>("distances");
        var reverse = result.Outputs["reverseDistances"].Require<IReadOnlyList<double>>("reverseDistances");
        Assert.Equal(11, forward.Count);
        Assert.Equal(11, reverse.Count);
        Assert.All(forward, value => Assert.Equal(2d, value, 9));
        Assert.All(reverse, value => Assert.Equal(2d, value, 9));

        var point = result.Outputs["maxDeviationPoint"].Require<VisionPoint2D>("maxDeviationPoint");
        var matched = result.Outputs["maxDeviationMatchedPoint"].Require<VisionPoint2D>("maxDeviationMatchedPoint");
        Assert.Equal(0d, point.X, 9);
        Assert.Equal(2d, point.Y, 9);
        Assert.Equal(0d, matched.X, 9);
        Assert.Equal(0d, matched.Y, 9);
        Assert.Equal(2d, result.Outputs["maxDeviationDistance"].Require<double>("maxDeviationDistance"), 9);
        Assert.Equal(0d, result.Outputs["maxDeviationDx"].Require<double>("maxDeviationDx"), 9);
        Assert.Equal(2d, result.Outputs["maxDeviationDy"].Require<double>("maxDeviationDy"), 9);
        Assert.Equal(90d, result.Outputs["maxDeviationDirectionDeg"].Require<double>("maxDeviationDirectionDeg"), 6);
        Assert.Equal("measured", result.Outputs["maxDeviationSource"].Require<string>("maxDeviationSource"));
        Assert.Equal("outward", result.Outputs["maxDeviationSide"].Require<string>("maxDeviationSide"));

        var heatmap = result.Outputs["distanceHeatmap"].Require<VisionImage>("distanceHeatmap");
        using (heatmap)
        {
            Assert.False(heatmap.Mat.Empty());
            Assert.True(heatmap.Width >= 16 && heatmap.Height >= 16);
        }
        Assert.Contains(result.Overlays!, overlay => overlay.Id == "max-deviation");
        var diagnostics = JsonDocument.Parse(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")).RootElement;
        Assert.Equal("contour-distance-field-v1", diagnostics.GetProperty("schema").GetString());
        Assert.Equal("forward", diagnostics.GetProperty("direction").GetString());
        Assert.Equal("max", diagnostics.GetProperty("distanceMetric").GetString());
        Assert.True(diagnostics.GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task ContourDistance_SingleNoisePointDoesNotDominateRobustPercentiles()
    {
        var reference = Line(51, 2);
        var points = reference.Select(point => new VisionPoint2D(point.X, point.Y)).Append(new VisionPoint2D(50, 25)).ToArray();

        var result = await Run(points, reference, """{"tolerance":5,"maxDistance":30,"direction":"forward"}""");

        var mean = result.Outputs["meanDistance"].Require<double>("meanDistance");
        var p95 = result.Outputs["p95Distance"].Require<double>("p95Distance");
        var p99 = result.Outputs["p99Distance"].Require<double>("p99Distance");
        var max = result.Outputs["maxDistance"].Require<double>("maxDistance");
        Assert.Equal(25d / 52d, mean, 9);
        Assert.Equal(0d, p95, 9);
        Assert.True(p99 > p95 && p99 < max, $"p95={p95}, p99={p99}, max={max}");
        Assert.Equal(25d, max, 9);
        Assert.Equal(25d, result.Outputs["hausdorffDistance"].Require<double>("hausdorffDistance"), 9);
        Assert.Equal(25d / 104d, result.Outputs["chamferDistance"].Require<double>("chamferDistance"), 9);
        Assert.Equal(1d / 52d, result.Outputs["extraPointRatio"].Require<double>("extraPointRatio"), 9);
        Assert.Equal(0d, result.Outputs["missingPointRatio"].Require<double>("missingPointRatio"), 9);
        Assert.False(result.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("distance-exceeded", result.Outputs["reason"].Require<string>("reason"));

        var deviation = result.Outputs["maxDeviationPoint"].Require<VisionPoint2D>("maxDeviationPoint");
        Assert.Equal(50d, deviation.X, 9);
        Assert.Equal(25d, deviation.Y, 9);
        Assert.Equal(90d, result.Outputs["maxDeviationDirectionDeg"].Require<double>("maxDeviationDirectionDeg"), 6);

        // 鲁棒百分位主指标不会被单个噪声点拉爆。
        var robust = await Run(points, reference,
            """{"tolerance":5,"maxDistance":30,"direction":"forward","distanceMetric":"percentile","robustPercentile":95}""");
        Assert.Equal(0d, robust.Outputs["distance"].Require<double>("distance"), 9);
        Assert.True(robust.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("ok", robust.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task ContourDistance_BidirectionalReportsMissingAndExtraRatios()
    {
        var reference = Line(11, 10);
        var points = reference.Take(8).ToArray();

        var bidirectional = await Run(points, reference,
            """{"tolerance":5,"maxDistance":50,"direction":"bidirectional","distanceMetric":"percentile","robustPercentile":50}""");

        Assert.Equal(0d, bidirectional.Outputs["forwardMeanDistance"].Require<double>("forwardMeanDistance"), 9);
        Assert.Equal(60d / 11d, bidirectional.Outputs["reverseMeanDistance"].Require<double>("reverseMeanDistance"), 9);
        Assert.Equal(30d / 11d, bidirectional.Outputs["chamferDistance"].Require<double>("chamferDistance"), 9);
        Assert.Equal(30d / 11d, bidirectional.Outputs["meanDistance"].Require<double>("meanDistance"), 9);
        Assert.Equal(30d, bidirectional.Outputs["hausdorffDistance"].Require<double>("hausdorffDistance"), 9);
        Assert.Equal(30d, bidirectional.Outputs["maxDistance"].Require<double>("maxDistance"), 9);
        Assert.Equal(25d, bidirectional.Outputs["p95Distance"].Require<double>("p95Distance"), 9);
        Assert.Equal(29d, bidirectional.Outputs["p99Distance"].Require<double>("p99Distance"), 9);
        Assert.Equal(0d, bidirectional.Outputs["extraPointRatio"].Require<double>("extraPointRatio"), 9);
        Assert.Equal(3d / 11d, bidirectional.Outputs["missingPointRatio"].Require<double>("missingPointRatio"), 9);
        Assert.True(bidirectional.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("ok", bidirectional.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("reference", bidirectional.Outputs["maxDeviationSource"].Require<string>("maxDeviationSource"));

        var gated = await Run(points, reference,
            """{"tolerance":5,"maxDistance":50,"direction":"bidirectional","distanceMetric":"percentile","robustPercentile":50,"maxMissingRatio":0.2}""");
        Assert.False(gated.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("missing-ratio-exceeded", gated.Outputs["reason"].Require<string>("reason"));

        var reverse = await Run(points, reference, """{"tolerance":5,"maxDistance":50,"direction":"reverse"}""");
        Assert.Equal(60d / 11d, reverse.Outputs["meanDistance"].Require<double>("meanDistance"), 9);
        Assert.Equal(30d, reverse.Outputs["maxDistance"].Require<double>("maxDistance"), 9);
        Assert.Equal(60d / 11d, reverse.Outputs["reverseMeanDistance"].Require<double>("reverseMeanDistance"), 9);
    }

    [Fact]
    public async Task ContourDistance_ExtraContourPenaltyAffectsGate()
    {
        var reference = Line(6, 10);
        var points = reference.Append(new VisionPoint2D(50, 8)).ToArray();

        var relaxed = await Run(points, reference,
            """{"tolerance":5,"maxDistance":50,"direction":"forward","distanceMetric":"mean","extraContourPenalty":14}""");
        Assert.Equal(8d / 7d, relaxed.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(1d / 7d, relaxed.Outputs["extraPointRatio"].Require<double>("extraPointRatio"), 9);
        Assert.Equal(2d, relaxed.Outputs["extraContourPenalty"].Require<double>("extraContourPenalty"), 9);
        Assert.Equal(8d / 7d + 2d, relaxed.Outputs["penalizedDistance"].Require<double>("penalizedDistance"), 9);
        Assert.True(relaxed.Outputs["passed"].Require<bool>("passed"));

        var rejected = await Run(points, reference,
            """{"tolerance":5,"maxDistance":50,"direction":"forward","distanceMetric":"mean","extraContourPenalty":35}""");
        Assert.Equal(5d, rejected.Outputs["extraContourPenalty"].Require<double>("extraContourPenalty"), 9);
        Assert.Equal(8d / 7d + 5d, rejected.Outputs["penalizedDistance"].Require<double>("penalizedDistance"), 9);
        Assert.False(rejected.Outputs["passed"].Require<bool>("passed"));
        Assert.Equal("distance-exceeded", rejected.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task ContourDistance_NormalizesByAutoPointSpacing()
    {
        var reference = Line(11, 10);
        var points = reference.Select(point => new VisionPoint2D(point.X, 5)).ToArray();

        var raw = await Run(points, reference, """{"tolerance":6,"maxDistance":30,"direction":"forward"}""");
        Assert.Equal(5d, raw.Outputs["meanDistance"].Require<double>("meanDistance"), 9);
        Assert.Equal(10d, raw.Outputs["pointSpacing"].Require<double>("pointSpacing"), 9);
        Assert.False(raw.Outputs["normalizedBySpacing"].Require<bool>("normalizedBySpacing"));
        Assert.Equal("px", raw.Outputs["unit"].Require<string>("unit"));
        Assert.True(raw.Outputs["passed"].Require<bool>("passed"));

        var normalized = await Run(points, reference,
            """{"tolerance":0.75,"maxDistance":3,"normalizeBySpacing":true,"direction":"forward"}""");
        Assert.Equal(10d, normalized.Outputs["pointSpacing"].Require<double>("pointSpacing"), 9);
        Assert.Equal(0.1, normalized.Outputs["normalizationScale"].Require<double>("normalizationScale"), 9);
        Assert.True(normalized.Outputs["normalizedBySpacing"].Require<bool>("normalizedBySpacing"));
        Assert.Equal("spacing", normalized.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(0.5, normalized.Outputs["meanDistance"].Require<double>("meanDistance"), 9);
        Assert.Equal(0.5, normalized.Outputs["maxDistance"].Require<double>("maxDistance"), 9);
        Assert.Equal(0.5, normalized.Outputs["p95Distance"].Require<double>("p95Distance"), 9);
        Assert.Equal(0.5, normalized.Outputs["maxDeviationDistance"].Require<double>("maxDeviationDistance"), 9);
        Assert.Equal(0.5, normalized.Outputs["maxDeviationDy"].Require<double>("maxDeviationDy"), 9);
        Assert.True(normalized.Outputs["passed"].Require<bool>("passed"));
        Assert.All(normalized.Outputs["distances"].Require<IReadOnlyList<double>>("distances"),
            value => Assert.Equal(0.5, value, 9));

        // 采样更密的点列会把中位点间距拉低，归一化距离随密度自动调整。
        var dense = Line(21, 5).Select(point => new VisionPoint2D(point.X, 5)).ToArray();
        var denseNormalized = await Run(dense, reference,
            """{"tolerance":2,"maxDistance":5,"normalizeBySpacing":true,"direction":"forward"}""");
        Assert.Equal(5d, denseNormalized.Outputs["pointSpacing"].Require<double>("pointSpacing"), 9);
        var denseExpected = (11 * 5d + 10 * Math.Sqrt(50d)) / 21d / 5d;
        Assert.Equal(denseExpected, denseNormalized.Outputs["meanDistance"].Require<double>("meanDistance"), 6);
    }

    [Fact]
    public async Task ContourDistance_AutoDetectsContourOrientation()
    {
        var reference = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(10, 0),
            new VisionPoint2D(10, 10), new VisionPoint2D(0, 10)
        };
        var reversed = reference.Reverse().ToArray();

        var corrected = await Run(reversed, reference, """{"tolerance":1,"maxDistance":30}""");
        Assert.Equal("clockwise", corrected.Outputs["referenceOrientation"].Require<string>("referenceOrientation"));
        Assert.Equal("counterclockwise", corrected.Outputs["pointsOrientation"].Require<string>("pointsOrientation"));
        Assert.False(corrected.Outputs["orientationMatched"].Require<bool>("orientationMatched"));
        Assert.True(corrected.Outputs["orientationCorrected"].Require<bool>("orientationCorrected"));
        Assert.Equal(0d, corrected.Outputs["maxDistance"].Require<double>("maxDistance"), 9);
        Assert.True(corrected.Outputs["passed"].Require<bool>("passed"));

        var disabled = await Run(reversed, reference, """{"tolerance":1,"maxDistance":30,"autoOrient":false}""");
        Assert.False(disabled.Outputs["orientationCorrected"].Require<bool>("orientationCorrected"));
        Assert.Equal(0d, disabled.Outputs["maxDistance"].Require<double>("maxDistance"), 9);
    }

    // ---------------------------------------------------------------- 辅助

    private static VisionPoint2D[] Line(int count, double step)
        => Enumerable.Range(0, count).Select(index => new VisionPoint2D(index * step, 0)).ToArray();

    private static async Task<NodeExecutorResult> Run(VisionPoint2D[] points, VisionPoint2D[] reference, string json)
        => await new ContourDistanceMatchNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["points"] = VisionValue.PointList(points),
                ["reference"] = VisionValue.PointList(reference)
            }),
            new NodeDefinition("n1", "match.contourDistance", null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)),
            CancellationToken.None);
}
