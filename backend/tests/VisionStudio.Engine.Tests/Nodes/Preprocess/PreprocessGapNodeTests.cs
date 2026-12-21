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

        // 16 位输入保留 CV_16U 精度；32 位浮点输入仍被明确拒绝
        var res16 = await new ClaheNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(new Mat(8, 8, MatType.CV_16UC1, Scalar.All(1000)))) }),
            Def("image.clahe", """{"clipLimit":0,"tilesX":4,"tilesY":4}"""), CancellationToken.None);
        using var out16 = res16.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, out16.Mat.Depth());
        Assert.True(res16.Outputs["clipLimit"].Require<double>("clipLimit") >= 0.5);
        Assert.True(res16.Outputs["noiseAmplification"].Require<double>("noiseAmplification") >= 0);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ClaheNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(new Mat(8, 8, MatType.CV_32FC1, Scalar.All(1)))) }),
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
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(new Mat(8, 8, MatType.CV_64FC1, Scalar.All(1)))) }),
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

    [Fact]
    public async Task WhiteBalance_GrayCard_ColorDeviation_AndCameraWbRecord()
    {
        using var biased = VisionImage.Own(new Mat(32, 32, MatType.CV_8UC3, new Scalar(80, 120, 180)));
        biased.SetMetadata(new Dictionary<string, string>
        {
            ["cameraWbMode"] = "Manual",
            ["cameraGainR"] = "1.42"
        });
        var roi = new VisionRoi(VisionRoiType.Rectangle, X: 4, Y: 4, Width: 16, Height: 16);

        var res = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(biased), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.whiteBalance", """{"mode":"grayCard","roiMode":"estimateAndApplyFullImage"}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        var devBefore = res.Outputs["colorDeviationBefore"].Require<double>("colorDeviationBefore");
        var devAfter = res.Outputs["colorDeviationAfter"].Require<double>("colorDeviationAfter");
        var devDelta = res.Outputs["colorDeviationDelta"].Require<double>("colorDeviationDelta");
        Assert.True(devBefore > 10d);
        Assert.True(devAfter < devBefore);
        Assert.True(devDelta < 0d);

        var recordJson = res.Outputs["cameraWbRecordJson"].Require<string>("cameraWbRecordJson");
        using var recordDoc = JsonDocument.Parse(recordJson);
        Assert.Equal("graycard", recordDoc.RootElement.GetProperty("mode").GetString());
        Assert.False(recordDoc.RootElement.GetProperty("locked").GetBoolean());
        Assert.Equal("1.42", recordDoc.RootElement.GetProperty("cameraMetadata").GetProperty("cameraGainR").GetString());
        Assert.Equal("graycard", outImg.Metadata["whiteBalanceMode"]);

        var gainR = res.Outputs["gainR"].Require<double>("gainR");
        var gainG = res.Outputs["gainG"].Require<double>("gainG");
        var gainB = res.Outputs["gainB"].Require<double>("gainB");
        var locked = await new WhiteBalanceNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(biased) }),
            Def("image.whiteBalance", $$"""{"mode":"locked","lockedR":{{gainR}},"lockedG":{{gainG}},"lockedB":{{gainB}}}"""),
            CancellationToken.None);
        using var lockedImg = locked.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("true", lockedImg.Metadata["whiteBalanceLocked"]);
        Assert.Equal(gainR, locked.Outputs["gainR"].Require<double>("gainR"), 6);
    }

    [Fact]
    public async Task Clahe_SupportsMaskPort_AutoClipLimit_16BitColor_AndContrastMetrics()
    {
        using var img16 = new Mat(32, 32, MatType.CV_16UC3);
        for (var y = 0; y < 32; y++)
            for (var x = 0; x < 32; x++)
                img16.Set(y, x, new Vec3w((ushort)(1000 + x * 100), (ushort)(2000 + x * 150), (ushort)(3000 + y * 150)));
        using var maskMat = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(maskMat, new Rect(4, 4, 24, 24), Scalar.All(255), -1);

        var res = await new ClaheNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = VisionValue.Image(VisionImage.Own(img16.Clone())),
                ["mask"] = VisionValue.Image(VisionImage.Own(maskMat.Clone()))
            }),
            Def("image.clahe", """{"clipLimit":0,"tilesX":4,"tilesY":4,"colorMode":"luminance","reportQualityDelta":true}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, outImg.Mat.Depth());
        Assert.Equal(3, outImg.Mat.Channels());
        Assert.True(res.Outputs["clipLimit"].Require<double>("clipLimit") >= 0.5);
        Assert.True(res.Outputs["noiseAmplification"].Require<double>("noiseAmplification") >= 0);
        Assert.True(res.Outputs["localContrastRatio"].Require<double>("localContrastRatio") > 0);
        Assert.True(res.Outputs["globalContrastRatio"].Require<double>("globalContrastRatio") > 0);
        Assert.False(string.IsNullOrWhiteSpace(res.Outputs["qualityDelta"].Require<string>("qualityDelta")));
    }

    [Fact]
    public async Task ContrastNormalize_ZScore_LockedReference_MultiChannel16Bit_AndIgnoreBackground()
    {
        // Z-score + ignoreZeroBackground + mask
        using var mat = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mat, new Rect(4, 4, 8, 8), Scalar.All(100), -1);
        Cv2.Rectangle(mat, new Rect(8, 4, 4, 8), Scalar.All(200), -1);
        var zRes = await new ContrastNormalizeNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(mat.Clone())) }),
            Def("image.contrastNormalize", """{"method":"zscore","ignoreZeroBackground":true,"outputMin":0,"outputMax":255}"""),
            CancellationToken.None);
        using var zOut = zRes.Outputs["image"].Require<VisionImage>("image");
        Assert.True(zRes.Outputs["dynamicRangeBefore"].Require<double>("dynamicRangeBefore") > 90);
        Assert.True(zRes.Outputs["dynamicRangeRatio"].Require<double>("dynamicRangeRatio") > 0);
        Assert.True(zRes.Outputs["clippedRatio"].Require<double>("clippedRatio") >= 0);
        Assert.Equal(1L, zRes.Outputs["warningCount"].Require<long>("warningCount")); // auto mode emits per-frame drift warning

        // Locked reference mode prevents per-frame drift (warningCount=0, exact scaleUsed/offsetUsed)
        var locked = await new ContrastNormalizeNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(mat.Clone())) }),
            Def("image.contrastNormalize", """{"method":"minmax","referenceMode":"locked","lockedMin":50,"lockedMax":150,"outputMin":0,"outputMax":255}"""),
            CancellationToken.None);
        using var lockedOut = locked.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(0L, locked.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Equal(2.55, locked.Outputs["scaleUsed"].Require<double>("scaleUsed"), 6);
        Assert.True(locked.Outputs["clippedRatio"].Require<double>("clippedRatio") > 0);

        // Multi-channel 16-bit perChannel preserves 16-bit and 3 channels
        using var color16 = new Mat(8, 8, MatType.CV_16UC3, new Scalar(1000, 2000, 3000));
        Cv2.Rectangle(color16, new Rect(0, 0, 4, 8), new Scalar(10000, 20000, 30000), -1);
        var res16 = await new ContrastNormalizeNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(color16)) }),
            Def("image.contrastNormalize", """{"channelMode":"perChannel","outputMin":0,"outputMax":65535}"""),
            CancellationToken.None);
        using var out16 = res16.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, out16.Mat.Depth());
        Assert.Equal(3, out16.Mat.Channels());
    }

    [Fact]
    public async Task IlluminationNormalize_FlatField_Subtract_NonUniformity_Drift_AndOverexposure()
    {
        // Uneven gradient illumination: left 60, right 200
        using var gradient = new Mat(32, 64, MatType.CV_8UC1);
        using var flatField = new Mat(32, 64, MatType.CV_8UC1);
        for (var y = 0; y < 32; y++)
            for (var x = 0; x < 64; x++)
            {
                var bg = (byte)(60 + 140 * x / 63);
                gradient.Set(y, x, bg);
                flatField.Set(y, x, bg);
            }
        var ffVision = VisionImage.Own(flatField.Clone());
        ffVision.SetMetadata(new Dictionary<string, string> { ["flatFieldVersion"] = "ff-2026.12" });

        // Flat-field division flattens gradient and records version
        var ffRes = await new IlluminationNormalizeNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = VisionValue.Image(VisionImage.Own(gradient.Clone())),
                ["flatField"] = VisionValue.Image(ffVision)
            }),
            Def("image.illuminationNormalize", """{"windowSize":15,"targetMean":128,"referenceMean":80,"maxDriftRatio":0.2}"""),
            CancellationToken.None);
        using var ffOut = ffRes.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("ff-2026.12", ffRes.Outputs["flatFieldVersion"].Require<string>("flatFieldVersion"));
        Assert.True(ffRes.Outputs["nonUniformityBefore"].Require<double>("nonUniformityBefore") > 0.2);
        Assert.True(ffRes.Outputs["nonUniformityAfter"].Require<double>("nonUniformityAfter") < 0.05);
        Assert.True(ffRes.Outputs["illuminationDrift"].Require<double>("illuminationDrift") > 0.2);
        Assert.True(ffRes.Outputs["warningCount"].Require<long>("warningCount") >= 1);
        Assert.False(string.IsNullOrWhiteSpace(ffRes.Outputs["distributionBeforeJson"].Require<string>("distributionBeforeJson")));
        Assert.False(string.IsNullOrWhiteSpace(ffRes.Outputs["distributionAfterJson"].Require<string>("distributionAfterJson")));

        // Low-frequency subtraction with gaussian estimator + reflect101 + overexposure warning
        var subRes = await new IlluminationNormalizeNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(gradient.Clone())) }),
            Def("image.illuminationNormalize", """{"operation":"subtract","backgroundEstimator":"gaussian","borderMode":"reflect101","windowSize":15,"targetMean":255,"overexposureWarningThreshold":0.01}"""),
            CancellationToken.None);
        using var subOut = subRes.Outputs["image"].Require<VisionImage>("image");
        Assert.True(subRes.Outputs["warningCount"].Require<long>("warningCount") >= 1);
    }

    [Fact]
    public async Task QualityMetrics_ExtendedMetrics_AndPassWarnFailPolicies()
    {
        using var img = new Mat(32, 32, MatType.CV_8UC3, new Scalar(60, 100, 180));
        Cv2.Rectangle(img, new Rect(8, 8, 16, 16), new Scalar(220, 220, 220), -1);

        var passRes = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(img.Clone())) }),
            Def("image.qualityMetrics", """{"qualityPolicy":"pass","minContrast":10}"""),
            CancellationToken.None);
        Assert.True(passRes.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("pass", passRes.Outputs["qualityStatus"].Require<string>("qualityStatus"));
        Assert.True(passRes.Outputs["dynamicRange"].Require<double>("dynamicRange") > 50);
        Assert.True(passRes.Outputs["edgeDensity"].Require<double>("edgeDensity") > 0);
        Assert.True(passRes.Outputs["blurScore"].Require<double>("blurScore") is > 0 and <= 1);
        Assert.True(passRes.Outputs["brightnessUniformity"].Require<double>("brightnessUniformity") is >= 0 and <= 1);
        Assert.True(passRes.Outputs["textureStrength"].Require<double>("textureStrength") > 0);
        Assert.True(passRes.Outputs["colorDeviation"].Require<double>("colorDeviation") > 0);
        Assert.True(double.IsFinite(passRes.Outputs["snr"].Require<double>("snr")));

        var warnRes = await new QualityMetricsNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(img.Clone())) }),
            Def("image.qualityMetrics", """{"qualityPolicy":"warn","minContrast":250}"""),
            CancellationToken.None);
        Assert.False(warnRes.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("warn", warnRes.Outputs["qualityStatus"].Require<string>("qualityStatus"));
        Assert.Equal(1L, warnRes.Outputs["qualityViolationCount"].Require<long>("qualityViolationCount"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new QualityMetricsNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(img.Clone())) }),
                Def("image.qualityMetrics", """{"qualityPolicy":"fail","minContrast":250}"""),
                CancellationToken.None).AsTask());
    }

    [Fact]
    public async Task ImageFilter_MeanGuided_16BitFloat_Adaptive_KernelBudget_AndEdgeLoss()
    {
        using var step = NoisyStep(64, 64, noise: 18);

        // Mean filter + edgeLossRatio + reportQualityDelta
        var meanRes = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(step.Clone())) }),
            Def("image.filter", """{"method":"mean","kernelSize":7,"borderType":"reflect101","reportQualityDelta":true}"""),
            CancellationToken.None);
        using var meanOut = meanRes.Outputs["image"].Require<VisionImage>("image");
        Assert.True(meanRes.Outputs["edgeLossRatio"].Require<double>("edgeLossRatio") > 0);
        Assert.False(string.IsNullOrWhiteSpace(meanRes.Outputs["qualityDelta"].Require<string>("qualityDelta")));

        // Guided filter preserves edges better (lower edgeLossRatio than mean) and supports 16-bit & float32
        var guidedRes = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(step.Clone())) }),
            Def("image.filter", """{"method":"guided","kernelSize":7,"guidedEps":0.005,"parameterMode":"adaptive","reportQualityDelta":true}"""),
            CancellationToken.None);
        using var guidedOut = guidedRes.Outputs["image"].Require<VisionImage>("image");
        Assert.True(guidedRes.Outputs["edgeLossRatio"].Require<double>("edgeLossRatio") < meanRes.Outputs["edgeLossRatio"].Require<double>("edgeLossRatio"));

        using var img16 = new Mat(16, 16, MatType.CV_16UC1, Scalar.All(25000));
        var guided16 = await new ImageFilterNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(img16)) }),
            Def("image.filter", """{"method":"guided","kernelSize":5}"""),
            CancellationToken.None);
        using var out16 = guided16.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, out16.Mat.Depth());

        // Kernel ops budget rejects oversized kernel before filtering
        var budgetEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageFilterNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(step.Clone())) }),
                Def("image.filter", """{"method":"gaussian","kernelSize":15,"maxKernelOps":10000}"""),
                CancellationToken.None).AsTask());
        Assert.Contains("kernelBudgetExceeded", budgetEx.Message);
    }

    [Fact]
    public async Task ImageSharpen_Methods_Threshold_EdgeProtection_Overshoot_AndMeasurementCap()
    {
        using var step = NoisyStep(48, 48, noise: 10);

        // Unsharp without edge protection produces overshoot & ringing
        var unsharp = await new ImageSharpenNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(step.Clone())) }),
            Def("image.sharpen", """{"method":"unsharp","windowSize":5,"amount":3.0,"edgeProtection":false}"""),
            CancellationToken.None);
        using var _ = unsharp.Outputs["image"].Require<VisionImage>("image");
        Assert.True(unsharp.Outputs["overshootRatio"].Require<double>("overshootRatio") > 0);
        Assert.True(unsharp.Outputs["noiseAmplification"].Require<double>("noiseAmplification") > 0);
        Assert.Equal("displayOnly", unsharp.Outputs["usageScope"].Require<string>("usageScope"));

        // Edge protection eliminates 3x3 neighborhood overshoot
        var protectedRes = await new ImageSharpenNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(step.Clone())) }),
            Def("image.sharpen", """{"method":"highBoost","windowSize":5,"amount":3.0,"threshold":15,"edgeProtection":true}"""),
            CancellationToken.None);
        using var __ = protectedRes.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(0d, protectedRes.Outputs["overshootRatio"].Require<double>("overshootRatio"), 6);
        Assert.Equal(0d, protectedRes.Outputs["ringingRatio"].Require<double>("ringingRatio"), 6);

        // Laplacian + usageScope=measurement caps gain to metrologyMaxAmount and warns
        var metrologyRes = await new ImageSharpenNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(step.Clone())) }),
            Def("image.sharpen", """{"method":"laplacian","amount":4.0,"usageScope":"measurement","metrologyMaxAmount":0.75}"""),
            CancellationToken.None);
        using var ___ = metrologyRes.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("measurement", metrologyRes.Outputs["usageScope"].Require<string>("usageScope"));
        Assert.Equal(0.75, metrologyRes.Outputs["amountUsed"].Require<double>("amountUsed"), 6);
        Assert.True(metrologyRes.Outputs["warningCount"].Require<long>("warningCount") >= 1);
    }

    [Fact]
    public async Task ImageFlip_Handedness_RoiAndCalibrationSync_AndCoordinateWarnings()
    {
        using var mat = new Mat(20, 40, MatType.CV_8UC1, Scalar.All(10));
        using var img = VisionImage.Own(mat);
        var calJson = JsonSerializer.Serialize(new CameraCalibrationModel(
            40, 20, [[500.0, 0.0, 12.0], [0.0, 500.0, 8.0], [0.0, 0.0, 1.0]], new double[5], 0.1));
        img.SetMetadata(new Dictionary<string, string> { ["calibrationJson"] = calJson });
        var roi = new VisionRoi(VisionRoiType.Rectangle, X: 4, Y: 2, Width: 10, Height: 6);

        var hRes = await new ImageFlipNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.flip", """{"mode":"horizontal"}"""),
            CancellationToken.None);
        using var hOut = hRes.Outputs["image"].Require<VisionImage>("image");
        Assert.True(hRes.Outputs["handednessChanged"].Require<bool>("handednessChanged"));
        Assert.Equal("flipped-x-handedness-inverted", hRes.Outputs["axisOrientation"].Require<string>("axisOrientation"));
        Assert.False(string.IsNullOrWhiteSpace(hRes.Outputs["transformMatrixJson"].Require<string>("transformMatrixJson")));

        var flippedRoi = hRes.Outputs["flippedRoi"].Require<VisionRoi>("flippedRoi");
        Assert.Equal(26.0, flippedRoi.X!.Value, 6); // 40 - (4 + 10)
        Assert.Equal(2.0, flippedRoi.Y!.Value, 6);

        var updatedCal = JsonSerializer.Deserialize<CameraCalibrationModel>(hOut.Metadata["calibrationJson"])!;
        Assert.Equal(27.0, updatedCal.CameraMatrix[0][2], 6); // 40 - 1 - 12

        using var diagDoc = JsonDocument.Parse(hRes.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        var warnings = diagDoc.RootElement.GetProperty("warnings").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains(warnings, w => w!.Contains("image-coordinate-handedness-inverted"));
        Assert.Contains(warnings, w => w!.Contains("robot-coordinate-handeye-recalibration-required"));

        // Both mode preserves handedness
        var bothRes = await new ImageFlipNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img) }),
            Def("image.flip", """{"mode":"both"}"""),
            CancellationToken.None);
        using var _ = bothRes.Outputs["image"].Require<VisionImage>("image");
        Assert.False(bothRes.Outputs["handednessChanged"].Require<bool>("handednessChanged"));

        // geometrySyncPolicy=fail rejects mirror flip on calibrated image
        var syncEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageFlipNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(img) }),
                Def("image.flip", """{"mode":"vertical","geometrySyncPolicy":"fail"}"""),
                CancellationToken.None).AsTask());
        Assert.Contains("geometrySyncRequired", syncEx.Message);
    }

    [Fact]
    public async Task ImageWarpAffine_NearSingular_Inverse_Tiled_Components_AndRoi()
    {
        using var mat = new Mat(128, 128, MatType.CV_8UC1, Scalar.All(80));
        Cv2.Rectangle(mat, new Rect(32, 32, 48, 48), Scalar.All(220), -1);
        using var img = VisionImage.Own(mat);

        // Near-singular matrix rejected
        var nearSingular = new VisionTransform2D("CurrentImage", "Target", "px", 1, 0, 0, 0, 1e-9, 0, 0, 0, 1);
        var singEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ImageWarpAffineNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(img), ["transform"] = VisionValue.Transform(nearSingular) }),
                Def("image.warpAffine", "{}"),
                CancellationToken.None).AsTask());
        Assert.Contains("nearSingularMatrix", singEx.Message);

        // Tiled cubic warp with inverse mapping, shear/scale/rotation decomposition, validMask, and warpedRoi
        var affine = new VisionTransform2D("CurrentImage", "Target", "px", 1.0, 0.1, 5.0, 0.0, 1.0, -3.0, 0, 0, 1);
        var roi = new VisionRoi(VisionRoiType.Rectangle, X: 20, Y: 20, Width: 30, Height: 30);
        var res = await new ImageWarpAffineNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img), ["transform"] = VisionValue.Transform(affine), ["roi"] = VisionValue.Roi(roi) }),
            Def("image.warpAffine", """{"interpolation":"cubic","mappingDirection":"inverse","borderMode":"reflect","tileSize":64}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        using var validMask = res.Outputs["validMask"].Require<VisionImage>("validMask");
        Assert.Equal(4L, Convert.ToInt64(res.Summary["tileCount"]));
        Assert.True(Cv2.CountNonZero(validMask.Mat) > 0);
        Assert.True(res.Outputs.ContainsKey("warpedRoi"));

        var compJson = res.Outputs["affineComponentsJson"].Require<string>("affineComponentsJson");
        using var compDoc = JsonDocument.Parse(compJson);
        Assert.Equal("inverse", compDoc.RootElement.GetProperty("mappingDirection").GetString());
        Assert.InRange(Math.Abs(compDoc.RootElement.GetProperty("shear").GetDouble()), 0.05, 0.15);
    }

    [Fact]
    public async Task PolarUnwrap_Resolutions_CenterOffset_InversePoints_AndNonCircularWarning()
    {
        // Off-center ring: ring centered at (60, 60) but unwrapped at (72, 60) -> triggers non-circular/offcenter warning
        using var ring = Ring(60, 60, 20, 30, size: 120);
        using var img = VisionImage.Own(ring);

        var stripPts = new VisionPoint2D[] { new(0, 0), new(18, 10) };
        var res = await new PolarUnwrapNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(img), ["stripPoints"] = VisionValue.PointList(stripPts) }),
            Def("image.polarUnwrap",
                """{"centerX":60,"centerY":60,"centerOffsetX":12,"centerOffsetY":0,"innerRadius":10,"outerRadius":50,"radialSamples":40,"angularSamples":36,"angleStartDeg":0,"angleSweepDeg":360,"direction":"clockwise"}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        using var validMask = res.Outputs["validMask"].Require<VisionImage>("validMask");
        Assert.Equal(1.0, res.Outputs["radialResolutionPx"].Require<double>("radialResolutionPx"), 6);
        Assert.Equal(10.0, res.Outputs["angularResolutionDeg"].Require<double>("angularResolutionDeg"), 6);
        Assert.Equal(72.0, res.Outputs["centerX"].Require<double>("centerX"), 6);
        Assert.False(string.IsNullOrWhiteSpace(res.Outputs["inverseMapJson"].Require<string>("inverseMapJson")));
        Assert.True(res.Outputs["warningCount"].Require<long>("warningCount") >= 1);

        var sourcePts = res.Outputs["sourcePoints"].Require<IReadOnlyList<VisionPoint2D>>("sourcePoints");
        Assert.Equal(2, sourcePts.Count);
        // u=0, v=0 -> angle = 5 deg, r = 10.5 -> x = 72 + 10.5 * cos(5deg) ~ 82.46
        Assert.InRange(sourcePts[0].X, 82.0, 83.0);
    }

    [Fact]
    public async Task DepthScale_32F_Units_InvalidDepth_Confidence_Clipping_AndStats()
    {
        // 16U camera raw units: 0=invalid, 1000..4000 (depthScaleToMm=0.5 -> 500..2000 mm -> 0.5..2.0 m)
        using var depth16 = new Mat(2, 4, MatType.CV_16UC1);
        depth16.Set(0, 0, (ushort)0);     // invalid sentinel
        depth16.Set(0, 1, (ushort)1000);  // 0.5 m
        depth16.Set(0, 2, (ushort)2000);  // 1.0 m
        depth16.Set(0, 3, (ushort)3000);  // 1.5 m
        depth16.Set(1, 0, (ushort)4000);  // 2.0 m
        depth16.Set(1, 1, (ushort)2500);  // 1.25 m (low confidence -> excluded)
        depth16.Set(1, 2, (ushort)10000); // 5.0 m (exceeds maxDepthClip=2.5 -> invalidated)
        depth16.Set(1, 3, (ushort)2000);  // 1.0 m

        using var conf = new Mat(2, 4, MatType.CV_8UC1, Scalar.All(255));
        conf.Set(1, 1, (byte)10); // below minConfidence=50

        using var srcImg = VisionImage.Own(depth16);
        srcImg.SetMetadata(new Dictionary<string, string> { ["cameraDepthCal"] = "depth-cal-v1" });

        var res = await new DepthScaleNode().ExecuteAsync(
            Ctx(new()
            {
                ["image"] = VisionValue.Image(srcImg),
                ["confidence"] = VisionValue.Image(VisionImage.Own(conf))
            }),
            Def("image.depthScale",
                """{"outputBits":"32f","inputUnit":"raw","outputUnit":"m","depthScaleToMm":0.5,"ignoreInvalidDepth":true,"invalidDepthValue":0,"minConfidence":50,"minDepthClip":0.1,"maxDepthClip":2.5,"depthClipMode":"invalidate"}"""),
            CancellationToken.None);

        using var outImg = res.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_32F, outImg.Mat.Depth());
        Assert.Equal("m", res.Outputs["depthUnit"].Require<string>("depthUnit"));
        Assert.Equal("m", outImg.Metadata["depthUnit"]);
        Assert.Equal("depth-cal-v1", outImg.Metadata["cameraDepthCal"]);
        // 5 valid pixels out of 8 (0, low-conf, and 5.0m excluded)
        Assert.Equal(5.0 / 8.0, res.Outputs["validDepthRatio"].Require<double>("validDepthRatio"), 6);
        Assert.Equal(0.5, res.Outputs["minDepth"].Require<double>("minDepth"), 4);
        Assert.Equal(2.0, res.Outputs["maxDepth"].Require<double>("maxDepth"), 4);
        Assert.Equal(1.0, res.Outputs["medianDepth"].Require<double>("medianDepth"), 4);
    }

    [Fact]
    public async Task ImageDistanceTransform_Chessboard_MaxPoint_Unit_Stats_AndBitDepths()
    {
        using var mask = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mask, new Rect(6, 6, 20, 20), Scalar.All(255), -1);

        var cRes = await new ImageDistanceTransformNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(mask.Clone())) }),
            Def("image.distanceTransform", """{"distanceType":"c","maskSize":3,"mode":"foreground"}"""),
            CancellationToken.None);
        using var cOut = cRes.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_32F, cOut.Mat.Depth());
        Assert.Equal("px", cRes.Outputs["distanceUnit"].Require<string>("distanceUnit"));
        var maxPt = cRes.Outputs["maxDistancePoint"].Require<VisionPoint2D>("maxDistancePoint");
        Assert.InRange(maxPt.X, 14, 17);
        Assert.InRange(maxPt.Y, 14, 17);
        Assert.False(string.IsNullOrWhiteSpace(cRes.Outputs["distanceStatsJson"].Require<string>("distanceStatsJson")));

        // Explicit 16-bit output
        var u16Res = await new ImageDistanceTransformNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(mask.Clone())) }),
            Def("image.distanceTransform", """{"distanceType":"l2","outputBitDepth":"16"}"""),
            CancellationToken.None);
        using var u16Out = u16Res.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, u16Out.Mat.Depth());
    }

    [Fact]
    public async Task ImageGradient_Laplacian_Components_AngleRange_Histogram_AndEdgeQuality()
    {
        using var step = NoisyStep(32, 32, noise: 0); // vertical step at x=16

        var sobelRes = await new ImageGradientNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(step.Clone())) }),
            Def("image.gradient", """{"operator":"sobel","component":"x","angleRange":"0_180","borderType":"replicate","histogramBins":9,"emitComponents":true}"""),
            CancellationToken.None);
        using var sOut = sobelRes.Outputs["image"].Require<VisionImage>("image");
        using var dirOut = sobelRes.Outputs["direction"].Require<VisionImage>("direction");
        using var gx = sobelRes.Outputs["gradX"].Require<VisionImage>("gradX");
        using var gy = sobelRes.Outputs["gradY"].Require<VisionImage>("gradY");
        Assert.True(sobelRes.Outputs["edgeDensity"].Require<double>("edgeDensity") > 0);
        Assert.False(string.IsNullOrWhiteSpace(sobelRes.Outputs["edgeQualityJson"].Require<string>("edgeQualityJson")));
        using var histDoc = JsonDocument.Parse(sobelRes.Outputs["directionHistogramJson"].Require<string>("directionHistogramJson"));
        Assert.Equal("0_180", histDoc.RootElement.GetProperty("angleRange").GetString());
        Assert.Equal(9, histDoc.RootElement.GetProperty("bins").GetInt32());

        // Laplacian 16-bit
        using var img16 = new Mat(24, 24, MatType.CV_16UC1, Scalar.All(1000));
        Cv2.Rectangle(img16, new Rect(8, 8, 8, 8), Scalar.All(40000), -1);
        var lapRes = await new ImageGradientNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(img16)) }),
            Def("image.gradient", """{"operator":"laplacian","kernelSize":3}"""),
            CancellationToken.None);
        using var lapOut = lapRes.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(MatType.CV_16U, lapOut.Mat.Depth());
        Assert.True(lapRes.Outputs["maxMagnitude"].Require<double>("maxMagnitude") > 0);
    }

    [Fact]
    public async Task ImageInpaint_Telea_NS_Harmonic_MaskValidation_Boundary_Provenance_AndMetrologyGuard()
    {
        using var img = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(120));
        Cv2.Rectangle(img, new Rect(12, 12, 8, 8), Scalar.All(10), -1);
        using var mask = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(mask, new Rect(12, 12, 8, 8), Scalar.All(255), -1);

        foreach (var method in new[] { "telea", "ns", "harmonic" })
        {
            var res = await new MaskedRepairNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(img.Clone())), ["mask"] = VisionValue.Image(VisionImage.Own(mask.Clone())) }),
                Def("image.inpaint", $$"""{"method":"{{method}}","radius":3,"precision":0.01}"""),
                CancellationToken.None);
            using var repaired = res.Outputs["image"].Require<VisionImage>("image");
            using var boundary = res.Outputs["repairBoundaryMask"].Require<VisionImage>("repairBoundaryMask");

            Assert.Equal(method, res.Outputs["methodUsed"].Require<string>("methodUsed"));
            Assert.Equal(3.0, res.Outputs["radiusUsed"].Require<double>("radiusUsed"), 6);
            Assert.Equal(64L, res.Outputs["repairedAreaPx"].Require<long>("repairedAreaPx"));
            Assert.True(res.Outputs["repairedAreaRatio"].Require<double>("repairedAreaRatio") > 0);
            Assert.True(res.Outputs["repairBoundaryLengthPx"].Require<long>("repairBoundaryLengthPx") > 0);
            Assert.True(Cv2.CountNonZero(boundary.Mat) > 0);
            Assert.True(res.Outputs["isRepairedDerivative"].Require<bool>("isRepairedDerivative"));
            Assert.True(res.Outputs["notForCriticalMetrology"].Require<bool>("notForCriticalMetrology"));
            Assert.Contains("MUST NOT", res.Outputs["metrologyWarning"].Require<string>("metrologyWarning"));
            Assert.Contains(method, res.Outputs["repairProvenanceJson"].Require<string>("repairProvenanceJson"));
            Assert.Equal("true", repaired.Metadata["notForCriticalMetrology"]);
            // Repaired center pixel should move from 10 toward surrounding 120
            Assert.True(repaired.Mat.At<byte>(16, 16) > 60);
        }

        // Empty mask rejected
        using var emptyMask = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(0));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new MaskedRepairNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(img.Clone())), ["mask"] = VisionValue.Image(VisionImage.Own(emptyMask)) }),
                Def("image.inpaint", "{}"), CancellationToken.None).AsTask());

        // Full mask rejected
        using var fullMask = new Mat(32, 32, MatType.CV_8UC1, Scalar.All(255));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            new MaskedRepairNode().ExecuteAsync(
                Ctx(new() { ["image"] = VisionValue.Image(VisionImage.Own(img.Clone())), ["mask"] = VisionValue.Image(VisionImage.Own(fullMask)) }),
                Def("image.inpaint", "{}"), CancellationToken.None).AsTask());
    }
}
