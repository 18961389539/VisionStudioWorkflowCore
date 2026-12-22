using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Section 9 P0 单应性配准（match.homography）测试：
/// 1. 内点空间覆盖率（sourceInlierHullCoverage / targetInlierHullCoverage / occupiedGridRatio / maxEmptyGridRatio / extrapolationDistance）；
/// 2. 双向重投影误差（forward / backward / symmetric transfer / maxLocalError）；
/// 3. 局部误差风险图（verified / interpolation / extrapolation / high-risk）与抓取目标点验证门控。
/// </summary>
public sealed class HomographyP0RiskTests
{
    [Fact]
    public void Catalog_HomographyDeclaresSpatialCoverageBidirectionalAndRiskMapOutputs()
    {
        var item = BuiltInNodeCatalog.Require("match.homography");
        foreach (var name in new[]
        {
            "sourceInlierHullCoverage", "targetInlierHullCoverage", "occupiedGridRatio",
            "maxEmptyGridRatio", "extrapolationDistance",
            "forwardReprojRms", "forwardMaxError", "backwardReprojRms", "backwardMaxError",
            "symmetricTransferRms", "symmetricTransferMaxError", "maxLocalError",
            "verifiedRegionRatio", "interpolationRegionRatio", "extrapolationRegionRatio",
            "highRiskRegionRatio", "riskMapJson", "queryPointsInVerifiedRegion", "queryPointsRiskJson"
        })
        {
            Assert.Contains(item.Outputs, o => o.Name == name);
        }

        Assert.Contains(item.Inputs, i => i.Name == "queryPoints");
        Assert.Contains(item.Parameters, p => p.Name == "riskGridCols");
        Assert.Contains(item.Parameters, p => p.Name == "riskGridRows");
        Assert.Contains(item.Parameters, p => p.Name == "requireVerifiedRegion");
    }

    [Fact]
    public async Task SpatialCoverage_ClusteredTopLeftInliers_ReportLowCoverageAndHighExtrapolation()
    {
        var src = new List<VisionPoint2D>();
        var dst = new List<VisionPoint2D>();

        // 98 points clustered in top-left [20..180, 20..180] of an 800x800 canvas
        for (var r = 0; r < 10; r++)
        for (var c = 0; c < 10; c++)
        {
            if (r == 9 && c >= 8) continue;
            var x = 20 + c * 16.0;
            var y = 20 + r * 16.0;
            src.Add(new VisionPoint2D(x, y));
            dst.Add(TransformPoint(x, y));
        }

        using var canvas = new Mat(800, 800, MatType.CV_8UC1, Scalar.All(0));
        var result = await RunHomography(src, dst, canvas, """{"method":"least-squares","riskGridCols":8,"riskGridRows":8}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));

        var srcCov = result.Outputs["sourceInlierHullCoverage"].Require<double>("sourceInlierHullCoverage");
        var dstCov = result.Outputs["targetInlierHullCoverage"].Require<double>("targetInlierHullCoverage");
        var occ = result.Outputs["occupiedGridRatio"].Require<double>("occupiedGridRatio");
        var maxEmpty = result.Outputs["maxEmptyGridRatio"].Require<double>("maxEmptyGridRatio");
        var extrap = result.Outputs["extrapolationDistance"].Require<double>("extrapolationDistance");

        Assert.InRange(srcCov, 0.01, 0.08);
        Assert.InRange(dstCov, 0.01, 0.15);
        Assert.InRange(occ, 0.02, 0.12);
        Assert.True(maxEmpty > 0.80, $"Expected large connected empty region, got {maxEmpty:F3}");
        Assert.True(extrap > 700, $"Expected large extrapolation distance to bottom-right corner, got {extrap:F1}");
    }

    [Fact]
    public async Task SpatialCoverage_WellDistributedInliers_ReportHighCoverageAndLowExtrapolation()
    {
        var src = new List<VisionPoint2D>();
        var dst = new List<VisionPoint2D>();

        for (var r = 0; r < 8; r++)
        for (var c = 0; c < 8; c++)
        {
            var x = 40 + c * 100.0;
            var y = 40 + r * 100.0;
            src.Add(new VisionPoint2D(x, y));
            dst.Add(TransformPoint(x, y));
        }

        using var canvas = new Mat(800, 800, MatType.CV_8UC1, Scalar.All(0));
        var result = await RunHomography(src, dst, canvas, """{"method":"least-squares","riskGridCols":8,"riskGridRows":8}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));

