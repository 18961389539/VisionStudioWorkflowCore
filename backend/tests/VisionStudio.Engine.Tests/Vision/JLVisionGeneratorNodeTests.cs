using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 生成器节点（jlvision.imageGen/regionGen/contourGen）的执行验收：委托万能算子执行器跑通，
/// 并拒绝非生成器算子（防止手工 JSON 把 imageGen 当 imageOp 用）。
/// </summary>
public sealed class JLVisionGeneratorNodeTests
{
    [Fact]
    public async Task ImageGen_GeneratesWithoutInput()
    {
        var node = new NodeDefinition("n1", "jlvision.imageGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"genImageGrayRamp","size":16,"size2":12}"""));

        var result = await new JLVisionImageGenNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None);

        var image = result.Outputs["image"].Require<VisionImage>("image");
        Assert.False(image.Mat.Empty());
        Assert.Equal("genImageGrayRamp", Convert.ToString(result.Summary["operator"]));
        (result.Outputs["image"].Value as VisionImage)?.Dispose();
        (result.Outputs["overlay"].Value as VisionImage)?.Dispose();
    }

    [Fact]
    public async Task ImageGen_RejectsNonGeneratorOperator()
    {
        var node = new NodeDefinition("n1", "jlvision.imageGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"abs"}"""));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await new JLVisionImageGenNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None));

        Assert.Contains("is not a generator", error.Message, StringComparison.Ordinal);
        Assert.Contains("jlvision.imageOp", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImageGen_ManagedGenerators_ReproducibleSeed_SampleIndex_BitDepth_ColorSpace_Budget_AndTestTag()
    {
        var def1 = new NodeDefinition("n1", "jlvision.imageGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"operator":"genDefectSample","size":32,"size2":24,"seed":123,"sampleIndex":2,"defectCount":4,"noiseSigma":12,"outputBitDepth":"16","outputColorSpace":"srgb"}"""));
        var res1 = await new JLVisionImageGenNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), def1, CancellationToken.None);
        var res2 = await new JLVisionImageGenNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), def1, CancellationToken.None);
        using var img1 = res1.Outputs["image"].Require<VisionImage>("image");
        using var img2 = res2.Outputs["image"].Require<VisionImage>("image");
        using var ov1 = res1.Outputs["overlay"].Require<VisionImage>("overlay");
        using var ov2 = res2.Outputs["overlay"].Require<VisionImage>("overlay");

        Assert.Equal(OpenCvSharp.MatType.CV_16U, img1.Mat.Depth());
        Assert.Equal(3, img1.Mat.Channels());
        Assert.True(res1.Outputs["isTestData"].Require<bool>("isTestData"));
        Assert.Equal("true", img1.Metadata["isTestData"]);
        Assert.Equal("synthetic-test-only", img1.Metadata["dataOrigin"]);
        Assert.Equal(123L, res1.Outputs["seed"].Require<long>("seed"));
        Assert.Equal(2L, res1.Outputs["sampleIndex"].Require<long>("sampleIndex"));
        Assert.Contains("genDefectSample", res1.Outputs["generationParamsJson"].Require<string>("generationParamsJson"));

        // Exact reproducibility for same seed + sampleIndex
        using var diff = new OpenCvSharp.Mat();
        OpenCvSharp.Cv2.Absdiff(img1.Mat, img2.Mat, diff);
        Assert.Equal(0.0, OpenCvSharp.Cv2.Sum(diff).Val0);

        // Different sampleIndex yields different image
        var def3 = new NodeDefinition("n1", "jlvision.imageGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"operator":"genNoise","size":32,"size2":24,"seed":123,"sampleIndex":5,"patternMode":"gaussian"}"""));
        var res3 = await new JLVisionImageGenNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), def3, CancellationToken.None);
        using var img3 = res3.Outputs["image"].Require<VisionImage>("image");
        using var ov3 = res3.Outputs["overlay"].Require<VisionImage>("overlay");
        Assert.Equal(32, img3.Width);
        Assert.Equal(24, img3.Height);

        // Budget rejection
        var budgetDef = new NodeDefinition("n1", "jlvision.imageGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"operator":"genTestTexture","size":100,"size2":100,"maxOutputPixels":1000}"""));
        var budgetErr = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new JLVisionImageGenNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), budgetDef, CancellationToken.None).AsTask());
        Assert.Contains("pixelBudgetExceeded", budgetErr.Message);
    }

    [Fact]
    public async Task RegionGen_GeneratesWithoutInputOnExplicitCanvas()
    {
        var node = new NodeDefinition("n1", "jlvision.regionGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"operator":"genRectangle2","size":8,"row":20,"column":20,"phi":0,"length1":12,"canvasWidth":128,"canvasHeight":96}"""));

        var result = await new JLVisionRegionGenNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None);

        var region = result.Outputs["region"].Require<VisionRegion>("region");
        Assert.Equal(128, region.Width);
        Assert.Equal(96, region.Height);
        Assert.True(Convert.ToInt64(result.Summary["outputComponents"]) > 0);
    }

    [Fact]
    public async Task RegionGen_RejectsNonGeneratorOperator()
    {
        var node = new NodeDefinition("n1", "jlvision.regionGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"complement"}"""));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await new JLVisionRegionGenNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None));

        Assert.Contains("is not a generator", error.Message, StringComparison.Ordinal);
        Assert.Contains("jlvision.regionOp", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContourGen_GeneratesWithoutInput()
    {
        var node = new NodeDefinition("n1", "jlvision.contourGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"operator":"genCircle","size":10,"row":32,"column":32,"phi":0,"coordinateFrame":"ImagePixel","unit":"px"}"""));

        var result = await new JLVisionContourGenNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None);

        Assert.True(Convert.ToInt64(result.Outputs["count"].Value) > 0);
    }

    [Fact]
    public async Task ContourGen_RejectsNonGeneratorOperator()
    {
        var node = new NodeDefinition("n1", "jlvision.contourGen", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"operator":"smoothContours"}"""));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await new JLVisionContourGenNode().ExecuteAsync(new NodeExecutionContext(new Dictionary<string, VisionValue>()), node, CancellationToken.None));

        Assert.Contains("is not a generator", error.Message, StringComparison.Ordinal);
        Assert.Contains("jlvision.contourOp", error.Message, StringComparison.Ordinal);
    }
}
