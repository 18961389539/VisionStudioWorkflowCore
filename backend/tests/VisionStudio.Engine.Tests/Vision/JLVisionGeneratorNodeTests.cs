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
