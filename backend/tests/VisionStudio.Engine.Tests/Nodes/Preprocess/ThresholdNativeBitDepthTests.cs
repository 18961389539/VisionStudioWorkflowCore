using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// D1 原生位深阈值回归：computeDomain=native 时 16 位与 Float32 输入直接在原始样本单位下阈值，
/// 不经过隐式 8 位压缩；NaN/Inf 永远不是前景且不污染 Otsu/自适应统计。
/// </summary>
public sealed class ThresholdNativeBitDepthTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static VisionValue Img(Mat m) => VisionValue.Image(VisionImage.Own(m.Clone()));
    private static double Number(NodeExecutorResult result, string port) => Convert.ToDouble(result.Outputs[port].Value);

    private static JsonElement ParseDiag(NodeExecutorResult result)
    {
        using var document = JsonDocument.Parse(result.Outputs["diagnostics"].Require<string>("diagnostics"));
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task ManualUInt16Native_ResolvesSingleEffectiveGrayLevel()
    {
        // 12 位有效数据的 16 位容器渐变：0..4095。阈值 2047 必须精确落在 2047/2048 两列之间，
        // 8 位归一化会把这些列压成同一灰度级而无法分辨。
        using var image = new Mat(8, 4096, MatType.CV_16UC1);
        for (var y = 0; y < image.Rows; y++)
        for (var x = 0; x < image.Cols; x++)
            image.Set(y, x, (ushort)x);

        var result = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"manual","threshold":2047,"computeDomain":"native","inputBitDepth":"12"}"""),
            CancellationToken.None);

        Assert.Equal(2047d, Number(result, "threshold"), 9);
        Assert.Equal(0.5d, Number(result, "foregroundRatio"), 9);
        using var output = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(0, output.Mat.At<byte>(0, 2046));
        Assert.Equal(0, output.Mat.At<byte>(0, 2047));
        Assert.Equal(255, output.Mat.At<byte>(0, 2048));
        Assert.Equal(255, output.Mat.At<byte>(0, 4095));

        var diag = ParseDiag(result);
        Assert.Equal("manual", diag.GetProperty("algorithm").GetString());
        Assert.Equal("native", diag.GetProperty("computeDomain").GetString());
        Assert.Equal("raw uint16 samples (0..65535)", diag.GetProperty("thresholdUnits").GetString());
        Assert.Equal("CV_16U", diag.GetProperty("inputDepth").GetString());
        Assert.Equal("CV_8U", diag.GetProperty("outputDepth").GetString());
        Assert.Equal(12, diag.GetProperty("effectiveBitDepth").GetInt32());
        Assert.Equal(1d, diag.GetProperty("scale").GetDouble(), 9);
        Assert.False(diag.GetProperty("conversionApplied").GetBoolean());
        Assert.Equal(0L, diag.GetProperty("clippedPixelCount").GetInt64());
        Assert.Equal("native", Convert.ToString(result.Summary["computeDomain"]));
        Assert.Equal(1d, Convert.ToDouble(result.Summary["byteScale"]));
    }

    [Theory]
    [InlineData("12", 1000, 3000)]
    [InlineData("14", 4000, 12000)]
    public async Task OtsuUInt16Native_MatchesDeclaredEffectiveBitDepth(string bits, int low, int high)
    {
        // 有效位深数据放在 16 位容器里：声明 12/14 位与声明 16 位必须得到同一阈值、同一输出。
        using var image = new Mat(80, 200, MatType.CV_16UC1, Scalar.All(low));
        Cv2.Rectangle(image, new Rect(100, 0, 100, 80), Scalar.All(high), -1);

        var declared = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", $$"""{"mode":"otsu","computeDomain":"native","inputBitDepth":"{{bits}}"}"""),
            CancellationToken.None);
        var full = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"otsu","computeDomain":"native","inputBitDepth":"16"}"""),
            CancellationToken.None);

        Assert.Equal((double)low, Number(declared, "threshold"), 9);
        Assert.Equal((double)low, Number(full, "threshold"), 9);
        Assert.Equal(0.5d, Number(declared, "foregroundRatio"), 9);
        using var declaredOut = declared.Outputs["image"].Require<VisionImage>("image");
        using var fullOut = full.Outputs["image"].Require<VisionImage>("image");
        using var diff = new Mat();
        Cv2.Absdiff(declaredOut.Mat, fullOut.Mat, diff);
        Assert.Equal(0, Cv2.CountNonZero(diff));
        Assert.Equal(0, declaredOut.Mat.At<byte>(40, 50));
        Assert.Equal(255, declaredOut.Mat.At<byte>(40, 150));

        var declaredDiag = ParseDiag(declared);
        Assert.Equal(int.Parse(bits), declaredDiag.GetProperty("effectiveBitDepth").GetInt32());
        Assert.Equal(1 << int.Parse(bits), declaredDiag.GetProperty("otsuHistogramBins").GetInt32());
        Assert.Equal(1d, declaredDiag.GetProperty("otsuBinWidth").GetDouble(), 9);
        Assert.Equal((double)low, declaredDiag.GetProperty("otsuMinValue").GetDouble(), 9);
        Assert.Equal((double)high, declaredDiag.GetProperty("otsuMaxValue").GetDouble(), 9);
        Assert.False(declaredDiag.GetProperty("otsuUniform").GetBoolean());
        Assert.Equal("native", declaredDiag.GetProperty("computeDomain").GetString());

        var fullDiag = ParseDiag(full);
        Assert.Equal(16, fullDiag.GetProperty("effectiveBitDepth").GetInt32());
        Assert.Equal(65536, fullDiag.GetProperty("otsuHistogramBins").GetInt32());
        Assert.Equal(declaredDiag.GetProperty("threshold").GetDouble(), fullDiag.GetProperty("threshold").GetDouble(), 12);
    }

    [Fact]
    public async Task OtsuUInt16Native_UsesRoiPixelsOnly()
    {
        // ROI 内 1000/2000，ROI 外 30000：Otsu 必须只看 ROI，且 ROI 外清零。
        using var image = new Mat(100, 200, MatType.CV_16UC1, Scalar.All(30000));
        Cv2.Rectangle(image, new Rect(0, 0, 50, 100), Scalar.All(1000), -1);
        Cv2.Rectangle(image, new Rect(50, 0, 50, 100), Scalar.All(2000), -1);

        var result = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"otsu","computeDomain":"native","roi":{"type":"Rectangle","x":0,"y":0,"width":100,"height":100}}"""),
            CancellationToken.None);

        Assert.Equal(1000d, Number(result, "threshold"), 9);
        Assert.Equal(0.5d, Number(result, "foregroundRatio"), 9);
        using var output = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(0, output.Mat.At<byte>(10, 10));
        Assert.Equal(255, output.Mat.At<byte>(10, 60));
        Assert.Equal(0, output.Mat.At<byte>(10, 150));
        Assert.Equal(0, output.Mat.At<byte>(90, 10));
        var diag = ParseDiag(result);
        Assert.Equal(10000L, diag.GetProperty("domainPixels").GetInt64());
        Assert.Equal(10000L, diag.GetProperty("validDomainPixels").GetInt64());
    }

    [Fact]
    public async Task ManualFloat32Native_ExcludesNonFiniteFromForegroundAndDenominator()
    {
        using var image = new Mat(4, 100, MatType.CV_32FC1);
        for (var y = 0; y < image.Rows; y++)
        for (var x = 0; x < image.Cols; x++)
            image.Set(y, x, x < 50 ? 0.25f : 0.75f);
        image.Set(0, 10, float.NaN);
        image.Set(1, 60, float.PositiveInfinity);
        image.Set(2, 70, float.NegativeInfinity);

        var normal = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"manual","threshold":0.5,"computeDomain":"native","maxValue":200}"""),
            CancellationToken.None);
        using (var outMat = normal.Outputs["image"].Require<VisionImage>("image"))
        {
            Assert.Equal(200, outMat.Mat.At<byte>(0, 99));
            Assert.Equal(0, outMat.Mat.At<byte>(0, 0));
            Assert.Equal(0, outMat.Mat.At<byte>(0, 10));
            Assert.Equal(0, outMat.Mat.At<byte>(1, 60));
            Assert.Equal(0, outMat.Mat.At<byte>(2, 70));
        }
        // 右半 200 个前景减去 2 个非有限；分母为 400 - 3 个非有限。
        Assert.Equal(198d / 397d, Number(normal, "foregroundRatio"), 9);
        var diag = ParseDiag(normal);
        Assert.Equal("CV_32F", diag.GetProperty("inputDepth").GetString());
        Assert.Equal(3L, diag.GetProperty("nonFinitePixelCount").GetInt64());
        Assert.Equal(400L, diag.GetProperty("domainPixels").GetInt64());
        Assert.Equal(397L, diag.GetProperty("validDomainPixels").GetInt64());
        Assert.Equal("raw float32 samples", diag.GetProperty("thresholdUnits").GetString());
        Assert.Equal(1d, diag.GetProperty("scale").GetDouble(), 9);
        Assert.False(diag.GetProperty("conversionApplied").GetBoolean());

        // 反转时 NaN/Inf 也不能变成前景。
        var inverted = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"manual","threshold":0.5,"computeDomain":"native","maxValue":200,"invert":true}"""),
            CancellationToken.None);
        using (var invertedMat = inverted.Outputs["image"].Require<VisionImage>("image"))
        {
            Assert.Equal(200, invertedMat.Mat.At<byte>(0, 0));
            Assert.Equal(0, invertedMat.Mat.At<byte>(0, 99));
            Assert.Equal(0, invertedMat.Mat.At<byte>(0, 10));
            Assert.Equal(0, invertedMat.Mat.At<byte>(1, 60));
            Assert.Equal(0, invertedMat.Mat.At<byte>(2, 70));
        }
        Assert.Equal(199d / 397d, Number(inverted, "foregroundRatio"), 9);
    }

    [Fact]
    public async Task OtsuFloat32Native_IgnoresNonFiniteSamples()
    {
        using var clean = new Mat(40, 100, MatType.CV_32FC1);
        for (var y = 0; y < clean.Rows; y++)
        for (var x = 0; x < clean.Cols; x++)
            clean.Set(y, x, x < 50 ? 1.0f : 5.0f);
        using var polluted = clean.Clone();
        polluted.Set(0, 0, float.NaN);
        polluted.Set(0, 1, float.PositiveInfinity);
        polluted.Set(0, 2, float.NegativeInfinity);
        polluted.Set(0, 70, float.NaN);
        polluted.Set(1, 80, float.PositiveInfinity);
        polluted.Set(2, 90, float.NegativeInfinity);

        var cleanResult = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(clean) }),
            Def("image.threshold", """{"mode":"otsu","computeDomain":"native"}"""), CancellationToken.None);
        var pollutedResult = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(polluted) }),
            Def("image.threshold", """{"mode":"otsu","computeDomain":"native"}"""), CancellationToken.None);

        Assert.Equal(Number(cleanResult, "threshold"), Number(pollutedResult, "threshold"), 12);
        Assert.InRange(Number(pollutedResult, "threshold"), 1.0, 5.0);
        using var pollutedOut = pollutedResult.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(0, pollutedOut.Mat.At<byte>(0, 0));
        Assert.Equal(0, pollutedOut.Mat.At<byte>(0, 1));
        Assert.Equal(0, pollutedOut.Mat.At<byte>(0, 2));
        Assert.Equal(0, pollutedOut.Mat.At<byte>(0, 70));
        Assert.Equal(0, pollutedOut.Mat.At<byte>(1, 80));
        Assert.Equal(0, pollutedOut.Mat.At<byte>(2, 90));
        Assert.Equal(0, pollutedOut.Mat.At<byte>(0, 10));
        Assert.Equal(255, pollutedOut.Mat.At<byte>(0, 80));
        Assert.Equal(0.5d, Number(pollutedResult, "foregroundRatio"), 9);

        var diag = ParseDiag(pollutedResult);
        Assert.Equal(6L, diag.GetProperty("nonFinitePixelCount").GetInt64());
        Assert.Equal(6L, diag.GetProperty("otsuNonFinitePixels").GetInt64());
        Assert.Equal(3994L, diag.GetProperty("otsuValidPixels").GetInt64());
        Assert.Equal(3994L, diag.GetProperty("validDomainPixels").GetInt64());
        Assert.Equal(1d, diag.GetProperty("otsuMinValue").GetDouble(), 9);
        Assert.Equal(5d, diag.GetProperty("otsuMaxValue").GetDouble(), 9);
        Assert.Equal(65536, diag.GetProperty("otsuHistogramBins").GetInt32());
        Assert.False(diag.GetProperty("otsuUniform").GetBoolean());
    }

    [Fact]
    public async Task OtsuFloat32Native_UniformRoiSelectsNoForeground()
    {
        using var image = new Mat(16, 16, MatType.CV_32FC1, Scalar.All(2.5));
        image.Set(0, 0, float.NaN);
        var result = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"otsu","computeDomain":"native"}"""), CancellationToken.None);

        Assert.Equal(2.5d, Number(result, "threshold"), 9);
        Assert.Equal(0d, Number(result, "foregroundRatio"), 9);
        using var output = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(0, Cv2.CountNonZero(output.Mat));
        var diag = ParseDiag(result);
        Assert.True(diag.GetProperty("otsuUniform").GetBoolean());
        Assert.Equal(0, diag.GetProperty("otsuHistogramBins").GetInt32());
        Assert.Equal(1L, diag.GetProperty("nonFinitePixelCount").GetInt64());
        Assert.Equal(255L, diag.GetProperty("validDomainPixels").GetInt64());
    }

    [Fact]
    public async Task AdaptiveUInt16Native_ResolvesSubEightBitStep()
    {
        // 1000 与 1001 在 8 位归一化里会被压成同一灰度；原生自适应在边界右侧仍能分出前景。
        using var image = new Mat(120, 120, MatType.CV_16UC1);
        Cv2.Rectangle(image, new Rect(0, 0, 60, 120), Scalar.All(1000), -1);
        Cv2.Rectangle(image, new Rect(60, 0, 60, 120), Scalar.All(1001), -1);

        var result = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"adaptive","computeDomain":"native","blockSize":15,"c":0,"method":"mean"}"""),
            CancellationToken.None);

        using var output = result.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal(255, output.Mat.At<byte>(60, 61));
        Assert.Equal(0, output.Mat.At<byte>(60, 10));
        Assert.Equal(0, output.Mat.At<byte>(60, 110));
        Assert.True(Cv2.CountNonZero(output.Mat) > 0);
        Assert.True(Number(result, "foregroundRatio") > 0);

        var diag = ParseDiag(result);
        Assert.Equal("adaptive", diag.GetProperty("algorithm").GetString());
        Assert.Equal("native", diag.GetProperty("computeDomain").GetString());
        Assert.Equal("CV_16U", diag.GetProperty("inputDepth").GetString());
        Assert.Equal(15, diag.GetProperty("blockSize").GetInt32());
        Assert.Equal("raw uint16 sample units", diag.GetProperty("cUnits").GetString());
        Assert.Equal(120L * 120L, diag.GetProperty("domainPixels").GetInt64());
        Assert.Equal(120L * 120L, diag.GetProperty("validDomainPixels").GetInt64());
    }

    [Fact]
    public async Task AdaptiveUInt16Native_RoiMatchesFullImageInsideSelection()
    {
        using var image = new Mat(120, 120, MatType.CV_16UC1);
        for (var y = 0; y < image.Rows; y++)
        for (var x = 0; x < image.Cols; x++)
            image.Set(y, x, (ushort)(900 + (x * 7 + y * 3) % 240));
        var roi = new Rect(30, 30, 60, 50);
        var full = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"adaptive","computeDomain":"native","blockSize":15,"c":2,"method":"gaussian"}"""),
            CancellationToken.None);
        var masked = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"adaptive","computeDomain":"native","blockSize":15,"c":2,"method":"gaussian","roi":{"type":"Rectangle","x":30,"y":30,"width":60,"height":50}}"""),
            CancellationToken.None);

        using var fullMat = full.Outputs["image"].Require<VisionImage>("image");
        using var maskedMat = masked.Outputs["image"].Require<VisionImage>("image");
        using var fullPatch = new Mat(fullMat.Mat, roi).Clone();
        using var maskedPatch = new Mat(maskedMat.Mat, roi).Clone();
        using var diff = new Mat();
        Cv2.Absdiff(fullPatch, maskedPatch, diff);
        Assert.Equal(0, Cv2.CountNonZero(diff));
        using var outside = new Mat(maskedMat.Mat, new Rect(0, 0, 20, 20));
        Assert.Equal(0, Cv2.CountNonZero(outside));
    }

    [Fact]
    public async Task AdaptiveFloat32Native_NonFiniteDoesNotPolluteNeighbours()
    {
        using var clean = new Mat(40, 40, MatType.CV_32FC1, Scalar.All(0.5));
        using var polluted = clean.Clone();
        polluted.Set(20, 20, float.NaN);

        var cleanResult = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(clean) }),
            Def("image.threshold", """{"mode":"adaptive","computeDomain":"native","blockSize":5,"c":0,"method":"mean"}"""),
            CancellationToken.None);
        using (var cleanOut = cleanResult.Outputs["image"].Require<VisionImage>("image"))
            Assert.Equal(0, Cv2.CountNonZero(cleanOut.Mat));

        var pollutedResult = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(polluted) }),
            Def("image.threshold", """{"mode":"adaptive","computeDomain":"native","blockSize":5,"c":0,"method":"mean"}"""),
            CancellationToken.None);
        using (var pollutedOut = pollutedResult.Outputs["image"].Require<VisionImage>("image"))
        {
            Assert.Equal(0, pollutedOut.Mat.At<byte>(20, 20));
            // 归一化卷积只用有效像素：邻域均值仍为 0.5，有限像素不应被 NaN 推成前景。
            Assert.Equal(0, Cv2.CountNonZero(pollutedOut.Mat));
        }
        Assert.Equal(0d, Number(pollutedResult, "foregroundRatio"), 9);
        var diag = ParseDiag(pollutedResult);
        Assert.Equal(1L, diag.GetProperty("nonFinitePixelCount").GetInt64());
        Assert.Equal(1599L, diag.GetProperty("validDomainPixels").GetInt64());
        Assert.Equal(1600L, diag.GetProperty("domainPixels").GetInt64());
    }

    [Fact]
    public async Task NativeThreshold_RejectsAllNonFiniteDomain()
    {
        using var image = new Mat(16, 16, MatType.CV_32FC1, Scalar.All(double.NaN));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
                Def("image.threshold", """{"mode":"manual","threshold":0.5,"computeDomain":"native"}"""),
                CancellationToken.None));
        Assert.Contains("no finite pixels", error.Message);
    }

    [Fact]
    public async Task NativeOtsu_RejectsSamplesAboveDeclaredBitDepth()
    {
        using var image = new Mat(16, 16, MatType.CV_16UC1, Scalar.All(5000));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
                Def("image.threshold", """{"mode":"otsu","computeDomain":"native","inputBitDepth":"12"}"""),
                CancellationToken.None));
        Assert.Contains("inputBitDepth=12", error.Message);
        Assert.Contains("5000", error.Message);
    }

    [Fact]
    public async Task NativeThreshold_RejectsUnsupportedDepthDomainAndRange()
    {
        using var float64 = new Mat(8, 8, MatType.CV_64FC1, Scalar.All(1.0));
        var depthError = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(float64) }),
                Def("image.threshold", """{"mode":"manual","threshold":0.5,"computeDomain":"native"}"""),
                CancellationToken.None));
        Assert.Contains("computeDomain=native supports", depthError.Message);

        using var u16 = new Mat(8, 8, MatType.CV_16UC1, Scalar.All(1000));
        var domainError = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(u16) }),
                Def("image.threshold", """{"computeDomain":"bogus"}"""), CancellationToken.None));
        Assert.Contains("computeDomain 'bogus' is unsupported", domainError.Message);

        var rangeError = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(u16) }),
                Def("image.threshold", """{"mode":"manual","threshold":70000,"computeDomain":"native"}"""),
                CancellationToken.None));
        Assert.Contains("uint16 sample range", rangeError.Message);
    }

    [Fact]
    public async Task NativeOnUInt8_MatchesLegacyAndReportsComputeDomain()
    {
        using var image = new Mat(32, 64, MatType.CV_8UC1, Scalar.All(40));
        Cv2.Rectangle(image, new Rect(32, 0, 32, 32), Scalar.All(200), -1);
        var native = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"manual","threshold":100,"computeDomain":"native"}"""),
            CancellationToken.None);
        var legacy = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(image) }),
            Def("image.threshold", """{"mode":"manual","threshold":100}"""), CancellationToken.None);

        Assert.Equal(Number(legacy, "foregroundRatio"), Number(native, "foregroundRatio"), 9);
        using var nativeOut = native.Outputs["image"].Require<VisionImage>("image");
        using var legacyOut = legacy.Outputs["image"].Require<VisionImage>("image");
        using var diff = new Mat();
        Cv2.Absdiff(nativeOut.Mat, legacyOut.Mat, diff);
        Assert.Equal(0, Cv2.CountNonZero(diff));

        var nativeDiag = ParseDiag(native);
        Assert.Equal("native", nativeDiag.GetProperty("computeDomain").GetString());
        Assert.Equal("raw uint8 samples (0..255)", nativeDiag.GetProperty("thresholdUnits").GetString());
        Assert.Equal("CV_8U", nativeDiag.GetProperty("inputDepth").GetString());
        var legacyDiag = ParseDiag(legacy);
        Assert.Equal("normalized8", legacyDiag.GetProperty("computeDomain").GetString());
        Assert.Equal("8-bit normalized (0..255)", legacyDiag.GetProperty("thresholdUnits").GetString());
    }

    [Fact]
    public async Task AllBlackAndAllWhiteWarnings_AndThresholdStatsJson()
    {
        using var flat = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(100));

        // All-black manual
        var black = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(flat) }),
            Def("image.threshold", """{"mode":"manual","threshold":200}"""), CancellationToken.None);
        Assert.Equal(1L, black.Outputs["warningCount"].Require<long>("warningCount"));
        using var blackStats = JsonDocument.Parse(black.Outputs["thresholdStatsJson"].Require<string>("thresholdStatsJson"));
        Assert.True(blackStats.RootElement.GetProperty("allBlack").GetBoolean());
        Assert.False(blackStats.RootElement.GetProperty("allWhite").GetBoolean());

        // All-white manual (inverted)
        var white = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(flat) }),
            Def("image.threshold", """{"mode":"manual","threshold":200,"invert":true}"""), CancellationToken.None);
        Assert.Equal(1L, white.Outputs["warningCount"].Require<long>("warningCount"));
        using var whiteStats = JsonDocument.Parse(white.Outputs["thresholdStatsJson"].Require<string>("thresholdStatsJson"));
        Assert.False(whiteStats.RootElement.GetProperty("allBlack").GetBoolean());
        Assert.True(whiteStats.RootElement.GetProperty("allWhite").GetBoolean());

        // Otsu on uniform image warns all-white or all-black
        var otsuUniform = await new ThresholdNode().ExecuteAsync(Ctx(new() { ["image"] = Img(flat) }),
            Def("image.threshold", """{"mode":"otsu"}"""), CancellationToken.None);
        Assert.Equal(1L, otsuUniform.Outputs["warningCount"].Require<long>("warningCount"));
        var otsuDiag = ParseDiag(otsuUniform);
        var otsuWarnings = otsuDiag.GetProperty("warnings").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains(otsuWarnings, w => w is "all-black-output" or "all-white-output");
    }
}
