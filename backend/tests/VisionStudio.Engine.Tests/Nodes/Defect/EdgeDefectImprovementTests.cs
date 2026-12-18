using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;
using VisionStudio.Imaging;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.edgeDefect 的参考边、法向偏差、分类、门限、单位和证据。
/// 默认 nominal + px + scale 1 的旧口径由 BatchDefectAnalysisTests 守住。
/// </summary>
public sealed class EdgeDefectImprovementTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("edge", "defect.edgeDefect", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static List<VisionPoint2D> LineSamples(int count, double y, Func<int, double>? offset = null)
    {
        var samples = new List<VisionPoint2D>(count);
        for (var x = 0; x < count; x++) samples.Add(new VisionPoint2D(x, y + (offset?.Invoke(x) ?? 0)));
        return samples;
    }

    private static VisionLine2D Line(int count, double y) => new(new VisionPoint2D(0, y), new VisionPoint2D(count - 1, y));

    private static async Task<NodeExecutorResult> Run(IReadOnlyList<VisionPoint2D> samples, string json, VisionLine2D? line = null, Dictionary<string, VisionValue>? extra = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList(samples.ToArray())
        };
        if (line is { } nominal) inputs["nominalLine"] = VisionValue.Line(nominal);
        if (extra is not null)
            foreach (var pair in extra) inputs[pair.Key] = pair.Value;
        return await new EdgeDefectNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);
    }

    private static JsonElement[] Defects(NodeExecutorResult result)
    {
        using var document = JsonDocument.Parse((string)result.Outputs["defectsJson"].Value!);
        return document.RootElement.GetProperty("defects").EnumerateArray().Select(item => item.Clone()).ToArray();
    }

    private static string Text(NodeExecutorResult result, string port) => (string)result.Outputs[port].Value!;

    private static double Number(NodeExecutorResult result, string port) => (double)result.Outputs[port].Value!;

    private static long Integer(NodeExecutorResult result, string port) => (long)result.Outputs[port].Value!;

    [Fact]
    public void Locator_IgnoresSaturatedSpike()
    {
        var gray = Enumerable.Repeat(40d, 17).ToArray();
        gray[2] = 255;
        for (var i = 14; i < 17; i++) gray[i] = 180;
        var defined = Enumerable.Repeat(true, 17).ToArray();
        var saturated = new bool[17];
        saturated[2] = true;
        var raw = EdgeProfileLocator.Locate(gray, defined, saturated, "gradientPeak", "any", false, 0, 250);
        var clean = EdgeProfileLocator.Locate(gray, defined, saturated, "gradientPeak", "any", true, 0, 250);
        Assert.True(clean.Offset > raw.Offset + 4, $"raw {raw.Offset:0.###} found {raw.Found} clean {clean.Offset:0.###} found {clean.Found} hot {clean.Saturated}");
    }

    [Fact]
    public async Task StraightEdge_NegativeChipAndPositiveBurrUseNormalSign()
    {
        var chip = await Run(LineSamples(160, 50, x => x is >= 40 and < 70 ? -3 : 0),
            """{"maxDeviation":1,"minSegmentLength":2,"polarity":"both"}""", Line(160, 50));
        var chipDefect = Assert.Single(Defects(chip));
        Assert.Equal("chip", chipDefect.GetProperty("classification").GetString());
        Assert.True(chipDefect.GetProperty("depth").GetDouble() < -2);
        Assert.True(chipDefect.GetProperty("normalDirection").GetProperty("y").GetDouble() > 0.9);
        Assert.InRange(chipDefect.GetProperty("length").GetDouble(), 28, 34);

        var burr = await Run(LineSamples(160, 50, x => x is >= 80 and < 84 ? 2.5 : 0),
            """{"maxDeviation":1,"minSegmentLength":2}""", Line(160, 50));
        var burrDefect = Assert.Single(Defects(burr));
        Assert.Equal("burr", burrDefect.GetProperty("classification").GetString());
        Assert.True(burrDefect.GetProperty("depth").GetDouble() > 2);

        var protrusion = await Run(LineSamples(160, 50, x => x is >= 20 and < 50 ? 2.2 : 0),
            """{"maxDeviation":1,"minSegmentLength":2}""", Line(160, 50));
        Assert.Equal("protrusion", Assert.Single(Defects(protrusion)).GetProperty("classification").GetString());

        var dent = await Run(LineSamples(160, 50, x => x is >= 90 and < 94 ? -2.4 : 0),
            """{"maxDeviation":1,"minSegmentLength":2}""", Line(160, 50));
        Assert.Equal("dent", Assert.Single(Defects(dent)).GetProperty("classification").GetString());
    }

    [Fact]
    public async Task CircleAndClosedCad_SeparateInwardChipFromOutwardBurr()
    {
        var circle = new List<VisionPoint2D>();
        for (var degree = 0; degree < 360; degree += 2)
        {
            var radians = degree * Math.PI / 180;
            var radius = degree is >= 20 and < 60 ? 35.0 : 40;
            circle.Add(new VisionPoint2D(100 + radius * Math.Cos(radians), 100 + radius * Math.Sin(radians)));
        }
        var notch = await new EdgeDefectNode().ExecuteAsync(Ctx(new()
        {
            ["samples"] = VisionValue.PointList(circle.ToArray()),
            ["nominalCircle"] = VisionValue.Circle(new VisionCircle(100, 100, 40))
        }), Def("""{"maxDeviation":1,"minSegmentLength":2}"""), CancellationToken.None);
        var notchDefect = Assert.Single(Defects(notch));
        Assert.Equal("chip", notchDefect.GetProperty("classification").GetString());
        Assert.True(notchDefect.GetProperty("depth").GetDouble() < 0);
        Assert.InRange(Math.Abs(notchDefect.GetProperty("referenceCurvature").GetDouble()), 0.02, 0.04);

        var square = Square(40);
        var measured = square.Select(point => point.Y == 0 && point.X is >= 8 and < 28 ? point with { Y = 3 }
            : point.X == 40 && point.Y is >= 12 and < 16 ? point with { X = 44 }
            : point).ToArray();
        var cad = await Run(measured, """{"referenceMode":"cad","closedContour":true,"maxDeviation":1,"minSegmentLength":2}""",
            extra: new() { ["referenceSamples"] = VisionValue.PointList(square.ToArray()) });
        var kinds = Defects(cad).Select(item => item.GetProperty("classification").GetString()).OrderBy(item => item).ToArray();
        Assert.Contains("chip", kinds);
        Assert.Contains("burr", kinds);
        Assert.Equal("outward", JsonDocument.Parse(Text(cad, "defectsJson")).RootElement.GetProperty("normalConvention").GetString());
    }

    [Fact]
    public async Task LengthDepthAndAdjacentGates_AreIndependent()
    {
        var samples = LineSamples(180, 40, x => x switch
        {
            >= 20 and < 26 => 2.5,
            >= 70 and < 100 => 2.5,
            >= 130 and < 138 => 1.3,
            >= 150 and < 158 => 3.2,
            _ => 0
        });
        var line = Line(180, 40);
        var json = """{"maxDeviation":1,"minSegmentLength":2,"mergeGapPx":1}""";
        Assert.Equal(4, Defects(await Run(samples, json, line)).Length);

        var byLength = await Run(samples, """{"maxDeviation":1,"minSegmentLength":2,"mergeGapPx":1,"minDefectLength":12}""", line);
        Assert.Equal(1L, Integer(byLength, "count"));
        Assert.InRange(Number(byLength, "totalLength"), 28, 34);

        var byDepth = await Run(samples, """{"maxDeviation":1,"minSegmentLength":2,"mergeGapPx":1,"minDefectDepth":2}""", line);
        Assert.Equal(3L, Integer(byDepth, "count"));
        Assert.All(Defects(byDepth), item => Assert.True(item.GetProperty("absoluteDeviation").GetDouble() >= 2));

        var merged = await Run(samples, """{"maxDeviation":1,"minSegmentLength":2,"mergeGapPx":40}""", line);
        Assert.True(Integer(merged, "count") < 4);

        var sorted = Defects(await Run(samples, """{"maxDeviation":1,"minSegmentLength":2,"mergeGapPx":1,"sortBy":"depth"}""", line));
        Assert.True(sorted[0].GetProperty("absoluteDeviation").GetDouble() >= sorted[^1].GetProperty("absoluteDeviation").GetDouble());
        Assert.Equal(1, sorted[0].GetProperty("defectId").GetInt32());
    }

    [Fact]
    public async Task NominalOffsetIsADefect_FittedLineKeepsOnlyTheLocalChip()
    {
        var samples = LineSamples(120, 50, x => x is >= 40 and < 55 ? -4 : 0);
        var shifted = await Run(samples, """{"maxDeviation":1,"minSegmentLength":2}""", new VisionLine2D(new VisionPoint2D(0, 53), new VisionPoint2D(119, 53)));
        Assert.True(Number(shifted, "referenceFitError") > 1.5);
        Assert.True(Number(shifted, "totalLength") > 80);

        var fitted = await Run(samples, """{"referenceMode":"fittedGeometry","fittedShape":"line","maxDeviation":1,"minSegmentLength":2}""");
        Assert.Equal(1L, Integer(fitted, "count"));
        Assert.True(Number(fitted, "referenceFitError") < 0.5);
        Assert.InRange(Number(fitted, "maxDepth"), 3, 4.5);
        Assert.Equal("chip", Assert.Single(Defects(fitted)).GetProperty("classification").GetString());
    }

    [Fact]
    public async Task PreviousFrameSlidesTangentially_GoldenLineSeesNormalOffset()
    {
        var samples = LineSamples(80, 20);
        var shifted = samples.Select(point => new VisionPoint2D(point.X + 3, point.Y)).ToArray();
        var previous = await Run(samples, """{"referenceMode":"previousFrame","maxDeviation":0.5,"minSegmentLength":2}""",
            extra: new() { ["referenceSamples"] = VisionValue.PointList(shifted) });
        Assert.Equal(0L, Integer(previous, "count"));
        Assert.Equal("pass", Text(previous, "judgment"));

        var golden = await Run(LineSamples(80, 20, x => x is >= 30 and < 42 ? 2.5 : 0),
            """{"referenceMode":"goldenImage","maxDeviation":1,"minSegmentLength":2}""",
            extra: new() { ["referenceSamples"] = VisionValue.PointList(LineSamples(80, 20).ToArray()) });
        Assert.Equal("protrusion", Assert.Single(Defects(golden)).GetProperty("classification").GetString());
    }

    [Fact]
    public async Task UnitsScaleProfileAndEvidence_NameTheMeasurement()
    {
        var samples = LineSamples(100, 10, x => x is >= 30 and < 45 ? 2 : 0);
        var millimetres = await Run(samples,
            """{"maxDeviation":0.01,"minSegmentLength":0.02,"measurementUnit":"mm","scale":0.01,"calibrationId":"cam-a","calibrationVersion":"v3"}""",
            Line(100, 10));
        Assert.Equal("mm", Text(millimetres, "measurementUnit"));
        Assert.Equal("cam-a", Text(millimetres, "calibrationId"));
        Assert.Equal("v3", Text(millimetres, "calibrationVersion"));
        Assert.Equal(0.01, Number(millimetres, "scaleUsed"), 6);
        Assert.InRange(Number(millimetres, "maxDepth"), 0.015, 0.025);

        var scales = Enumerable.Repeat(1d, 100).ToArray();
        for (var x = 30; x < 45; x++) scales[x] = 2;
        var profile = await Run(samples, """{"maxDeviation":1,"minSegmentLength":2}""", Line(100, 10),
            new() { ["scaleProfile"] = VisionValue.NumberList(scales) });
        Assert.InRange(Number(profile, "maxDepth"), 3.5, 4.5);

        using var evidence = JsonDocument.Parse(Text(millimetres, "evidenceJson"));
        Assert.Equal("edge-defect-2", evidence.RootElement.GetProperty("algorithmVersion").GetString());
        Assert.Equal("v3", evidence.RootElement.GetProperty("calibration").GetProperty("calibrationVersion").GetString());
        Assert.True(evidence.RootElement.GetProperty("parameters").TryGetProperty("maxDeviation", out _));
        Assert.Contains("edge-defect-2", Text(millimetres, "diagnostics"));
        Assert.DoesNotContain("sample-jump", Text(millimetres, "diagnostics"));
    }

    [Fact]
    public async Task UnevenSampling_KeepsChipLength()
    {
        static List<VisionPoint2D> Notch(double step)
        {
            var samples = new List<VisionPoint2D>();
            for (var x = 0d; x <= 80; x += step)
                samples.Add(new VisionPoint2D(x, 30 + (x is >= 30 and <= 42 ? -3 : 0)));
            return samples;
        }
        var coarse = await Run(Notch(1), """{"maxDeviation":1,"minSegmentLength":2}""", new VisionLine2D(new VisionPoint2D(0, 30), new VisionPoint2D(80, 30)));
        var fine = await Run(Notch(0.5), """{"maxDeviation":1,"minSegmentLength":2}""", new VisionLine2D(new VisionPoint2D(0, 30), new VisionPoint2D(80, 30)));
        Assert.InRange(Number(fine, "totalLength"), Number(coarse, "totalLength") * 0.75, Number(coarse, "totalLength") * 1.25);
    }

    [Fact]
    public async Task GuardBandAndSeverity_DoNotFlickerAtTheThreshold()
    {
        var mild = await Run(LineSamples(80, 0, x => x is >= 20 and < 36 ? 1.2 : 0),
            """{"maxDeviation":1,"minSegmentLength":2,"guardBand":0.5,"majorDepth":2,"criticalDepth":4}""", Line(80, 0));
        Assert.Equal(1L, Integer(mild, "count"));
        Assert.Equal("uncertain", Text(mild, "judgment"));
        Assert.Equal("uncertain", Text(mild, "guardBandStatus"));
        Assert.Equal("minor", Text(mild, "severity"));

        var severe = await Run(LineSamples(80, 0, x => x is >= 20 and < 36 ? 4.5 : 0),
            """{"maxDeviation":1,"minSegmentLength":2,"guardBand":0.5,"majorDepth":2,"criticalDepth":4}""", Line(80, 0));
        Assert.Equal("fail", Text(severe, "judgment"));
        Assert.Equal("critical", Text(severe, "severity"));

        var zoned = await Run(LineSamples(80, 0, x => x is >= 20 and < 36 ? 1.4 : 0),
            """{"maxDeviation":1,"minSegmentLength":2,"majorDepth":100,"criticalDepth":200,"criticalArcStart":15,"criticalArcEnd":40}""", Line(80, 0));
        Assert.Equal("major", Text(zoned, "severity"));
    }

    [Fact]
    public async Task Confirmation_StaysCandidateUntilTheNextFrameAgrees()
    {
        var samples = LineSamples(90, 5, x => x is >= 20 and < 35 ? 3 : 0);
        var line = Line(90, 5);
        var first = await Run(samples, """{"maxDeviation":1,"minSegmentLength":2,"confirmationFrames":2}""", line,
            new() { ["priorHits"] = VisionValue.Integer(0) });
        Assert.False((bool)first.Outputs["found"].Value!);
        Assert.True(Integer(first, "candidateCount") >= 1);
        Assert.Equal(0L, Integer(first, "confirmedCount"));
        Assert.Equal("candidate", Assert.Single(Defects(first)).GetProperty("status").GetString());
        Assert.Equal("uncertain", Text(first, "judgment"));

        var second = await Run(samples, """{"maxDeviation":1,"minSegmentLength":2,"confirmationFrames":2}""", line,
            new()
            {
                ["priorHits"] = VisionValue.Integer(1),
                ["previousDeviations"] = VisionValue.NumberList(Signed(first))
            });
        Assert.True((bool)second.Outputs["found"].Value!);
        Assert.Equal("confirmed", Assert.Single(Defects(second)).GetProperty("status").GetString());
        Assert.True(Number(second, "frameConsistency") > 0.8);
    }

    [Fact]
    public async Task GoodEdgeIsRepeatable_AndCriticalSizeStaysUncertain()
    {
        var good = LineSamples(100, 8, x => Math.Sin(x) * 0.05);
        var once = await Run(good, """{"maxDeviation":1,"minSegmentLength":2}""", Line(100, 8));
        var twice = await Run(good, """{"maxDeviation":1,"minSegmentLength":2}""", Line(100, 8));
        Assert.Equal(0L, Integer(once, "count"));
        Assert.Equal("pass", Text(once, "judgment"));
        Assert.Equal(Number(once, "edgeQuality"), Number(twice, "edgeQuality"));

        var critical = await Run(LineSamples(100, 8, x => x is >= 40 and < 52 ? 1.05 : 0),
            """{"maxDeviation":1,"minSegmentLength":2,"guardBand":0.2}""", Line(100, 8));
        Assert.Equal("uncertain", Text(critical, "judgment"));
    }

    [Fact]
    public async Task JumpRoiAndOpenContour_AreReportedWithoutRenamingTheJump()
    {
        var jumped = new List<VisionPoint2D> { new(0, 0), new(1, 0), new(2, 0), new(40, 0), new(41, 0) };
        var jump = await Run(jumped, """{"maxDeviation":1,"minSegmentLength":1,"maxSampleJumpPx":5}""", new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(41, 0)));
        Assert.Contains("jump", Text(jump, "sampleDiagnosticsJson"));
        Assert.DoesNotContain("sample-jump", Text(jump, "diagnostics"));
        Assert.True(Integer(jump, "count") == 0);

        var outside = await Run(LineSamples(100, 50, x => x is >= 40 and < 55 ? 3 : 0),
            """{"maxDeviation":1,"minSegmentLength":2,"canvasWidth":20,"canvasHeight":20,"requireEdgeQuality":true,"maxOutsideRatio":0.2}""",
            Line(100, 50));
        Assert.False((bool)outside.Outputs["found"].Value!);
        Assert.Equal("uncertain", Text(outside, "judgment"));
        Assert.Contains("roi-out-of-range", Text(outside, "diagnostics"));

        var roi = await Run(LineSamples(80, 10, x => x is >= 20 and < 30 ? -3 : 0),
            """{"maxDeviation":1,"minSegmentLength":2,"requireEdgeQuality":true,"maxOutsideRatio":0.1}""",
            Line(80, 10),
            new() { ["roi"] = VisionValue.Roi(new VisionRoi(VisionRoiType.Rectangle, 0, 0, 15, 30)) });
        Assert.Equal("uncertain", Text(roi, "judgment"));
        Assert.Contains("roi-out-of-range", Text(roi, "diagnostics"));
    }

    [Fact]
    public async Task ImageExtract_FollowsTheStep_AndGlareDoesNot()
    {
        using var image = new Mat(48, 120, MatType.CV_8UC1, Scalar.All(40));
        for (var y = 24; y < image.Rows; y++)
            for (var x = 0; x < image.Cols; x++) image.Set<byte>(y, x, 180);
        var seeds = LineSamples(80, 18).Select(point => new VisionPoint2D(point.X + 10, point.Y)).ToArray();
        var extracted = await Run(seeds,
            """{"maxDeviation":1,"minSegmentLength":2,"extractEdge":true,"edgeDetector":"gradientPeak","searchRadiusPx":8}""",
            new VisionLine2D(new VisionPoint2D(10, 18), new VisionPoint2D(89, 18)),
            new() { ["image"] = VisionValue.Image(VisionImage.Own(image.Clone())) });
        var actualY = MeanActualY(extracted);
        Assert.InRange(actualY, 22, 26);

        for (var x = 0; x < image.Cols; x++) image.Set<byte>(12, x, 255);
        var glare = await Run(seeds,
            """{"maxDeviation":1,"minSegmentLength":2,"extractEdge":true,"suppressLighting":false,"searchRadiusPx":8}""",
            new VisionLine2D(new VisionPoint2D(10, 18), new VisionPoint2D(89, 18)),
            new() { ["image"] = VisionValue.Image(VisionImage.Own(image.Clone())) });
        var suppressed = await Run(seeds,
            """{"maxDeviation":1,"minSegmentLength":2,"extractEdge":true,"suppressLighting":true,"saturationLevel":250,"searchRadiusPx":8}""",
            new VisionLine2D(new VisionPoint2D(10, 18), new VisionPoint2D(89, 18)),
            new() { ["image"] = VisionValue.Image(VisionImage.Own(image.Clone())) });
        Assert.True(MeanActualY(suppressed) > MeanActualY(glare) + 4, $"glare {MeanActualY(glare)} suppressed {MeanActualY(suppressed)}");

        using var faint = new Mat(40, 80, MatType.CV_8UC1, Scalar.All(100));
        for (var y = 20; y < faint.Rows; y++)
            for (var x = 0; x < faint.Cols; x++) faint.Set<byte>(y, x, 106);
        var low = await Run(LineSamples(60, 16).Select(point => new VisionPoint2D(point.X + 8, point.Y)).ToArray(),
            """{"maxDeviation":1,"minSegmentLength":2,"extractEdge":true,"contrastThreshold":40,"searchRadiusPx":6}""",
            new VisionLine2D(new VisionPoint2D(8, 16), new VisionPoint2D(67, 16)),
            new() { ["image"] = VisionValue.Image(VisionImage.Own(faint.Clone())) });
        Assert.Equal(0L, Integer(low, "count"));
        Assert.True(Number(low, "validSampleRatio") < 0.5);
        Assert.True(Number(low, "contrastScore") < 0.25);
        Assert.Equal("uncertain", Text(low, "judgment"));

        var untouched = await Run(LineSamples(160, 50, x => x is >= 40 and < 70 ? -3 : 0),
            """{"maxDeviation":1,"minSegmentLength":2}""", Line(160, 50),
            new() { ["image"] = VisionValue.Image(VisionImage.Own(new Mat(32, 32, MatType.CV_8UC1, Scalar.All(80)))) });
        Assert.Equal(1L, Integer(untouched, "count"));
        Assert.Equal("chip", Assert.Single(Defects(untouched)).GetProperty("classification").GetString());
    }

    [Fact]
    public async Task PreviewAndReplay_KeepTheDecisionTraceable()
    {
        var samples = LineSamples(90, 15, x => x is >= 20 and < 40 ? 3 : 0);
        var loose = await Run(samples, """{"maxDeviation":10,"minSegmentLength":2,"emitPreview":false}""", Line(90, 15));
        var tight = await Run(samples, """{"maxDeviation":1,"minSegmentLength":2,"emitPreview":true,"calibrationId":"replay","calibrationVersion":"edge-defect-2"}""", Line(90, 15));
        Assert.Equal(0L, Integer(loose, "count"));
        Assert.Equal(1L, Integer(tight, "count"));
        // 输出键是 overlay（与目录/实现一致）：emitPreview=false 时为 1px 占位图，true 时为真实预览。
        Assert.Equal(1, ((VisionImage)loose.Outputs["overlay"].Value!).Width);
        Assert.True(((VisionImage)tight.Outputs["overlay"].Value!).Width > 1);
        Assert.NotEmpty(tight.Overlays!);
        Assert.Contains("edge-defect-2", Text(tight, "evidenceJson"));
        Assert.Contains("replay", Text(tight, "evidenceJson"));
    }

    [Fact]
    public async Task EllipseFit_ReportsTheOutwardSpike()
    {
        var samples = new List<VisionPoint2D>();
        for (var degree = 0; degree < 360; degree += 5)
        {
            var radians = degree * Math.PI / 180;
            var scale = degree is >= 40 and < 55 ? 1.2 : 1;
            samples.Add(new VisionPoint2D(80 + 40 * scale * Math.Cos(radians), 60 + 18 * scale * Math.Sin(radians)));
        }
        var result = await Run(samples, """{"referenceMode":"fittedGeometry","fittedShape":"ellipse","maxDeviation":1,"minSegmentLength":2}""");
        Assert.Equal("ellipse", JsonDocument.Parse(Text(result, "defectsJson")).RootElement.GetProperty("referenceShape").GetString());
        var defect = Assert.Single(Defects(result));
        Assert.True(defect.GetProperty("depth").GetDouble() > 0);
        Assert.Contains(defect.GetProperty("classification").GetString(), new[] { "burr", "protrusion" });
    }

    private static List<VisionPoint2D> Square(int size)
    {
        var points = new List<VisionPoint2D>();
        for (var x = 0; x <= size; x++) points.Add(new VisionPoint2D(x, 0));
        for (var y = 1; y <= size; y++) points.Add(new VisionPoint2D(size, y));
        for (var x = size - 1; x >= 0; x--) points.Add(new VisionPoint2D(x, size));
        for (var y = size - 1; y >= 1; y--) points.Add(new VisionPoint2D(0, y));
        return points;
    }

    private static double[] Signed(NodeExecutorResult result)
    {
        using var document = JsonDocument.Parse(Text(result, "profileJson"));
        return document.RootElement.GetProperty("signedDeviation").EnumerateArray().Select(item => item.GetDouble()).ToArray();
    }

    private static double MeanActualY(NodeExecutorResult result)
    {
        using var document = JsonDocument.Parse(Text(result, "profileJson"));
        var values = document.RootElement.GetProperty("actualY").EnumerateArray().Select(item => item.GetDouble()).ToArray();
        return values.Average();
    }
}
