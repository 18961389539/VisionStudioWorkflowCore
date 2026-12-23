using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class ScratchDetectionTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(VisionImage image, string json,
        Dictionary<string, VisionValue>? extraInputs = null)
    {
        var node = new NodeDefinition("test", "defect.scratch", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        var inputs = new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(image) };
        if (extraInputs is not null) foreach (var pair in extraInputs) inputs[pair.Key] = pair.Value;
        var result = await new ScratchInspectionNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static VisionImage Canvas(byte background = 180, int width = 96, int height = 96)
        => VisionImage.Own(new Mat(height, width, MatType.CV_8UC1, Scalar.All(background)));

    private static void Line(VisionImage image, Point p1, Point p2, byte value, int thickness = 3)
        => Cv2.Line(image.Mat, p1, p2, Scalar.All(value), thickness);

    private static List<JsonElement> Scratches(NodeExecutorResult result)
        => JsonDocument.Parse(result.Outputs["scratches"].Require<string>("scratches")).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    private static List<JsonElement> Candidates(NodeExecutorResult result)
        => JsonDocument.Parse(result.Outputs["candidates"].Require<string>("candidates")).RootElement.EnumerateArray().Select(e => e.Clone()).ToList();

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "backend", "VisionStudio.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root.");
    }

    [Fact]
    public async Task HorizontalDarkScratchIsMeasuredAndClassified()
    {
        using var image = Canvas();
        Line(image, new Point(10, 30), new Point(52, 30), 100, 3);
        var result = await Run(image, """{"minLength":10,"polarity":"dark"}""");
        var json = result.Outputs["scratches"].Require<string>("scratches");
        Assert.True(result.Outputs["found"].Require<bool>("found"), $"count={result.Summary["count"]} json={json}");
        Assert.Equal(1L, result.Outputs["count"].Require<long>("count"));
        var item = JsonDocument.Parse(json).RootElement[0];
        Assert.Equal("scratch", item.GetProperty("classification").GetString());
        Assert.InRange(item.GetProperty("length").GetDouble(), 36, 46);
        Assert.InRange(item.GetProperty("meanWidth").GetDouble(), 1.5, 6);
        Assert.InRange(item.GetProperty("orientationDeg").GetDouble(), 0, 5);
        Assert.True(item.GetProperty("depthProxy").GetDouble() > 5);
        Assert.Equal("gray-contrast-proxy-not-physical-depth", item.GetProperty("depthProxyKind").GetString());
        Assert.Contains(item.GetProperty("severity").GetString(), new[] { "minor", "major", "critical" });
        Assert.True(item.TryGetProperty("startPoint", out _));
        Assert.True(item.TryGetProperty("endPoint", out _));
        Assert.True(item.TryGetProperty("centerPoint", out _));
        Assert.True(item.TryGetProperty("maxWidth", out _));
        Assert.True(item.TryGetProperty("area", out _));
        Assert.True(item.TryGetProperty("uncertainty", out var uncertainty));
        Assert.True(uncertainty.TryGetProperty("confidenceInterval", out _));
    }

    [Fact]
    public async Task ShortBoundaryScratchNearMinLength_IsFoundWithoutRelaxingThresholds()
    {
        var imagePath = Path.Combine(RepositoryRoot(), "datasets", "scratch", "v1", "images", "scratch-boundary-short.png");
        using var mat = Cv2.ImRead(imagePath, ImreadModes.Grayscale);
        using var image = VisionImage.Own(mat.Clone());
        var result = await Run(image, """{"low":4,"high":10,"minLength":20,"minCount":1,"light":false}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"),
            $"candidates={result.Outputs["candidates"].Require<string>("candidates")} evidence={result.Outputs["evidence"].Require<string>("evidence")}");
        Assert.True(result.Outputs["count"].Require<long>("count") >= 1);
    }

    [Fact]
    public async Task MinLengthBoundary_AcceptsAtThresholdAndRejectsOnePixelAboveWithStageEvidence()
    {
        using var image = Canvas();
        Line(image, new Point(10, 48), new Point(70, 48), 100, 3);
        var probe = await Run(image, JsonSerializer.Serialize(new { minLength = 1.0, polarity = "dark" }));
        var measured = Scratches(probe)[0].GetProperty("length").GetDouble();
        var threshold = (int)Math.Floor(measured);

        var below = await Run(image, JsonSerializer.Serialize(new { minLength = threshold - 1.0, polarity = "dark" }));
        var at = await Run(image, JsonSerializer.Serialize(new { minLength = (double)threshold, polarity = "dark" }));
        var above = await Run(image, JsonSerializer.Serialize(new { minLength = threshold + 1.0, polarity = "dark" }));

        Assert.True(below.Outputs["found"].Require<bool>("found"), $"measured={measured} threshold={threshold}");
        Assert.True(at.Outputs["found"].Require<bool>("found"), $"measured={measured} threshold={threshold}");
        Assert.False(above.Outputs["found"].Require<bool>("found"), $"measured={measured} threshold={threshold}");

        using var evidence = JsonDocument.Parse(above.Outputs["evidence"].Require<string>("evidence"));
        var stageCounts = evidence.RootElement.GetProperty("stageCounts");
        Assert.True(stageCounts.GetProperty("belowMinLength").GetInt32() >= 1, evidence.RootElement.ToString());
        Assert.True(evidence.RootElement.GetProperty("rejectionCounts").GetProperty("belowMinLength").GetInt32() >= 1);
        Assert.True(evidence.RootElement.GetProperty("centerlineLengths").GetArrayLength() >= 1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(135)]
    public async Task ShortScratchesInMultipleDirections_AreDetectedAtMinLength(int angleDeg)
    {
        using var image = Canvas();
        var radians = angleDeg * Math.PI / 180.0;
        var dx = (int)Math.Round(20 * Math.Cos(radians));
        var dy = (int)Math.Round(20 * Math.Sin(radians));
        Line(image, new Point(48 - dx, 48 - dy), new Point(48 + dx, 48 + dy), 100, 3);
        var result = await Run(image, """{"minLength":20,"polarity":"dark","low":2,"high":5}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"),
            $"angle={angleDeg} candidates={result.Outputs["candidates"].Require<string>("candidates")}");
        var scratches = Scratches(result);
        Assert.NotEmpty(scratches);
        Assert.All(scratches, item => Assert.True(item.GetProperty("length").GetDouble() >= 20.0));
    }

    [Fact]
    public async Task ShortScratchNearBorder_IsDetectedWhileTouchingBorderRemainsEdgeArtifact()
    {
        using var image = Canvas();
        Line(image, new Point(8, 28), new Point(8, 68), 100, 3);
        var result = await Run(image, """{"minLength":20,"polarity":"dark","low":2,"high":5}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"),
            $"candidates={result.Outputs["candidates"].Require<string>("candidates")} evidence={result.Outputs["evidence"].Require<string>("evidence")}");
        Assert.Equal("scratch", Scratches(result)[0].GetProperty("classification").GetString());

        using var edgeImage = Canvas();
        Line(edgeImage, new Point(2, 28), new Point(2, 68), 100, 3);
        var edge = await Run(edgeImage, """{"minLength":20,"polarity":"dark","low":2,"high":5}""");
        Assert.False(edge.Outputs["found"].Require<bool>("found"));
        Assert.Contains(Candidates(edge), item => item.GetProperty("classification").GetString() == "edgeArtifact");
    }

    [Theory]
    [InlineData("vertical", 90)]
    [InlineData("diagonal", 45)]
    public async Task VerticalAndDiagonalScratchesReportOrientation(string kind, double expected)
    {
        using var image = Canvas();
        if (kind == "vertical") Line(image, new Point(40, 10), new Point(40, 70), 100, 3);
        else Line(image, new Point(15, 15), new Point(75, 75), 100, 3);
        var result = await Run(image, """{"minLength":10,"polarity":"dark"}""");
        var scratches = Scratches(result);
        Assert.True(scratches.Count > 0, $"kind={kind} candidates={result.Outputs["candidates"].Require<string>("candidates")} summary={JsonSerializer.Serialize(result.Summary)}");
        var orientation = scratches[0].GetProperty("orientationDeg").GetDouble();
        var diff = Math.Abs(((orientation - expected) % 180 + 180) % 180);
        if (diff > 90) diff = 180 - diff;
        Assert.True(diff < 12, $"orientation={orientation} expected={expected} json={result.Outputs["scratches"].Require<string>("scratches")}");
    }

    [Fact]
    public async Task ThinAndWideScratchesAreBothEnhancedAndWidthsDiffer()
    {
        using var image = Canvas();
        Line(image, new Point(10, 20), new Point(70, 20), 100, 1);
        Line(image, new Point(10, 55), new Point(70, 55), 100, 9);
        var result = await Run(image, """{"minLength":15,"polarity":"dark","minScratchWidth":1,"maxScratchWidth":12,"scaleCount":4}""");
        var scratches = Scratches(result);
        Assert.True(scratches.Count >= 2, $"count={result.Summary["count"]} json={result.Outputs["scratches"].Require<string>("scratches")} candidates={result.Outputs["candidates"].Require<string>("candidates")}");
        var widths = scratches.Select(item => item.GetProperty("meanWidth").GetDouble()).OrderBy(v => v).ToArray();
        Assert.True(widths[^1] > widths[0] + 1.5, $"widths={string.Join(',', widths)}");
    }

    [Fact]
    public async Task BrokenScratchIsBridgedWhenGapAndDirectionMatch()
    {
        using var image = Canvas();
        Line(image, new Point(10, 30), new Point(40, 30), 100, 3);
        Line(image, new Point(52, 30), new Point(82, 30), 100, 3);
        var split = await Run(image, """{"minLength":10,"polarity":"dark","bridgeGapPx":0}""");
        var bridged = await Run(image, """{"minLength":10,"polarity":"dark","bridgeGapPx":22,"directionToleranceDeg":30}""");
        Assert.Equal(2L, split.Outputs["count"].Require<long>("count"));
        Assert.True(1L == bridged.Outputs["count"].Require<long>("count"),
            $"count={bridged.Outputs["count"]} summary={JsonSerializer.Serialize(bridged.Summary)} scratches={bridged.Outputs["scratches"].Require<string>("scratches")}");
        var length = Scratches(bridged)[0].GetProperty("length").GetDouble();
        Assert.True(length > 60, $"bridged length={length}");
        Assert.True(bridged.Summary.ContainsKey("bridgedGapCount"));
    }

    [Fact]
    public async Task CurvedScratchProducesCenterlineAndOrientationSpread()
    {
        using var image = Canvas();
        var points = new List<Point>();
        for (var x = 15; x <= 75; x += 3)
        {
            var y = (int)Math.Round(40 + 18 * Math.Sin((x - 15) * Math.PI / 60));
            points.Add(new Point(x, y));
        }
        Cv2.Polylines(image.Mat, new[] { points.ToArray() }, false, Scalar.All(100), 3);
        var result = await Run(image, """{"minLength":20,"polarity":"dark","minSpurLengthPx":2}""");
        var scratches = Scratches(result);
        Assert.NotEmpty(scratches);
        var item = scratches[0];
        Assert.True(item.GetProperty("orientationSpreadDeg").GetDouble() > 3, item.ToString());
        Assert.True(item.GetProperty("curvatureDegPerPx").GetDouble() > 0, item.ToString());
        Assert.True(item.GetProperty("centerline").GetArrayLength() >= 5);
    }

    [Fact]
    public async Task CrossingScratchesAreSplitAndNumberedSeparately()
    {
        using var image = Canvas();
        Line(image, new Point(12, 12), new Point(72, 72), 100, 3);
        Line(image, new Point(12, 72), new Point(72, 12), 100, 3);
        var result = await Run(image, """{"minLength":15,"polarity":"dark","directionToleranceDeg":25}""");
        var scratches = Scratches(result);
        Assert.True(scratches.Count >= 2, $"count={scratches.Count} json={result.Outputs["scratches"].Require<string>("scratches")}");
        var orientations = scratches.Select(item => item.GetProperty("orientationDeg").GetDouble()).OrderBy(v => v).ToArray();
        Assert.Contains(orientations, angle => Math.Abs(angle - 45) < 12);
        Assert.Contains(orientations, angle => Math.Abs(angle - 135) < 12);
        var ids = scratches.Select(item => item.GetProperty("scratchId").GetInt32()).Distinct().Count();
        Assert.Equal(scratches.Count, ids);
    }

    [Fact]
    public async Task ParallelScratchesRemainSeparate()
    {
        using var image = Canvas();
        Line(image, new Point(10, 25), new Point(70, 25), 100, 2);
        Line(image, new Point(10, 45), new Point(70, 45), 100, 2);
        var result = await Run(image, """{"minLength":15,"polarity":"dark"}""");
        Assert.True(2L == result.Outputs["count"].Require<long>("count"),
            $"count={result.Outputs["count"]} scratches={result.Outputs["scratches"].Require<string>("scratches")} candidates={result.Outputs["candidates"].Require<string>("candidates")}");
    }

    [Fact]
    public async Task DarkAndBrightPolaritiesAreSeparatelyEnhanced()
    {
        using var darkBackground = Canvas(90);
        Line(darkBackground, new Point(10, 30), new Point(70, 30), 200, 3);
        var darkOnly = await Run(darkBackground, """{"minLength":10,"polarity":"dark"}""");
        var brightBoth = await Run(darkBackground, """{"minLength":10,"polarity":"both"}""");
        Assert.False(darkOnly.Outputs["found"].Require<bool>("found"));
        Assert.True(brightBoth.Outputs["found"].Require<bool>("found"));
        Assert.Equal("bright", Scratches(brightBoth)[0].GetProperty("polarity").GetString());

        using var image = Canvas();
        Line(image, new Point(10, 25), new Point(70, 25), 40, 3);
        Line(image, new Point(10, 60), new Point(70, 60), 240, 3);
        var both = await Run(image, """{"minLength":10,"polarity":"both"}""");
        var polarities = Scratches(both).Select(item => item.GetProperty("polarity").GetString()).OrderBy(v => v).ToArray();
        Assert.Equal(new[] { "bright", "dark" }, polarities);
    }

    [Fact]
    public async Task LowContrastScratchIsDetectedWithAdjustedThresholds()
    {
        using var image = Canvas(180);
        Line(image, new Point(10, 30), new Point(70, 30), 164, 3);
        var result = await Run(image, """{"minLength":10,"polarity":"dark","low":1,"high":3}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"), $"json={result.Outputs["scratches"].Require<string>("scratches")}");
        Assert.True(Scratches(result)[0].GetProperty("depthProxy").GetDouble() < 30);
    }

    [Fact]
    public async Task GradientIlluminationIsRemovedBeforeScratchMeasurement()
    {
        using var image = VisionImage.Own(new Mat(96, 96, MatType.CV_8UC1, Scalar.All(0)));
        for (var y = 0; y < 96; y++)
        for (var x = 0; x < 96; x++)
            image.Mat.Set(y, x, (byte)Math.Clamp(120 + x * 1.1, 0, 240));
        Line(image, new Point(12, 48), new Point(82, 48), 90, 3);
        var result = await Run(image, """{"minLength":12,"polarity":"dark","backgroundKernel":41,"suppressNonScratch":false}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"), $"json={result.Outputs["candidates"].Require<string>("candidates")}");
        var scratch = Candidates(result).FirstOrDefault(item => item.GetProperty("orientationDeg").GetDouble() < 5);
        Assert.True(scratch.ValueKind == JsonValueKind.Object, result.Outputs["candidates"].Require<string>("candidates"));
        Assert.InRange(scratch.GetProperty("length").GetDouble(), 55, 75);
    }

    [Fact]
    public async Task SaturationMaskSuppressesOverexposedReflection()
    {
        using var image = Canvas(100);
        Cv2.Rectangle(image.Mat, new Rect(20, 20, 30, 20), Scalar.All(255), -1);
        var result = await Run(image, """{"minLength":8,"polarity":"both","saturationThreshold":250,"low":2,"high":5}""");
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.True(Convert.ToDouble(result.Summary["saturatedPixelRatio"]) > 0.05);
    }

    [Fact]
    public async Task BrushedTextureIsSuppressedWhileDiagonalScratchIsKept()
    {
        using var image = Canvas(190);
        // 拉丝纹理：水平细线
        for (var y = 8; y < 88; y += 4)
            Line(image, new Point(4, y), new Point(91, y), 170, 1);
        Line(image, new Point(12, 12), new Point(84, 84), 60, 3);
        var result = await Run(image, """{"minLength":10,"polarity":"dark","textureDirectionDeg":0,"textureDirectionToleranceDeg":15,"low":2,"high":5}""");
        var scratches = Scratches(result);
        Assert.NotEmpty(scratches);
        Assert.All(scratches, item => Assert.Equal("scratch", item.GetProperty("classification").GetString()));
        Assert.All(scratches, item =>
        {
            var orientation = item.GetProperty("orientationDeg").GetDouble();
            var diffToHorizontal = Math.Min(orientation, 180 - orientation);
            Assert.True(diffToHorizontal > 10, $"horizontal texture accepted: {item}");
        });
        var countsJson = result.Summary["classificationCounts"] as Dictionary<string, int>;
        Assert.NotNull(countsJson);
        Assert.True(countsJson!["texture"] > 0, $"classificationCounts={JsonSerializer.Serialize(countsJson)}");
    }

    [Fact]
    public async Task StainIsClassifiedButNotAcceptedWhenSuppressionEnabled()
    {
        using var image = Canvas(180);
        Cv2.Circle(image.Mat, new Point(48, 48), 9, Scalar.All(110), -1);
        var suppressed = await Run(image, """{"minLength":8,"polarity":"dark","low":2,"high":5,"suppressNonScratch":true}""");
        var kept = await Run(image, """{"minLength":8,"polarity":"dark","low":2,"high":5,"suppressNonScratch":false}""");
        Assert.False(suppressed.Outputs["found"].Require<bool>("found"));
        Assert.True(kept.Outputs["found"].Require<bool>("found"));
        Assert.Contains(Candidates(kept), item => item.GetProperty("classification").GetString() == "stain");
    }

    [Fact]
    public async Task EdgeTouchingScratchIsClassifiedAsEdgeArtifact()
    {
        using var image = Canvas(180);
        Line(image, new Point(2, 10), new Point(2, 80), 100, 3);
        var suppressed = await Run(image, """{"minLength":10,"polarity":"dark","low":2,"high":5,"suppressNonScratch":true}""");
        var kept = await Run(image, """{"minLength":10,"polarity":"dark","low":2,"high":5,"suppressNonScratch":false}""");
        Assert.False(suppressed.Outputs["found"].Require<bool>("found"));
        Assert.Contains(Candidates(kept), item => item.GetProperty("classification").GetString() == "edgeArtifact");
    }

    [Fact]
    public async Task OrientationRangeRejectsScratchOutsideAllowedDirections()
    {
        using var image = Canvas();
        Line(image, new Point(15, 15), new Point(75, 75), 100, 3);
        var rejected = await Run(image, """{"minLength":10,"polarity":"dark","orientationMode":"range","orientationStartDeg":100,"orientationEndDeg":170,"low":2,"high":5}""");
        var accepted = await Run(image, """{"minLength":10,"polarity":"dark","orientationMode":"range","orientationStartDeg":20,"orientationEndDeg":70,"low":2,"high":5}""");
        Assert.False(rejected.Outputs["found"].Require<bool>("found"));
        Assert.True(accepted.Outputs["found"].Require<bool>("found"));
    }

    [Theory]
    [InlineData("hessian")]
    [InlineData("tophat")]
    [InlineData("log")]
    public async Task AllEnhancementMethodsDetectScratch(string method)
    {
        using var image = Canvas();
        Line(image, new Point(10, 40), new Point(74, 40), 90, 3);
        var result = await Run(image, JsonSerializer.Serialize(new { minLength = 10, polarity = "dark", enhanceMethod = method, low = 2, high = 5 }));
        Assert.True(result.Outputs["found"].Require<bool>("found"), $"method={method} json={result.Outputs["scratches"].Require<string>("scratches")}");
    }

    [Fact]
    public async Task CriticalRegionAndExcludeRegionAffectSeverityAndDetection()
    {
        using var image = Canvas(180, 96, 96);
        Line(image, new Point(39, 12), new Point(39, 78), 110, 3);
        var critical = new VisionRegion(96, 96, [new([.. Enumerable.Range(0, 96).Select(row => new VisionRegionRun(row, 20, 60))])]);
        var baseline = await Run(image, """{"minLength":15,"polarity":"dark","majorScore":0.2,"criticalScore":0.95}""");
        var weighted = await Run(image, """{"minLength":15,"polarity":"dark","majorScore":0.2,"criticalScore":0.95,"criticalRegionWeight":2}""",
            new() { ["region"] = VisionValue.Region(critical) });
        var baseItem = Scratches(baseline)[0];
        var weightedItem = Scratches(weighted)[0];
        Assert.False(baseItem.GetProperty("inCriticalRegion").GetBoolean());
        Assert.True(weightedItem.GetProperty("inCriticalRegion").GetBoolean());
        Assert.True(weightedItem.GetProperty("severityScore").GetDouble() > baseItem.GetProperty("severityScore").GetDouble());

        var excluded = await Run(image, """{"minLength":15,"polarity":"dark"}""",
            new() { ["excludeRegion"] = VisionValue.Region(critical) });
        Assert.False(excluded.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task NearThresholdResultIsMarkedUncertain()
    {
        using var image = Canvas();
        Line(image, new Point(15, 30), new Point(65, 30), 100, 3);
        var uncertain = await Run(image, """{"minLength":46,"polarity":"dark","guardBandRatio":0.5,"majorScore":0.95,"criticalScore":1.2}""");
        var item = Scratches(uncertain)[0];
        Assert.Equal("uncertain", item.GetProperty("status").GetString());
        Assert.Equal("uncertain", uncertain.Outputs["verdict"].Require<string>("verdict"));

        var strongImage = await Run(image, """{"minLength":10,"polarity":"dark","guardBandRatio":0.01,"majorScore":1.15,"criticalScore":1.4}""");
        Assert.Equal("fail", strongImage.Outputs["verdict"].Require<string>("verdict"));
    }

    [Fact]
    public async Task OverlayResponseAndEvidenceOutputsAreEmitted()
    {
        using var image = Canvas();
        Line(image, new Point(10, 30), new Point(70, 30), 100, 3);
        var result = await Run(image, """{"minLength":10,"polarity":"dark"}""");
        Assert.Equal(96, result.Outputs["image"].Require<VisionImage>("image").Width);
        Assert.False(result.Outputs["responseImage"].Require<VisionImage>("responseImage").Mat.Empty());
        Assert.False(result.Outputs["binaryImage"].Require<VisionImage>("binaryImage").Mat.Empty());
        Assert.False(result.Outputs["bridgedBinaryImage"].Require<VisionImage>("bridgedBinaryImage").Mat.Empty());
        Assert.False(result.Outputs["componentImage"].Require<VisionImage>("componentImage").Mat.Empty());
        Assert.False(result.Outputs["overlay"].Require<VisionImage>("overlay").Mat.Empty());
        using var evidence = JsonDocument.Parse(result.Outputs["evidence"].Require<string>("evidence"));
        Assert.Equal("scratch-multiscale-v2", evidence.RootElement.GetProperty("algorithmVersion").GetString());
        Assert.Equal("dark", evidence.RootElement.GetProperty("polarity").GetString());
        Assert.Equal(96, evidence.RootElement.GetProperty("width").GetInt32());
        Assert.True(evidence.RootElement.GetProperty("connectedComponentsAfterBridge").GetInt32() >= 1);
        Assert.True(evidence.RootElement.GetProperty("stageCounts").GetProperty("measuredCandidates").GetInt32() >= 1);
        Assert.True(evidence.RootElement.GetProperty("topComponents").GetArrayLength() >= 1);
        Assert.True(evidence.RootElement.GetProperty("centerlineLengths").GetArrayLength() >= 1);
        Assert.True(evidence.RootElement.TryGetProperty("rejectionCounts", out var rejectionCounts));
        Assert.Equal(JsonValueKind.Object, rejectionCounts.ValueKind);
        Assert.Equal("accepted", Candidates(result)[0].GetProperty("rejectionReason").GetString());
    }

    [Fact]
    public async Task SubpixelWidthAndParameterValidation()
    {
        using var image = Canvas();
        Line(image, new Point(10, 30), new Point(70, 30), 100, 3);
        var subpixel = await Run(image, """{"minLength":10,"polarity":"dark","subpixelWidth":true}""");
        var pixel = await Run(image, """{"minLength":10,"polarity":"dark","subpixelWidth":false}""");
        var w1 = Scratches(subpixel)[0].GetProperty("meanWidth").GetDouble();
        var w2 = Scratches(pixel)[0].GetProperty("meanWidth").GetDouble();
        Assert.InRange(Math.Abs(w1 - w2), 0, 2.5);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(image, """{"low":10,"high":5}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(image, """{"minScratchWidth":10,"maxScratchWidth":2}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(image, """{"majorScore":0.8,"criticalScore":0.5}"""));
    }
}
