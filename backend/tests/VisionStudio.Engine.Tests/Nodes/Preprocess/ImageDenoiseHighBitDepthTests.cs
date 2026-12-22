using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// Section 10 P1 16位图像降噪（image.denoise）验收测试：
/// 1. 支持 10、12、14、16 位有效位深，输出保留原始 CV_16U 位深与有效范围；
/// 2. 低对比度细节不会因中间 8 位量化而消失（原生高位深 NLM vs 8 位残差）；
/// 3. 覆盖原生 NLM / Guided / Bilateral / Anisotropic / Wavelet / Temporal / DepthAware 算法；
/// 4. 报告降噪前后噪声变化（noiseBefore/noiseAfter/noiseDelta/noiseReduction）与边缘位置偏移（edgeShiftPx）；
/// 5. 支持速度优先（speed）与精度优先（precision）。
/// </summary>
public sealed class ImageDenoiseHighBitDepthTests
{
    [Fact]
    public void Catalog_ImageDenoiseDeclaresHighBitDepthAlgorithmsAndMetrics()
    {
        var item = BuiltInNodeCatalog.Require("image.denoise");
        Assert.Contains(item.Inputs, i => i.Name == "frameSet");
        foreach (var outName in new[] { "noiseDelta", "edgeShiftPx", "maxEdgeShiftPx", "algorithm", "priority", "effectiveBitDepth" })
            Assert.Contains(item.Outputs, o => o.Name == outName);
        Assert.Contains(item.Parameters, p => p.Name == "algorithm");
        Assert.Contains(item.Parameters, p => p.Name == "priority");
        Assert.Contains(item.Parameters, p => p.Name == "inputBitDepth");
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(14)]
    [InlineData(16)]
    public async Task EffectiveBitDepths_10_12_14_16_PreserveContainerDepthAndRange(int bits)
    {
        var maxVal = (1 << bits) - 1;
        using var src = CreateNoisy16BitStep(96, 96, maxVal, stepLow: maxVal / 4, stepHigh: maxVal * 3 / 4, noiseStd: maxVal * 0.02);

        var result = await RunDenoise(src, $$"""{"algorithm":"nlm","priority":"precision","inputBitDepth":"{{bits}}","h":4,"searchWindowSize":11}""");
        var outImg = result.Outputs["image"].Require<VisionImage>("image");
        try
        {
            Assert.Equal(MatType.CV_16U, outImg.Mat.Depth());
            Assert.Equal(bits, result.Outputs["effectiveBitDepth"].Require<long>("effectiveBitDepth"));
            Cv2.MinMaxLoc(outImg.Mat, out double minV, out double maxV);
            Assert.InRange(minV, 0, maxVal);
            Assert.InRange(maxV, 0, maxVal);
            Assert.True(result.Outputs["noiseAfter"].Require<double>("noiseAfter") < result.Outputs["noiseBefore"].Require<double>("noiseBefore"));
            Assert.True(result.Outputs["noiseDelta"].Require<double>("noiseDelta") < 0);
            Assert.True(result.Outputs["edgeShiftPx"].Require<double>("edgeShiftPx") >= 0);
        }
        finally
        {
            outImg.Dispose();
        }
    }

    [Fact]
    public async Task LowContrast16BitDefect_PreservedByNativeNlmWithout8BitQuantizationLoss()
    {
        // A subtle 80-count defect on a 16-bit background (0.31 gray levels in 8-bit, < 1 LSB!)
        // with small noise (std = 12 counts).
        using var src = new Mat(80, 80, MatType.CV_16UC1, Scalar.All(20000));
        var rng = new Random(7);
        for (var y = 0; y < src.Rows; y++)
        for (var x = 0; x < src.Cols; x++)
        {
            var baseVal = (x >= 30 && x < 50 && y >= 30 && y < 50) ? 20080 : 20000;
            var noise = (int)Math.Round((rng.NextDouble() - 0.5) * 24);
            src.Set(y, x, (ushort)Math.Clamp(baseVal + noise, 0, 65535));
        }

        var res = await RunDenoise(src, """{"algorithm":"nlm","priority":"precision","inputBitDepth":"16","h":0.5,"templateWindowSize":5,"searchWindowSize":11}""");
        var outImg = res.Outputs["image"].Require<VisionImage>("image");
        try
        {
            using var bgRoi = new Mat(outImg.Mat, new Rect(4, 4, 20, 20));
            using var defectRoi = new Mat(outImg.Mat, new Rect(34, 34, 12, 12));
            var bgMean = Cv2.Mean(bgRoi).Val0;
            var defectMean = Cv2.Mean(defectRoi).Val0;
            var contrast = defectMean - bgMean;
            Assert.InRange(contrast, 50, 110);
        }
        finally
        {
            outImg.Dispose();
        }
    }

