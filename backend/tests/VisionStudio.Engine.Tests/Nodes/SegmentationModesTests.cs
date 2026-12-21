using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;
using VisionStudio.Imaging;

namespace VisionStudio.Engine.Tests;

public sealed class SegmentationModesTests
{
    private static async Task<NodeExecutorResult> Run(
        IVisionNodeExecutor executor, string parameters, Dictionary<string, VisionValue> inputs)
    {
        var node = new NodeDefinition("n1", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parameters));
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static Mat Blobs()
    {
        var mat = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(30));
        Cv2.Rectangle(mat, new Rect(15, 15, 30, 30), Scalar.All(230), -1);
        Cv2.Rectangle(mat, new Rect(60, 60, 20, 20), Scalar.All(200), -1);
        return mat;
    }

    private static long Area(VisionRegion region) =>
        region.Components.Sum(component => component.Runs.Sum(run => (long)(run.EndColumn - run.StartColumn + 1)));

    private static VisionRegion RectRegion(int x, int y, int width, int height) => new(100, 100,
        [new VisionRegionComponent(Enumerable.Range(y, height).Select(row => new VisionRegionRun(row, x, x + width - 1)).ToArray())]);

    [Fact]
    public async Task Threshold_ReportsMethodBackendCountsRatioAndQuality()
    {
        using var mat = Blobs();
        using var image = VisionImage.Own(mat.Clone());
        var result = await Run(new JLVisionSegmentationNode(),
            """{"operator":"threshold","thresholdMin":128,"thresholdMax":255}""",
            new() { ["image"] = VisionValue.Image(image) });

        Assert.Equal("threshold", result.Outputs["method"].Require<string>("method"));
        Assert.Equal("jlvision", result.Outputs["backend"].Require<string>("backend"));
        Assert.Equal(2L, result.Outputs["count"].Require<long>("count"));
        Assert.Equal(2L, result.Outputs["candidateCount"].Require<long>("candidateCount"));
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.False(result.Outputs["truncated"].Require<bool>("truncated"));
        var ratio = result.Outputs["foregroundRatio"].Require<double>("foregroundRatio");
        Assert.Equal(1300d / 10000d, ratio, 9);
        var quality = result.Outputs["quality"].Require<double>("quality");
        Assert.InRange(quality, 0.99, 1.0);
        var region = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Equal(1300, Area(region));
        Assert.Contains("\"qualityDetails\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task Threshold_FiltersSmallRegionsAndTruncatesByLargestArea()
    {
        using var mat = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(20));
        Cv2.Rectangle(mat, new Rect(5, 5, 10, 10), Scalar.All(220), -1);   // 100 px
        Cv2.Rectangle(mat, new Rect(30, 5, 6, 6), Scalar.All(220), -1);    // 36 px
        Cv2.Rectangle(mat, new Rect(50, 5, 2, 2), Scalar.All(220), -1);    // 4 px (filtered)
        using var image = VisionImage.Own(mat.Clone());
        var result = await Run(new JLVisionSegmentationNode(),
            """{"operator":"threshold","thresholdMin":128,"thresholdMax":255,"minRegionArea":10,"maxRegions":1}""",
            new() { ["image"] = VisionValue.Image(image) });

        Assert.Equal(3L, result.Outputs["candidateCount"].Require<long>("candidateCount"));
        Assert.Equal(1L, result.Outputs["count"].Require<long>("count"));
        Assert.True(result.Outputs["truncated"].Require<bool>("truncated"));
        var region = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Equal(100, Area(region));
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"filteredOutByArea\":1", diagnostics);
        Assert.Contains("\"omittedByMaxRegions\":1", diagnostics);
    }

    [Fact]
    public async Task Segmentation_RejectsUnsupportedParameterCombinationBeforeNativeCall()
    {
        using var mat = Blobs();
        using var image = VisionImage.Own(mat.Clone());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new JLVisionSegmentationNode(),
            """{"operator":"threshold","minArea":50}""", new() { ["image"] = VisionValue.Image(image) }));
        Assert.Contains("rejects irrelevant non-default parameters", error.Message);
        Assert.Contains("minArea", error.Message);

        var reversed = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new JLVisionSegmentationNode(),
            """{"operator":"edgeSegmentation","edgeLow":80,"edgeHigh":20}""", new() { ["image"] = VisionValue.Image(image) }));
        Assert.Contains("edgeLow <= edgeHigh", reversed.Message);
    }

    [Fact]
    public async Task RegionGrowing_UsesSeededGrowthAndValidatesSeeds()
    {
        using var mat = Blobs();
        using var image = VisionImage.Own(mat.Clone());
        var result = await Run(new JLVisionSegmentationNode(),
            """{"operator":"regionGrowing","growSeedsJson":"[[30,30]]","growTolerance":5}""",
            new() { ["image"] = VisionValue.Image(image) });

        Assert.Equal("regionGrowing", result.Outputs["method"].Require<string>("method"));
        Assert.Equal(1L, result.Outputs["count"].Require<long>("count"));
        var region = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Equal(900, Area(region));
        var run = region.Components.Single().Runs[0];
        Assert.InRange(run.Row, 14, 16);
        Assert.InRange(run.StartColumn, 14, 16);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new JLVisionSegmentationNode(),
            """{"operator":"regionGrowing","growSeedsJson":"[[100,50]]"}""", new() { ["image"] = VisionValue.Image(image) }));
        Assert.Contains("outside the image", error.Message);
    }

    [Fact]
    public async Task EdgeSegmentation_ExtractsRegionsEnclosedByEdges()
    {
        using var mat = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mat, new Rect(20, 20, 40, 40), Scalar.All(255), -1);
        using var image = VisionImage.Own(mat.Clone());
        var result = await Run(new JLVisionSegmentationNode(),
            """{"operator":"edgeSegmentation","edgeLow":20,"edgeHigh":60,"edgeCloseSize":3}""",
            new() { ["image"] = VisionValue.Image(image) });

        Assert.Equal("edgeSegmentation", result.Outputs["method"].Require<string>("method"));
        Assert.Equal("jlvision+opencv", result.Outputs["backend"].Require<string>("backend"));
        Assert.True(result.Outputs["count"].Require<long>("count") >= 1);
        var region = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.InRange(Area(region), 900, 2600);
        Assert.InRange(result.Outputs["quality"].Require<double>("quality"), 0.5, 1.0);
        Assert.Contains("\"edgeClosureBackend\":\"opencv\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task RoiAndDomain_RestrictTheAnalysisArea()
    {
        using var mat = Blobs();
        using var image = VisionImage.Own(mat.Clone());
        var parameterRoi = await Run(new JLVisionSegmentationNode(),
            """{"operator":"threshold","thresholdMin":128,"thresholdMax":255}""",
            new()
            {
                ["image"] = VisionValue.Image(image),
                ["roi"] = VisionValue.Roi(new VisionRoi(VisionRoiType.Rectangle, 0, 0, 50, 100))
            });
        Assert.Equal(1L, parameterRoi.Outputs["count"].Require<long>("count"));
        Assert.Equal(900, Area(parameterRoi.Outputs["region"].Require<VisionRegion>("region")));

        var domain = RectRegion(50, 0, 50, 100);
        using var domainImage = new VisionDomainImage(VisionImage.Own(mat.Clone()), domain);
        using var source = VisionImage.Own(mat.Clone());
        var domainResult = await Run(new JLVisionSegmentationNode(),
            """{"operator":"threshold","thresholdMin":128,"thresholdMax":255}""",
            new() { ["domainImage"] = VisionValue.DomainImage(domainImage) });
        Assert.Equal(1L, domainResult.Outputs["count"].Require<long>("count"));
        Assert.Equal(400, Area(domainResult.Outputs["region"].Require<VisionRegion>("region")));
        Assert.Contains("\"domainApplied\":true", domainResult.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task EmptyAnalysisDomain_ReturnsValidEmptyRegionWithoutNativeCall()
    {
        using var mat = Blobs();
        using var image = VisionImage.Own(mat.Clone());
        using var domainImage = new VisionDomainImage(VisionImage.Own(mat.Clone()), new VisionRegion(100, 100, []));
        var result = await Run(new JLVisionSegmentationNode(),
            """{"operator":"threshold","thresholdMin":128,"thresholdMax":255}""",
            new() { ["domainImage"] = VisionValue.DomainImage(domainImage) });

        Assert.Equal(0L, result.Outputs["count"].Require<long>("count"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0d, result.Outputs["foregroundRatio"].Require<double>("foregroundRatio"));
        Assert.Equal(0d, result.Outputs["quality"].Require<double>("quality"));
        Assert.True(result.Outputs["region"].Require<VisionRegion>("region").Components.Count == 0);
    }

    [Fact]
    public async Task TimeBudget_RejectsWhenElapsedExceedsBudget()
    {
        using var mat = Blobs();
        using var image = VisionImage.Own(mat.Clone());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new JLVisionSegmentationNode(),
            """{"operator":"threshold","thresholdMin":128,"thresholdMax":255,"timeBudgetMs":0.000001}""",
            new() { ["image"] = VisionValue.Image(image) }));
        Assert.Contains("stage=time-budget", error.Message);
    }

    [Fact]
    public async Task StandardNodes_ShareTheSameContract()
    {
        using var mat = Blobs();
        using var image = VisionImage.Own(mat.Clone());
        var threshold = await Run(new RegionSegmentThresholdNode(), """{"thresholdMin":128,"thresholdMax":255}""",
            new() { ["image"] = VisionValue.Image(image) });
        Assert.Equal("threshold", threshold.Outputs["method"].Require<string>("method"));
        Assert.Equal(2L, threshold.Outputs["count"].Require<long>("count"));
        Assert.Equal(1300d / 10000d, threshold.Outputs["foregroundRatio"].Require<double>("foregroundRatio"), 9);
        Assert.InRange(threshold.Outputs["quality"].Require<double>("quality"), 0.99, 1.0);
        Assert.False(threshold.Outputs.ContainsKey("primaryCount"));

        var growing = await Run(new RegionSegmentRegionGrowingNode(), """{"seedRow":30,"seedColumn":30,"growTolerance":5}""",
            new() { ["image"] = VisionValue.Image(image) });
        Assert.Equal(1L, growing.Outputs["count"].Require<long>("count"));
        Assert.Equal(900, Area(growing.Outputs["region"].Require<VisionRegion>("region")));

        using var watershedMat = new Mat(96, 96, MatType.CV_8UC1, Scalar.All(220));
        Cv2.Circle(watershedMat, new Point(35, 40), 15, Scalar.All(10), -1);
        using var watershedImage = VisionImage.Own(watershedMat.Clone());
        var watershed = await Run(new RegionSegmentWatershedNode(), """{"threshold":10,"maxRegions":50}""",
            new() { ["image"] = VisionValue.Image(watershedImage) });
        Assert.Equal("watershedsThreshold", watershed.Outputs["method"].Require<string>("method"));
        Assert.True(watershed.Outputs["count"].Require<long>("count") > 0);
    }
}
