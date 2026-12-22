using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// P0 动态阈值节点：分区阈值覆盖（提高/降低/禁用/极性）、背景源统一与固定背景显式失败、
/// 自适应背景算法、亮暗阈值图与区域统计输出。
/// </summary>
public sealed class DynamicThresholdP0Tests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        Mat source, string parametersJson = "{}", Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var image = VisionImage.Own(source.Clone());
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;
        var node = new NodeDefinition("t", "image.dynamicThreshold", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DynamicThresholdNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat Flat(int size = 80, byte value = 100)
        => new(size, size, MatType.CV_8UC1, Scalar.All(value));

    private static void Fill(Mat mat, int x, int y, int w, int h, byte value)
    {
        using var roi = new Mat(mat, new Rect(x, y, w, h));
        roi.SetTo(Scalar.All(value));
    }

    private static VisionRegionComponent RectComponent(int x, int y, int w, int h)
        => new(Enumerable.Range(y, h).Select(row => new VisionRegionRun(row, x, x + w - 1)).ToArray());

    private static byte MaskAt(NodeExecutorResult result, int x, int y)
        => result.Outputs["mask"].Require<VisionImage>("mask").Mat.At<byte>(y, x);

    private static JsonElement RegionStats(NodeExecutorResult result)
        => JsonDocument.Parse(result.Outputs["regionStatisticsJson"].Require<string>("regionStatisticsJson")).RootElement;

    [Fact]
    public async Task RegionThreshold_RaiseLocalThreshold_RemovesLocalFalsePositiveAndKeepsOtherRegionUnchanged()
    {
        using var mat = Flat();
        Fill(mat, 8, 8, 10, 10, 118);
        Fill(mat, 50, 50, 10, 10, 118);
        const string baseParameters = """{"polarity":"bright","offset":10,"windowSize":31,"minArea":0}""";
        var baseline = await Run(mat, baseParameters);
        Assert.Equal(255, MaskAt(baseline, 12, 12));
        Assert.Equal(255, MaskAt(baseline, 54, 54));

        var overridden = await Run(mat,
            """{"polarity":"bright","offset":10,"windowSize":31,"minArea":0,"regionThresholdsJson":"[{\"name\":\"A\",\"offset\":40,\"polarity\":\"bright\",\"rect\":{\"x\":4,\"y\":4,\"width\":20,\"height\":20}}]"}""");

        Assert.Equal(0, MaskAt(overridden, 12, 12));
        Assert.Equal(255, MaskAt(overridden, 54, 54));
        var baseMask = baseline.Outputs["mask"].Require<VisionImage>("mask").Mat;
        var overrideMask = overridden.Outputs["mask"].Require<VisionImage>("mask").Mat;
        for (var y = 0; y < mat.Height; y++)
        for (var x = 0; x < mat.Width; x++)
        {
            if (x is >= 4 and < 24 && y is >= 4 and < 24) continue;
            Assert.Equal(baseMask.At<byte>(y, x), overrideMask.At<byte>(y, x));
        }

        var effective = overridden.Outputs["effectiveThresholdMap"].Require<VisionImage>("effectiveThresholdMap").Mat;
        var inside = effective.At<float>(12, 12);
        var outside = effective.At<float>(54, 54);
        Assert.Equal(30f, inside - outside, 1);
        var stats = RegionStats(overridden);
        Assert.Equal(1, stats.GetProperty("appliedRegionCount").GetInt32());
        var region = stats.GetProperty("regions")[0];
        Assert.Equal("A", region.GetProperty("name").GetString());
        Assert.Equal("applied", region.GetProperty("status").GetString());
        Assert.Equal(40, region.GetProperty("offset").GetDouble(), 6);
        Assert.Equal(400, region.GetProperty("pixelCount").GetInt64());
        Assert.Equal(0, region.GetProperty("detectedPixels").GetInt64());
        Assert.True(region.GetProperty("clearedDetectedPixels").GetInt64() > 0);
    }

    [Fact]
    public async Task RegionThreshold_LowerLocalThreshold_RecoversMissedDetection()
    {
        using var mat = Flat();
        Fill(mat, 50, 50, 10, 10, 115);
        var baseline = await Run(mat, """{"polarity":"bright","offset":25,"windowSize":31,"minArea":0}""");
        Assert.Equal(0, MaskAt(baseline, 54, 54));

        var overridden = await Run(mat,
            """{"polarity":"bright","offset":25,"windowSize":31,"minArea":0,"regionThresholdsJson":"[{\"name\":\"B\",\"offset\":5,\"polarity\":\"bright\",\"rect\":{\"x\":44,\"y\":44,\"width\":22,\"height\":22}}]"}""");

        Assert.Equal(255, MaskAt(overridden, 54, 54));
        var stats = RegionStats(overridden);
        var region = stats.GetProperty("regions")[0];
        Assert.Equal("applied", region.GetProperty("status").GetString());
        Assert.True(region.GetProperty("detectedPixels").GetInt64() > 0);
    }

    [Fact]
    public async Task RegionThreshold_DisabledRegion_ClearsDetectionsAndReportsDisabled()
    {
        using var mat = Flat();
        Fill(mat, 50, 50, 10, 10, 160);
        var baseline = await Run(mat, """{"polarity":"bright","offset":10,"windowSize":31}""");
        Assert.Equal(255, MaskAt(baseline, 54, 54));

        var overridden = await Run(mat,
            """{"polarity":"bright","offset":10,"windowSize":31,"regionThresholdsJson":"[{\"name\":\"D\",\"disabled\":true,\"rect\":{\"x\":44,\"y\":44,\"width\":22,\"height\":22}}]"}""");

        Assert.Equal(0, MaskAt(overridden, 54, 54));
        Assert.False(overridden.Outputs["found"].Require<bool>("found"));
        var stats = RegionStats(overridden);
        Assert.Equal(1, stats.GetProperty("disabledRegionCount").GetInt32());
        var region = stats.GetProperty("regions")[0];
        Assert.Equal("D", region.GetProperty("name").GetString());
        Assert.Equal("disabled", region.GetProperty("status").GetString());
        Assert.True(region.GetProperty("clearedDetectedPixels").GetInt64() > 0);
        Assert.Contains("disabled", overridden.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task RegionThreshold_PolarityOverride_DetectsDarkFeatureInsideBrightRegion()
    {
        using var mat = Flat();
        Fill(mat, 10, 10, 10, 10, 160);
        Fill(mat, 50, 50, 10, 10, 60);
        var baseline = await Run(mat, """{"polarity":"bright","offset":10,"windowSize":31}""");
        Assert.Equal(255, MaskAt(baseline, 14, 14));
        Assert.Equal(0, MaskAt(baseline, 54, 54));

        var overridden = await Run(mat,
            """{"polarity":"bright","offset":10,"windowSize":31,"regionThresholdsJson":"[{\"name\":\"dark-zone\",\"offset\":10,\"polarity\":\"dark\",\"rect\":{\"x\":44,\"y\":44,\"width\":22,\"height\":22}}]"}""");
        Assert.Equal(255, MaskAt(overridden, 54, 54));
        Assert.Equal(255, MaskAt(overridden, 14, 14));
    }

    [Fact]
    public async Task RegionThreshold_ComponentIndexGeometry_UsesRegionInputComponents()
    {
        using var mat = Flat();
        Fill(mat, 10, 10, 8, 8, 150);
        Fill(mat, 50, 50, 8, 8, 150);
        var region = new VisionRegion(80, 80, [RectComponent(6, 6, 16, 16), RectComponent(46, 46, 16, 16)]);
        var result = await Run(mat,
            """{"polarity":"bright","offset":10,"windowSize":31,"regionThresholdsJson":"[{\"name\":\"B\",\"offset\":50,\"polarity\":\"bright\",\"componentIndex\":1}]"}""",
            new() { ["region"] = VisionValue.Region(region) });

        Assert.Equal(255, MaskAt(result, 14, 14));
        Assert.Equal(0, MaskAt(result, 54, 54));
        var stats = RegionStats(result);
        var entry = stats.GetProperty("regions")[0];
        Assert.Equal("component", entry.GetProperty("geometry").GetProperty("type").GetString());
        Assert.Equal(1, entry.GetProperty("geometry").GetProperty("componentIndex").GetInt32());
        Assert.Equal(256, entry.GetProperty("pixelCount").GetInt64());
    }
    [Fact]
    public async Task FixedBackground_MissingOrMismatchedSource_FailsExplicitly()
    {
        using var mat = Flat();
        var missingPath = Path.Combine(Path.GetTempPath(), $"vs-dyn-missing-{Guid.NewGuid():N}.png");
        var emptyPathError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(mat,
            """{"backgroundMode":"model","backgroundSourceMode":"fixed","polarity":"bright","offset":10,"windowSize":15,"modelBackgroundPath":""}"""));
        Assert.Contains("modelBackgroundPath", emptyPathError.Message);

        var missingError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(mat,
            $$"""{"backgroundMode":"model","backgroundSourceMode":"fixed","polarity":"bright","offset":10,"windowSize":15,"modelBackgroundPath":"{{missingPath.Replace("\\", "\\\\")}}"}"""));
        Assert.Contains("not found", missingError.Message);

        var realtimeModelError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(mat,
            $$"""{"backgroundMode":"model","backgroundSourceMode":"realtime","polarity":"bright","offset":10,"windowSize":15,"modelBackgroundPath":"{{missingPath.Replace("\\", "\\\\")}}"}"""));
        Assert.Contains("not found", realtimeModelError.Message);

        var fixedMeanError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(mat,
            """{"backgroundMode":"mean","backgroundSourceMode":"fixed","polarity":"bright","offset":10,"windowSize":15}"""));
        Assert.Contains("backgroundSourceMode=fixed", fixedMeanError.Message);

        var fixedMedianPath = Path.Combine(Path.GetTempPath(), $"vs-dyn-bg-{Guid.NewGuid():N}.png");
        try
        {
            using var model = Flat(80, 100);
            Assert.True(Cv2.ImWrite(fixedMedianPath, model));
            using var source = Flat();
            Fill(source, 20, 20, 12, 12, 180);
            var loaded = await Run(source,
                $$"""{"backgroundMode":"model","backgroundSourceMode":"fixed","polarity":"bright","offset":20,"windowSize":15,"modelBackgroundPath":"{{fixedMedianPath.Replace("\\", "\\\\")}}"}""");
            Assert.Equal("fixed", loaded.Outputs["backgroundSourceMode"].Require<string>("backgroundSourceMode"));
            Assert.Equal("fixedModel", loaded.Summary["backgroundEstimator"]);
            Assert.True(loaded.Outputs["found"].Require<bool>("found"));
        }
        finally
        {
            if (File.Exists(fixedMedianPath)) File.Delete(fixedMedianPath);
        }
    }

    [Fact]
    public async Task DualPolarity_EmitsBrightAndDarkThresholdMapsAndDiagnostics()
    {
        using var source = Flat(64, 100);
        Fill(source, 20, 20, 8, 8, 130);
        Fill(source, 40, 40, 8, 8, 70);
        using var background = VisionImage.Own(Flat(64, 100));
        var result = await Run(source,
            """{"polarity":"both","offset":20,"windowSize":15}""",
            new() { ["background"] = VisionValue.Image(background) });

        var bright = result.Outputs["thresholdMapBright"].Require<VisionImage>("thresholdMapBright").Mat;
        var dark = result.Outputs["thresholdMapDark"].Require<VisionImage>("thresholdMapDark").Mat;
        var effective = result.Outputs["effectiveThresholdMap"].Require<VisionImage>("effectiveThresholdMap").Mat;
        var legacy = result.Outputs["thresholdMap"].Require<VisionImage>("thresholdMap").Mat;
        Assert.Equal(120f, bright.At<float>(0, 0), 3);
        Assert.Equal(80f, dark.At<float>(0, 0), 3);
        Assert.Equal(120f, effective.At<float>(0, 0), 3);
        Assert.Equal(120f, legacy.At<float>(0, 0), 3);
        Assert.Equal(255, MaskAt(result, 24, 24));
        Assert.Equal(255, MaskAt(result, 44, 44));
        Assert.True(result.Outputs.ContainsKey("noiseMap"));
        Assert.True(result.Outputs.ContainsKey("localContrastMap"));
        Assert.Equal("input", result.Summary["backgroundEstimator"]);
    }

    [Theory]
    [InlineData("mean", "localMean")]
    [InlineData("median", "localMedian")]
    [InlineData("gaussian", "localGaussian")]
    [InlineData("morphologicalOpening", "morphologicalOpening")]
    [InlineData("morphologicalClosing", "morphologicalClosing")]
    [InlineData("rollingBall", "rollingBall")]
    [InlineData("polynomialSurface", "polynomialSurface")]
    [InlineData("localMeanStdDev", "localMeanStdDev")]
    [InlineData("sauvola", "sauvola")]
    public async Task AdaptiveBackgroundModes_EmitMapsAndDiagnosticsMatchAlgorithm(string mode, string expectedEstimator)
    {
        using var mat = Flat(64, 100);
        Fill(mat, 20, 20, 12, 12, 180);
        var result = await Run(mat,
            $$"""{"backgroundMode":"{{mode}}","polarity":"bright","offset":20,"windowSize":15,"minArea":0}""");

        Assert.Equal(mode, result.Outputs["backgroundMode"].Require<string>("backgroundMode"));
        Assert.Equal(expectedEstimator, result.Summary["backgroundEstimator"]);
        Assert.Contains($"\"backgroundEstimator\":\"{expectedEstimator}\"",
            result.Outputs["diagnostics"].Require<string>("diagnostics"));
        foreach (var key in new[]
                 {
                     "backgroundImage", "thresholdMapBright", "thresholdMapDark", "thresholdMap",
                     "noiseMap", "effectiveThresholdMap", "localContrastMap"
                 })
        {
            var image = result.Outputs[key].Require<VisionImage>(key);
            Assert.False(image.Mat.Empty(), key);
            Assert.Equal(MatType.CV_32FC1, image.Mat.Type());
        }
        var stats = RegionStats(result);
        Assert.Equal(1, stats.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(expectedEstimator, stats.GetProperty("backgroundEstimator").GetString());
    }

    [Fact]
    public async Task Sauvola_DetectsLowContrastDarkText()
    {
        using var mat = Flat(64, 200);
        Fill(mat, 24, 26, 16, 8, 120);
        var result = await Run(mat,
            """{"backgroundMode":"sauvola","polarity":"dark","offset":5,"windowSize":15,"minArea":5}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(255, MaskAt(result, 28, 28));
        var dark = result.Outputs["thresholdMapDark"].Require<VisionImage>("thresholdMapDark").Mat;
        Assert.True(dark.At<float>(28, 28) < 200f);
    }

    [Fact]
    public async Task RegionThreshold_MissingGeometry_IsReportedAsSkippedNotApplied()
    {
        using var mat = Flat(64, 100);
        var result = await Run(mat,
            """{"polarity":"both","offset":15,"windowSize":15,"regionThresholdsJson":"[{\"name\":\"edge\",\"offset\":8}]"}""");
        var stats = RegionStats(result);
        Assert.Equal(1, stats.GetProperty("skippedRegionCount").GetInt32());
        Assert.Equal(0, stats.GetProperty("appliedRegionCount").GetInt32());
        var region = stats.GetProperty("regions")[0];
        Assert.Equal("skipped", region.GetProperty("status").GetString());
        Assert.Equal("missing-geometry", region.GetProperty("reason").GetString());
        var diag = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("edge", diag);
        Assert.Contains("offset=8", diag);
        Assert.Contains("missing-geometry", diag);
    }
}