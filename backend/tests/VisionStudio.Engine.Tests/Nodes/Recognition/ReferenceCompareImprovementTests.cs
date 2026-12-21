using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class ReferenceCompareImprovementTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(VisionImage image, VisionImage reference, string json,
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        var node = new NodeDefinition("test", "defect.referenceCompare", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        var inputs = new Dictionary<string, VisionValue>
        {
            ["image"] = VisionValue.Image(image), ["reference"] = VisionValue.Image(reference)
        };
        if (extraInputs is not null) foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;
        var result = await new ReferenceCompareNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static VisionImage Canvas(byte value = 100, int width = 64, int height = 64)
        => VisionImage.Own(new Mat(height, width, MatType.CV_8UC1, Scalar.All(value)));

    private static void Rect(VisionImage image, int x, int y, int width, int height, byte value)
    {
        using var patch = new Mat(image.Mat, new Rect(x, y, width, height));
        patch.SetTo(Scalar.All(value));
    }

    private static List<JsonElement> Defects(NodeExecutorResult result)
        => JsonDocument.Parse(result.Outputs["defects"].Require<string>("defects")).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    private static VisionRegion RectRegion(int canvasWidth, int canvasHeight, int x, int y, int width, int height)
        => new(canvasWidth, canvasHeight,
            [new(Enumerable.Range(y, height).Select(row => new VisionRegionRun(row, x, x + width - 1)).ToArray())]);

    private static VisionImage Pattern(byte background = 90, int width = 64, int height = 64)
    {
        var image = Canvas(background, width, height);
        Cv2.Rectangle(image.Mat, new Rect(8, 8, 16, 14), Scalar.All(170), -1);
        Cv2.Circle(image.Mat, new Point(42, 20), 8, Scalar.All(200), -1);
        Cv2.Rectangle(image.Mat, new Rect(20, 38, 24, 10), Scalar.All(140), -1);
        Cv2.Line(image.Mat, new Point(6, 58), new Point(56, 50), Scalar.All(190), 2);
        return image;
    }

    [Fact]
    public async Task RotationRegistrationReportsTransformQualityAndOverlap()
    {
        using var reference = Pattern();
        var matrix = Cv2.GetRotationMatrix2D(new Point2f(32, 32), 5, 1.0);
        matrix.Set(0, 2, matrix.At<double>(0, 2) + 2);
        matrix.Set(1, 2, matrix.At<double>(1, 2) - 1);
        using var source = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(90)));
        Cv2.WarpAffine(reference.Mat, source.Mat, matrix, new Size(64, 64), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(90));
        var result = await Run(source, reference, """{"registrationMode":"euclidean","threshold":25,"minArea":4,"majorArea":1000,"criticalArea":2000}""");
        Assert.Equal("ok", result.Outputs["registrationStatus"].Require<string>("registrationStatus"));
        Assert.True(result.Outputs["registrationQuality"].Require<double>("registrationQuality") > 0.6,
            $"quality={result.Outputs["registrationQuality"]} errors={result.Summary["referenceSampleAlignmentErrors"]}");
        Assert.True(result.Outputs["overlapRatio"].Require<double>("overlapRatio") > 0.7);
        var rotation = result.Outputs["rotationDeg"].Require<double>("rotationDeg");
        Assert.True(Math.Abs(Math.Abs(rotation) - 5) < 1.5, $"rotation={rotation}");
        using var transform = JsonDocument.Parse(result.Outputs["transformJson"].Require<string>("transformJson"));
        Assert.Equal("euclidean", transform.RootElement.GetProperty("mode").GetString());
        Assert.True(result.Outputs.ContainsKey("inlierCount"));
    }

    [Fact]
    public async Task AffineRegistrationRecoversScaleAndTranslation()
    {
        using var reference = Pattern();
        var matrix = Cv2.GetRotationMatrix2D(new Point2f(32, 32), -4, 1.06);
        matrix.Set(0, 2, matrix.At<double>(0, 2) + 1.5);
        matrix.Set(1, 2, matrix.At<double>(1, 2) + 2.5);
        using var source = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(90)));
        Cv2.WarpAffine(reference.Mat, source.Mat, matrix, new Size(64, 64), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(90));
        var result = await Run(source, reference, """{"registrationMode":"affine","threshold":25,"minArea":4,"majorArea":1000,"criticalArea":2000}""");
        Assert.Equal("ok", result.Outputs["registrationStatus"].Require<string>("registrationStatus"));
        Assert.True(result.Outputs["registrationQuality"].Require<double>("registrationQuality") > 0.5);
        var scale = result.Outputs["scale"].Require<double>("scale");
        Assert.InRange(scale, 0.95, 1.18);
    }

    [Fact]
    public async Task RegistrationQualityGateReturnsUncertainInsteadOfDefects()
    {
        using var reference = Canvas();
        using var source = Canvas();
        for (var x = 0; x < 64; x += 4) Cv2.Line(source.Mat, new Point(x, 0), new Point(x, 63), Scalar.All(200), 2);
        for (var y = 0; y < 64; y += 4) Cv2.Line(reference.Mat, new Point(0, y), new Point(63, y), Scalar.All(200), 2);
        var result = await Run(source, reference, """{"threshold":15,"minArea":1,"minRegistrationQuality":0.95}""");
        Assert.Equal("uncertain", result.Outputs["verdict"].Require<string>("verdict"));
        Assert.Equal("uncertain", result.Outputs["registrationStatus"].Require<string>("registrationStatus"));
        Assert.False(result.Outputs["pass"].Require<bool>("pass"));
        Assert.Equal("registration-quality-below-threshold", result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(0L, result.Outputs["count"].Require<long>("count"));
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0d, result.Outputs["area"].Require<double>("area"));
        Assert.False(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
    }

    [Fact]
    public async Task MeanStdNormalizationRemovesLinearExposureChange()
    {
        using var reference = Pattern(80);
        using var source = VisionImage.Own(new Mat());
        reference.Mat.ConvertTo(source.Mat, MatType.CV_8UC1, 1.2, 8);
        var raw = await Run(source, reference, """{"threshold":12,"minArea":4}""");
        var normalized = await Run(source, reference, """{"threshold":12,"minArea":4,"normalization":"meanStd"}""");
        Assert.True(raw.Outputs["count"].Require<long>("count") > 0);
        Assert.Equal(0L, normalized.Outputs["count"].Require<long>("count"));
        Assert.Equal("meanStd", normalized.Summary["normalization"]);
    }

    [Fact]
    public async Task FlatFieldNormalizationReducesIlluminationGradientResidual()
    {
        using var reference = Canvas(120);
        using var source = Canvas(120);
        Rect(reference, 25, 25, 10, 10, 60);
        for (var y = 0; y < 64; y++)
        for (var x = 0; x < 64; x++)
            source.Mat.Set(y, x, (byte)Math.Clamp(reference.Mat.At<byte>(y, x) + (x - 32) * 0.6, 0, 255));
        var raw = await Run(source, reference, """{"threshold":15,"minArea":2}""");
        var normalized = await Run(source, reference, """{"threshold":15,"minArea":2,"normalization":"flatField","normalizationWindow":61}""");
        Assert.True(normalized.Outputs["area"].Require<double>("area") < raw.Outputs["area"].Require<double>("area"),
            $"raw={raw.Outputs["area"]} normalized={normalized.Outputs["area"]}");
    }

    [Theory]
    [InlineData("absoluteDifference", 30, 1L)]
    [InlineData("squaredDifference", 5000, 1L)]
    [InlineData("normalizedDifference", 30, 1L)]
    [InlineData("gradientDifference", 8, 1L)]
    [InlineData("structuralDifference", 20, 1L)]
    public async Task DifferenceMetricModesDetectBrightPatch(string mode, double threshold, long expected)
    {
        using var reference = Canvas();
        using var source = Canvas();
        Rect(source, 20, 20, 6, 6, 200);
        var result = await Run(source, reference, JsonSerializer.Serialize(new { compareMode = mode, threshold, minArea = 2 }));
        Assert.True(result.Outputs["count"].Require<long>("count") >= expected,
            $"mode={mode} count={result.Outputs["count"]} summary={JsonSerializer.Serialize(result.Summary)}");
    }

    [Fact]
    public async Task HysteresisWeakThresholdConnectsWeakExtensionAndMinLengthFilters()
    {
        using var reference = Canvas();
        using var source = Canvas();
        Rect(source, 10, 20, 20, 4, 130);
        Rect(source, 30, 20, 10, 4, 115);
        var strongOnly = await Run(source, reference, """{"threshold":30,"minArea":1}""");
        var hysteresis = await Run(source, reference, """{"threshold":30,"weakThreshold":10,"minArea":1}""");
        Assert.True(hysteresis.Outputs["area"].Require<double>("area") > strongOnly.Outputs["area"].Require<double>("area"));

        using var lineSource = Canvas();
        using var lineRef = Canvas();
        Rect(lineSource, 10, 20, 2, 12, 200);
        var shortDropped = await Run(lineSource, lineRef, """{"threshold":30,"minArea":1,"minLength":25}""");
        var kept = await Run(lineSource, lineRef, """{"threshold":30,"minArea":1,"minLength":5}""");
        Assert.Equal(0L, shortDropped.Outputs["count"].Require<long>("count"));
        Assert.Equal(1L, kept.Outputs["count"].Require<long>("count"));
    }

    [Fact]
    public async Task FillHolesMergeDistanceAndEdgeMarginFilterMask()
    {
        using var reference = Canvas();
        using var ring = Canvas();
        Cv2.Rectangle(ring.Mat, new Rect(20, 20, 11, 11), Scalar.All(200), 2);
        var ringRaw = await Run(ring, reference, """{"threshold":30,"minArea":1}""");
        var ringFilled = await Run(ring, reference, """{"threshold":30,"minArea":1,"fillHoles":true}""");
        Assert.True(ringFilled.Outputs["area"].Require<double>("area") > ringRaw.Outputs["area"].Require<double>("area"));

        using var mergeSource = Canvas();
        using var mergeRef = Canvas();
        Rect(mergeSource, 10, 10, 2, 2, 200);
        Rect(mergeSource, 14, 10, 2, 2, 200);
        var separate = await Run(mergeSource, mergeRef, """{"threshold":30,"minArea":1}""");
        var merged = await Run(mergeSource, mergeRef, """{"threshold":30,"minArea":1,"mergeDistancePx":2}""");
        Assert.Equal(2L, separate.Outputs["count"].Require<long>("count"));
        Assert.Equal(1L, merged.Outputs["count"].Require<long>("count"));

        using var marginSource = Canvas();
        using var marginRef = Canvas();
        Rect(marginSource, 1, 20, 4, 4, 200);
        Rect(marginSource, 30, 30, 4, 4, 200);
        var margin = await Run(marginSource, marginRef, """{"threshold":30,"minArea":1,"edgeMarginPx":5}""");
        Assert.Equal(1L, margin.Outputs["count"].Require<long>("count"));
        Assert.Equal(16d, margin.Outputs["area"].Require<double>("area"));
    }

    [Theory]
    [InlineData("scratch", 4, 2, 24, 200)]
    [InlineData("stain", 15, 6, 6, 130)]
    [InlineData("missing", 25, 6, 6, 20)]
    [InlineData("extra", 25, 6, 6, 180)]
    public async Task DefectTypesAndCompleteGeometryAreReported(string expectedType, int threshold, int width, int height, byte value)
    {
        using var reference = Canvas();
        using var source = Canvas();
        Rect(source, 20, 20, width, height, value);
        var result = await Run(source, reference, JsonSerializer.Serialize(new { threshold, minArea = 2 }));
        var defects = Defects(result);
        Assert.NotEmpty(defects);
        var item = defects[0];
        Assert.Equal(expectedType, item.GetProperty("type").GetString());
        Assert.True(item.TryGetProperty("defectId", out _));
        Assert.True(item.TryGetProperty("bbox", out _));
        Assert.True(item.TryGetProperty("center", out _));
        Assert.True(item.TryGetProperty("contour", out _));
        Assert.True(item.TryGetProperty("meanDifference", out _));
        Assert.True(item.TryGetProperty("maxDifference", out _));
        Assert.True(item.TryGetProperty("severity", out _));
        Assert.True(item.TryGetProperty("confidence", out _));
        Assert.True(item.TryGetProperty("sourceRegion", out _));
        Assert.True(item.TryGetProperty("referenceValue", out _));
        Assert.True(item.TryGetProperty("currentValue", out _));
        Assert.True(item.TryGetProperty("status", out _));
        Assert.True(item.GetProperty("contour").GetArrayLength() >= 3);
    }

    [Fact]
    public async Task ShiftedEdgeAndRegistrationArtifactAreClassified()
    {
        using var reference = Canvas();
        using var shifted = Canvas();
        Rect(shifted, 20, 20, 4, 8, 130);
        Rect(shifted, 24, 20, 4, 8, 70);
        var shiftedResult = await Run(shifted, reference, """{"threshold":20,"minArea":2}""");
        Assert.Contains(Defects(shiftedResult), item => item.GetProperty("type").GetString() == "shifted");

        using var borderSource = Canvas();
        Rect(borderSource, 0, 20, 4, 4, 130);
        var artifact = await Run(borderSource, reference, """{"threshold":20,"minArea":2}""");
        Assert.Contains(Defects(artifact), item => item.GetProperty("type").GetString() == "registrationArtifact");
    }

    [Fact]
    public async Task CriticalAndExcludeRegionsApplyIndependentThresholdAndWeight()
    {
        using var reference = Canvas();
        using var source = Canvas();
        Rect(source, 10, 10, 4, 4, 125);
        Rect(source, 34, 30, 4, 4, 113);
        var critical = RectRegion(64, 64, 30, 26, 14, 14);
        var baseline = await Run(source, reference, """{"threshold":20,"minArea":2,"criticalRegionWeight":2}""");
        var criticalResult = await Run(source, reference, """{"threshold":20,"minArea":2,"criticalThreshold":10,"criticalRegionWeight":2}""",
            new() { ["criticalRegion"] = VisionValue.Region(critical) });
        Assert.Equal(1L, baseline.Outputs["count"].Require<long>("count"));
        Assert.Equal(2L, criticalResult.Outputs["count"].Require<long>("count"));
        var criticalDefect = Defects(criticalResult).Single(item => item.GetProperty("sourceRegion").GetString() == "critical");
        Assert.True(criticalDefect.GetProperty("inCriticalRegion").GetBoolean());

        var excluded = await Run(source, reference, """{"threshold":20,"minArea":2}""",
            new() { ["excludeRegion"] = VisionValue.Region(RectRegion(64, 64, 8, 8, 10, 10)) });
        Assert.Equal(0L, excluded.Outputs["count"].Require<long>("count"));
    }

    [Fact]
    public async Task GuardBandVerdictDistinguishesPassFailUncertain()
    {
        using var reference = Canvas();
        using var source = Canvas();
        var pass = await Run(source, reference, """{"threshold":20,"minArea":2}""");
        Assert.Equal("pass", pass.Outputs["verdict"].Require<string>("verdict"));
        Assert.True(pass.Outputs["pass"].Require<bool>("pass"));
        Assert.True(pass.Outputs["qualityPassed"].Require<bool>("qualityPassed"));

        Rect(source, 20, 20, 5, 5, 120);
        var edge = await Run(source, reference, """{"threshold":20,"minArea":2,"guardBandRatio":0.1}""");
        Assert.Equal("uncertain", edge.Outputs["verdict"].Require<string>("verdict"));
        Assert.Equal("uncertain", Defects(edge)[0].GetProperty("status").GetString());
        Assert.False(edge.Outputs["pass"].Require<bool>("pass"));

        Rect(source, 40, 40, 5, 5, 180);
        var confirmed = await Run(source, reference, """{"threshold":20,"minArea":2,"guardBandRatio":0.05}""");
        Assert.Equal("fail", confirmed.Outputs["verdict"].Require<string>("verdict"));
        Assert.False(confirmed.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Contains(Defects(confirmed), item => item.GetProperty("status").GetString() == "fail");
    }

    [Fact]
    public async Task MedianReferenceAggregationResistsOutlierReference()
    {
        using var reference = Canvas(100);
        using var second = Canvas(100);
        using var outlier = Canvas(200);
        using var source = Canvas(100);
        Rect(source, 20, 20, 4, 4, 130);
        var inputs = new Dictionary<string, VisionValue>
        {
            ["reference2"] = VisionValue.Image(second), ["reference3"] = VisionValue.Image(outlier)
        };
        var median = await Run(source, reference, """{"threshold":20,"minArea":1,"referenceAggregation":"median"}""", inputs);
        var mean = await Run(source, reference, """{"threshold":20,"minArea":1,"referenceAggregation":"mean"}""", inputs);
        Assert.Equal(16d, median.Outputs["area"].Require<double>("area"));
        Assert.True(mean.Outputs["area"].Require<double>("area") > 100, $"meanArea={mean.Outputs["area"]}");
    }

    [Fact]
    public async Task TwoStageRegistrationMasksLargeDefectAndReportsState()
    {
        using var reference = Pattern();
        using var source = VisionImage.Own(new Mat());
        // 平移 1 像素 + 大块缺陷
        var matrix = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
        matrix.Set(0, 0, 1d); matrix.Set(1, 1, 1d); matrix.Set(0, 2, 1.0); matrix.Set(1, 2, 1.0);
        Cv2.WarpAffine(reference.Mat, source.Mat, matrix, new Size(64, 64), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(90));
        Rect(source, 30, 10, 12, 12, 230);
        var result = await Run(source, reference, """{"registrationTolerance":2,"threshold":30,"minArea":3,"twoStageRegistration":true,"majorArea":1000,"criticalArea":2000}""");
        Assert.True(Convert.ToBoolean(result.Summary["twoStageRegistrationApplied"]), $"summary={JsonSerializer.Serialize(result.Summary)}");
        Assert.True(Convert.ToInt64(result.Summary["twoStageMaskedPixels"]) > 0);
        Assert.Equal("ok", result.Outputs["registrationStatus"].Require<string>("registrationStatus"));
    }

    [Fact]
    public async Task OverlayDifferenceEvidenceAndReferenceVersionAreEmitted()
    {
        using var reference = Canvas();
        using var source = Canvas();
        Rect(source, 20, 20, 5, 5, 180);
        var result = await Run(source, reference, """{"threshold":20,"minArea":2,"referenceVersion":"gold-v3.2","compareMode":"absoluteDifference"}""");
        Assert.False(result.Outputs["overlay"].Require<VisionImage>("overlay").Mat.Empty());
        Assert.False(result.Outputs["differenceImage"].Require<VisionImage>("differenceImage").Mat.Empty());
        using var evidence = JsonDocument.Parse(result.Outputs["evidence"].Require<string>("evidence"));
        Assert.Equal("gold-v3.2", evidence.RootElement.GetProperty("referenceVersion").GetString());
        Assert.Equal("reference-compare-v2", evidence.RootElement.GetProperty("algorithmVersion").GetString());
        Assert.Equal("absoluteDifference", evidence.RootElement.GetProperty("compareMode").GetString());
        Assert.Equal("gold-v3.2", result.Summary["referenceVersion"]);
        Assert.True(result.Outputs["globalScore"].Require<double>("globalScore") < 1);
    }

    [Fact]
    public async Task InvalidExtendedParametersAndReferenceValidityAreRejected()
    {
        using var source = Canvas();
        using var reference = Canvas();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source, reference, """{"weakThreshold":30,"strongThreshold":20}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source, reference, """{"registrationMode":"magic"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source, reference, """{"normalization":"magic"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source, reference, """{"compareMode":"magic"}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source, reference, """{"mergeDistancePx":4,"fillHoles":true,"guardBandRatio":0.6}"""));

        using var overexposed = Canvas(255);
        var satError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source, overexposed, """{"maxReferenceSaturatedRatio":0.5}"""));
        Assert.Contains("reference saturation ratio", satError.Message);

        using var colorReference = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC3, new Scalar(100, 100, 100)));
        var channelError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source, colorReference, "{}"));
        Assert.Contains("channel counts must match", channelError.Message);
    }

    [Fact]
    public async Task EdgeRegistrationAlignsShiftedPatternDespiteBrightness()
    {
        using var reference = Pattern();
        using var shifted = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(90)));
        using var matrix = Cv2.GetRotationMatrix2D(new Point2f(0, 0), 0, 1);
        matrix.Set(0, 2, 3d);
        Cv2.WarpAffine(reference.Mat, shifted.Mat, matrix, new Size(64, 64), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(90));
        using var source = VisionImage.Own(new Mat());
        shifted.Mat.ConvertTo(source.Mat, MatType.CV_8UC1, 1, 40);
        var aligned = await Run(source, reference, """{"registrationMode":"edges","registrationTolerance":5,"compareMode":"gradientDifference","threshold":18,"minArea":8,"majorArea":1000,"criticalArea":2000}""");
        Assert.Equal("ok", aligned.Outputs["registrationStatus"].Require<string>("registrationStatus"));
        var shift = Math.Abs(Convert.ToDouble(aligned.Summary["shiftX"]));
        Assert.InRange(shift, 1.5, 4.5);
        Assert.True(aligned.Outputs["overlapRatio"].Require<double>("overlapRatio") > 0.8);
    }

    [Fact]
    public async Task FeatureRegistrationReportsInliersForRotatedTexture()
    {
        using var reference = Canvas(30, 128, 128);
        Cv2.Rectangle(reference.Mat, new Rect(12, 16, 46, 30), Scalar.All(220), -1);
        Cv2.Circle(reference.Mat, new Point(96, 40), 16, Scalar.All(190), -1);
        Cv2.Rectangle(reference.Mat, new Rect(24, 78, 72, 18), Scalar.All(150), -1);
        Cv2.Line(reference.Mat, new Point(10, 118), new Point(112, 100), Scalar.All(240), 3);
        using var source = VisionImage.Own(new Mat(128, 128, MatType.CV_8UC1, Scalar.All(30)));
        using var matrix = Cv2.GetRotationMatrix2D(new Point2f(64, 64), 6, 1);
        Cv2.WarpAffine(reference.Mat, source.Mat, matrix, new Size(128, 128), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(30));
        var result = await Run(source, reference, """{"registrationMode":"features","threshold":30,"minArea":8,"majorArea":4000,"criticalArea":8000}""");
        var status = result.Outputs["registrationStatus"].Require<string>("registrationStatus");
        Assert.True(status == "ok", $"status={status} inliers={result.Outputs["inlierCount"].Value} quality={result.Outputs["registrationQuality"].Value}");
        Assert.True(result.Outputs["inlierCount"].Require<long>("inlierCount") >= 4);
        Assert.True(result.Outputs["registrationQuality"].Require<double>("registrationQuality") > 0.45);
        using var transform = JsonDocument.Parse(result.Outputs["transformJson"].Require<string>("transformJson"));
        Assert.Equal("features", transform.RootElement.GetProperty("mode").GetString());
    }

    [Fact]
    public async Task PartitionRegistrationAbsorbsOppositeHalfShifts()
    {
        using var reference = Pattern();
        using var source = Canvas(90);
        for (var y = 0; y < 64; y++)
        for (var x = 0; x < 64; x++)
        {
            var fromX = x < 32 ? x - 2 : x + 2;
            var sampleX = Math.Clamp(fromX, 0, 63);
            source.Mat.Set<byte>(y, x, reference.Mat.At<byte>(y, sampleX));
        }
        var globalOnly = await Run(source, reference, """{"registrationTolerance":4,"threshold":18,"minArea":8,"majorArea":2000,"criticalArea":4000}""");
        var partitioned = await Run(source, reference, """{"registrationTolerance":4,"partitionGrid":2,"maxDeformationPx":4,"threshold":18,"minArea":8,"majorArea":2000,"criticalArea":4000}""");
        Assert.True(partitioned.Outputs["deformationMagnitude"].Require<double>("deformationMagnitude") > 0.5);
        Assert.True(partitioned.Outputs["area"].Require<double>("area") < globalOnly.Outputs["area"].Require<double>("area"));
    }

    [Fact]
    public async Task EdgeDifferenceIgnoresUniformBrightnessAndKeepsAScratch()
    {
        using var reference = Canvas(100);
        using var brighter = Canvas(160);
        using var scratched = Canvas(160);
        Cv2.Line(scratched.Mat, new Point(8, 30), new Point(56, 34), Scalar.All(20), 1);
        var exposure = await Run(brighter, reference, """{"compareMode":"edgeDifference","threshold":20,"minArea":4}""");
        var defect = await Run(scratched, reference, """{"compareMode":"edgeDifference","threshold":20,"minArea":4}""");
        Assert.Equal(0L, exposure.Outputs["count"].Require<long>("count"));
        Assert.True(defect.Outputs["count"].Require<long>("count") >= 1);
        Assert.True(defect.Outputs["area"].Require<double>("area") < 400);
        Assert.Equal("edgeDifference", defect.Summary["compareMode"]);
    }

    [Fact]
    public async Task MinDiffAggregationMatchesClosestReferencePerLocalRegion()
    {
        using var r1 = Canvas(100);
        using var r2 = Canvas(120);
        using var r3 = Canvas(140);
        using var source = Canvas(102);
        var inputs = new Dictionary<string, VisionValue>
        {
            ["reference2"] = VisionValue.Image(r2), ["reference3"] = VisionValue.Image(r3)
        };

        static double ReferenceMean(NodeExecutorResult result)
            => Cv2.Mean(result.Outputs["alignedReference"].Require<VisionImage>("alignedReference").Mat).Val0;

        var mean = await Run(source, r1, """{"referenceAggregation":"mean","threshold":10,"minArea":1}""", inputs);
        var median = await Run(source, r1, """{"referenceAggregation":"median","threshold":10,"minArea":1}""", inputs);
        var minDiff = await Run(source, r1, """{"referenceAggregation":"minDiff","threshold":10,"minArea":1}""", inputs);

        // 三种聚合对同一像素(100/120/140，检测图 102)的参考灰度：均值=120，中值=120，最小差异=100。
        Assert.Equal(120d, ReferenceMean(mean), 1);
        Assert.Equal(120d, ReferenceMean(median), 1);
        Assert.Equal(100d, ReferenceMean(minDiff), 0.5);

        // |102-120|=18 达到阈值10 产生缺陷；|102-100|=2 不产生缺陷，杜绝误判。
        Assert.True(mean.Outputs["count"].Require<long>("count") > 0, $"meanCount={mean.Outputs["count"].Value}");
        Assert.True(median.Outputs["count"].Require<long>("count") > 0, $"medianCount={median.Outputs["count"].Value}");
        Assert.Equal(0L, minDiff.Outputs["count"].Require<long>("count"));
    }

    [Fact]
    public async Task MinDiffReportsMatchedReferenceIndexAndContribution()
    {
        using var r1 = Canvas(100);
        using var r2 = Canvas(120);
        using var r3 = Canvas(140);
        using var source = Canvas(102);
        var inputs = new Dictionary<string, VisionValue>
        {
            ["reference2"] = VisionValue.Image(r2), ["reference3"] = VisionValue.Image(r3)
        };
        var result = await Run(source, r1, """{"referenceAggregation":"minDiff","threshold":10,"minArea":1}""", inputs);

        Assert.True(result.Outputs.ContainsKey("referenceContribution"));
        Assert.True(result.Outputs.ContainsKey("minDiffReferenceIndex"));

        using var contribution = JsonDocument.Parse(result.Outputs["referenceContribution"].Require<string>("referenceContribution"));
        var shares = contribution.RootElement.GetProperty("shares").EnumerateArray().Select(e => e.GetDouble()).ToArray();
        Assert.Equal(3, shares.Length);
        Assert.Equal(1d, shares[0], 3);
        Assert.Equal(0d, shares[1], 3);
        Assert.Equal(0d, shares[2], 3);
        Assert.Equal(1d, contribution.RootElement.GetProperty("consistency").GetDouble(), 3);

        var indexMat = result.Outputs["minDiffReferenceIndex"].Require<VisionImage>("minDiffReferenceIndex").Mat;
        Assert.Equal(1f, indexMat.At<float>(0, 0));
        Assert.Equal(1d, Cv2.Mean(indexMat).Val0, 4);
    }

    private static VisionImage CanvasWithMeta(byte value, params (string Key, string Value)[] metadata)
    {
        var image = VisionImage.Own(new Mat(64, 64, MatType.CV_8UC1, Scalar.All(value)));
        image.SetMetadata(metadata.Select(pair => new KeyValuePair<string, string>(pair.Key, pair.Value)));
        return image;
    }

    [Fact]
    public async Task ProductModelMismatch_BlocksRun()
    {
        using var reference = CanvasWithMeta(100, ("productModel", "B-200"));
        using var source = Canvas(100);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(source, reference, """{"productModel":"A-100","threshold":20,"minArea":1}"""));
        Assert.Contains("stage=reference-metadata-mismatch", error.Message);
    }

    [Fact]
    public async Task ResolutionMismatch_BlocksRun()
    {
        using var reference = CanvasWithMeta(100, ("width", "128"), ("height", "128"));
        using var source = Canvas(100); // 64x64
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(source, reference, """{"threshold":20,"minArea":1}"""));
        Assert.Contains("stage=reference-resolution-mismatch", error.Message);
    }

    [Fact]
    public async Task CameraSerialChange_InvalidatesReferenceInStrictMode()
    {
        using var reference = CanvasWithMeta(100, ("cameraSerial", "CAM-OLD"));
        using var source = CanvasWithMeta(100, ("cameraSerial", "CAM-NEW"));
        var strict = await Run(source, reference, """{"threshold":20,"minArea":1}""");
        Assert.False(strict.Outputs["referenceValid"].Require<bool>("referenceValid"));
        Assert.Equal("uncertain", strict.Outputs["verdict"].Require<string>("verdict"));
        Assert.False(strict.Outputs["pass"].Require<bool>("pass"));
        Assert.Contains("reference-invalid", strict.Outputs["reason"].Require<string>("reason"));
        Assert.Contains("cameraSerial", strict.Outputs["referenceIssues"].Require<string>("referenceIssues"));

        // warn 模式只记录警告，不使参考图失效，正常良品仍可 pass。
        using var reference2 = CanvasWithMeta(100, ("cameraSerial", "CAM-OLD"));
        using var source2 = CanvasWithMeta(100, ("cameraSerial", "CAM-NEW"));
        var warn = await Run(source2, reference2, """{"threshold":20,"minArea":1,"referenceValidationMode":"warn"}""");
        Assert.True(warn.Outputs["referenceValid"].Require<bool>("referenceValid"));
        Assert.Equal("pass", warn.Outputs["verdict"].Require<string>("verdict"));
        Assert.Contains("cameraSerial", warn.Outputs["referenceWarnings"].Require<string>("referenceWarnings"));
    }

    [Fact]
    public async Task ReferenceVersionMismatch_InvalidatesWithoutBlocking()
    {
        using var reference = CanvasWithMeta(100, ("referenceVersion", "v2"));
        using var source = Canvas(100);
        var result = await Run(source, reference, """{"threshold":20,"minArea":1,"referenceVersion":"v3"}""");
        Assert.False(result.Outputs["referenceValid"].Require<bool>("referenceValid"));
        Assert.Equal("uncertain", result.Outputs["verdict"].Require<string>("verdict"));
        Assert.Equal("strict", result.Outputs["referenceValidationMode"].Require<string>("referenceValidationMode"));
    }

    [Fact]
    public async Task OverexposedReference_IsInvalidAndNeverPass()
    {
        using var reference = Canvas(255);
        using var source = Canvas(100);
        var result = await Run(source, reference, """{"threshold":20,"minArea":1}""");
        Assert.False(result.Outputs["referenceValid"].Require<bool>("referenceValid"));
        Assert.False(result.Outputs["pass"].Require<bool>("pass"));
        Assert.NotEqual("pass", result.Outputs["verdict"].Require<string>("verdict"));
        Assert.Contains("reference-overexposed", result.Outputs["referenceIssues"].Require<string>("referenceIssues"));
    }

    [Fact]
    public async Task EmptyInspectionDomain_NeverEmitsPass()
    {
        using var reference = Canvas(100);
        using var source = Canvas(100);
        var result = await Run(source, reference, """{"threshold":20,"minArea":1}""",
            new() { ["excludeRegion"] = VisionValue.Region(RectRegion(64, 64, 0, 0, 64, 64)) });
        Assert.False(result.Outputs["referenceValid"].Require<bool>("referenceValid"));
        Assert.Equal("uncertain", result.Outputs["verdict"].Require<string>("verdict"));
        Assert.False(result.Outputs["pass"].Require<bool>("pass"));
        Assert.Contains("empty-inspection-domain", result.Outputs["reason"].Require<string>("reason"));
    }
}