        Assert.True(result.Outputs["sourceInlierHullCoverage"].Require<double>("sourceInlierHullCoverage") > 0.70);
        Assert.Equal(1.0, result.Outputs["occupiedGridRatio"].Require<double>("occupiedGridRatio"), 6);
        Assert.Equal(0.0, result.Outputs["maxEmptyGridRatio"].Require<double>("maxEmptyGridRatio"), 6);
        Assert.True(result.Outputs["extrapolationDistance"].Require<double>("extrapolationDistance") < 90);
    }

    [Fact]
    public async Task BidirectionalErrors_ReportForwardBackwardSymmetricAndMaxLocal()
    {
        var src = new List<VisionPoint2D>();
        var dst = new List<VisionPoint2D>();
        var rng = new Random(123);

        for (var r = 0; r < 5; r++)
        for (var c = 0; c < 5; c++)
        {
            var x = 50 + c * 100.0;
            var y = 50 + r * 100.0;
            var t = TransformPoint(x, y);
            src.Add(new VisionPoint2D(x, y));
            dst.Add(new VisionPoint2D(t.X + (rng.NextDouble() - 0.5) * 0.8, t.Y + (rng.NextDouble() - 0.5) * 0.8));
        }

        var result = await RunHomography(src, dst, null, """{"method":"ransac","ransacThresholdPx":2.0}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));

        var fwdRms = result.Outputs["forwardReprojRms"].Require<double>("forwardReprojRms");
        var fwdMax = result.Outputs["forwardMaxError"].Require<double>("forwardMaxError");
        var bwdRms = result.Outputs["backwardReprojRms"].Require<double>("backwardReprojRms");
        var bwdMax = result.Outputs["backwardMaxError"].Require<double>("backwardMaxError");
        var symRms = result.Outputs["symmetricTransferRms"].Require<double>("symmetricTransferRms");
        var maxLocal = result.Outputs["maxLocalError"].Require<double>("maxLocalError");

        Assert.True(fwdRms > 0 && fwdRms < 1.0);
        Assert.True(bwdRms > 0 && bwdRms < 1.0);
        Assert.True(symRms > 0 && symRms < 1.0);
        Assert.Equal(Math.Max(fwdMax, bwdMax), maxLocal, 6);
    }

    [Fact]
    public async Task RiskMap_And_RequireVerifiedRegionGate_EnforcesSafeGraspTargets()
    {
        var src = new List<VisionPoint2D>();
        var dst = new List<VisionPoint2D>();

        // Inliers only in top-left quadrant [50..350, 50..350] of an 800x800 image,
        // leaving an interior hole around (200,200) for interpolation, near-hull for extrapolation,
        // and far bottom-right (700,700) as high-risk.
        var ring = new[]
        {
            (50d, 50d), (150d, 50d), (250d, 50d), (350d, 50d),
            (350d, 150d), (350d, 250d), (350d, 350d),
            (250d, 350d), (150d, 350d), (50d, 350d),
            (50d, 250d), (50d, 150d)
        };
        foreach (var (x, y) in ring)
        {
            src.Add(new VisionPoint2D(x, y));
            dst.Add(TransformPoint(x, y));
        }

        using var canvas = new Mat(800, 800, MatType.CV_8UC1, Scalar.All(0));

        // 1. Query point inside verified cell (50, 50) passes requireVerifiedRegion=true
        var safeQuery = new[] { new VisionPoint2D(50, 50) };
        var safeResult = await RunHomography(src, dst, canvas,
            """{"method":"least-squares","riskGridCols":8,"riskGridRows":8,"requireVerifiedRegion":true}""",
            safeQuery);
        Assert.True(safeResult.Outputs["found"].Require<bool>("found"));
        Assert.True(safeResult.Outputs["queryPointsInVerifiedRegion"].Require<bool>("queryPointsInVerifiedRegion"));

        var riskMap = JsonDocument.Parse(safeResult.Outputs["riskMapJson"].Require<string>("riskMapJson")).RootElement;
        Assert.Equal(8, riskMap.GetProperty("gridCols").GetInt32());
        Assert.Equal(8, riskMap.GetProperty("gridRows").GetInt32());
        Assert.True(riskMap.GetProperty("counts").GetProperty("verified").GetInt32() > 0);
        Assert.True(riskMap.GetProperty("counts").GetProperty("interpolation").GetInt32() > 0);
        Assert.True(riskMap.GetProperty("counts").GetProperty("extrapolation").GetInt32() > 0);
        Assert.True(riskMap.GetProperty("counts").GetProperty("highRisk").GetInt32() > 0);

        // 2. Query point in far high-risk bottom-right corner (750, 750) fails requireVerifiedRegion=true
        var unsafeQuery = new[] { new VisionPoint2D(50, 50), new VisionPoint2D(750, 750) };
        var unsafeResult = await RunHomography(src, dst, canvas,
            """{"method":"least-squares","riskGridCols":8,"riskGridRows":8,"requireVerifiedRegion":true}""",
            unsafeQuery);
        Assert.False(unsafeResult.Outputs["found"].Require<bool>("found"));
        Assert.False(unsafeResult.Outputs["queryPointsInVerifiedRegion"].Require<bool>("queryPointsInVerifiedRegion"));
        Assert.Contains("outside the verified region", unsafeResult.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    private static VisionPoint2D TransformPoint(double x, double y)
    {
        var w = 1.0 + 0.00015 * x - 0.0001 * y;
        var u = (1.05 * x + 0.08 * y + 25.0) / w;
        var v = (-0.06 * x + 1.02 * y + 18.0) / w;
        return new VisionPoint2D(u, v);
    }

    private static async Task<NodeExecutorResult> RunHomography(
        IReadOnlyList<VisionPoint2D> sourcePoints,
        IReadOnlyList<VisionPoint2D> targetPoints,
        Mat? image,
        string parametersJson,
        IReadOnlyList<VisionPoint2D>? queryPoints = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["sourcePoints"] = VisionValue.PointList(sourcePoints),
            ["targetPoints"] = VisionValue.PointList(targetPoints)
        };
        if (image is not null)
            inputs["image"] = VisionValue.Image(VisionImage.Own(image.Clone()));
        if (queryPoints is not null)
            inputs["queryPoints"] = VisionValue.PointList(queryPoints);

        try
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson)!;
            var node = new NodeDefinition("h1", "match.homography", null, null, parameters);
            return await new HomographyRegistrationNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            foreach (var value in inputs.Values) (value.Value as VisionImage)?.Dispose();
        }
    }
}
