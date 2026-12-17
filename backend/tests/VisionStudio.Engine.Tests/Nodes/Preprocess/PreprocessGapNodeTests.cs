using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 图像预处理补全批（node-gap-analysis.md 第九节）的行为覆盖。
///
/// 用例都用**可计算的合成图**（水平渐变、同心环、阶跃噪声、常量通道），
/// 断言落在解析值附近：CLAHE 必须真的提升暗侧局部对比度、极坐标展开的亮环必须落在预期行、
/// 白平衡必须把三个通道的均值拉到同一水平、位深映射必须精确命中。
/// </summary>
public sealed class PreprocessGapNodeTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    /// <summary>左暗右亮的水平渐变（0..255）。</summary>
    private static Mat Gradient(int width = 96, int height = 32)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                mat.Set(y, x, (byte)(255 * x / (width - 1)));
        return mat;
    }

    /// <summary>同心环：r∈[inner,outer] 为 255，其余 0。</summary>
    private static Mat Ring(double cx, double cy, double inner, double outer, int size = 120)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(0));
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var r = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (r >= inner && r <= outer) mat.Set(y, x, (byte)255);
            }
        }
        return mat;
    }

    /// <summary>左 50 右 200 的阶跃图，叠加可复现的均匀噪声。</summary>
    private static Mat NoisyStep(int width = 64, int height = 64, int noise = 20)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1);
        var random = new Random(1234);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var baseValue = x < width / 2 ? 50 : 200;
                var value = Math.Clamp(baseValue + random.Next(-noise, noise + 1), 0, 255);
                mat.Set(y, x, (byte)value);
            }
        }
        return mat;
    }

    private static double RegionStdDev(Mat mat, int fromX, int toX)
    {
        using var roi = new Mat(mat, new Rect(fromX, 0, toX - fromX, mat.Height));
        Cv2.MeanStdDev(roi, out _, out var stddev);
        return stddev.Val0;
    }

    [Fact]
    public void RoiComposite_FailureLeavesInputOwnedByCaller()
    {
        using var source = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(10));
        using var processed = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(42));
        using var invalidMask = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(255));

        Assert.Throws<OpenCVException>(() => PreprocessGapMath.Composite(processed, source, invalidMask));
        Assert.Equal(42, processed.At<byte>(0, 0));
    }

    [Fact]
    public void ByteSaturation_CountsLowAndHighSamplesAcrossChannels()
    {
        using var source = new Mat(2, 2, MatType.CV_8UC3, Scalar.All(128));
        source.Set(0, 0, new Vec3b(0, 255, 128));
        source.Set(0, 1, new Vec3b(255, 0, 255));
        source.Set(1, 0, new Vec3b(0, 0, 0));
        source.Set(1, 1, new Vec3b(1, 254, 2));

        var saturation = PreprocessP1Diagnostics.ByteSaturation(source, 255);

        Assert.Equal(5, saturation.Low);
        Assert.Equal(3, saturation.High);
        Assert.Equal(2d / 3, saturation.Ratio, 12);
    }

    // ── CLAHE ───────────────────────────────────────────────────────
    [Fact]
    public async Task Clahe_RaisesLocalContrast_InTheDarkHalf()
    {
        using var source = Gradient();
        var before = RegionStdDev(source, 0, 24);

        using var vision = VisionImage.Own(source.Clone());
        var result = await new ClaheNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(vision) }),
            Def("image.clahe", """{"clipLimit":4,"tilesX":8,"tilesY":8,"colorMode":"luminance"}"""), CancellationToken.None);

        var image = result.Outputs["image"].Require<VisionImage>("image");
        var after = RegionStdDev(image.Mat, 0, 24);
        Assert.True(after > before, $"CLAHE must raise local contrast in the dark half (before {before:0.##}, after {after:0.##})");
        Assert.Equal(1L, result.Outputs["channels"].Require<long>("channels"));

        // 灰阶输出：彩色输入 + colorMode=gray 必须真的塌成单通道
        using var color = new Mat(32, 32, MatType.CV_8UC3, Scalar.All(90));
        using var colorVision = VisionImage.Own(color.Clone());
        var gray = await new ClaheNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(colorVision) }),
            Def("image.clahe", """{"colorMode":"gray"}"""), CancellationToken.None);
        Assert.Equal(1L, gray.Outputs["channels"].Require<long>("channels"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ClaheNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(new Mat(8, 8, MatType.CV_16UC1, Scalar.All(1000)))) }),
                Def("image.clahe"), CancellationToken.None));
    }

    // ── 极坐标展开 ──────────────────────────────────────────────────
    [Fact]
    public async Task PolarUnwrap_PutsTheRingOnTheExpectedRows()
    {
        using var source = Ring(60, 60, 20, 30);
        using var vision = VisionImage.Own(source.Clone());
        var result = await new PolarUnwrapNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(vision) }),
            Def("image.polarUnwrap", """{"centerX":60,"centerY":60,"innerRadius":10,"outerRadius":50,"radialSamples":40,"angularSamples":36}"""),
            CancellationToken.None);

        Assert.Equal(36L, result.Outputs["width"].Require<long>("width"));
        Assert.Equal(40L, result.Outputs["height"].Require<long>("height"));
        var strip = result.Outputs["image"].Require<VisionImage>("image").Mat;
        Assert.Equal(40, strip.Rows);

        // 行 y ↔ 半径 10 + (y + 0.5)；r∈[20,30] → y∈[9.5,19.5]
        var inside = Cv2.Mean(new Mat(strip, new Rect(0, 11, strip.Cols, 6))).Val0;
        var outside = Cv2.Mean(new Mat(strip, new Rect(0, 2, strip.Cols, 4))).Val0;
        Assert.True(inside > 200, $"ring rows must be bright, got {inside:0.#}");
        Assert.True(outside < 60, $"rows outside the ring must stay dark, got {outside:0.#}");
    }

    [Fact]
    public async Task PolarUnwrap_UsesCircleInput_AndRejectsBadBand()
    {
        using var source = Ring(40, 40, 10, 20);
        using var vision = VisionImage.Own(source.Clone());
        var result = await new PolarUnwrapNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = VisionValue.Image(vision),
                ["circle"] = VisionValue.Circle(new VisionCircle(40, 40, 30))
            }),
            Def("image.polarUnwrap", """{"radialSamples":20,"angularSamples":24}"""), CancellationToken.None);
        Assert.Equal(30d, result.Outputs["outerRadius"].Require<double>("outerRadius"), 3);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new PolarUnwrapNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) }),
                Def("image.polarUnwrap", """{"centerX":40,"centerY":40,"innerRadius":20,"outerRadius":10}"""), CancellationToken.None));
    }

    // ── 双边滤波（合并入 image.filter，method=bilateral） ─────────────
    [Fact]
    public async Task Bilateral_DenoisesFlatAreas_AndKeepsTheStepEdge()
    {
        using var source = NoisyStep();
        var noiseBefore = RegionStdDev(source, 4, 24);
        using var vision = VisionImage.Own(source.Clone());
        var result = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(vision) }),
            Def("image.filter", """{"method":"bilateral","diameter":9,"sigmaColor":15,"sigmaSpace":9}"""), CancellationToken.None);

        var filtered = result.Outputs["image"].Require<VisionImage>("image").Mat;
        var noiseAfter = RegionStdDev(filtered, 4, 24);
        Assert.True(noiseAfter < noiseBefore * .75, $"bilateral must suppress flat-area noise ({noiseBefore:0.##} -> {noiseAfter:0.##})");

        // 阶跃必须还在：两侧均值差不能塌
        var left = Cv2.Mean(new Mat(filtered, new Rect(4, 4, 20, 56))).Val0;
        var right = Cv2.Mean(new Mat(filtered, new Rect(40, 4, 20, 56))).Val0;
        Assert.True(right - left > 120, $"step edge must survive (left {left:0.#}, right {right:0.#})");
    }

    [Fact]
    public async Task Bilateral_LegacyAliasMatchesCanonicalImageFilter()
    {
        using var source = NoisyStep();
        using var canonicalInput = VisionImage.Own(source.Clone());
        using var legacyInput = VisionImage.Own(source.Clone());
        var canonical = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(canonicalInput) }),
            Def("image.filter", """{"method":"bilateral","diameter":9,"sigmaColor":15,"sigmaSpace":9}"""), CancellationToken.None);
        var legacy = await new BilateralFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(legacyInput) }),
            Def("image.bilateral", """{"diameter":9,"sigmaColor":15,"sigmaSpace":9}"""), CancellationToken.None);

        using var canonicalImage = canonical.Outputs["image"].Require<VisionImage>("image");
        using var legacyImage = legacy.Outputs["image"].Require<VisionImage>("image");
        canonicalImage.Mat.GetArray(out byte[] canonicalBytes);
        legacyImage.Mat.GetArray(out byte[] legacyBytes);
        Assert.Equal(legacyBytes, canonicalBytes);
        Assert.Equal(9L, canonical.Outputs["diameter"].Require<long>("diameter"));
        Assert.Equal(9L, legacy.Outputs["diameter"].Require<long>("diameter"));
    }

    // ── 白平衡 ──────────────────────────────────────────────────────
    private static Mat FlatBgr(byte b, byte g, byte r, int size = 32)
        => new(size, size, MatType.CV_8UC3, new Scalar(b, g, r));

    [Fact]
    public async Task WhiteBalance_GrayWorld_EqualizesChannelMeans()
    {
        using var source = FlatBgr(100, 150, 200);
        using var vision = VisionImage.Own(source.Clone());
        var result = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(vision) }),
            Def("image.whiteBalance", """{"mode":"grayWorld","preserveBrightness":true}"""), CancellationToken.None);

        Assert.Equal(1.5, result.Outputs["gainB"].Require<double>("gainB"), 2);
        Assert.Equal(0.75, result.Outputs["gainR"].Require<double>("gainR"), 2);

        var balanced = result.Outputs["image"].Require<VisionImage>("image").Mat;
        Cv2.Split(balanced, out var channels);
        try
        {
            foreach (var channel in channels)
                Assert.InRange(Cv2.Mean(channel).Val0, 148, 152);
        }
        finally { foreach (var channel in channels) channel.Dispose(); }
    }

    [Fact]
    public async Task WhiteBalance_ManualGains_AndRejectsGrayInput()
    {
        using var source = FlatBgr(100, 100, 100);
        using var vision = VisionImage.Own(source.Clone());
        var result = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(vision) }),
            Def("image.whiteBalance", """{"mode":"manual","manualB":2,"manualG":1.5,"manualR":1,"preserveBrightness":false}"""),
            CancellationToken.None);
        var balanced = result.Outputs["image"].Require<VisionImage>("image").Mat;
        Cv2.Split(balanced, out var channels);
        try
        {
            Assert.InRange(Cv2.Mean(channels[0]).Val0, 198, 202);
            Assert.InRange(Cv2.Mean(channels[1]).Val0, 148, 152);
            Assert.InRange(Cv2.Mean(channels[2]).Val0, 98, 102);
        }
        finally { foreach (var channel in channels) channel.Dispose(); }

        using var gray = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(100));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new WhiteBalanceNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(gray.Clone())) }),
                Def("image.whiteBalance"), CancellationToken.None));
    }

    [Fact]
    public async Task WhiteBalance_ManualGains_OnlyModifyPixelsInsideRoi()
    {
        using var source = FlatBgr(100, 100, 100, 16);
        using var input = VisionImage.Own(source.Clone());
        var result = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = VisionValue.Image(input),
                ["roi"] = VisionValue.Roi(new VisionRoi(VisionRoiType.Rectangle, 2, 2, 6, 6))
            }),
            Def("image.whiteBalance", """{"mode":"manual","manualB":2,"manualG":1,"manualR":1,"preserveBrightness":false}"""),
            CancellationToken.None);

        using var output = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(new Vec3b(200, 100, 100), output.Mat.At<Vec3b>(4, 4));
        Assert.Equal(new Vec3b(100, 100, 100), output.Mat.At<Vec3b>(12, 12));
    }

    [Fact]
    public async Task WhiteBalance_CatalogDeclaresRoiSupportAndExplicitScopeOptions()
    {
        var item = BuiltInNodeCatalog.Require("image.whiteBalance");
        Assert.True(item.Capabilities?.SupportsRoi);
        Assert.Contains(item.Parameters, parameter => parameter.Name == "roi" && parameter.Internal);
        var scope = item.Parameters.Single(parameter => parameter.Name == "roiMode");
        Assert.Equal("select", scope.Type);
        Assert.Equal(["estimateOnly", "estimateAndApply", "estimateAndApplyFullImage"],
            scope.Options!.Select(option => option.Value).ToArray());
        Assert.Contains(item.Parameters, parameter => parameter.Name == "mode" && parameter.Options!.Any(option => option.Value == "locked"));
    }

    [Fact]
    public async Task WhiteBalance_RoiSampleApplyFullImage_ChangesPixelsOutsideTheRoi()
    {
        using var source = new Mat(32, 32, MatType.CV_8UC3, new Scalar(60, 80, 100));
        Cv2.Rectangle(source, new Rect(4, 4, 8, 8), new Scalar(100, 120, 150), -1);

        var input = VisionImage.Own(source.Clone());
        var result = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = VisionValue.Image(input),
                ["roi"] = VisionValue.Roi(new VisionRoi(VisionRoiType.Rectangle, 4, 4, 8, 8))
            }),
            Def("image.whiteBalance", """{"mode":"grayWorld","roiMode":"estimateAndApplyFullImage"}"""),
            CancellationToken.None);

        // 增益只由 8×8 灰卡（100,120,150）估计，与灰卡外背景色无关。
        Assert.Equal(123.33333333333333 / 100d, result.Outputs["gainB"].Require<double>("gainB"), 3);
        Assert.Equal(123.33333333333333 / 150d, result.Outputs["gainR"].Require<double>("gainR"), 3);
        Assert.Equal("roi", result.Summary["sampleScope"]);
        Assert.Equal("wholeImage", result.Summary["applyScope"]);

        using var output = result.Outputs["image"].Require<VisionImage>("image");
        // ROI 内被校正为中性灰；ROI 外也在整图校正范围内发生变化。
        var inside = output.Mat.At<Vec3b>(6, 6);
        Assert.InRange(inside.Item0, 122, 124);
        Assert.InRange(inside.Item1, 122, 124);
        Assert.InRange(inside.Item2, 122, 124);
        var outside = output.Mat.At<Vec3b>(20, 20);
        Assert.NotEqual(source.At<Vec3b>(20, 20), outside);
        Assert.True(outside.Item0 > 60 && outside.Item2 < 100);
    }

    [Fact]
    public async Task WhiteBalance_ClippingReport_SeparatesHighLowAndAddedClipping()
    {
        using var source = new Mat(8, 8, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Rectangle(source, new Rect(0, 4, 8, 2), new Scalar(200, 100, 100), -1);
        Cv2.Rectangle(source, new Rect(0, 6, 8, 2), new Scalar(200, 249, 249), -1);

        var result = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) }),
            Def("image.whiteBalance", """{"mode":"grayWorld","preserveBrightness":false,"minValidPixels":16}"""),
            CancellationToken.None);

        // 黑背景 32 像素（96 通道样本）计入暗部压黑，不应再被算作高光饱和。
        Assert.Equal(0d, result.Outputs["clippedHighRatioBefore"].Require<double>("clippedHighRatioBefore"), 4);
        Assert.Equal(0.5d, result.Outputs["clippedLowRatioBefore"].Require<double>("clippedLowRatioBefore"), 4);
        Assert.Equal(32d / 192d, result.Outputs["clippedHighRatioAfter"].Require<double>("clippedHighRatioAfter"), 4);
        Assert.Equal(32d / 192d, result.Outputs["clippedHighAddedRatio"].Require<double>("clippedHighAddedRatio"), 4);
        Assert.Equal(0.5d, result.Outputs["clippedLowRatioAfter"].Require<double>("clippedLowRatioAfter"), 4);
        Assert.Equal(32d / 192d, Convert.ToDouble(result.Summary["clippedHighRatio"]), 4);
        Assert.Equal(32L, Convert.ToInt64(result.Summary["clippedHighAddedPixels"]));
    }

    [Fact]
    public async Task WhiteBalance_WhitePatch_UsesTheSameReferencePixelsForAllChannels()
    {
        using var source = new Mat(16, 16, MatType.CV_8UC3, new Scalar(200, 80, 80));
        Cv2.Rectangle(source, new Rect(8, 0, 8, 16), new Scalar(20, 80, 180), -1);

        var result = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) }),
            Def("image.whiteBalance", """{"mode":"whitePatch","percentile":99,"preserveBrightness":false}"""),
            CancellationToken.None);

        // 旧实现逐通道取 99 分位会把红色参考取到暗区物体的 180，这里必须都来自同一批最亮像素 (200,80,80)。
        Assert.Equal(1d, result.Outputs["gainB"].Require<double>("gainB"), 3);
        Assert.Equal(2.5d, result.Outputs["gainG"].Require<double>("gainG"), 3);
        Assert.Equal(2.5d, result.Outputs["gainR"].Require<double>("gainR"), 3);
        Assert.Equal(256L, result.Outputs["validSamplePixels"].Require<long>("validSamplePixels"));
    }

    [Fact]
    public async Task WhiteBalance_GrayWorld_ExcludesDarkAndSaturatedPixels()
    {
        using var source = new Mat(16, 16, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Rectangle(source, new Rect(4, 4, 8, 8), new Scalar(100, 120, 140), -1);
        Cv2.Rectangle(source, new Rect(0, 0, 4, 4), new Scalar(255, 255, 255), -1);

        var result = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) }),
            Def("image.whiteBalance", """{"mode":"grayWorld","preserveBrightness":true}"""),
            CancellationToken.None);

        Assert.Equal(64L, result.Outputs["validSamplePixels"].Require<long>("validSamplePixels"));
        Assert.Equal(176L, Convert.ToInt64(result.Summary["excludedDarkPixels"]));
        Assert.Equal(16L, Convert.ToInt64(result.Summary["excludedSaturatedPixels"]));
        Assert.True(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal(1.2d, result.Outputs["gainB"].Require<double>("gainB"), 3);
        Assert.Equal(1d, result.Outputs["gainG"].Require<double>("gainG"), 3);
        Assert.Equal(120d / 140d, result.Outputs["gainR"].Require<double>("gainR"), 3);
    }

    [Fact]
    public async Task WhiteBalance_ManualAndLockedGains_AreAppliedAsIsAndReproducePreview()
    {
        using var flat = FlatBgr(100, 100, 100, 16);
        var manual = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(flat.Clone())) }),
            Def("image.whiteBalance", """{"mode":"manual","manualB":2,"manualG":1.5,"manualR":1,"preserveBrightness":true}"""),
            CancellationToken.None);
        Assert.Equal(2d, manual.Outputs["inputGainB"].Require<double>("inputGainB"), 4);
        Assert.Equal(2d, manual.Outputs["gainB"].Require<double>("gainB"), 4);
        Assert.False(Convert.ToBoolean(manual.Summary["preserveApplied"]));
        using (var manualImage = manual.Outputs["image"].Require<VisionImage>("image"))
        {
            Cv2.Split(manualImage.Mat, out var channels);
            try
            {
                Assert.InRange(Cv2.Mean(channels[0]).Val0, 199, 201);
                Assert.InRange(Cv2.Mean(channels[1]).Val0, 149, 151);
                Assert.InRange(Cv2.Mean(channels[2]).Val0, 99, 101);
            }
            finally { foreach (var channel in channels) channel.Dispose(); }
        }

        // 先用白块 + 保持亮度预览，再把实际应用增益锁定；锁定模式必须逐字节复现预览且不二次缩放。
        using var colored = FlatBgr(100, 150, 200);
        var preview = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(colored.Clone())) }),
            Def("image.whiteBalance", """{"mode":"whitePatch","preserveBrightness":true}"""),
            CancellationToken.None);
        var gainB = preview.Outputs["gainB"].Require<double>("gainB");
        var gainG = preview.Outputs["gainG"].Require<double>("gainG");
        var gainR = preview.Outputs["gainR"].Require<double>("gainR");
        Assert.Equal(1.5d, gainB, 3);
        Vec3b[] previewPixels;
        using (var previewImage = preview.Outputs["image"].Require<VisionImage>("image"))
        {
            previewImage.Mat.GetArray(out previewPixels);
        }

        var locked = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(colored.Clone())) }),
            Def("image.whiteBalance", $$"""{"mode":"locked","lockedB":{{gainB}},"lockedG":{{gainG}},"lockedR":{{gainR}},"preserveBrightness":true}"""),
            CancellationToken.None);
        Assert.Equal(gainB, locked.Outputs["inputGainB"].Require<double>("inputGainB"), 6);
        Assert.Equal(gainB, locked.Outputs["gainB"].Require<double>("gainB"), 6);
        Assert.Equal(gainG, locked.Outputs["gainG"].Require<double>("gainG"), 6);
        Assert.Equal(gainR, locked.Outputs["gainR"].Require<double>("gainR"), 6);
        Assert.False(Convert.ToBoolean(locked.Summary["preserveApplied"]));
        using var lockedImage = locked.Outputs["image"].Require<VisionImage>("image");
        lockedImage.Mat.GetArray(out Vec3b[] lockedPixels);
        Assert.Equal(previewPixels, lockedPixels);
    }

    [Fact]
    public async Task WhiteBalance_QualityGate_ReportsOrFailsOnInsufficientOrExcessiveSamples()
    {
        using var sparse = new Mat(16, 16, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Rectangle(sparse, new Rect(0, 0, 2, 2), new Scalar(100, 100, 100), -1);
        var reported = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(sparse.Clone())) }),
            Def("image.whiteBalance", """{"mode":"grayWorld"}"""), CancellationToken.None);
        Assert.False(reported.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.True(reported.Outputs["qualityViolationCount"].Require<long>("qualityViolationCount") >= 2);
        var reportedDiagnostics = reported.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("validSamplePixels 4", reportedDiagnostics);
        Assert.Contains("minValidPixels 64", reportedDiagnostics);

        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new WhiteBalanceNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(sparse.Clone())) }),
                Def("image.whiteBalance", """{"mode":"grayWorld","qualityPolicy":"fail"}"""), CancellationToken.None));
        Assert.Contains("image.whiteBalance.qualityGateFailed", rejected.Message);
        Assert.Contains("validSamplePixels", rejected.Message);

        using var reddish = FlatBgr(10, 100, 100);
        var excessive = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(reddish.Clone())) }),
            Def("image.whiteBalance", """{"mode":"grayWorld"}"""), CancellationToken.None);
        Assert.False(excessive.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        var excessiveDiagnostics = excessive.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("required gain B 7", excessiveDiagnostics);
        Assert.Contains("outside [0.25, 4]", excessiveDiagnostics);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new WhiteBalanceNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(reddish.Clone())) }),
                Def("image.whiteBalance", """{"mode":"grayWorld","qualityPolicy":"fail"}"""), CancellationToken.None));
    }

    // ── 质量指标 ────────────────────────────────────────────────────
    [Fact]
    public async Task QualityMetrics_ReadsContrastSharpnessAndSaturation()
    {
        // 渐变图：对比度必须接近满量程
        using var gradient = Gradient(96, 48);
        var gradientResult = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(gradient.Clone())) }),
            Def("image.qualityMetrics", """{"saturationThreshold":254,"darkThreshold":1}"""), CancellationToken.None);
        Assert.True(gradientResult.Outputs["contrast"].Require<double>("contrast") > 200);
        Assert.Equal(96L * 48, gradientResult.Outputs["pixelCount"].Require<long>("pixelCount"));

        // 平场 + 右下 24×24 白块：饱和占比 ≈ 576 / 4608 = 12.5%
        using var masked = new Mat(48, 96, MatType.CV_8UC1, Scalar.All(100));
        Cv2.Rectangle(masked, new Rect(72, 24, 24, 24), Scalar.All(255), -1);
        var maskedResult = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(masked.Clone())) }),
            Def("image.qualityMetrics", """{"saturationThreshold":254,"darkThreshold":1}"""), CancellationToken.None);
        Assert.InRange(maskedResult.Outputs["saturationRatio"].Require<double>("saturationRatio"), .11, .14);
        Assert.Equal(0d, maskedResult.Outputs["darkRatio"].Require<double>("darkRatio"), 6);

        // 噪声图必须报出更大的 noiseSigma
        using var flat = new Mat(48, 48, MatType.CV_8UC1, Scalar.All(120));
        using var noisy = NoisyStep(48, 48, 6);
        var flatResult = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(flat.Clone())) }),
            Def("image.qualityMetrics"), CancellationToken.None);
        var noisyResult = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(noisy.Clone())) }),
            Def("image.qualityMetrics"), CancellationToken.None);
        Assert.True(noisyResult.Outputs["noiseSigma"].Require<double>("noiseSigma")
            > flatResult.Outputs["noiseSigma"].Require<double>("noiseSigma") + .5);
    }

    // ── 位深映射 ────────────────────────────────────────────────────
    [Fact]
    public async Task DepthScale_MapsFullRange_AndHonoursInputBits()
    {
        using var source = new Mat(8, 8, MatType.CV_16UC1, Scalar.All(32768));
        using var vision = VisionImage.Own(source.Clone());
        var to8 = await new DepthScaleNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(vision) }),
            Def("image.depthScale", """{"outputBits":"8"}"""), CancellationToken.None);
        Assert.InRange(to8.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(0, 0), 126, 129);
        Assert.Equal(8L, to8.Outputs["outputBits"].Require<long>("outputBits"));

        // 12 位数据装在 16 位容器里：显式 inputBits=12 才能整幅拉满
        using var twelve = new Mat(8, 8, MatType.CV_16UC1, Scalar.All(4095));
        using var twelveVision = VisionImage.Own(twelve.Clone());
        var scaled = await new DepthScaleNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(twelveVision) }),
            Def("image.depthScale", """{"inputBits":12,"outputBits":"8"}"""), CancellationToken.None);
        Assert.Equal(255, scaled.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(0, 0));
        Assert.Equal(255d / 4095, scaled.Outputs["scaleUsed"].Require<double>("scaleUsed"), 4);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new DepthScaleNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(new Mat(8, 8, MatType.CV_32FC1, Scalar.All(1)))) }),
                Def("image.depthScale"), CancellationToken.None));
    }

    // ── 通道混合 ────────────────────────────────────────────────────
    [Fact]
    public async Task ChannelMix_UsesWeights_AndRejectsZeroSum()
    {
        using var source = FlatBgr(10, 20, 30);
        using var vision = VisionImage.Own(source.Clone());
        var result = await new ChannelMixNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(vision) }),
            Def("image.channelMix", """{"weight1":0.114,"weight2":0.587,"weight3":0.299,"normalize":true}"""), CancellationToken.None);
        Assert.InRange(result.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(0, 0), 21, 22);
        Assert.Equal(3L, result.Outputs["channels"].Require<long>("channels"));

        // 红减蓝：负权是允许的，只要总和不被 normalize 归零
        using var contrast = FlatBgr(30, 30, 200);
        using var contrastVision = VisionImage.Own(contrast.Clone());
        var redMinusBlue = await new ChannelMixNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(contrastVision) }),
            Def("image.channelMix", """{"weight1":-1,"weight2":0,"weight3":1,"normalize":false}"""), CancellationToken.None);
        Assert.Equal(170, redMinusBlue.Outputs["image"].Require<VisionImage>("image").Mat.At<byte>(0, 0));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ChannelMixNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(contrast.Clone())) }),
                Def("image.channelMix", """{"weight1":-1,"weight2":0,"weight3":1,"normalize":true}"""), CancellationToken.None));
    }

    // ── ROI 端口 / 像素预算 / 质量门控 ──────────────────────────────
    [Fact]
    public async Task Filter_RoiPortOverridesLocalParameter_AndClearsOutside()
    {
        // 参数 ROI 选左半，端口 ROI 选右半：只有端口 ROI 里的像素允许非零。
        using var source = Gradient(32, 16);
        using var input = VisionImage.Own(source.Clone());
        var result = await new ImageFilterNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = VisionValue.Image(input),
                ["roi"] = VisionValue.Roi(new VisionRoi(VisionRoiType.Rectangle, 16, 0, 16, 16))
            }),
            Def("image.filter", """{"method":"gaussian","kernelSize":3,"roi":{"type":"Rectangle","x":0,"y":0,"width":16,"height":16}}"""),
            CancellationToken.None);

        using var output = result.Outputs["image"].Require<VisionImage>("image");
        Assert.True(output.Mat.At<byte>(8, 24) > 0, "端口 ROI 内应保留滤波结果。");
        Assert.Equal(0, output.Mat.At<byte>(8, 8));
        Assert.Contains("\"inputDepth\":\"CV_8U\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task Morphology_RoiPortClearsOutside()
    {
        using var source = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(255));
        using var input = VisionImage.Own(source.Clone());
        var result = await new MorphologyNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = VisionValue.Image(input),
                ["roi"] = VisionValue.Roi(new VisionRoi(VisionRoiType.Rectangle, 8, 8, 16, 16))
            }),
            Def("image.morphology", """{"operation":"erode","kernelSize":3,"iterations":1,"inputMode":"binary"}"""),
            CancellationToken.None);

        using var output = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(255, output.Mat.At<byte>(16, 16));
        Assert.Equal(0, output.Mat.At<byte>(2, 2));
    }

    [Fact]
    public async Task PreprocessNodes_RejectPixelBudgetBeforeAllocation()
    {
        using var source = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(128));
        using var input = VisionImage.Own(source.Clone());
        var context = Ctx(new() { ["image"] = VisionValue.Image(input) });

        var threshold = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ThresholdNode().ExecuteAsync(
                context, Def("image.threshold", """{"mode":"manual","maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.threshold.pixelBudgetExceeded", threshold.Message);

        var filter = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageFilterNode().ExecuteAsync(
                context, Def("image.filter", """{"method":"gaussian","maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.filter.pixelBudgetExceeded", filter.Message);

        var morphology = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new MorphologyNode().ExecuteAsync(
                context, Def("image.morphology", """{"operation":"dilate","maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.morphology.pixelBudgetExceeded", morphology.Message);
    }

    [Fact]
    public async Task QualityMetrics_GateReportsViolations_AndFailsOnDemand()
    {
        using var flat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(128));

        var reported = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(flat.Clone())) }),
            Def("image.qualityMetrics", """{"minContrast":10,"qualityPolicy":"report"}"""), CancellationToken.None);
        Assert.False(Convert.ToBoolean(reported.Outputs["qualityPassed"].Value));
        Assert.Equal(1L, reported.Outputs["qualityViolationCount"].Require<long>("qualityViolationCount"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new QualityMetricsNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(flat.Clone())) }),
                Def("image.qualityMetrics", """{"minContrast":10,"qualityPolicy":"fail"}"""), CancellationToken.None));
        Assert.Contains("qualityGateFailed", error.Message);
        Assert.Contains("minContrast", error.Message);
    }

    [Fact]
    public async Task Filter_ReportsBeforeAfterQualityWhenAsked()
    {
        using var noisy = NoisyStep(64, 64, 20);
        var result = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(noisy.Clone())) }),
            Def("image.filter", """{"method":"gaussian","kernelSize":5,"reportQualityDelta":true}"""), CancellationToken.None);

        using var document = JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));
        var root = document.RootElement;
        Assert.True(root.GetProperty("qualityDeltaReported").GetBoolean());
        Assert.True(root.GetProperty("afterNoiseSigma").GetDouble() < root.GetProperty("beforeNoiseSigma").GetDouble(),
            "高斯滤波后的噪声估计应低于处理前。");
        Assert.True(root.GetProperty("beforeContrast").GetDouble() > 0);
    }

    [Fact]
    public async Task Clahe_ReportsSchemaAndContrastGain()
    {
        using var lowContrast = new Mat(64, 64, MatType.CV_8UC1);
        for (var y = 0; y < 64; y++)
            for (var x = 0; x < 64; x++)
                lowContrast.Set(y, x, (byte)(110 + x % 16));

        var result = await new ClaheNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(lowContrast.Clone())) }),
            Def("image.clahe", """{"clipLimit":4,"tilesX":4,"tilesY":4,"colorMode":"gray","reportQualityDelta":true}"""),
            CancellationToken.None);

        using var document = JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("clahe", root.GetProperty("algorithm").GetString());
        Assert.True(root.GetProperty("qualityDeltaReported").GetBoolean());
        Assert.True(root.GetProperty("afterContrast").GetDouble() > root.GetProperty("beforeContrast").GetDouble(),
            "CLAHE 在低对比度图上的 P95-P5 应上升。");
    }

    [Fact]
    public async Task EnhancementNodes_RejectPixelBudgetBeforeAllocation()
    {
        using var source = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(120));

        var clahe = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ClaheNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) }),
                Def("image.clahe", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.clahe.pixelBudgetExceeded", clahe.Message);

        var contrast = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ContrastNormalizeNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) }),
                Def("image.contrastNormalize", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.contrastNormalize.pixelBudgetExceeded", contrast.Message);

        var illumination = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new IlluminationNormalizeNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) }),
                Def("image.illuminationNormalize", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.illuminationNormalize.pixelBudgetExceeded", illumination.Message);

        var convolve = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CustomConvolutionNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(source.Clone())) }),
                Def("image.convolve", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.convolve.pixelBudgetExceeded", convolve.Message);
    }

    [Fact]
    public async Task ColorAndDepthNodes_RejectPixelBudgetBeforeAllocation()
    {
        using var gray = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(120));
        using var bgr = new Mat(100, 100, MatType.CV_8UC3, new Scalar(120, 120, 120));

        var channel = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ChannelExtractNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(gray.Clone())) }),
                Def("image.channel", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.channel.pixelBudgetExceeded", channel.Message);

        var mix = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ChannelMixNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(gray.Clone())) }),
                Def("image.channelMix", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.channelMix.pixelBudgetExceeded", mix.Message);

        var balance = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new WhiteBalanceNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(bgr.Clone())) }),
                Def("image.whiteBalance", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.whiteBalance.pixelBudgetExceeded", balance.Message);

        var depth = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new DepthScaleNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(gray.Clone())) }),
                Def("image.depthScale", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.depthScale.pixelBudgetExceeded", depth.Message);

        var sharpen = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ImageSharpenNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(gray.Clone())) }),
                Def("image.sharpen", """{"maxPixels":1000}"""), CancellationToken.None));
        Assert.Contains("image.sharpen.pixelBudgetExceeded", sharpen.Message);
    }
}
