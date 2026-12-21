using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class MarkerSplitNodeTests
{
    private static async Task<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, string json = "{}")
    {
        var executor = new MarkerSplitNode();
        var node = new NodeDefinition("n1", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static VisionValue Img(Mat mat) => VisionValue.Image(VisionImage.Own(mat.Clone()));

    private static Mat Gray(int rows = 64, int cols = 64, byte value = 0) =>
        new(rows, cols, MatType.CV_8UC1, Scalar.All(value));

    private static Dictionary<string, VisionValue> Inputs(Mat image, Mat markers, Mat? foreground = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = Img(image),
            ["markers"] = Img(markers)
        };
        if (foreground is not null) inputs["foreground"] = Img(foreground);
        return inputs;
    }

    private static long Area(VisionRegion region) =>
        region.Components.Sum(c => c.Runs.Sum(r => (long)(r.EndColumn - r.StartColumn + 1)));

    [Fact]
    public async Task GradientSplitReportsPerSeedRegionsBoundariesAndQuality()
    {
        using var image = Gray();
        using var markers = Gray();
        Cv2.Line(image, new Point(32, 0), new Point(32, 63), Scalar.All(255));
        markers.Set(30, 10, (byte)255);
        markers.Set(30, 50, (byte)255);

        var result = await Run(Inputs(image, markers));

        Assert.Equal(2L, result.Outputs["seedCount"].Require<long>("seedCount"));
        Assert.Equal(2L, result.Outputs["splitCount"].Require<long>("splitCount"));
        Assert.Equal(2L, result.Outputs["count"].Require<long>("count"));
        Assert.Equal("none", result.Outputs["foregroundSource"].Require<string>("foregroundSource"));
        Assert.False(result.Outputs["overSegmentationRisk"].Require<bool>("overSegmentationRisk"));
        Assert.False(result.Outputs["underSegmentationRisk"].Require<bool>("underSegmentationRisk"));
        Assert.Equal(0L, result.Outputs["warningCount"].Require<long>("warningCount"));

        var quality = result.Outputs["quality"].Require<double>("quality");
        Assert.InRange(quality, 0.2, 1.0);

        var region = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Equal(2, region.Components.Count);
        Assert.True(Area(region) > 0);

        var areas = result.Outputs["areas"].Require<IReadOnlyList<double>>("areas");
        var centroids = result.Outputs["centroids"].Require<IReadOnlyList<double>>("centroids");
        Assert.Equal(2, areas.Count);
        Assert.Equal(4, centroids.Count);
        Assert.True(centroids[0] < 32);
        Assert.True(centroids[2] > 32);
        Assert.InRange(centroids[1], 20, 44);
        Assert.InRange(centroids[3], 20, 44);

        var boundary = result.Outputs["boundaryMask"].Require<VisionImage>("boundaryMask");
        Assert.True(Cv2.CountNonZero(boundary.Mat) > 0);

        using var regionsDoc = JsonDocument.Parse(result.Outputs["regionsJson"].Require<string>("regionsJson"));
        var rows = regionsDoc.RootElement.GetProperty("regions");
        Assert.Equal(2, rows.GetArrayLength());
        Assert.Equal(areas[0], rows[0].GetProperty("area").GetDouble(), 3);
        Assert.Equal(centroids[0], rows[0].GetProperty("centroidX").GetDouble(), 3);
        Assert.Contains("\"seedCount\":2", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public void OpenCvFallbackProducesSameContractForGradientAndDistanceModes()
    {
        using var image = Gray();
        using var markers = Gray();
        Cv2.Line(image, new Point(32, 0), new Point(32, 63), Scalar.All(255));
        markers.Set(30, 10, (byte)255);
        markers.Set(30, 50, (byte)255);
        var gradientOptions = new MarkerSplitOptions("gradient", 0, false, "reject", 2, 8);
        using (var ctx = MarkerSplitOps.Prepare(image, markers, null, gradientOptions, CancellationToken.None))
        using (var raw = MarkerSplitOps.WatershedOpenCv(ctx, CancellationToken.None))
        using (var result = MarkerSplitOps.Analyze(ctx, raw, "opencv", gradientOptions, CancellationToken.None))
        {
            Assert.Equal(2, result.SplitCount);
            Assert.Equal(2, result.Region.Components.Count);
            Assert.True(result.Quality > 0.2);
            Assert.False(result.OverSegmentationRisk);
            Assert.False(result.UnderSegmentationRisk);
        }

        using var fgImage = Gray(40, 80, 200);
        using var foreground = Gray(40, 80);
        using var fgMarkers = Gray(40, 80);
        Cv2.Rectangle(foreground, new Rect(4, 8, 24, 24), Scalar.All(255), -1);
        Cv2.Rectangle(foreground, new Rect(48, 8, 24, 24), Scalar.All(255), -1);
        fgMarkers.Set(20, 16, (byte)255);
        fgMarkers.Set(20, 60, (byte)255);
        var distanceOptions = new MarkerSplitOptions("distanceTransform", 0, false, "reject", 2, 8);
        using (var ctx = MarkerSplitOps.Prepare(fgImage, fgMarkers, foreground, distanceOptions, CancellationToken.None))
        using (var raw = MarkerSplitOps.WatershedOpenCv(ctx, CancellationToken.None))
        using (var result = MarkerSplitOps.Analyze(ctx, raw, "opencv", distanceOptions, CancellationToken.None))
        {
            Assert.Equal(2, result.SplitCount);
            Assert.Equal(2, result.Region.Components.Count);
            Assert.False(result.OverSegmentationRisk);
            Assert.False(result.UnderSegmentationRisk);
        }
    }

    [Fact]
    public async Task RejectsSeedCountsOutsideTwoTo255()
    {
        using var image = Gray();
        using var one = Gray();
        one.Set(30, 30, (byte)255);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(Inputs(image, one)));

        using var many = Gray();
        for (var gy = 0; gy < 16; gy++)
        for (var gx = 0; gx < 16; gx++)
            many.Set(2 + gy * 4, 2 + gx * 4, (byte)255);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Run(Inputs(image, many)));
        Assert.Contains("2 to 255", ex.Message);

        using var maxSeeds = Gray();
        for (var gy = 0; gy < 17; gy++)
        for (var gx = 0; gx < 15; gx++)
            maxSeeds.Set(2 + gy * 3, 2 + gx * 3, (byte)255);
        var options = new MarkerSplitOptions("gradient", 0, false, "reject", 0, 8);
        using var prepared = MarkerSplitOps.Prepare(image, maxSeeds, null, options, CancellationToken.None);
        Assert.Equal(255, prepared.SeedCount);
    }

    [Fact]
    public async Task ValidatesSeedsInsideForegroundAndCanWarn()
    {
        using var image = Gray();
        using var markers = Gray();
        using var foreground = Gray();
        Cv2.Line(image, new Point(32, 0), new Point(32, 63), Scalar.All(255));
        Cv2.Rectangle(foreground, new Rect(5, 5, 54, 54), Scalar.All(255), -1);
        markers.Set(30, 2, (byte)255);   // outside foreground
        markers.Set(30, 50, (byte)255);  // inside foreground

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Inputs(image, markers, foreground)));
        Assert.Contains("seedOutsideForeground", rejected.Message);

        var result = await Run(Inputs(image, markers, foreground), """{"seedValidation":"warn"}""");
        Assert.Equal("input", result.Outputs["foregroundSource"].Require<string>("foregroundSource"));
        Assert.True(result.Outputs["warningCount"].Require<long>("warningCount") >= 1);
        Assert.Contains("seedOutsideForeground", result.Outputs["warningsJson"].Require<string>("warningsJson"));
        Assert.Contains("\"seedsOutsideForeground\":1", result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(2L, result.Outputs["splitCount"].Require<long>("splitCount"));
    }

    [Fact]
    public async Task TargetSeedChecksReportOverAndUnderSegmentationRisk()
    {
        using var image = Gray();
        using var foreground = Gray();
        Cv2.Rectangle(foreground, new Rect(4, 4, 24, 56), Scalar.All(255), -1);
        Cv2.Rectangle(foreground, new Rect(40, 4, 20, 56), Scalar.All(255), -1);
        Cv2.Line(image, new Point(33, 0), new Point(33, 63), Scalar.All(255));

        using var good = Gray();
        good.Set(30, 8, (byte)255);
        good.Set(30, 50, (byte)255);
        var goodResult = await Run(Inputs(image, good, foreground));
        Assert.False(goodResult.Outputs["overSegmentationRisk"].Require<bool>("overSegmentationRisk"));
        Assert.False(goodResult.Outputs["underSegmentationRisk"].Require<bool>("underSegmentationRisk"));
        Assert.Contains("\"targetCount\":2", goodResult.Outputs["diagnostics"].Require<string>("diagnostics"));

        using var badImage = image.Clone();
        Cv2.Line(badImage, new Point(15, 0), new Point(15, 63), Scalar.All(255));
        using var bad = Gray();
        bad.Set(15, 10, (byte)255);
        bad.Set(45, 20, (byte)255);
        var badResult = await Run(Inputs(badImage, bad, foreground));
        Assert.True(badResult.Outputs["overSegmentationRisk"].Require<bool>("overSegmentationRisk"));
        Assert.True(badResult.Outputs["underSegmentationRisk"].Require<bool>("underSegmentationRisk"));
        var diagnostics = badResult.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"targetsWithMultipleSeeds\":1", diagnostics);
        Assert.Contains("\"targetsWithoutSeed\":1", diagnostics);
        var warnings = badResult.Outputs["warningsJson"].Require<string>("warningsJson");
        Assert.Contains("targetMultipleSeeds", warnings);
        Assert.Contains("targetWithoutSeed", warnings);
    }

    [Fact]
    public async Task WarnsOnSeedsNearImageAndForegroundBoundaries()
    {
        using var image = Gray();
        using var markers = Gray();
        Cv2.Line(image, new Point(32, 0), new Point(32, 63), Scalar.All(255));
        markers.Set(30, 1, (byte)255);
        markers.Set(30, 50, (byte)255);
        var nearImage = await Run(Inputs(image, markers));
        Assert.True(nearImage.Outputs["warningCount"].Require<long>("warningCount") >= 1);
        var nearImageWarnings = nearImage.Outputs["warningsJson"].Require<string>("warningsJson");
        Assert.Contains("seedNearBoundary", nearImageWarnings);
        Assert.Contains("image-border", nearImageWarnings);

        var disabled = await Run(Inputs(image, markers), """{"seedBoundaryMargin":0}""");
        Assert.Equal(0L, disabled.Outputs["warningCount"].Require<long>("warningCount"));

        using var fgMarkers = Gray();
        using var foreground = Gray();
        Cv2.Rectangle(foreground, new Rect(10, 10, 44, 44), Scalar.All(255), -1);
        fgMarkers.Set(30, 11, (byte)255);
        fgMarkers.Set(30, 40, (byte)255);
        var nearForeground = await Run(Inputs(image, fgMarkers, foreground));
        var warnings = nearForeground.Outputs["warningsJson"].Require<string>("warningsJson");
        Assert.Contains("foreground-boundary", warnings);
        Assert.Contains("\"nearBoundary\":true", nearForeground.Outputs["regionsJson"].Require<string>("regionsJson"));
    }

    [Fact]
    public async Task DistanceTransformModeSplitsFromExplicitOrAutoForeground()
    {
        using var image = Gray(40, 80, 200);
        using var foreground = Gray(40, 80);
        Cv2.Rectangle(foreground, new Rect(4, 8, 24, 24), Scalar.All(255), -1);
        Cv2.Rectangle(foreground, new Rect(48, 8, 24, 24), Scalar.All(255), -1);
        using var markers = Gray(40, 80);
        markers.Set(20, 16, (byte)255);
        markers.Set(20, 60, (byte)255);

        var explicitResult = await Run(Inputs(image, markers, foreground),
            """{"mode":"distanceTransform"}""");
        Assert.Equal("input", explicitResult.Outputs["foregroundSource"].Require<string>("foregroundSource"));
        Assert.Equal(2L, explicitResult.Outputs["splitCount"].Require<long>("splitCount"));
        Assert.False(explicitResult.Outputs["overSegmentationRisk"].Require<bool>("overSegmentationRisk"));
        Assert.False(explicitResult.Outputs["underSegmentationRisk"].Require<bool>("underSegmentationRisk"));
        var centroids = explicitResult.Outputs["centroids"].Require<IReadOnlyList<double>>("centroids");
        Assert.True(centroids[0] < 40);
        Assert.True(centroids[2] > 40);

        using var bright = Gray(40, 80);
        Cv2.Rectangle(bright, new Rect(4, 8, 24, 24), Scalar.All(220), -1);
        Cv2.Rectangle(bright, new Rect(48, 8, 24, 24), Scalar.All(220), -1);
        var otsuResult = await Run(Inputs(bright, markers), """{"mode":"distanceTransform"}""");
        Assert.Equal("otsu", otsuResult.Outputs["foregroundSource"].Require<string>("foregroundSource"));
        Assert.Equal(2L, otsuResult.Outputs["splitCount"].Require<long>("splitCount"));
        Assert.False(otsuResult.Outputs["overSegmentationRisk"].Require<bool>("overSegmentationRisk"));
        Assert.False(otsuResult.Outputs["underSegmentationRisk"].Require<bool>("underSegmentationRisk"));

        var thresholdResult = await Run(Inputs(bright, markers),
            """{"mode":"distanceTransform","foregroundThreshold":100}""");
        Assert.Equal("threshold", thresholdResult.Outputs["foregroundSource"].Require<string>("foregroundSource"));
        Assert.Equal(2L, thresholdResult.Outputs["splitCount"].Require<long>("splitCount"));
    }

    [Fact]
    public async Task DistanceTransformRequiresNonEmptyForeground()
    {
        using var image = Gray();
        using var markers = Gray();
        markers.Set(30, 10, (byte)255);
        markers.Set(30, 50, (byte)255);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Inputs(image, markers), """{"mode":"distanceTransform"}"""));
        Assert.Contains("distanceTransform requires a non-empty foreground", ex.Message);
    }

    [Fact]
    public async Task WeakBoundaryFlagsOverSegmentationAndQualityDrops()
    {
        using var strong = Gray();
        using var weak = Gray(64, 64, 100);
        using var markers = Gray();
        Cv2.Line(strong, new Point(32, 0), new Point(32, 63), Scalar.All(255));
        Cv2.Line(weak, new Point(32, 0), new Point(32, 63), Scalar.All(140));
        markers.Set(30, 10, (byte)255);
        markers.Set(30, 50, (byte)255);

        var strongResult = await Run(Inputs(strong, markers));
        var weakResult = await Run(Inputs(weak, markers), """{"minBoundaryContrast":60}""");
        var strongQuality = strongResult.Outputs["quality"].Require<double>("quality");
        var weakQuality = weakResult.Outputs["quality"].Require<double>("quality");
        Assert.True(strongQuality > weakQuality);
        Assert.InRange(weakQuality, 0.0, 0.2);
        Assert.True(weakResult.Outputs["overSegmentationRisk"].Require<bool>("overSegmentationRisk"));
        Assert.False(weakResult.Outputs["underSegmentationRisk"].Require<bool>("underSegmentationRisk"));
        Assert.False(strongResult.Outputs["overSegmentationRisk"].Require<bool>("overSegmentationRisk"));
    }
}
