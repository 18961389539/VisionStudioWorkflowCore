using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class RangeSegmentationEnhancementTests
{
    private static async Task<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, string json = "{}")
    {
        var executor = new RegionFromRangeNode();
        var node = new NodeDefinition("n1", executor.Type, null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await executor.ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }

    private static VisionValue Img(Mat mat) => VisionValue.Image(VisionImage.Own(mat.Clone()));

    private static Dictionary<string, VisionValue> Inputs(Mat image) => new() { ["image"] = Img(image) };

    private static long Long(NodeExecutorResult result, string port) => Convert.ToInt64(result.Outputs[port].Value);
    private static double Double(NodeExecutorResult result, string port) => Convert.ToDouble(result.Outputs[port].Value);

    [Fact]
    public async Task SupportsPerChannelColorRangesOnEightBitImages()
    {
        using var image = new Mat(30, 40, MatType.CV_8UC3, new Scalar(0, 0, 0));
        using (var red = new Mat(image, new Rect(0, 0, 10, 10))) red.SetTo(new Scalar(0, 0, 255));
        using (var green = new Mat(image, new Rect(10, 0, 10, 10))) green.SetTo(new Scalar(0, 255, 0));
        using (var blue = new Mat(image, new Rect(20, 0, 10, 10))) blue.SetTo(new Scalar(255, 0, 0));
        using (var yellow = new Mat(image, new Rect(0, 10, 10, 10))) yellow.SetTo(new Scalar(0, 255, 255));

        var result = await Run(Inputs(image),
            """{"mode":"color","space":"rgb","min1":0.8,"max1":1,"min2":0.8,"max2":1,"min3":0,"max3":0.2}""");

        Assert.Equal(100d, Double(result, "area"), 6);
        Assert.Equal(1L, Long(result, "blobCount"));
        Assert.Equal(100d / 1200d, Double(result, "foregroundRatio"), 6);
        Assert.Equal("parameters", result.Outputs["thresholdSource"].Require<string>("thresholdSource"));
        var summary = result.Outputs["grayRangeSummary"].Require<string>("grayRangeSummary");
        Assert.Contains("\"space\":\"rgb\"", summary);
        Assert.Contains("\"index\":1", summary);
    }

    [Fact]
    public async Task SupportsSixteenBitAndFloatGrayAndColorRanges()
    {
        using var gray16 = new Mat(20, 20, MatType.CV_16UC1, Scalar.All(1000));
        using (var bright = new Mat(gray16, new Rect(0, 0, 10, 20))) bright.SetTo(Scalar.All(3000));
        var gray16Result = await Run(Inputs(gray16), """{"mode":"gray","minGray":2000,"maxGray":4000}""");
        Assert.Equal(200d, Double(gray16Result, "area"), 6);
        Assert.Equal("uint2", Convert.ToString(gray16Result.Summary["pixelType"]));
        Assert.Contains("\"observedMin\":1000", gray16Result.Outputs["grayRangeSummary"].Require<string>("grayRangeSummary"));

        using var grayFloat = new Mat(20, 20, MatType.CV_32FC1, Scalar.All(0.25));
        using (var bright = new Mat(grayFloat, new Rect(0, 0, 10, 20))) bright.SetTo(Scalar.All(1.5));
        var grayFloatResult = await Run(Inputs(grayFloat), """{"mode":"gray","minGray":1.0,"maxGray":2.0}""");
        Assert.Equal(200d, Double(grayFloatResult, "area"), 6);
        Assert.Equal("real", Convert.ToString(grayFloatResult.Summary["pixelType"]));

        using var color16 = new Mat(20, 20, MatType.CV_16UC3, new Scalar(65535, 0, 0));
        using (var red = new Mat(color16, new Rect(0, 0, 10, 20))) red.SetTo(new Scalar(0, 0, 65535));
        var color16Result = await Run(Inputs(color16),
            """{"mode":"color","space":"rgb","min1":0.8,"max1":1,"min2":0,"max2":1,"min3":0,"max3":1}""");
        Assert.Equal(200d, Double(color16Result, "area"), 6);
        Assert.Equal("uint2", Convert.ToString(color16Result.Summary["pixelType"]));

        using var colorFloat = new Mat(20, 20, MatType.CV_32FC3, new Scalar(1, 0, 0));
        using (var red = new Mat(colorFloat, new Rect(0, 0, 10, 20))) red.SetTo(new Scalar(0, 0, 1));
        var colorFloatResult = await Run(Inputs(colorFloat),
            """{"mode":"color","space":"hsv","min1":350,"max1":10,"min2":0.8,"max2":1,"min3":0.9,"max3":1}""");
        Assert.Equal(200d, Double(colorFloatResult, "area"), 6);
        Assert.Equal("real", Convert.ToString(colorFloatResult.Summary["pixelType"]));
    }

    [Fact]
    public async Task SupportsInclusiveAndExclusiveBoundaries()
    {
        using var image = new Mat(40, 40, MatType.CV_8UC1);
        for (var y = 0; y < 40; y++)
        for (var x = 0; x < 40; x++)
            image.Set(y, x, (byte)(10 + (x / 10) * 10));

        var inclusive = await Run(Inputs(image), """{"mode":"gray","minGray":20,"maxGray":30}""");
        Assert.Equal(800d, Double(inclusive, "area"), 6);

        var lowerExclusive = await Run(Inputs(image), """{"mode":"gray","minGray":20,"maxGray":30,"lowerInclusive":false}""");
        Assert.Equal(400d, Double(lowerExclusive, "area"), 6);

        var upperExclusive = await Run(Inputs(image), """{"mode":"gray","minGray":20,"maxGray":30,"upperInclusive":false}""");
        Assert.Equal(400d, Double(upperExclusive, "area"), 6);

        var bothExclusive = await Run(Inputs(image), """{"mode":"gray","minGray":20,"maxGray":30,"lowerInclusive":false,"upperInclusive":false}""");
        Assert.Equal(0d, Double(bothExclusive, "area"), 6);
        Assert.False(bothExclusive.Outputs["found"].Require<bool>("found"));

        using var color = new Mat(10, 30, MatType.CV_8UC3, new Scalar(100, 100, 0));
        Cv2.Rectangle(color, new Rect(0, 0, 10, 10), new Scalar(100, 100, 60), -1);
        Cv2.Rectangle(color, new Rect(10, 0, 10, 10), new Scalar(100, 100, 120), -1);
        Cv2.Rectangle(color, new Rect(20, 0, 10, 10), new Scalar(100, 100, 180), -1);
        var colorExclusive = await Run(Inputs(color),
            """{"mode":"color","space":"rgb","min1":0.3,"max1":0.7,"lowerInclusive":false,"min2":0.1,"max2":1,"min3":0.1,"max3":1}""");
        Assert.Equal(100d, Double(colorExclusive, "area"), 6);
    }

    [Fact]
    public async Task SupportsRoiPortAndMaskInputAndInvertStaysInsideEffectiveDomain()
    {
        using var image = new Mat(40, 40, MatType.CV_8UC1, Scalar.All(0));
        using (var block1 = new Mat(image, new Rect(4, 4, 10, 10))) block1.SetTo(Scalar.All(200));
        using (var block2 = new Mat(image, new Rect(4, 20, 10, 10))) block2.SetTo(Scalar.All(200));
        using (var block3 = new Mat(image, new Rect(20, 4, 10, 10))) block3.SetTo(Scalar.All(200));

        using var mask = new Mat(40, 40, MatType.CV_8UC1, Scalar.All(0));
        using (var left = new Mat(mask, new Rect(0, 0, 20, 40))) left.SetTo(Scalar.All(255));
        var inputs = Inputs(image);
        inputs["roi"] = VisionValue.Roi(new VisionRoi(VisionRoiType.Rectangle, 0, 0, 20, 20));
        inputs["mask"] = Img(mask);

        var selected = await Run(inputs, """{"mode":"gray","minGray":150,"maxGray":255}""");
        Assert.Equal(100d, Double(selected, "area"), 6);
        Assert.Equal(1L, Long(selected, "blobCount"));
        Assert.Equal(0.25d, Double(selected, "foregroundRatio"), 6);
        var diagnostics = selected.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"hasMask\":true", diagnostics);
        Assert.Contains("\"hasRoi\":true", diagnostics);
        Assert.Contains("\"roiSource\":\"port\"", diagnostics);

        var inverted = await Run(inputs, """{"mode":"gray","minGray":150,"maxGray":255,"invert":true}""");
        Assert.Equal(300d, Double(inverted, "area"), 6);
        Assert.Equal(0.75d, Double(inverted, "foregroundRatio"), 6);

        using var wrongMask = new Mat(10, 10, MatType.CV_8UC1, Scalar.All(255));
        var wrongInputs = Inputs(image);
        wrongInputs["mask"] = Img(wrongMask);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(wrongInputs));
    }

    [Fact]
    public async Task ReportsForegroundRatioRangeSummaryWarningsAndThresholdSource()
    {
        using var image = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(50));
        using (var bright = new Mat(image, new Rect(32, 0, 32, 64))) bright.SetTo(Scalar.All(200));

        var normal = await Run(Inputs(image), """{"mode":"gray","minGray":150,"maxGray":255}""");
        Assert.Equal(0.5d, Double(normal, "foregroundRatio"), 6);
        Assert.Equal("parameters", normal.Outputs["thresholdSource"].Require<string>("thresholdSource"));
        Assert.Equal(0L, Long(normal, "warningCount"));
        using (var doc = JsonDocument.Parse(normal.Outputs["grayRangeSummary"].Require<string>("grayRangeSummary")))
        {
            Assert.Equal(50d, doc.RootElement.GetProperty("observedMin").GetDouble(), 6);
            Assert.Equal(200d, doc.RootElement.GetProperty("observedMax").GetDouble(), 6);
            Assert.Equal(125d, doc.RootElement.GetProperty("observedMean").GetDouble(), 6);
            Assert.Equal(150d, doc.RootElement.GetProperty("bounds").GetProperty("minGray").GetDouble(), 6);
        }

        var ports = Inputs(image);
        ports["minGray"] = VisionValue.Double(150);
        ports["maxGray"] = VisionValue.Double(255);
        var portResult = await Run(ports, """{"mode":"gray","minGray":0,"maxGray":50}""");
        Assert.Equal("ports", portResult.Outputs["thresholdSource"].Require<string>("thresholdSource"));
        Assert.Equal(0.5d, Double(portResult, "foregroundRatio"), 6);

        var mixed = Inputs(image);
        mixed["minGray"] = VisionValue.Double(150);
        var mixedResult = await Run(mixed, """{"mode":"gray","minGray":0,"maxGray":255}""");
        Assert.Equal("mixed(min=port,max=parameter)", mixedResult.Outputs["thresholdSource"].Require<string>("thresholdSource"));

        var tooNarrow = await Run(Inputs(image), """{"mode":"gray","minGray":250,"maxGray":255}""");
        Assert.Equal(0d, Double(tooNarrow, "foregroundRatio"), 6);
        Assert.Equal(1L, Long(tooNarrow, "warningCount"));
        Assert.Contains("range-too-narrow", tooNarrow.Outputs["warningsJson"].Require<string>("warningsJson"));

        var tooWide = await Run(Inputs(image), """{"mode":"gray","minGray":0,"maxGray":255}""");
        Assert.Equal(1d, Double(tooWide, "foregroundRatio"), 6);
        Assert.Equal(1L, Long(tooWide, "warningCount"));
        Assert.Contains("range-too-wide", tooWide.Outputs["warningsJson"].Require<string>("warningsJson"));

        var customNarrow = await Run(Inputs(image), """{"mode":"gray","minGray":150,"maxGray":255,"narrowRangeRatio":0.6}""");
        Assert.Contains("range-too-narrow", customNarrow.Outputs["warningsJson"].Require<string>("warningsJson"));
        var customWide = await Run(Inputs(image), """{"mode":"gray","minGray":150,"maxGray":255,"wideRangeRatio":0.4}""");
        Assert.Contains("range-too-wide", customWide.Outputs["warningsJson"].Require<string>("warningsJson"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Inputs(image), """{"mode":"gray","narrowRangeRatio":0.9,"wideRangeRatio":0.1}"""));
    }

    [Fact]
    public async Task DistinguishesRegionObjectCountAndConnectedComponentCountAndHandlesEmpty()
    {
        using var image = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(50));
        using (var first = new Mat(image, new Rect(4, 4, 10, 10))) first.SetTo(Scalar.All(200));
        using (var second = new Mat(image, new Rect(30, 30, 10, 10))) second.SetTo(Scalar.All(200));

        var selected = await Run(Inputs(image), """{"mode":"gray","minGray":150,"maxGray":255}""");
        Assert.Equal(1L, Long(selected, "count"));
        Assert.Equal(1L, Long(selected, "regionObjectCount"));
        Assert.Equal(2L, Long(selected, "blobCount"));
        Assert.Equal(2L, Long(selected, "connectedComponentCount"));
        Assert.Equal(200d, Double(selected, "area"), 6);

        var empty = await Run(Inputs(image), """{"mode":"gray","minGray":250,"maxGray":255}""");
        Assert.False(empty.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0L, Long(empty, "count"));
        Assert.Equal(0L, Long(empty, "regionObjectCount"));
        Assert.Equal(0L, Long(empty, "blobCount"));
        Assert.Equal(0L, Long(empty, "connectedComponentCount"));
        Assert.Equal(0d, Double(empty, "foregroundRatio"), 6);
        Assert.Contains("range-too-narrow", empty.Outputs["warningsJson"].Require<string>("warningsJson"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(Inputs(image), """{"mode":"gray","minGray":250,"maxGray":255,"emptyPolicy":"fail"}"""));
    }
}
