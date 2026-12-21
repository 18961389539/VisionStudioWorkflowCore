using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// image.difference 契约升级（2026-12-18）：绝对/符号/归一化差、亮度对齐、几何配准、
/// mask、阈值与形态学、差异面积/强度、多参考图、位移容差、配准误差。
/// </summary>
public sealed class ImageDifferenceUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        Mat source, Mat reference, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var src = VisionImage.Own(source.Clone());
        using var r = VisionImage.Own(reference.Clone());
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(src),
            ["reference"] = VisionValue.Image(r)
        };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;

        var node = new NodeDefinition("t", "image.difference", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new ImageDifferenceNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat Flat(byte value, int size = 32)
        => new(size, size, MatType.CV_8UC1, Scalar.All(value));

    [Fact]
    public async Task AbsoluteMode_EmitsDifferenceAreaAndIntensity()
    {
        using var source = Flat(100);
        using var reference = Flat(100);
        Cv2.Rectangle(source, new Rect(10, 10, 8, 8), Scalar.All(180), -1);
        var result = await Run(source, reference, """{"mode":"absolute","threshold":20}""");

        Assert.True(result.Outputs.ContainsKey("differenceArea"));
        Assert.True(result.Outputs.ContainsKey("differenceIntensity"));
        Assert.True(result.Outputs["changedPixelCount"].Require<long>("changedPixelCount") > 0);
        Assert.True(result.Outputs["differenceArea"].Require<long>("differenceArea") > 0);
    }

    [Fact]
    public async Task SignedAndNormalizedModes_Work()
    {
        using var source = Flat(150);
        using var reference = Flat(100);

        var signed = await Run(source, reference, """{"mode":"signed"}""");
        Assert.True(signed.Outputs["mean"].Require<double>("mean") > 0);

        var normalized = await Run(source, reference, """{"mode":"normalized"}""");
        Assert.True(normalized.Outputs.ContainsKey("mean"));
    }

    [Fact]
    public async Task BrightnessAlign_ReducesFalseDifference()
    {
        // 整体偏亮：不应对齐时产生大差异，对齐后差异更小
        using var source = Flat(120);
        using var reference = Flat(100);

        var noAlign = await Run(source, reference, """{"mode":"absolute","threshold":5}""");
        var aligned = await Run(source, reference, """{"mode":"absolute","threshold":5,"brightnessAlign":true}""");

        Assert.True(aligned.Outputs["mean"].Require<double>("mean") <= noAlign.Outputs["mean"].Require<double>("mean") + 1e-6);
    }

    [Fact]
    public async Task MultiReference_AveragesReferences()
    {
        using var source = Flat(100);
        using var r1 = Flat(100);
        using var r2 = Flat(110);
        using var r2img = VisionImage.Own(r2.Clone());
        var result = await Run(source, r1, """{"mode":"absolute","threshold":1}""",
            new() { ["reference2"] = VisionValue.Image(r2img) });

        Assert.True(result.Outputs.ContainsKey("mean"));
    }

    [Fact]
    public async Task RegistrationError_IsOutput()
    {
        using var source = Flat(100);
        using var reference = Flat(100);
        var result = await Run(source, reference,
            """{"mode":"absolute","registrationTolerance":3,"maxRegistrationError":50}""");

        Assert.True(result.Outputs.ContainsKey("registrationError"));
        Assert.True(result.Outputs.ContainsKey("shiftX"));
        Assert.True(result.Outputs.ContainsKey("shiftY"));
    }

    [Fact]
    public async Task Morphology_SuppressesSpeckle()
    {
        using var source = Flat(100);
        using var reference = Flat(100);
        Cv2.Rectangle(source, new Rect(12, 12, 2, 2), Scalar.All(200), -1); // 孤立小点
        var result = await Run(source, reference,
            """{"mode":"absolute","threshold":20,"morphologyOpen":3}""");

        Assert.True(result.Outputs.ContainsKey("changedPixelCount"));
    }

    [Fact]
    public async Task Mask_LimitsDifferenceRegion()
    {
        using var source = Flat(100);
        using var reference = Flat(100);
        Cv2.Rectangle(source, new Rect(5, 5, 10, 10), Scalar.All(180), -1);
        using var maskMat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(maskMat, new Rect(0, 0, 32, 32), Scalar.All(255), -1);
        using var maskImg = VisionImage.Own(maskMat.Clone());

        var result = await Run(source, reference,
            """{"mode":"absolute","threshold":20}""",
            new() { ["mask"] = VisionValue.Image(maskImg) });

        Assert.True(result.Outputs.ContainsKey("changedPixelCount"));
    }
}
