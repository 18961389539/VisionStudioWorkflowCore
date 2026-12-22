using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>image.difference P0：mask ROI 统计一致性、亚像素/旋转/ECC/仿射配准与失败策略、
/// 多参考图配准/异常剔除/波动图、资源释放。</summary>
public sealed class ImageDifferenceP0Tests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        Mat source, Mat reference, string parametersJson = "{}",
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        using var sourceImage = VisionImage.Own(source.Clone());
        using var referenceImage = VisionImage.Own(reference.Clone());
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(sourceImage),
            ["reference"] = VisionValue.Image(referenceImage)
        };
        if (extraInputs is not null)
            foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;
        var node = new NodeDefinition("t", "image.difference", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new ImageDifferenceNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static Mat Flat(byte value, int size = 64)
        => new(size, size, MatType.CV_8UC1, Scalar.All(value));

    private static void Fill(Mat mat, int x, int y, int w, int h, byte value)
    {
        using var roi = new Mat(mat, new Rect(x, y, w, h));
        roi.SetTo(Scalar.All(value));
    }

    private static Mat Pattern(int size = 96)
    {
        var mat = new Mat(size, size, MatType.CV_8UC1, Scalar.All(90));
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var value = 120 + 34 * Math.Sin(x * 0.31) + 28 * Math.Cos(y * 0.24) + 18 * Math.Sin((x + y) * 0.17);
            mat.Set(y, x, (byte)Math.Clamp((int)Math.Round(value), 0, 255));
        }
        Cv2.Rectangle(mat, new Rect(size / 7, size / 6, size / 5, size / 5), Scalar.All(205), -1);
        Cv2.Circle(mat, new Point(size * 2 / 3, size / 4), size / 9, Scalar.All(45), -1);
        Cv2.Rectangle(mat, new Rect(size / 5, size * 2 / 3, size / 3, size / 8), Scalar.All(170), -1);
        Cv2.Line(mat, new Point(size / 12, size - size / 8), new Point(size - size / 8, size * 3 / 4), Scalar.All(30), 2);
        return mat;
    }

    private static Mat WarpPattern(Mat reference, double shiftX, double shiftY, double angleDeg = 0, double scale = 1)
    {
        var center = new Point2f((reference.Width - 1) / 2f, (reference.Height - 1) / 2f);
        using var matrix = Cv2.GetRotationMatrix2D(center, angleDeg, scale);
        matrix.Set(0, 2, matrix.At<double>(0, 2) + shiftX);
        matrix.Set(1, 2, matrix.At<double>(1, 2) + shiftY);
        var output = new Mat(reference.Size(), MatType.CV_8UC1, Scalar.All(90));
        Cv2.WarpAffine(reference, output, matrix, reference.Size(), InterpolationFlags.Cubic, BorderTypes.Reflect101);
        return output;
    }

    [Fact]
    public async Task MaskOutsideChanges_DoNotAffectRoiStatistics()
    {
        using var reference = Flat(100, 80);
        using var source = Flat(100, 80);
        Fill(source, 30, 30, 6, 6, 180);   // ROI 内 36 像素
        Fill(source, 0, 0, 60, 8, 220);    // ROI 外大块差异
        using var maskMat = new Mat(80, 80, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(maskMat, new Rect(24, 24, 24, 24), Scalar.All(255), -1);
        using var mask = VisionImage.Own(maskMat.Clone());
        var parameters = """{"mode":"absolute","threshold":20}""";
        var result = await Run(source, reference, parameters, new() { ["mask"] = VisionValue.Image(mask) });

        Assert.Equal(6400L, result.Outputs["fullImagePixelCount"].Require<long>("fullImagePixelCount"));
        Assert.Equal(576L, result.Outputs["validPixelCount"].Require<long>("validPixelCount"));
        Assert.Equal(36L, result.Outputs["rawChangedPixelCount"].Require<long>("rawChangedPixelCount"));
        Assert.Equal(36L, result.Outputs["filteredChangedPixelCount"].Require<long>("filteredChangedPixelCount"));
        Assert.Equal(36d / 576, result.Outputs["rawChangedRatio"].Require<double>("rawChangedRatio"), 8);
        Assert.Equal(36d / 576, result.Outputs["filteredChangedRatio"].Require<double>("filteredChangedRatio"), 8);
        Assert.Equal(576d / 6400, result.Outputs["maskCoverageRatio"].Require<double>("maskCoverageRatio"), 8);
        Assert.Equal(36d / 576, result.Outputs["aboveThresholdFraction"].Require<double>("aboveThresholdFraction"), 8);
        Assert.Equal(36L, result.Outputs["changedPixelCount"].Require<long>("changedPixelCount"));

        // 只改变 Mask 外的像素：ROI 内外统计必须逐项保持不变。
        Fill(source, 0, 0, 60, 8, 40);
        Fill(source, 0, 52, 80, 5, 250);
        var changedOutside = await Run(source, reference, parameters, new() { ["mask"] = VisionValue.Image(mask) });
        foreach (var key in new[]
                 {
                     "fullImagePixelCount", "validPixelCount", "rawChangedPixelCount", "filteredChangedPixelCount",
                     "changedPixelCount", "differenceArea", "aboveThresholdFraction"
                 })
        {
            if (key is "aboveThresholdFraction")
                Assert.Equal(result.Outputs[key].Require<double>(key), changedOutside.Outputs[key].Require<double>(key), 8);
            else if (key is "differenceArea")
                Assert.Equal(result.Outputs[key].Require<long>(key), changedOutside.Outputs[key].Require<long>(key));
            else
                Assert.Equal(result.Outputs[key].Require<long>(key), changedOutside.Outputs[key].Require<long>(key));
        }
        Assert.Equal(result.Outputs["rawChangedRatio"].Require<double>("rawChangedRatio"),
            changedOutside.Outputs["rawChangedRatio"].Require<double>("rawChangedRatio"), 8);
        Assert.Equal(result.Outputs["filteredChangedRatio"].Require<double>("filteredChangedRatio"),
            changedOutside.Outputs["filteredChangedRatio"].Require<double>("filteredChangedRatio"), 8);
        Assert.Equal(result.Outputs["maskCoverageRatio"].Require<double>("maskCoverageRatio"),
            changedOutside.Outputs["maskCoverageRatio"].Require<double>("maskCoverageRatio"), 8);
    }

    [Theory]
    [InlineData("subpixelTranslation", 0.1, 0.0)]
    [InlineData("subpixelTranslation", 0.35, -0.2)]
    [InlineData("phaseCorrelation", 0.5, 0.4)]
    [InlineData("phaseCorrelation", 1.3, -0.6)]
    [InlineData("ecc", 2.0, 1.0)]
    [InlineData("ecc", 0.25, 0.15)]
    public async Task SubpixelRegistration_RecoversSyntheticShift(string mode, double dx, double dy)
    {
        using var reference = Pattern();
        using var source = WarpPattern(reference, dx, dy);
        var tolerance = mode == "phaseCorrelation" ? 0 : 4;
        var result = await Run(source, reference,
            $$"""{"mode":"absolute","threshold":20,"registrationMode":"{{mode}}","registrationTolerance":{{tolerance}}}""");

        var shiftX = result.Outputs["shiftX"].Require<double>("shiftX");
        var shiftY = result.Outputs["shiftY"].Require<double>("shiftY");
        Assert.Equal(mode, result.Outputs["registrationMode"].Require<string>("registrationMode"));
        Assert.Equal("ok", result.Outputs["registrationStatus"].Require<string>("registrationStatus"));
        Assert.True(Math.Abs(shiftX - dx) <= 0.12, $"mode={mode} dx={dx} shiftX={shiftX} error={Math.Abs(shiftX - dx)}");
        Assert.True(Math.Abs(shiftY - dy) <= 0.12, $"mode={mode} dy={dy} shiftY={shiftY} error={Math.Abs(shiftY - dy)}");
        Assert.True(result.Outputs.ContainsKey("registrationValidMask"));
        Assert.True(result.Outputs.ContainsKey("alignedReference"));
        Assert.True(result.Outputs.ContainsKey("differenceBeforeRegistration"));
        Assert.True(result.Outputs.ContainsKey("differenceAfterRegistration"));
        var before = result.Outputs["meanAbsDifferenceBeforeRegistration"].Require<double>("meanAbsDifferenceBeforeRegistration");
        var after = result.Outputs["meanAbsDifferenceAfterRegistration"].Require<double>("meanAbsDifferenceAfterRegistration");
        Assert.True(after <= before + 1e-6, $"after={after} before={before}");
        Assert.True(result.Outputs["differenceReductionRatio"].Require<double>("differenceReductionRatio") > 0.3);
    }

    [Fact]
    public async Task RegistrationFailures_DoNotSilentlyReturnNormalResult()
    {
        using var flat = Flat(100, 32);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(flat, flat,
            """{"mode":"absolute","threshold":10,"registrationMode":"ecc"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(flat, flat,
            """{"mode":"absolute","threshold":10,"registrationMode":"translation","registrationTolerance":0}"""));

        using var reference = Pattern();
        using var shifted = WarpPattern(reference, 2, 1, angleDeg: 3.0);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(shifted, reference,
            """{"mode":"absolute","threshold":20,"registrationMode":"translation","registrationTolerance":4,"maxRegistrationError":0.0001}"""));
        Assert.Contains("exceeds maxRegistrationError", error.Message);
    }

    [Fact]
    public async Task SmallRotationRegistration_ReportsTransformAndValidRegion()
    {
        using var reference = Pattern();
        using var source = WarpPattern(reference, 1.2, -0.5, angleDeg: 2.0);
        var result = await Run(source, reference,
            """{"mode":"absolute","threshold":25,"registrationMode":"rotation","maxRotationDeg":5,"minRegistrationQuality":0.3}""");

        Assert.Equal("rotation", result.Outputs["registrationMode"].Require<string>("registrationMode"));
        Assert.Equal("ok", result.Outputs["registrationStatus"].Require<string>("registrationStatus"));
        Assert.InRange(Math.Abs(Math.Abs(result.Outputs["rotationDeg"].Require<double>("rotationDeg")) - 2.0), 0, 0.6);
        var validMask = result.Outputs["registrationValidMask"].Require<VisionImage>("registrationValidMask").Mat;
        Assert.Equal(MatType.CV_8UC1, validMask.Type());
        Assert.True(Cv2.CountNonZero(validMask) > 0);
        Assert.True(result.Outputs["registrationOverlapRatio"].Require<double>("registrationOverlapRatio") > 0.5);
    }

    [Fact]
    public async Task AffineRegistration_ReportsScaleAndTransformJson()
    {
        using var reference = Pattern();
        using var source = WarpPattern(reference, 1.0, 0.8, angleDeg: -1.5, scale: 1.04);
        var result = await Run(source, reference,
            """{"mode":"absolute","threshold":25,"registrationMode":"affine","minRegistrationQuality":0.3}""");

        Assert.Equal("affine", result.Outputs["registrationMode"].Require<string>("registrationMode"));
        Assert.Equal("ok", result.Outputs["registrationStatus"].Require<string>("registrationStatus"));
        Assert.InRange(result.Outputs["registrationQuality"].Require<double>("registrationQuality"), 0.3, 1.0);
        using var transform = JsonDocument.Parse(result.Outputs["registrationTransformJson"].Require<string>("registrationTransformJson"));
        Assert.Equal("affine", transform.RootElement.GetProperty("mode").GetString());
        Assert.Equal(6, transform.RootElement.GetProperty("matrix").GetArrayLength());
        Assert.InRange(transform.RootElement.GetProperty("scale").GetDouble(), 0.95, 1.1);
    }
    [Fact]
    public async Task MultiReference_AlignsBeforeAveragingAndProducesFluctuationMap()
    {
        using var anchor = Pattern();
        using var ref2 = WarpPattern(anchor, 0.6, -0.4);
        using var ref3 = WarpPattern(anchor, -0.5, 0.3);
        using var ref2Image = VisionImage.Own(ref2.Clone());
        using var ref3Image = VisionImage.Own(ref3.Clone());
        var extra = new Dictionary<string, VisionValue>
        {
            ["reference2"] = VisionValue.Image(ref2Image),
            ["reference3"] = VisionValue.Image(ref3Image)
        };
        var aligned = await Run(anchor, anchor,
            """{"mode":"absolute","threshold":20,"multiReferenceMode":"median","rejectOutlierReferences":true,"referenceAlignmentMode":"subpixelTranslation","referenceAlignmentTolerance":4}""",
            extra);
        var unaligned = await Run(anchor, anchor,
            """{"mode":"absolute","threshold":20,"multiReferenceMode":"median","rejectOutlierReferences":true,"referenceAlignmentMode":"none"}""",
            extra);

        Assert.Equal(3L, aligned.Outputs["referenceCount"].Require<long>("referenceCount"));
        Assert.Equal(3L, aligned.Outputs["validReferenceCount"].Require<long>("validReferenceCount"));
        Assert.Equal(0L, aligned.Outputs["rejectedReferenceCount"].Require<long>("rejectedReferenceCount"));
        var fluctuation = aligned.Outputs["fluctuationMap"].Require<VisionImage>("fluctuationMap").Mat;
        Assert.Equal(MatType.CV_32FC1, fluctuation.Type());
        Assert.Equal(96, fluctuation.Width);
        using (var center = new Mat(fluctuation, new Rect(16, 16, 64, 64)))
        {
            Cv2.MinMaxLoc(center, out double _, out double centerMax, out _, out _);
            Assert.True(centerMax < 35, $"center fluctuation max={centerMax}");
        }
        Assert.True(aligned.Summary["fluctuationMean"] is double mean && mean < 15,
            $"fluctuationMean={aligned.Summary["fluctuationMean"]}");

        using var quality = JsonDocument.Parse(aligned.Outputs["referenceQualityJson"].Require<string>("referenceQualityJson"));
        Assert.Equal(3, quality.RootElement.GetProperty("samples").GetArrayLength());
        Assert.Equal("subpixelTranslation", quality.RootElement.GetProperty("alignmentMode").GetString());
        var sample2 = quality.RootElement.GetProperty("samples")[1];
        Assert.InRange(Math.Abs(sample2.GetProperty("shiftX").GetDouble() + 0.6), 0, 0.25);
        Assert.InRange(Math.Abs(sample2.GetProperty("shiftY").GetDouble() - 0.4), 0, 0.25);
        var sample3 = quality.RootElement.GetProperty("samples")[2];
        Assert.InRange(Math.Abs(sample3.GetProperty("shiftX").GetDouble() - 0.5), 0, 0.25);
        Assert.InRange(Math.Abs(sample3.GetProperty("shiftY").GetDouble() + 0.3), 0, 0.25);
        Assert.True(aligned.Summary["fluctuationMean"] is double alignedFluctuation
                    && unaligned.Summary["fluctuationMean"] is double unalignedFluctuation
                    && alignedFluctuation <= unalignedFluctuation + 1e-6,
            $"alignedFluctuation={aligned.Summary["fluctuationMean"]} unalignedFluctuation={unaligned.Summary["fluctuationMean"]}");
    }

    [Fact]
    public async Task MultiReference_RejectsAbnormalReferenceSample()
    {
        using var anchor = Pattern();
        using var ref2 = WarpPattern(anchor, 0.4, 0.3);
        using var ref3 = WarpPattern(anchor, -0.3, 0.2);
        using var bad = anchor.Clone();
        Fill(bad, 24, 24, 32, 32, 250);
        using var ref2Image = VisionImage.Own(ref2.Clone());
        using var ref3Image = VisionImage.Own(ref3.Clone());
        using var badImage = VisionImage.Own(bad.Clone());
        var result = await Run(anchor, anchor,
            """{"mode":"absolute","threshold":20,"multiReferenceMode":"trimmedMean","referenceTrimRatio":0.2,"rejectOutlierReferences":true,"referenceAlignmentMode":"subpixelTranslation","referenceAlignmentTolerance":4}""",
            new()
            {
                ["reference2"] = VisionValue.Image(ref2Image),
                ["reference3"] = VisionValue.Image(ref3Image),
                ["reference4"] = VisionValue.Image(badImage)
            });

        Assert.Equal(4L, result.Outputs["referenceCount"].Require<long>("referenceCount"));
        Assert.Equal(3L, result.Outputs["validReferenceCount"].Require<long>("validReferenceCount"));
        Assert.Equal(1L, result.Outputs["rejectedReferenceCount"].Require<long>("rejectedReferenceCount"));
        using var quality = JsonDocument.Parse(result.Outputs["referenceQualityJson"].Require<string>("referenceQualityJson"));
        var samples = quality.RootElement.GetProperty("samples");
        JsonElement? rejected = null;
        foreach (var sample in samples.EnumerateArray())
            if (!sample.GetProperty("accepted").GetBoolean()) rejected = sample;
        Assert.True(rejected.HasValue);
        Assert.Equal(3, rejected!.Value.GetProperty("index").GetInt32());
        Assert.Contains("outlier-residual", rejected.Value.GetProperty("reasons")[0].GetString()!);
        var background = result.Outputs["referenceBackground"].Require<VisionImage>("referenceBackground").Mat;
        var anchorPixel = anchor.At<byte>(32, 32);
        Assert.InRange(background.At<float>(32, 32), anchorPixel - 20, anchorPixel + 20);
        Assert.True(result.Summary["fluctuationMean"] is double mean && mean < 10,
            $"fluctuationMean={result.Summary["fluctuationMean"]}");
    }

    [Fact]
    public async Task MultiReference_QualityCheckFlagsSaturatedReference()
    {
        using var anchor = Pattern();
        using var good = WarpPattern(anchor, 0.2, 0.1);
        using var white = Flat(255, 96);
        using var goodImage = VisionImage.Own(good.Clone());
        using var whiteImage = VisionImage.Own(white.Clone());
        var result = await Run(anchor, anchor,
            """{"mode":"absolute","threshold":20,"multiReferenceMode":"mean","rejectOutlierReferences":true,"referenceAlignmentMode":"subpixelTranslation"}""",
            new()
            {
                ["reference2"] = VisionValue.Image(goodImage),
                ["reference3"] = VisionValue.Image(whiteImage)
            });
        Assert.Equal(2L, result.Outputs["validReferenceCount"].Require<long>("validReferenceCount"));
        Assert.Equal(1L, result.Outputs["rejectedReferenceCount"].Require<long>("rejectedReferenceCount"));
        using var quality = JsonDocument.Parse(result.Outputs["referenceQualityJson"].Require<string>("referenceQualityJson"));
        var reasons = quality.RootElement.GetProperty("samples")[2].GetProperty("reasons").EnumerateArray().Select(v => v.GetString()).ToArray();
        Assert.Contains("saturated", reasons);
    }

    [Fact]
    public async Task RepeatedRuns_ReleaseNativeAndManagedTemporariesWithoutFailure()
    {
        using var reference = Pattern(48);
        using var source = WarpPattern(reference, 0.3, -0.2);
        using var maskMat = new Mat(48, 48, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(maskMat, new Rect(6, 6, 36, 36), Scalar.All(255), -1);
        using var mask = VisionImage.Own(maskMat.Clone());
        using var ref2 = WarpPattern(reference, 0.2, 0.1);
        using var ref2Image = VisionImage.Own(ref2.Clone());
        var node = new NodeDefinition("t", "image.difference", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                """{"mode":"absolute","threshold":20,"registrationMode":"subpixelTranslation","registrationTolerance":2,"multiReferenceMode":"median","referenceAlignmentMode":"subpixelTranslation"}"""));
        var parameters = node;
        var iterations = int.TryParse(Environment.GetEnvironmentVariable("VISION_DIFFERENCE_SOAK_RUNS"), out var configured) && configured > 0
            ? configured : 200;
        long baselinePrivateBytes = 0;
        var process = System.Diagnostics.Process.GetCurrentProcess();
        var soakLog = Environment.GetEnvironmentVariable("VISION_DIFFERENCE_SOAK_LOG");
        void Log(string line)
        {
            if (string.IsNullOrWhiteSpace(soakLog)) return;
            process.Refresh();
            File.AppendAllText(soakLog, $"{line} privateMB={process.PrivateMemorySize64 / 1048576.0:0.0} " +
                $"workingMB={process.WorkingSet64 / 1048576.0:0.0} managedMB={GC.GetTotalMemory(false) / 1048576.0:0.0} " +
                $"handles={process.HandleCount}{Environment.NewLine}");
        }
        for (var i = 0; i < iterations; i++)
        {
            if (i > 0 && i % 5000 == 0) Log($"iter={i}");
            using var sourceImage = VisionImage.Own(source.Clone());
            using var referenceImage = VisionImage.Own(reference.Clone());
            var inputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(sourceImage),
                ["reference"] = VisionValue.Image(referenceImage),
                ["reference2"] = VisionValue.Image(ref2Image),
                ["mask"] = VisionValue.Image(mask)
            };
            var result = await new ImageDifferenceNode().ExecuteAsync(new(inputs), parameters, CancellationToken.None);
            Assert.True(result.Outputs.ContainsKey("filteredChangedPixelCount"));
            foreach (var value in result.Outputs.Values)
                (value.Value as IDisposable)?.Dispose();
            if (i == 9)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                process.Refresh();
                baselinePrivateBytes = process.PrivateMemorySize64;
            }
        }
        if (iterations >= 5000 && baselinePrivateBytes > 0)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            process.Refresh();
            var growth = process.PrivateMemorySize64 - baselinePrivateBytes;
            Log($"final growthMB={growth / 1048576.0:0.0} baselineMB={baselinePrivateBytes / 1048576.0:0.0}");
            Assert.True(growth < 128L * 1024 * 1024,
                $"image.difference soak private memory grew {growth / 1048576.0:0.0} MiB over {iterations} runs");
        }
    }
}