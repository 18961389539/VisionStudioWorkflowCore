using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class RoiRasterizationEnhancementTests
{
    private static async Task<NodeExecutorResult> Run(VisionRoi? roi, string json = "{}", Dictionary<string, VisionValue>? extra = null)
    {
        var executor = new RegionFromRoiNode();
        var node = new NodeDefinition("n1", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        var inputs = extra ?? new Dictionary<string, VisionValue>();
        if (roi is not null) inputs["roi"] = VisionValue.Roi(roi);
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static double Double(NodeExecutorResult result, string port) => Convert.ToDouble(result.Outputs[port].Value);
    private static long Long(NodeExecutorResult result, string port) => Convert.ToInt64(result.Outputs[port].Value);
    private static Mat Mask(NodeExecutorResult result) => result.Outputs["mask"].Require<VisionImage>("mask").Mat;

    [Fact]
    public async Task SupportsRotatedRectangleAndRotationParameter()
    {
        var roi = new VisionRoi(VisionRoiType.RotatedRectangle, 20, 20, Width: 10, Height: 4, RotationDeg: 90);
        var result = await Run(roi, """{"canvasWidth":40,"canvasHeight":40}""");
        Assert.Equal("RotatedRectangle", result.Outputs["shapeType"].Require<string>("shapeType"));
        Assert.Equal(90d, Double(result, "rotationDeg"), 6);
        Assert.InRange(Double(result, "effectiveArea"), 30d, 60d);
        using var mask = Mask(result);
        Assert.Equal(255, mask.At<byte>(24, 20));
        Assert.Equal(0, mask.At<byte>(20, 24));

        var axisAligned = new VisionRoi(VisionRoiType.Rectangle, 15, 18, 10, 4);
        var rotated = await Run(axisAligned, """{"canvasWidth":40,"canvasHeight":40,"rotationDeg":90}""");
        Assert.Equal(90d, Double(rotated, "rotationDeg"), 6);
        Assert.InRange(Double(rotated, "effectiveArea"), 30d, 60d);
        using var rotatedMask = Mask(rotated);
        Assert.Equal(255, rotatedMask.At<byte>(24, 20));
        Assert.Equal(0, rotatedMask.At<byte>(20, 24));
    }

    [Fact]
    public async Task SupportsRingWithInnerAndOuterRadius()
    {
        var ring = new VisionRoi(VisionRoiType.Ring, 20, 20, Radius: 8, InnerRadius: 4);
        var result = await Run(ring, """{"canvasWidth":40,"canvasHeight":40}""");
        Assert.Equal("Ring", result.Outputs["shapeType"].Require<string>("shapeType"));
        Assert.InRange(Double(result, "effectiveArea"), 120d, 180d);
        using var mask = Mask(result);
        Assert.Equal(0, mask.At<byte>(20, 20));
        Assert.Equal(0, mask.At<byte>(20, 24));
        Assert.Equal(255, mask.At<byte>(20, 26));
        Assert.Equal(255, mask.At<byte>(20, 28));
        Assert.Equal(0, mask.At<byte>(20, 30));
    }

    [Fact]
    public async Task BrushAddAndEraseOperationsAreOrdered()
    {
        var brush = new VisionRoi(VisionRoiType.Brush, Strokes:
        [
            new VisionRoiBrushStroke(VisionRoiStrokeMode.Add, 6, [new VisionRoiPoint(10, 10), new VisionRoiPoint(30, 10)]),
            new VisionRoiBrushStroke(VisionRoiStrokeMode.Erase, 4, [new VisionRoiPoint(20, 10)])
        ]);
        var result = await Run(brush, """{"canvasWidth":40,"canvasHeight":40}""");
        using var mask = Mask(result);
        Assert.Equal(255, mask.At<byte>(10, 10));
        Assert.Equal(0, mask.At<byte>(10, 20));
        Assert.Equal(255, mask.At<byte>(10, 30));
        Assert.Equal(Double(result, "area"), Double(result, "effectiveArea"), 6);
        Assert.Equal(0d, Double(result, "clippedArea"), 6);
    }

    [Fact]
    public async Task ReportsEffectiveClippedAndRasterizedAreasAndGeneratedMask()
    {
        var roi = new VisionRoi(VisionRoiType.Rectangle, 30, 10, 20, 10);
        var result = await Run(roi, """{"canvasWidth":40,"canvasHeight":40}""");
        Assert.Equal(100d, Double(result, "area"), 6);
        Assert.Equal(100d, Double(result, "effectiveArea"), 6);
        Assert.Equal(200d, Double(result, "rasterizedArea"), 6);
        Assert.Equal(100d, Double(result, "clippedArea"), 6);
        Assert.Equal(0.5d, Double(result, "clippedRatio"), 6);
        var mask = Mask(result);
        var image = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(image.Mat.Size(), mask.Size());
        Assert.Equal(255, mask.At<byte>(10, 30));
        Assert.Equal(0, mask.At<byte>(10, 29));
        Assert.Equal(0, mask.At<byte>(10, 0));
        Assert.Equal(Cv2.CountNonZero(image.Mat), Cv2.CountNonZero(mask));
    }

    [Fact]
    public async Task SupportsPixelCenterAndCornerCoordinateSystemsAndFrameMetadata()
    {
        var roi = new VisionRoi(VisionRoiType.Rectangle, 1.2, 1.2, 2, 2, CoordinateFrame: "fixtureA");
        var centered = await Run(roi, """{"canvasWidth":20,"canvasHeight":20}""");
        Assert.Equal("imagePixelCenter", centered.Outputs["roiCoordinateSystem"].Require<string>("roiCoordinateSystem"));
        Assert.Equal("fixtureA", centered.Outputs["coordinateFrame"].Require<string>("coordinateFrame"));
        Assert.Equal("image-pixel-center-v1", centered.Outputs["pixelCenterRule"].Require<string>("pixelCenterRule"));
        Assert.Equal(VisionRegion.ImagePixelCenterContract,
            centered.Outputs["region"].Require<VisionRegion>("region").CoordinateSystem);
        using var centeredMask = Mask(centered);
        Assert.Equal(255, centeredMask.At<byte>(2, 2));
        Assert.Equal(0, centeredMask.At<byte>(1, 1));
        Assert.Equal(255, centeredMask.At<byte>(3, 3));

        var cornerRoi = new VisionRoi(VisionRoiType.Rectangle, 1.2, 1.2, 2, 2);
        var corner = await Run(cornerRoi, """{"canvasWidth":20,"canvasHeight":20,"roiCoordinateSystem":"imagePixelCorner"}""");
        Assert.Equal("imagePixelCorner", corner.Outputs["roiCoordinateSystem"].Require<string>("roiCoordinateSystem"));
        using var cornerMask = Mask(corner);
        Assert.Equal(255, cornerMask.At<byte>(1, 1));
        Assert.Equal(0, cornerMask.At<byte>(3, 3));
        Assert.Equal(255, cornerMask.At<byte>(2, 2));
    }

    [Fact]
    public async Task EnforcesConfigurableLargeCanvasBudget()
    {
        var roi = new VisionRoi(VisionRoiType.Rectangle, 0, 0, 10, 10);
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(roi, """{"canvasWidth":100,"canvasHeight":100,"maxCanvasPixels":5000}"""));
        Assert.Contains("canvasBudgetExceeded", rejected.Message);

        var accepted = await Run(roi, """{"canvasWidth":100,"canvasHeight":100,"maxCanvasPixels":20000}""");
        Assert.Equal(100d, Double(accepted, "effectiveArea"), 6);
        Assert.Contains("\"maxCanvasPixels\":20000", accepted.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task RejectsInvalidRingRotatedAndCoordinateSystemParameters()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new VisionRoi(VisionRoiType.Ring, 10, 10, Radius: 4, InnerRadius: 4), """{"canvasWidth":20,"canvasHeight":20}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new VisionRoi(VisionRoiType.RotatedRectangle, 10, 10, Width: -1, Height: 4), """{"canvasWidth":20,"canvasHeight":20}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new VisionRoi(VisionRoiType.Rectangle, 0, 0, 2, 2), """{"canvasWidth":20,"canvasHeight":20,"roiCoordinateSystem":"normalized"}"""));
    }
}
