using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// image.flatFieldCorrect 契约升级（2026-12-18）：暗场/亮场、固定参考、版本管理、
/// 位深/曝光检查、校正残差、有效区、温度与相机参数、过曝警告、失效拦截。
/// </summary>
public sealed class FlatFieldUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        Mat source, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var image = VisionImage.Own(source.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;

        var node = new NodeDefinition("t", "image.flatFieldCorrect", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new FlatFieldCorrectNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat Flat(byte value, int size = 32)
        => new(size, size, MatType.CV_8UC1, Scalar.All(value));

    [Fact]
    public async Task DarkBrightCorrection_EmitsResidualAndValidMask()
    {
        using var source = Flat(100);
        using var dark = Flat(10);
        using var bright = Flat(200);
        var result = await Run(source, """{"referenceMode":"gainOffset","targetMean":80}""",
            new()
            {
                ["dark"] = VisionValue.Image(VisionImage.Own(dark.Clone())),
                ["bright"] = VisionValue.Image(VisionImage.Own(bright.Clone()))
            });

        Assert.True(result.Outputs.ContainsKey("correctionResidual"));
        Assert.True(result.Outputs.ContainsKey("validMask"));
        Assert.True(result.Outputs.ContainsKey("validRatio"));
        Assert.True(result.Outputs.ContainsKey("gainMean"));
        Assert.True(result.Outputs["validRatio"].Require<double>("validRatio") > 0.5);
    }

    [Fact]
    public async Task VersionMismatch_WhenRequireValidCorrection_Fails()
    {
        using var source = Flat(100);
        using var bright = Flat(200);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(source,
                """{"referenceMode":"gain","expectedFlatFieldVersion":"v2","requireValidCorrection":true,"flatFieldVersion":"v1"}""",
                new() { ["bright"] = VisionValue.Image(VisionImage.Own(bright.Clone())) }));
    }

    [Fact]
    public async Task Overexposure_Warns()
    {
        // 亮场远高于源图 → 校正后大量饱和
        using var source = Flat(250);
        using var dark = Flat(0);
        using var bright = Flat(255);
        var result = await Run(source,
            """{"referenceMode":"gainOffset","outputType":"byte","maxSaturatedRatio":1.0}""",
            new()
            {
                ["dark"] = VisionValue.Image(VisionImage.Own(dark.Clone())),
                ["bright"] = VisionValue.Image(VisionImage.Own(bright.Clone()))
            });

        Assert.True(result.Outputs.ContainsKey("overexposureWarning"));
        Assert.True(result.Outputs.ContainsKey("saturatedRatio"));
    }

    [Fact]
    public async Task BitDepthAndCamera_AreRecorded()
    {
        using var source = Flat(100);
        using var bright = Flat(200);
        var result = await Run(source,
            """{"referenceMode":"gain","cameraId":"cam-7","cameraModel":"MV-CA","lensModel":"LM-8"}""",
            new() { ["bright"] = VisionValue.Image(VisionImage.Own(bright.Clone())) });

        Assert.Equal("cam-7", result.Outputs["cameraId"].Require<string>("cameraId"));
        Assert.Equal(8, result.Outputs["sourceBitDepth"].Require<long>("sourceBitDepth"));
        var record = JsonDocument.Parse(result.Outputs["calibrationRecordJson"].Require<string>("calibrationRecordJson")).RootElement;
        Assert.Equal("cam-7", record.GetProperty("cameraId").GetString());
        Assert.True(record.TryGetProperty("sourceBitDepth", out _));
    }

    [Fact]
    public async Task TemperatureDrift_IsWarned()
    {
        using var source = Flat(100);
        using var bright = Flat(200);
        var result = await Run(source,
            """{"referenceMode":"gain","calibrationTemperatureC":20,"currentTemperatureC":40,"maxTempDeltaC":5}""",
            new() { ["bright"] = VisionValue.Image(VisionImage.Own(bright.Clone())) });

        var record = JsonDocument.Parse(result.Outputs["calibrationRecordJson"].Require<string>("calibrationRecordJson")).RootElement;
        Assert.True(record.GetProperty("warnings").GetArrayLength() >= 1);
    }
}