    [Theory]
    [InlineData("nlm")]
    [InlineData("residualNlm")]
    [InlineData("guided")]
    [InlineData("bilateral")]
    [InlineData("anisotropic")]
    [InlineData("wavelet")]
    [InlineData("depthAware")]
    public async Task AllAlgorithms_ReduceNoiseOn16BitInputAndReportEdgeShift(string algorithm)
    {
        using var src = CreateNoisy16BitStep(80, 80, 65535, stepLow: 16000, stepHigh: 48000, noiseStd: 1400);
        var result = await RunDenoise(src, $$"""{"algorithm":"{{algorithm}}","inputBitDepth":"16","h":5,"templateWindowSize":5,"searchWindowSize":11}""");
        var outImg = result.Outputs["image"].Require<VisionImage>("image");
        try
        {
            Assert.Equal(MatType.CV_16U, outImg.Mat.Depth());
            Assert.Equal(algorithm, result.Outputs["algorithm"].Require<string>("algorithm"));
            var noiseBefore = result.Outputs["noiseBefore"].Require<double>("noiseBefore");
            var noiseAfter = result.Outputs["noiseAfter"].Require<double>("noiseAfter");
            Assert.True(noiseAfter < noiseBefore, $"{algorithm}: expected noiseAfter ({noiseAfter:F3}) < noiseBefore ({noiseBefore:F3})");
            Assert.True(result.Outputs["edgeShiftPx"].Require<double>("edgeShiftPx") < 1.0,
                $"{algorithm}: edgeShiftPx={result.Outputs["edgeShiftPx"].Require<double>("edgeShiftPx"):F3}");
        }
        finally
        {
            outImg.Dispose();
        }
    }

    [Fact]
    public async Task TemporalAlgorithm_ReducesNoiseAcrossMultiFrameSet()
    {
        var images = new Dictionary<string, IVisionImage>();
        var frames = new Dictionary<string, VisionFrameSetFrameInfo>();
        using var refMat = CreateNoisy16BitStep(64, 64, 4095, 1000, 3000, 120, seed: 1);
        for (var i = 0; i < 4; i++)
        {
            using var f = CreateNoisy16BitStep(64, 64, 4095, 1000, 3000, 120, seed: 10 + i);
            var img = VisionImage.Own(f.Clone());
            var cam = $"cam{i}";
            images[cam] = img;
            frames[cam] = new VisionFrameSetFrameInfo(cam, i, DateTimeOffset.UtcNow, null, null, "Mono12");
        }
        using var frameSet = new VisionFrameSet("g1", "host", 0, true, images, frames);
        var result = await RunDenoise(refMat, """{"algorithm":"temporal","inputBitDepth":"12","h":4}""", frameSet);
        var outImg = result.Outputs["image"].Require<VisionImage>("image");
        try
        {
            Assert.Equal(MatType.CV_16U, outImg.Mat.Depth());
            Assert.True(result.Outputs["noiseAfter"].Require<double>("noiseAfter") < result.Outputs["noiseBefore"].Require<double>("noiseBefore"));
        }
        finally
        {
            outImg.Dispose();
        }
    }

    [Fact]
    public async Task DepthAwareAlgorithm_PreservesInvalidZeroHolesWithoutBleeding()
    {
        using var depth = CreateNoisy16BitStep(64, 64, 65535, 10000, 40000, 400);
        // Set a 10x10 invalid depth hole to 0
        Cv2.Rectangle(depth, new Rect(25, 25, 10, 10), Scalar.All(0), -1);

        var result = await RunDenoise(depth, """{"algorithm":"depthAware","inputBitDepth":"16","h":5,"templateWindowSize":5,"searchWindowSize":11}""");
        var outImg = result.Outputs["image"].Require<VisionImage>("image");
        try
        {
            Assert.Equal((ushort)0, outImg.Mat.At<ushort>(30, 30));
            Assert.True(outImg.Mat.At<ushort>(24, 30) > 5000);
        }
        finally
        {
            outImg.Dispose();
        }
    }

    [Fact]
    public async Task PriorityModes_ReportSpeedAndPrecision()
    {
        using var src = CreateNoisy16BitStep(64, 64, 65535, 16000, 48000, 1200);
        var speed = await RunDenoise(src, """{"algorithm":"nlm","priority":"speed","inputBitDepth":"16","h":4}""");
        var precision = await RunDenoise(src, """{"algorithm":"nlm","priority":"precision","inputBitDepth":"16","h":4,"searchWindowSize":11}""");
        try
        {
            Assert.Equal("speed", speed.Outputs["priority"].Require<string>("priority"));
            Assert.Equal("precision", precision.Outputs["priority"].Require<string>("priority"));
        }
        finally
        {
            (speed.Outputs["image"].Value as VisionImage)?.Dispose();
            (precision.Outputs["image"].Value as VisionImage)?.Dispose();
        }
    }

    private static Mat CreateNoisy16BitStep(int w, int h, int maxVal, int stepLow, int stepHigh, double noiseStd, int seed = 42)
    {
        var mat = new Mat(h, w, MatType.CV_16UC1, Scalar.All(stepLow));
        var rng = new Random(seed);
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var baseVal = x >= w / 2 ? stepHigh : stepLow;
            var u1 = 1.0 - rng.NextDouble();
            var u2 = 1.0 - rng.NextDouble();
            var gauss = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
            var val = (int)Math.Round(baseVal + gauss * noiseStd);
            mat.Set(y, x, (ushort)Math.Clamp(val, 0, maxVal));
        }
        return mat;
    }

    private static async Task<NodeExecutorResult> RunDenoise(Mat source, string parametersJson, VisionFrameSet? frameSet = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(VisionImage.Own(source.Clone()))
        };
        if (frameSet is not null)
            inputs["frameSet"] = new VisionValue(VisionDataType.FrameSet, frameSet);
        try
        {
            var parameters = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson)!;
            var node = new NodeDefinition("d1", "image.denoise", null, null, parameters);
            return await new ImageDenoiseNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
        }
        finally
        {
            (inputs["image"].Value as VisionImage)?.Dispose();
        }
    }
}
