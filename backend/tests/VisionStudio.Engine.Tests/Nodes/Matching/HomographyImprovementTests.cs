using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class HomographyImprovementTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("test", "match.homography", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static VisionValue Points(IEnumerable<VisionPoint2D> points) => VisionValue.PointList(points.ToArray());

    private static VisionPoint2D Apply(double[] h, double x, double y)
    {
        var w = h[6] * x + h[7] * y + h[8];
        return new VisionPoint2D((h[0] * x + h[1] * y + h[2]) / w, (h[3] * x + h[4] * y + h[5]) / w);
    }

    private static async Task<NodeExecutorResult> Run(
        IReadOnlyList<VisionPoint2D> source, IReadOnlyList<VisionPoint2D> target,
        string parameters = "{}", VisionImage? image = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["sourcePoints"] = Points(source),
            ["targetPoints"] = Points(target)
        };
        if (image is not null) inputs["image"] = VisionValue.Image(image);
        return await new HomographyRegistrationNode().ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None);
    }

    [Fact]
    public async Task Homography_NormalizedDltReportsMaskErrorGeometryAndUncertainty()
    {
        var source = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(200, 0),
            new VisionPoint2D(0, 80), new VisionPoint2D(100, 80), new VisionPoint2D(200, 80)
        };
        double[] truth = [1.0, 0.04, 10, 0.02, 0.98, 5, 0.0005, 0.0002, 1];
        var target = source.Select(point => Apply(truth, point.X, point.Y)).ToArray();

        var result = await Run(source, target, """{"method":"least-squares","normalizeDlt":true}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(6L, result.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.Equal(1.0, result.Outputs["inlierRatio"].Require<double>("inlierRatio"), 6);
        var mask = JsonDocument.Parse(result.Outputs["inlierMask"].Require<string>("inlierMask")).RootElement;
        Assert.Equal(6, mask.GetArrayLength());
        Assert.All(mask.EnumerateArray(), item => Assert.Equal(1, item.GetInt32()));
        Assert.Equal(result.Outputs["inlierMask"].Require<string>("inlierMask"),
            result.Outputs["inlierMaskJson"].Require<string>("inlierMaskJson"));
        Assert.InRange(result.Outputs["reprojectionError"].Require<double>("reprojectionError"), 0, 1e-3);
        Assert.True(result.Outputs["conditionNumber"].Require<double>("conditionNumber") > 0);
        Assert.True(result.Outputs["determinant"].Require<double>("determinant") > 0);
        Assert.False(result.Outputs["nearSingular"].Require<bool>("nearSingular"));
        Assert.True(result.Outputs["perspectiveDistortion"].Require<double>("perspectiveDistortion") > 0);
        Assert.False(result.Outputs["quadrilateralFlipped"].Require<bool>("quadrilateralFlipped"));
        Assert.True(result.Outputs["normalizedDlt"].Require<bool>("normalizedDlt"));
        Assert.Equal("least-squares", result.Outputs["method"].Require<string>("method"));
        Assert.Equal(8, JsonDocument.Parse(result.Outputs["homographyStdJson"].Require<string>("homographyStdJson")).RootElement.GetArrayLength());
        Assert.Equal(4, JsonDocument.Parse(result.Outputs["cornerUncertaintyJson"].Require<string>("cornerUncertaintyJson")).RootElement.GetArrayLength());
        Assert.Contains("reprojStdPx", result.Outputs["uncertaintyJson"].Require<string>("uncertaintyJson"));
        Assert.Contains("inlierMask", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task Homography_UncertaintyIsPositiveOnNoisyInliers()
    {
        var source = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(200, 0),
            new VisionPoint2D(0, 80), new VisionPoint2D(100, 80), new VisionPoint2D(200, 80)
        };
        var target = source.Select((point, index) => new VisionPoint2D(
            point.X * 1.1 + 5 + (index % 2 == 0 ? 0.15 : -0.15),
            point.Y * 0.9 - 3 + (index % 3 == 0 ? 0.12 : -0.1))).ToArray();

        var result = await Run(source, target, """{"method":"least-squares"}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(result.Outputs["reprojStdPx"].Require<double>("reprojStdPx") > 0);
        Assert.True(result.Outputs["uncertaintyPx"].Require<double>("uncertaintyPx") > 0);
        Assert.True(result.Outputs["maxCornerUncertaintyPx"].Require<double>("maxCornerUncertaintyPx") > 0);
    }

    [Theory]
    [InlineData("usac")]
    [InlineData("usac-magsac")]
    [InlineData("magsac")]
    public async Task Homography_UsacAndMagsacRejectOutlier(string method)
    {
        var source = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(100, 80),
            new VisionPoint2D(0, 80), new VisionPoint2D(50, 40), new VisionPoint2D(25, 60)
        };
        var target = source.Select(point => new VisionPoint2D(point.X * 2 + 10, point.Y * 2 + 5)).ToArray();
        target[5] = new VisionPoint2D(target[5].X + 60, target[5].Y - 45);

        var result = await Run(source, target,
            $$"""{"method":"{{method}}","ransacThresholdPx":1.5,"minInliers":4}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(5L, result.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.InRange(result.Outputs["inlierRatio"].Require<double>("inlierRatio"), 5.0 / 6 - 1e-9, 5.0 / 6 + 1e-9);
        var mask = JsonDocument.Parse(result.Outputs["inlierMask"].Require<string>("inlierMask")).RootElement;
        Assert.Equal(6, mask.GetArrayLength());
        Assert.Equal(0, mask[5].GetInt32());
        Assert.Equal(method, result.Outputs["method"].Require<string>("method"));
    }

    [Fact]
    public async Task Homography_LowInlierRatioAndReprojectionGatesFailWithDiagnostics()
    {
        var source = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(100, 80),
            new VisionPoint2D(0, 80), new VisionPoint2D(30, 20), new VisionPoint2D(70, 20),
            new VisionPoint2D(30, 60), new VisionPoint2D(70, 60)
        };
        var target = source.Select(point => new VisionPoint2D(point.X * 2 + 10, point.Y * 2 + 5)).ToArray();
        for (var index = 5; index < target.Length; index++)
            target[index] = new VisionPoint2D(target[index].X + 80, target[index].Y - 50);

        var lowRatio = await Run(source, target,
            """{"method":"ransac","ransacThresholdPx":1.0,"minInliers":4,"minInlierRatio":0.9}""");
        Assert.False(lowRatio.Outputs["found"].Require<bool>("found"));
        Assert.Contains("inlier ratio", lowRatio.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);
        Assert.True(lowRatio.Outputs["inlierCount"].Require<long>("inlierCount") > 0);
        Assert.Contains("inlierMask", lowRatio.Outputs);

        var cleanSource = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(100, 80),
            new VisionPoint2D(0, 80), new VisionPoint2D(50, 40)
        };
        var noisyTarget = new[]
        {
            new VisionPoint2D(0.2, 0.1), new VisionPoint2D(100.1, -0.2),
            new VisionPoint2D(99.8, 80.2), new VisionPoint2D(-0.1, 79.9),
            new VisionPoint2D(50.4, 40.3)
        };
        var highError = await Run(cleanSource, noisyTarget,
            """{"method":"least-squares","maxErrorPx":0.05}""");
        Assert.False(highError.Outputs["found"].Require<bool>("found"));
        Assert.Contains("reprojection error", highError.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);
        Assert.True(highError.Outputs["reprojectionError"].Require<double>("reprojectionError") > 0);
    }

    [Fact]
    public async Task Homography_CollinearAndDuplicatePointSetsFailAsDegenerate()
    {
        var collinear = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(10, 0), new VisionPoint2D(20, 0), new VisionPoint2D(30, 0)
        };
        var exact = await Run(collinear, collinear);
        Assert.False(exact.Outputs["found"].Require<bool>("found"));
        Assert.True(exact.Outputs["collinear"].Require<bool>("collinear"));
        Assert.True(exact.Outputs["degeneratePointSet"].Require<bool>("degeneratePointSet"));
        Assert.Equal("collinear-points", exact.Outputs["degenerateReason"].Require<string>("degenerateReason"));
        Assert.True(exact.Outputs["collinearity"].Require<double>("collinearity") > 0.99);
        Assert.Contains("collinear", exact.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);

        var near = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(10, 0.001),
            new VisionPoint2D(20, 0.002), new VisionPoint2D(30, 0.003)
        };
        var nearResult = await Run(near, near);
        Assert.False(nearResult.Outputs["found"].Require<bool>("found"));
        Assert.True(nearResult.Outputs["collinear"].Require<bool>("collinear"));
        Assert.True(nearResult.Outputs["degeneratePointSet"].Require<bool>("degeneratePointSet"));
        Assert.True(nearResult.Outputs["sourceCollinearity"].Require<double>("sourceCollinearity") > 0.99);

        var duplicateSource = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(0, 80)
        };
        var duplicateTarget = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(10, 10), new VisionPoint2D(100, 0), new VisionPoint2D(0, 80)
        };
        var duplicate = await Run(duplicateSource, duplicateTarget);
        Assert.False(duplicate.Outputs["found"].Require<bool>("found"));
        Assert.True(duplicate.Outputs["degeneratePointSet"].Require<bool>("degeneratePointSet"));
        Assert.Equal("duplicate-points", duplicate.Outputs["degenerateReason"].Require<string>("degenerateReason"));
    }

    [Fact]
    public async Task Homography_FlippedQuadIsRejectedUnlessExplicitlyAllowed()
    {
        var source = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(100, 80), new VisionPoint2D(0, 80)
        };
        var target = source.Select(point => new VisionPoint2D(100 - point.X, point.Y)).ToArray();

        var rejected = await Run(source, target, """{"method":"least-squares"}""");
        Assert.False(rejected.Outputs["found"].Require<bool>("found"));
        Assert.True(rejected.Outputs["quadrilateralFlipped"].Require<bool>("quadrilateralFlipped"));
        Assert.Contains("flipped", rejected.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);

        var allowed = await Run(source, target, """{"method":"least-squares","allowFlippedQuad":true}""");
        Assert.True(allowed.Outputs["found"].Require<bool>("found"), allowed.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(allowed.Outputs["quadrilateralFlipped"].Require<bool>("quadrilateralFlipped"));
        Assert.True(allowed.Outputs["targetQuadSignedArea"].Require<double>("targetQuadSignedArea") < 0);
    }

    [Fact]
    public async Task Homography_OverlapAreaAndOutOfBoundsGates()
    {
        var source = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(80, 0), new VisionPoint2D(80, 80), new VisionPoint2D(0, 80)
        };
        var target = source.Select(point => new VisionPoint2D(point.X + 50, point.Y + 50)).ToArray();
        using var mat = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(0));
        using var image = VisionImage.Own(mat.Clone());

        var result = await Run(source, target, """{"method":"least-squares"}""", image);
        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.True(result.Outputs["imageBoundsKnown"].Require<bool>("imageBoundsKnown"));
        Assert.True(result.Outputs["outOfBounds"].Require<bool>("outOfBounds"));
        Assert.InRange(result.Outputs["validOverlapRatio"].Require<double>("validOverlapRatio"), 0.38, 0.40);
        Assert.InRange(result.Outputs["validOverlapArea"].Require<double>("validOverlapArea"), 2490, 2510);
        Assert.Equal(4, JsonDocument.Parse(result.Outputs["validOverlapPolygon"].Require<string>("validOverlapPolygon")).RootElement.GetArrayLength());

        var rejected = await Run(source, target, """{"method":"least-squares","rejectOutOfBounds":true}""", image);
        Assert.False(rejected.Outputs["found"].Require<bool>("found"));
        Assert.Contains("outside target image", rejected.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);
        Assert.True(rejected.Outputs["validOverlapRatio"].Require<double>("validOverlapRatio") < 1);

        var ratioRejected = await Run(source, target, """{"method":"least-squares","maxOutOfBoundsRatio":0.2}""", image);
        Assert.False(ratioRejected.Outputs["found"].Require<bool>("found"));
        Assert.Contains("out-of-bounds ratio", ratioRejected.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Homography_PerspectiveAndConditionNumberGates()
    {
        var source = new[]
        {
            new VisionPoint2D(0, 0), new VisionPoint2D(100, 0), new VisionPoint2D(100, 100), new VisionPoint2D(0, 100)
        };
        double[] truth = [1, 0, 0, 0, 1, 0, 0.005, 0, 1];
        var target = source.Select(point => Apply(truth, point.X, point.Y)).ToArray();

        var normal = await Run(source, target, """{"method":"least-squares"}""");
        Assert.True(normal.Outputs["found"].Require<bool>("found"), normal.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.InRange(normal.Outputs["perspectiveDistortion"].Require<double>("perspectiveDistortion"), 0.45, 0.55);

        var perspectiveRejected = await Run(source, target, """{"method":"least-squares","maxPerspectiveDistortion":0.1}""");
        Assert.False(perspectiveRejected.Outputs["found"].Require<bool>("found"));
        Assert.Contains("perspective distortion", perspectiveRejected.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);

        var conditionRejected = await Run(source, target, """{"method":"least-squares","maxConditionNumber":0.001}""");
        Assert.False(conditionRejected.Outputs["found"].Require<bool>("found"));
        Assert.Contains("singular", conditionRejected.Outputs["diagnostics"].Require<string>("diagnostics"), StringComparison.OrdinalIgnoreCase);
        Assert.True(conditionRejected.Outputs["conditionNumber"].Require<double>("conditionNumber") > 0.001);
    }
}
