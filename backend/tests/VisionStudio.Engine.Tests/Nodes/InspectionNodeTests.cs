using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class InspectionNodeTests
{
    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor, Mat? mat, string json = "{}",
        VisionPoint2D[]? points = null, VisionPoint2D[]? reference = null)
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require(executor.Type), executor, "builtin");
        using var image = mat is null ? null : VisionImage.Own(mat.Clone());
        var inputs = new Dictionary<string, VisionValue>();
        if (image != null) inputs.Add("image", VisionValue.Image(image));
        if (points != null) inputs.Add("points", VisionValue.PointList(points));
        if (reference != null) inputs.Add("reference", VisionValue.PointList(reference));
        var node = new NodeDefinition("sample", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await new VisionNodeDispatcher(registry).ExecuteAsync(node, inputs, null, default);
    }

    [Fact]
    public async Task BrightStripeProducesProfileEdgeWidthAndFeatures()
    {
        using var mat = new Mat(64, 96, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mat, new Rect(20, 10, 30, 42), Scalar.All(255), -1);
        var projection = await Run(new GrayProjectionNode(), mat);
        var values = projection.Outputs["profile"].Require<IReadOnlyList<double>>("profile");
        Assert.Equal(255d, values[30]);
        Assert.Equal(0d, values[5]);
        var edge = await Run(new FuzzyEdgeNode(), mat, """{"expectedX":20}""");
        Assert.InRange((double)edge.Outputs["x"].Value!, 18, 21);
        var pair = await Run(new FuzzyCaliperNode(), mat, """{"expectedWidth":30}""");
        Assert.InRange((double)pair.Outputs["width"].Value!, 29, 31);
        var quality = await Run(new TemplateQualityNode(), mat, """{"minCoverage":0.001}""");
        Assert.Equal(true, quality.Outputs["found"].Value);
    }

    [Fact]
    public async Task EmptyImageIsNotAValidMatch()
    {
        using var mat = new Mat(64, 96, MatType.CV_8UC1, Scalar.All(0));
        foreach (var node in new InspectionNode[] { new FuzzyEdgeNode(), new FuzzyCaliperNode(), new TemplateQualityNode() })
            Assert.Equal(false, (await Run(node, mat)).Outputs["found"].Value);
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new GrayProjectionNode(), mat, """{"row":0}"""));
    }

    [Fact]
    public async Task OffsetSamplesMeasureDistanceInPixels()
    {
        var result = await Run(new ContourDistanceMatchNode(), null, """{"tolerance":2}""",
            [new(5, 8), new(12, 8)], [new(5, 5), new(12, 5)]);
        Assert.Equal(3d, result.Outputs["meanDistance"].Value);
        Assert.Equal(false, result.Outputs["passed"].Value);
    }

    [Fact]
    public async Task RegularGridRemapsCenterAndRejectsMissingPoints()
    {
        using var mat = new Mat(65, 65, MatType.CV_8UC1, Scalar.All(120));
        var points = (from y in Enumerable.Range(0, 4) from x in Enumerable.Range(0, 4)
                      select new VisionPoint2D(8 + x * 16, 8 + y * 16)).ToArray();
        var result = await Run(new GridRectificationNode(), mat, """{"spacing":16}""", points);
        using var image = (VisionImage)result.Outputs["image"].Value!;
        Assert.Equal(120, image.Mat.At<byte>(image.Height / 2, image.Width / 2));
        await Assert.ThrowsAsync<ArgumentException>(() => Run(new GridRectificationNode(), mat, "{}", points[..6]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BrokenBeadFailsContinuity(bool gap)
    {
        using var mat = new Mat(64, 96, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Line(mat, new Point(10, 32), new Point(80, 32), Scalar.All(255), 3);
        if (gap) Cv2.Rectangle(mat, new Rect(40, 20, 6, 24), Scalar.All(0), -1);
        var result = await Run(new GlueBeadNode(), mat);
        using var image = (VisionImage)result.Outputs["image"].Value!;
        Assert.Equal(!gap, result.Outputs["passed"].Value);
    }

    [Fact]
    public async Task DarkLineIsDetectedAndFilteredByLength()
    {
        using var mat = new Mat(64, 96, MatType.CV_8UC1, Scalar.All(230));
        Cv2.Line(mat, new Point(10, 32), new Point(80, 32), Scalar.All(10), 1);
        foreach (var min in new[] { 20, 100 })
        {
            var result = await Run(new ScratchInspectionNode(), mat, JsonSerializer.Serialize(new { minLength = min }));
            using var image = (VisionImage)result.Outputs["image"].Value!;
            Assert.Equal(min == 20, result.Outputs["found"].Value);
        }
    }
}
