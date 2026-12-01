using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// docs/node-improvements/measurement 中 P2 可追溯性输出的回放验收。
/// 断言落在新增端口/原因码/叠加层上，确保“看得见、能复核”，而不是只看不抛异常。
/// </summary>
public sealed class MeasurementP2ContractTests
{
    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor,
        Dictionary<string, VisionValue> inputs, object? parameters = null, CancellationToken token = default)
        => await executor.ExecuteAsync(new NodeExecutionContext(inputs),
            new("test", executor.Type, null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters ?? new { }))),
            token);

    private static VisionPoint2D[] CirclePoints(double radius, double wobble = 0, int count = 72)
        => Enumerable.Range(0, count).Select(i =>
        {
            var angle = 2 * Math.PI * i / count;
            var r = radius + (i % 2 == 0 ? wobble : -wobble);
            return new VisionPoint2D(r * Math.Cos(angle), r * Math.Sin(angle));
        }).ToArray();

    private static VisionContour SquareContour(int index, double offset)
    {
        var points = new List<VisionPoint2D>();
        for (var i = 0; i < 40; i++)
        {
            var side = i / 10;
            var fraction = (i % 10) / 10.0;
            points.Add(side switch
            {
                0 => new VisionPoint2D(offset + 45 * fraction, offset),
                1 => new VisionPoint2D(offset + 45, offset + 45 * fraction),
                2 => new VisionPoint2D(offset + 45 - 45 * fraction, offset + 45),
                _ => new VisionPoint2D(offset, offset + 45 - 45 * fraction)
            });
        }
        return new VisionContour(index, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1));
    }

    [Fact]
    public async Task PointLineDistance_ReportsWhyProjectionWasClampedAndDrawsBothFeet()
    {
        var line = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0)));
        var inside = await Run(new PointLineDistanceNode(),
            new() { ["point"] = VisionValue.Point(new(5, 5)), ["line"] = line }, new { segment = true });
        Assert.Equal("none", inside.Outputs["clampReason"].Require<string>("clampReason"));
        Assert.DoesNotContain(inside.Overlays!, overlay => overlay.Id == "point-line-projection");

        var beyond = await Run(new PointLineDistanceNode(),
            new() { ["point"] = VisionValue.Point(new(15, 5)), ["line"] = line }, new { segment = true });
        Assert.Equal("clamped-to-end", beyond.Outputs["clampReason"].Require<string>("clampReason"));
        Assert.Equal(new VisionPoint2D(10, 0), beyond.Outputs["closestPoint"].Require<VisionPoint2D>("closestPoint"));
        Assert.Equal(new VisionPoint2D(15, 0), beyond.Outputs["projectedPoint"].Require<VisionPoint2D>("projectedPoint"));
        Assert.Contains(beyond.Overlays!, overlay => overlay.Id == "point-line-projection");
        Assert.Contains(beyond.Overlays!, overlay => overlay.Id == "line-reference");
        Assert.Contains(beyond.Overlays!, overlay => overlay.Id == "line-start");
        Assert.Contains(beyond.Overlays!, overlay => overlay.Id == "line-end");

        var infinite = await Run(new PointLineDistanceNode(),
            new() { ["point"] = VisionValue.Point(new(15, 5)), ["line"] = line });
        Assert.Equal("not-clamped", infinite.Outputs["clampReason"].Require<string>("clampReason"));
    }

    private static VisionImage TwoStripImage(bool sixteenBit = false)
    {
        var background = sixteenBit ? 5000 : 20;
        var bright = sixteenBit ? 40000 : 220;
        var mat = new Mat(64, 128, sixteenBit ? MatType.CV_16UC1 : MatType.CV_8UC1, Scalar.All(background));
        using (var first = new Mat(mat, new Rect(15, 0, 20, 64))) first.SetTo(Scalar.All(bright));
        using (var second = new Mat(mat, new Rect(65, 0, 30, 64))) second.SetTo(Scalar.All(bright));
        return VisionImage.Own(mat);
    }

    private static VisionImage VerticalStepImage(int width = 64, int edge = 32, bool sixteenBit = false)
    {
        var mat = new Mat(64, width, sixteenBit ? MatType.CV_16UC1 : MatType.CV_8UC1, Scalar.All(sixteenBit ? 0 : 20));
        using (var right = new Mat(mat, new Rect(edge, 0, width - edge, 64))) right.SetTo(Scalar.All(sixteenBit ? 1023 : 240));
        return VisionImage.Own(mat);
    }

    private static VisionImage SingleStripImage(double left = 30, double right = 40, bool sixteenBit = false)
    {
        var mat = new Mat(64, 128, sixteenBit ? MatType.CV_16UC1 : MatType.CV_8UC1, Scalar.All(sixteenBit ? 5000 : 20));
        using (var strip = new Mat(mat, new Rect((int)left, 0, (int)(right - left), 64))) strip.SetTo(Scalar.All(sixteenBit ? 40000 : 220));
        return VisionImage.Own(mat);
    }

    [Fact]
    public async Task CaliperWidth_ReportsSelectionAndRunnerUpEvidence()
    {
        using var image = TwoStripImage();
        var result = await Run(new CaliperWidthNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new { startX = 5, startY = 32, endX = 120, endY = 32, polarity = "bright", direction = "strongest" });
        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        Assert.Equal(2, result.Outputs["candidatePairCount"].Require<long>("candidatePairCount"));
        Assert.Contains(result.Outputs["selectedPairIndex"].Require<long>("selectedPairIndex"), new long[] { 0, 1 });
        Assert.NotEqual(0, result.Outputs["firstAmplitude"].Require<double>("firstAmplitude"));
        Assert.NotEqual(0, result.Outputs["secondAmplitude"].Require<double>("secondAmplitude"));
        Assert.Contains(result.Outputs["runnerUpPairIndex"].Require<long>("runnerUpPairIndex"), new long[] { 0, 1 });
        Assert.True(result.Outputs["widthDeltaToRunnerUp"].Require<double>("widthDeltaToRunnerUp") > 0);
        Assert.NotEqual(result.Outputs["selectedPairIndex"].Require<long>("selectedPairIndex"),
            result.Outputs["runnerUpPairIndex"].Require<long>("runnerUpPairIndex"));
        Assert.True(result.Summary.ContainsKey("strengthDeltaToRunnerUp"));
    }

    [Fact]
    public async Task Caliper_ShortProfileReportsGradientFallbackInsteadOfFakeSigma()
    {
        using var image = VerticalStepImage();
        var result = await Run(new CaliperNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new { startX = 28, startY = 32, endX = 32, endY = 32, sampleWidth = 1, sigma = 2.5, edgeThreshold = 5 });
        Assert.Equal("local-gradient", result.Outputs["filterBackend"].Require<string>("filterBackend"));
        Assert.Equal(0, result.Outputs["effectiveSigma"].Require<double>("effectiveSigma"));
        Assert.Equal("short-profile-gradient", result.Outputs["fallbackReason"].Require<string>("fallbackReason"));
        Assert.Contains("shortProfileSegments", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task CaliperCircle_RecordsUInt16BitDepthAndNormalization()
    {
        using var image = VerticalStepImage(sixteenBit: true);
        var result = await Run(new CaliperCircleNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new { centerX = 32, centerY = 32, radius = 20, caliperCount = 36, inputBitDepth = "10", minContrast = 5 });
        Assert.Equal(16, result.Outputs["sourceBitDepth"].Require<long>("sourceBitDepth"));
        Assert.Equal("uint16-10bit-to-8bit", result.Outputs["normalizationMode"].Require<string>("normalizationMode"));
        Assert.Equal(255d / 1023d, result.Outputs["grayScale"].Require<double>("grayScale"), 12);
        Assert.Equal("8-bit-gray-levels", result.Outputs["contrastUnit"].Require<string>("contrastUnit"));
    }

    [Fact]
    public async Task CaliperLine_SeparatesRequestedFitAndExtrapolatedSpan()
    {
        using var image = VerticalStepImage();
        var result = await Run(new CaliperLineNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new
            {
                startX = 20, startY = 32, endX = 44, endY = 32, sampleWidth = 3,
                edgeLength = 20, caliperCount = 9, extrapolatePx = 2
            });
        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        Assert.Equal(20, result.Outputs["requestedSpan"].Require<double>("requestedSpan"), 6);
        Assert.InRange(result.Outputs["fitSpan"].Require<double>("fitSpan"), 19, 21);
        Assert.Equal(result.Outputs["fitSpan"].Require<double>("fitSpan") + 4,
            result.Outputs["lineSpan"].Require<double>("lineSpan"), 6);
        Assert.True(result.Outputs.ContainsKey("extrapolatedLine"));
        Assert.InRange(result.Outputs["angleUncertaintyDeg"].Require<double>("angleUncertaintyDeg"), 0, 1);
    }

    [Fact]
    public async Task CaliperArray_ProfilesCarryCoordinateContract()
    {
        using var image = SingleStripImage();
        var result = await Run(new CaliperArrayNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new
            {
                startX = 20, startY = 32, endX = 50, endY = 32, sampleWidth = 3,
                edgeLength = 20, caliperCount = 3, includeProfiles = true, polarity = "bright"
            });
        using var json = JsonDocument.Parse(result.Outputs["calipersJson"].Require<string>("calipersJson"));
        var station = json.RootElement.EnumerateArray().First(item => item.GetProperty("found").GetBoolean());
        Assert.True(station.TryGetProperty("profileStart", out _));
        Assert.True(station.TryGetProperty("profileEnd", out _));
        Assert.True(station.GetProperty("spacing").GetDouble() > 0);
        Assert.True(station.TryGetProperty("profileDirection", out var direction));
        Assert.True(Math.Abs(direction.GetProperty("x").GetDouble()) > 0.9);
        Assert.Equal(1, station.GetProperty("validSegmentCount").GetInt32());
        Assert.True(station.GetProperty("longestValidSegment").GetInt32() > 0);
    }

    private static VisionContour ContourOf(IEnumerable<VisionPoint2D> points, bool closed = false)
        => new(0, points.ToArray(), -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1)) { Closed = closed };

    [Fact]
    public async Task ArcFit_NormalizesAnglesAndIdentifiesEndpointSamples()
    {
        var points = Enumerable.Range(0, 21)
            .Select(index => -90 + 9 * index)
            .Select(angle => new VisionPoint2D(10 * Math.Cos(angle * Math.PI / 180), 10 * Math.Sin(angle * Math.PI / 180)))
            .ToArray();
        var result = await Run(new ArcFitNode(),
            new() { ["contours"] = VisionValue.Contours([ContourOf(points)]) });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("[0,360)", result.Outputs["angleRange"].Require<string>("angleRange"));
        Assert.InRange(result.Outputs["startAngleDeg"].Require<double>("startAngleDeg"), 0, 360);
        Assert.InRange(result.Outputs["endAngleDeg"].Require<double>("endAngleDeg"), 0, 360);
        var startIndex = result.Outputs["startPointIndex"].Require<long>("startPointIndex");
        var endIndex = result.Outputs["endPointIndex"].Require<long>("endPointIndex");
        Assert.Equal(points[startIndex], result.Outputs["startPoint"].Require<VisionPoint2D>("startPoint"));
        Assert.Equal(points[endIndex], result.Outputs["endPoint"].Require<VisionPoint2D>("endPoint"));
        Assert.InRange(result.Outputs["sweepDeg"].Require<double>("sweepDeg"), 179, 181);
    }

    [Fact]
    public async Task MzCircle_ExposesContactSamplesAndOverlays()
    {
        // 最小区域圆：内外各有一组支撑点，接触点必须可回溯。
        var samples = Enumerable.Range(0, 36).Select(index =>
        {
            var angle = 2 * Math.PI * index / 36;
            var radius = index % 12 == 0 ? 10.2 : index % 12 == 6 ? 9.8 : 10;
            return new VisionPoint2D(radius * Math.Cos(angle), radius * Math.Sin(angle));
        }).ToArray();
        var result = await Run(new MinimumZoneCircleNode(),
            new() { ["contours"] = VisionValue.Contours([ContourOf(samples, closed: true)]) });
        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        using var json = JsonDocument.Parse(result.Outputs["contactsJson"].Require<string>("contactsJson"));
        Assert.Equal("both", json.RootElement.GetProperty("definingSet").GetString());
        Assert.True(json.RootElement.GetProperty("inner").GetArrayLength() >= 1);
        Assert.True(json.RootElement.GetProperty("outer").GetArrayLength() >= 1);
        Assert.True(result.Outputs["outerContactCount"].Require<long>("outerContactCount") >= 1);
        Assert.Contains(result.Overlays!, overlay => overlay.Id.StartsWith("mz-contact-outer-", StringComparison.Ordinal));
        Assert.Contains(result.Overlays!, overlay => overlay.Id == "mz-lsq-center");
    }

    [Fact]
    public async Task GrayHistogram_ReportsSourceDomainAndConversionEvidence()
    {
        using var mat = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(10));
        using var image = VisionImage.Own(mat.Clone());
        var result = await Run(new GrayHistogramNode(), new() { ["image"] = VisionValue.Image(image) });
        Assert.Equal("image", result.Outputs["sourceKind"].Require<string>("sourceKind"));
        Assert.False(result.Outputs["regionApplied"].Require<bool>("regionApplied"));
        Assert.Equal(64, result.Outputs["sourcePixelCount"].Require<long>("sourcePixelCount"));
        Assert.Equal(64, result.Outputs["domainPixelCount"].Require<long>("domainPixelCount"));
        Assert.Equal("identity-8bit", result.Outputs["grayConversion"].Require<string>("grayConversion"));
    }

    [Fact]
    public async Task RotatedRect_FlagsContourTouchingTheRoiBoundary()
    {
        using var mat = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        using (var part = new Mat(mat, new Rect(5, 5, 15, 15))) part.SetTo(Scalar.All(255));
        using var image = VisionImage.Own(mat.Clone());
        var result = await Run(new RotatedRectangleNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new { roi = new { type = "Rectangle", x = 0, y = 0, width = 20, height = 20 }, minArea = 25, unit = "px" });
        Assert.True(result.Outputs["roiApplied"].Require<bool>("roiApplied"));
        Assert.True(result.Outputs["touchesRoiBoundary"].Require<bool>("touchesRoiBoundary"));
        Assert.Equal("contour-touches-roi-boundary", result.Outputs["roiTouchReason"].Require<string>("roiTouchReason"));
        Assert.InRange(result.Outputs["roiBoundaryDistancePx"].Require<double>("roiBoundaryDistancePx"), 0, 1);
        Assert.Equal("axis-aligned-roi-bounds", result.Outputs["roiBoundaryBasis"].Require<string>("roiBoundaryBasis"));
    }

    [Fact]
    public async Task RoiTransform_DrawsBothRoisAndEchoesAnglePeriodWithoutDebugImage()
    {
        var result = await Run(new RoiTransformNode(), new(),
            new
            {
                roi = new { type = "Rectangle", x = 10, y = 20, width = 30, height = 40 },
                baseThetaDeg = 0, currentThetaDeg = 30, anglePeriodDeg = 360
            });
        Assert.Contains(result.Overlays!, overlay => overlay.Id.StartsWith("roi-transform-base", StringComparison.Ordinal));
        Assert.Contains(result.Overlays!, overlay => overlay.Id.StartsWith("roi-transform-corrected", StringComparison.Ordinal));
        Assert.Equal(360, result.Outputs["anglePeriodDeg"].Require<double>("anglePeriodDeg"), 9);
        Assert.Equal(result.Outputs["deltaThetaDeg"].Require<double>("deltaThetaDeg"),
            result.Outputs["normalizedAngleDifferenceDeg"].Require<double>("normalizedAngleDifferenceDeg"), 9);
    }

    [Fact]
    public async Task Datum_ClassifiesOptionalFitQuality()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["primary"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(100, 0)))
        };
        var unknown = await Run(new DatumFrameNode(), inputs);
        Assert.Equal("unknown", unknown.Outputs["datumQuality"].Require<string>("datumQuality"));
        Assert.False(unknown.Outputs.ContainsKey("fitRms"));

        var okInputs = new Dictionary<string, VisionValue>(inputs)
        {
            ["quality"] = VisionValue.String("""{"fitRms":0.5,"supportLength":100,"sampleCount":80}""")
        };
        var ok = await Run(new DatumFrameNode(), okInputs, new { maxFitRms = 1, minSupportLength = 50 });
        Assert.Equal("ok", ok.Outputs["datumQuality"].Require<string>("datumQuality"));
        Assert.Equal(0.5, ok.Outputs["fitRms"].Require<double>("fitRms"), 9);
        Assert.Equal(100, ok.Outputs["supportLength"].Require<double>("supportLength"), 9);
        Assert.Equal("ok", ok.Summary["datumQuality"]);

        okInputs["quality"] = VisionValue.String("""{"fitRms":2,"supportLength":100}""");
        var poor = await Run(new DatumFrameNode(), okInputs, new { maxFitRms = 1 });
        Assert.Equal("insufficient", poor.Outputs["datumQuality"].Require<string>("datumQuality"));
    }

    [Fact]
    public async Task Drf_OmitsOriginOffsetWithoutTertiaryAndDeclaresIt()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["primary"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(100, 0))),
            ["secondary"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(0, 100)))
        };
        var without = await Run(new DatumReferenceFrameNode(), inputs);
        Assert.False(without.Outputs["tertiaryProvided"].Require<bool>("tertiaryProvided"));
        Assert.False(without.Outputs.ContainsKey("originOffset"));
        using (var json = JsonDocument.Parse(without.Outputs["datumJson"].Require<string>("datumJson")))
            Assert.False(json.RootElement.GetProperty("tertiaryProvided").GetBoolean());

        inputs["tertiary"] = VisionValue.Point(new VisionPoint2D(5, 10));
        var with = await Run(new DatumReferenceFrameNode(), inputs);
        Assert.True(with.Outputs["tertiaryProvided"].Require<bool>("tertiaryProvided"));
        Assert.Equal(5, with.Outputs["originOffset"].Require<double>("originOffset"), 9);
    }

    [Fact]
    public async Task Profile_RequiresExplicitMeasurementOnlyWhenGateIsZero()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList([new(0, 1), new(5, 1), new(10, 1)]),
            ["nominalLine"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0)))
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new ProfileToleranceNode(), inputs));

        var report = await Run(new ProfileToleranceNode(), inputs, new { measurementOnly = true });
        Assert.False(report.Outputs["gateEnabled"].Require<bool>("gateEnabled"));
        Assert.False(report.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("not-evaluated", report.Outputs["evaluationState"].Require<string>("evaluationState"));
        Assert.Equal("measurement-only", report.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("pixel-uncalibrated", report.Outputs["calibrationSource"].Require<string>("calibrationSource"));

        var judged = await Run(new ProfileToleranceNode(), inputs, new { tolerance = 2 });
        Assert.True(judged.Outputs["gateEnabled"].Require<bool>("gateEnabled"));
        Assert.True(judged.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("pass", judged.Outputs["evaluationState"].Require<string>("evaluationState"));
    }

    [Fact]
    public async Task Runout_EmitsPerPointReadingsAndLargestGap()
    {
        var samples = Enumerable.Range(0, 12)
            .Select(index => 2 * Math.PI * index / 12)
            .Select(angle => new VisionPoint2D(10 * Math.Cos(angle), 10 * Math.Sin(angle)))
            .ToArray();
        var result = await Run(new RunoutToleranceNode(), new()
        {
            ["samples"] = VisionValue.PointList(samples),
            ["datum"] = VisionValue.Pose(new VisionPose2D(0, 0, 0))
        }, new { mode = "radial", tolerance = 0.5 });
        using var json = JsonDocument.Parse(result.Outputs["readingsJson"].Require<string>("readingsJson"));
        var readings = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(12, readings.Length);
        Assert.Equal(new[] { "index", "angleDeg", "x", "y", "datumX", "datumY", "value" },
            readings[0].EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(30, result.Outputs["maxAngularGapDeg"].Require<double>("maxAngularGapDeg"), 6);
        Assert.Contains(result.Outputs["maxAngularGapStartIndex"].Require<long>("maxAngularGapStartIndex"),
            Enumerable.Range(0, 12).Select(index => (long)index));
    }

    [Fact]
    public async Task Stackup_ContributionsExposeSignedExtremeContributions()
    {
        var result = await Run(new ToleranceStackupNode(), new(),
            new
            {
                method = "worstCase",
                contributionsJson = """[{"name":"a","nominal":10,"plus":0.1,"minus":0.2,"sign":1},{"name":"b","nominal":5,"plus":0.2,"minus":0.1,"sign":-1}]"""
            });
        using var json = JsonDocument.Parse(result.Outputs["contributionsJson"].Require<string>("contributionsJson"));
        var items = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(1, items[0].GetProperty("sign").GetInt32());
        Assert.Equal(10, items[0].GetProperty("signedNominal").GetDouble(), 9);
        Assert.Equal(0.1, items[0].GetProperty("plusDeviation").GetDouble(), 9);
        Assert.Equal(0.2, items[0].GetProperty("minusDeviation").GetDouble(), 9);
        Assert.Equal(10.1, items[0].GetProperty("upperContribution").GetDouble(), 9);
        Assert.Equal(9.8, items[0].GetProperty("lowerContribution").GetDouble(), 9);
        Assert.Equal(-1, items[1].GetProperty("sign").GetInt32());
        Assert.Equal(-5, items[1].GetProperty("signedNominal").GetDouble(), 9);
        Assert.Equal(-4.9, items[1].GetProperty("upperContribution").GetDouble(), 9);
    }

    [Fact]
    public async Task Stackup_RssShiftsTheMeanForAsymmetricBands()
    {
        var result = await Run(new ToleranceStackupNode(), new(),
            new
            {
                method = "rss",
                assumeIndependent = true,
                assumeSixSigma = true,
                contributionsJson = """[{"name":"a","nominal":0,"plus":0.02,"minus":0.01,"sign":1}]"""
            });
        // 中心偏移 (0.02-0.01)/2 = 0.005，sigma=(0.02+0.01)/6=0.005。
        Assert.Equal(0.005, result.Outputs["rssMean"].Require<double>("rssMean"), 9);
        Assert.Equal(0.02, result.Outputs["upperLimit"].Require<double>("upperLimit"), 9);
        Assert.Equal(-0.01, result.Outputs["lowerLimit"].Require<double>("lowerLimit"), 9);
    }

    [Fact]
    public async Task CircleSpacing_GapGatesNeverTreatUndefinedGapAsPass()
    {
        var input = new Dictionary<string, VisionValue>
        {
            ["circleA"] = VisionValue.Circle(new(0, 0, 5)),
            ["circleB"] = VisionValue.Circle(new(20, 0, 5))
        };
        var none = await Run(new CircleSpacingNode(), input);
        Assert.False(none.Outputs["toleranceEnabled"].Require<bool>("toleranceEnabled"));
        Assert.False(none.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("not-evaluated", none.Outputs["evaluationState"].Require<string>("evaluationState"));

        var pass = await Run(new CircleSpacingNode(), input, new { minGap = 8, maxGap = 12 });
        Assert.True(pass.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("pass", pass.Outputs["evaluationState"].Require<string>("evaluationState"));

        var small = await Run(new CircleSpacingNode(), input, new { minGap = 12 });
        Assert.Equal("gap-below-minimum", small.Outputs["reason"].Require<string>("reason"));
        var large = await Run(new CircleSpacingNode(), input, new { maxGap = 8 });
        Assert.Equal("gap-above-maximum", large.Outputs["reason"].Require<string>("reason"));
        var centre = await Run(new CircleSpacingNode(), input, new { maxCenterDistance = 15 });
        Assert.Equal("center-distance-exceeded", centre.Outputs["reason"].Require<string>("reason"));

        // 内含圆 gap=NaN：配置间隙门限必须显式失败，不能把 NaN 当合格。
        var contained = new Dictionary<string, VisionValue>
        {
            ["circleA"] = VisionValue.Circle(new(0, 0, 10)),
            ["circleB"] = VisionValue.Circle(new(0, 0, 3))
        };
        var undefined = await Run(new CircleSpacingNode(), contained, new { minGap = 0.1 });
        Assert.False(undefined.Outputs["gapValid"].Require<bool>("gapValid"));
        Assert.Equal("gap-undefined", undefined.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("fail", undefined.Outputs["evaluationState"].Require<string>("evaluationState"));
    }

    [Fact]
    public async Task Parallelism_KeepsSignedDeviationSide()
    {
        var positive = await Run(new ParallelismNode(), new()
        {
            ["a"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))),
            ["b"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 1)))
        }, new { mode = "parallel" });
        var negative = await Run(new ParallelismNode(), new()
        {
            ["a"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))),
            ["b"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, -1)))
        }, new { mode = "parallel" });
        Assert.True(positive.Outputs["signedAngleError"].Require<double>("signedAngleError") > 0);
        Assert.True(negative.Outputs["signedAngleError"].Require<double>("signedAngleError") < 0);
        Assert.Equal(positive.Outputs["angleError"].Require<double>("angleError"),
            negative.Outputs["angleError"].Require<double>("angleError"), 9);

        var perpendicular = await Run(new ParallelismNode(), new()
        {
            ["a"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))),
            ["b"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(1, 10)))
        }, new { mode = "perpendicular" });
        Assert.InRange(perpendicular.Outputs["signedAngleError"].Require<double>("signedAngleError"), -5.8, -5.6);
        Assert.InRange(perpendicular.Outputs["rawAngleDeg"].Require<double>("rawAngleDeg"), 84, 85);
        Assert.Equal(90 - perpendicular.Outputs["rawAngleDeg"].Require<double>("rawAngleDeg"),
            perpendicular.Outputs["angleError"].Require<double>("angleError"), 9);
    }

    [Fact]
    public async Task Straightness_ExposesSignedExtremaIndicesAndResidualOverlay()
    {
        var points = new[] { new VisionPoint2D(0, 1), new(1, -1), new(2, 1), new(3, -1), new(4, 1), new(5, -1), new(6, 1) };
        var result = await Run(new StraightnessNode(),
            new() { ["contours"] = VisionValue.Contours([new VisionContour(0, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))]) });
        Assert.InRange(result.Outputs["maxPositiveError"].Require<double>("maxPositiveError"), 0.8, 1.2);
        Assert.InRange(result.Outputs["maxNegativeError"].Require<double>("maxNegativeError"), -1.2, -0.8);
        Assert.Contains(result.Outputs["maxPositiveIndex"].Require<long>("maxPositiveIndex"), new long[] { 0, 2, 4, 6 });
        Assert.Contains(result.Outputs["maxNegativeIndex"].Require<long>("maxNegativeIndex"), new long[] { 1, 3, 5 });
        Assert.Contains(result.Overlays!, overlay => overlay.Id == "straightness-fit");
        Assert.Contains(result.Overlays!, overlay => overlay.Id.StartsWith("straightness-residual-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Roundness_EmitsAngleSortedRadialResidualsWithUnitAndFitMethod()
    {
        var result = await Run(new RoundnessNode(),
            new() { ["contours"] = VisionValue.Contours([new VisionContour(0, CirclePoints(20, 1), -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))]) });
        Assert.Equal("leastSquares", result.Outputs["fitMethod"].Require<string>("fitMethod"));
        Assert.Equal("px", result.Outputs["unit"].Require<string>("unit"));
        using var json = JsonDocument.Parse(result.Outputs["radialResidualsJson"].Require<string>("radialResidualsJson"));
        var samples = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(72, samples.Length);
        var angles = samples.Select(sample => sample.GetProperty("angleDeg").GetDouble()).ToArray();
        Assert.Equal(angles.OrderBy(value => value).ToArray(), angles);
        Assert.Equal(new[] { "index", "angleDeg", "radius", "signedResidual" }, samples[0].EnumerateObject().Select(p => p.Name).ToArray());
        Assert.InRange(samples.Average(sample => Math.Abs(sample.GetProperty("signedResidual").GetDouble())), 0.9, 1.1);
    }

    [Fact]
    public async Task WallThickness_SamplesCarryIndexUnitDirectionAndBasis()
    {
        var result = await Run(new WallThicknessNode(), new()
        {
            ["inner"] = VisionValue.Circle(new(2, 0, 5)),
            ["outer"] = VisionValue.Circle(new(0, 0, 10))
        }, new { sampleCount = 8, startAngleDeg = 13 });
        using var json = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson"));
        var first = json.RootElement[0];
        Assert.Equal(0, first.GetProperty("Index").GetInt32());
        Assert.Equal("deg", first.GetProperty("AngleUnit").GetString());
        Assert.Equal("image-pixel", first.GetProperty("CoordinateBasis").GetString());
        Assert.Equal("inner-circle-center", first.GetProperty("ReferenceCenter").GetString());
        Assert.True(first.TryGetProperty("AngleDirection", out _));
        Assert.True(first.TryGetProperty("Inner", out _));
        Assert.True(first.TryGetProperty("Outer", out _));
        Assert.True(first.TryGetProperty("Thickness", out _));
    }

    [Fact]
    public async Task FitLine_RecordsEffectiveSeedThresholdAndSource()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["point1"] = VisionValue.Point(new(0, 0)), ["point2"] = VisionValue.Point(new(10, 0)),
            ["point3"] = VisionValue.Point(new(20, 0)), ["point4"] = VisionValue.Point(new(30, 0))
        };
        var explicitThreshold = await Run(new FitLineNode(), inputs, new { seedInlierThresholdPx = 1.5 });
        Assert.Equal(1.5, Convert.ToDouble(explicitThreshold.Summary["seedInlierThresholdPx"]), 9);
        Assert.Equal("parameter", explicitThreshold.Summary["seedThresholdSource"]);
        Assert.Contains("\"seedInlierThresholdPx\":1.5", explicitThreshold.Outputs["diagnostics"].Require<string>("diagnostics"));

        var derived = await Run(new FitLineNode(), inputs, new { maxRmsError = 0.5 });
        Assert.Equal(0.75, Convert.ToDouble(derived.Summary["seedInlierThresholdPx"]), 9);
        Assert.Equal("maxRmsError", derived.Summary["seedThresholdSource"]);

        var fallback = await Run(new FitLineNode(), inputs);
        Assert.Equal(2, Convert.ToDouble(fallback.Summary["seedInlierThresholdPx"]), 9);
        Assert.Equal("default", fallback.Summary["seedThresholdSource"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new FitLineNode(), inputs, new { seedInlierThresholdPx = 101 }));
    }

    [Fact]
    public async Task FitCircle_AcceptsPointListAndRejectsMixedSources()
    {
        var circle = CirclePoints(15);
        var points = await Run(new FitCircleNode(),
            new() { ["points"] = VisionValue.PointList(circle) });
        Assert.True(points.Outputs["found"].Require<bool>("found"));
        Assert.InRange(points.Outputs["radius"].Require<double>("radius"), 14.99, 15.01);
        Assert.Equal(72, points.Outputs["pointCount"].Require<long>("pointCount"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new FitCircleNode(),
            new()
            {
                ["points"] = VisionValue.PointList(circle),
                ["point1"] = VisionValue.Point(new(0, 0)), ["point2"] = VisionValue.Point(new(1, 0)),
                ["point3"] = VisionValue.Point(new(0, 1))
            }));
    }

    [Fact]
    public async Task BestFitAlign_ThinsByArcLengthAndReportsResidualHotspots()
    {
        var measured = Enumerable.Range(0, 200).Select(index =>
        {
            var angle = 2 * Math.PI * index / 200;
            return new VisionPoint2D(30 * Math.Cos(angle), 30 * Math.Sin(angle));
        }).ToArray();
        var reference = measured.Select(point => new VisionPoint2D(point.X + 4, point.Y - 2)).ToArray();
        var result = await Run(new BestFitAlignNode(), new()
        {
            ["measured"] = VisionValue.PointList(measured),
            ["reference"] = VisionValue.PointList(reference)
        }, new { maxPoints = 60, autoInitialRotation = false, maxIterations = 60, tolerancePx = 1e-6 });
        Assert.True(result.Outputs["converged"].Require<bool>("converged"), JsonSerializer.Serialize(result.Summary));
        Assert.Equal("arcLength", result.Outputs["thinningMethod"].Require<string>("thinningMethod"));
        Assert.Equal("arcLength", result.Summary["thinningMethod"]);
        using var json = JsonDocument.Parse(result.Outputs["residualHotspotsJson"].Require<string>("residualHotspotsJson"));
        var hotspots = json.RootElement.EnumerateArray().ToArray();
        Assert.InRange(hotspots.Length, 1, 10);
        Assert.Equal(new[] { "sourceIndex", "x", "y", "distance" }, hotspots[0].EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal(hotspots.Max(item => item.GetProperty("distance").GetDouble()), hotspots[0].GetProperty("distance").GetDouble(), 9);
    }

    [Fact]
    public async Task FitRectangle_SelectsByStableContourIdAndReportsProvenance()
    {
        // 列表顺序为 [Index=3, Index=7]；用 contourId=7 选择第二项，重排后仍指向同一工件。
        var input = new Dictionary<string, VisionValue>
        {
            ["contours"] = VisionValue.Contours([SquareContour(3, 0), SquareContour(7, 100)])
        };
        var result = await Run(new JLVisionFitRectangleNode(), input, new { contourId = 7, index = 0 });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1, result.Outputs["selectedIndex"].Require<long>("selectedIndex"));
        Assert.Equal(7, result.Outputs["selectedContourId"].Require<long>("selectedContourId"));
        Assert.Equal(0, result.Outputs["requestedIndex"].Require<long>("requestedIndex"));
        using var json = JsonDocument.Parse(result.Outputs["rectanglesJson"].Require<string>("rectanglesJson"));
        var rectangles = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, rectangles.Length);
        Assert.Equal(new long[] { 3, 7 }, rectangles.Select(item => item.GetProperty("contourIndex").GetInt64()).ToArray());
        Assert.Equal(new long[] { 0, 1 }, rectangles.Select(item => item.GetProperty("listIndex").GetInt64()).ToArray());
        Assert.All(rectangles, item => Assert.True(item.GetProperty("fitted").GetBoolean()));
        Assert.Equal("tukey", rectangles[0].GetProperty("algorithm").GetString());

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new JLVisionFitRectangleNode(), input, new { contourId = 99 }));
    }

    [Fact]
    public async Task ContourDeviation_EmitsSignedSampleSchemaV2()
    {
        var current = ContourOf([new(0, 0), new(5, 2), new(10, 0)]);
        var reference = ContourOf([new(0, 0), new(10, 0)]);
        var result = await Run(new ContourDeviationNode(), new()
        {
            ["contours"] = VisionValue.Contours([current]),
            ["referenceContours"] = VisionValue.Contours([reference])
        }, new { sampleStep = 2, symmetric = false, closed = false });
        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        Assert.Equal(2, result.Outputs["samplesJsonSchemaVersion"].Require<long>("samplesJsonSchemaVersion"));
        Assert.True(result.Outputs["signedDistanceAvailable"].Require<bool>("signedDistanceAvailable"));
        using var json = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson"));
        var samples = json.RootElement.EnumerateArray().ToArray();
        Assert.NotEmpty(samples);
        Assert.Equal(new[] { "schemaVersion", "index", "direction", "x", "y", "arcLength", "samplingStep", "distance", "signedDistance", "referenceSegmentIndex" },
            samples[0].EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("current-to-reference", samples[0].GetProperty("direction").GetString());
        Assert.Equal(0, samples[0].GetProperty("signedDistance").GetDouble(), 6);
        Assert.True(samples.All(sample => sample.GetProperty("signedDistance").ValueKind == JsonValueKind.Number));
        Assert.True(samples.All(sample => sample.GetProperty("referenceSegmentIndex").GetInt32() == 0));
    }

    [Fact]
    public async Task ContourDistance_ReportsClosestProjectionAndFarthestPair()
    {
        var result = await Run(new ContourDistanceNode(), new()
        {
            ["contours"] = VisionValue.Contours([ContourOf([new(0, 0), new(5, 3), new(10, 0)])]),
            ["referenceContours"] = VisionValue.Contours([ContourOf([new(0, 5), new(10, 5)])])
        }, new { mode = "gap", direction = "aToB", sampleStep = 1, closed = false });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.InRange(result.Outputs["minDistance"].Require<double>("minDistance"), 1.9, 2.1);
        Assert.InRange(result.Outputs["maxDistance"].Require<double>("maxDistance"), 4.9, 5.1);
        Assert.Equal(0, result.Outputs["closestReferenceSegmentIndex"].Require<long>("closestReferenceSegmentIndex"));
        Assert.InRange(result.Outputs["closestProjectionT"].Require<double>("closestProjectionT"), 0.4, 0.6);
        Assert.InRange(result.Outputs["closestArcLengthA"].Require<double>("closestArcLengthA"), 5.8, 5.9);
        Assert.InRange(result.Outputs["closestArcLengthB"].Require<double>("closestArcLengthB"), 4.9, 5.1);
        Assert.True(result.Outputs["farthestDistance"].Require<double>("farthestDistance") > result.Outputs["minDistance"].Require<double>("minDistance"));
        Assert.Equal(5, result.Outputs["farthestPointB"].Require<VisionPoint2D>("farthestPointB").Y, 6);
        Assert.Equal(0, result.Outputs["farthestReferenceSegmentIndex"].Require<long>("farthestReferenceSegmentIndex"));
    }

    [Fact]
    public async Task Curvature_SuppressesCornersByArcLengthSpacing()
    {
        var result = await Run(new ContourCurvatureNode(),
            new() { ["contours"] = VisionValue.Contours([SquareContour(0, 0)]) },
            new { fittingWindow = 2, cornerRadius = 8, minCornerSpacing = 1000, closed = true });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1L, result.Outputs["cornerCount"].Require<long>("cornerCount"));
        Assert.True(result.Outputs["cornerSuppressedCount"].Require<long>("cornerSuppressedCount") >= 3);
        Assert.Equal(1000d, result.Outputs["minCornerSpacingPx"].Require<double>("minCornerSpacingPx"), 9);
        using var corners = JsonDocument.Parse(result.Outputs["cornerJson"].Require<string>("cornerJson"));
        var corner = corners.RootElement[0];
        Assert.True(corner.TryGetProperty("arcLength", out _));
        Assert.True(corner.TryGetProperty("salience", out _));
        Assert.True(corner.TryGetProperty("turnSign", out _));
        Assert.Contains("\"neighborhoodSuppression\":\"arcLength\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task ProfileFilter_LocksPhysicalCutoffAndReportsDerivation()
    {
        var points = Enumerable.Range(0, 64)
            .Select(index => new VisionPoint2D(index, Math.Sin(index * Math.PI / 8) * 2)).ToArray();
        var result = await Run(new ProfileFilterNode(),
            new() { ["contours"] = VisionValue.Contours([ContourOf(points)]) },
            new { unit = "mm", calibrationScale = 0.02, cutoffPhysical = 0.4 });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("physical", result.Outputs["cutoffSource"].Require<string>("cutoffSource"));
        Assert.Equal(20d, result.Outputs["cutoff"].Require<double>("cutoff"), 6);
        Assert.Equal(0.4, result.Outputs["cutoffPhysical"].Require<double>("cutoffPhysical"), 6);
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(0.02, result.Outputs["calibrationScale"].Require<double>("calibrationScale"), 9);
        Assert.Equal("calibrationScale", result.Outputs["unitConversionSource"].Require<string>("unitConversionSource"));
        Assert.InRange(result.Outputs["autoCutoffInputLength"].Require<double>("autoCutoffInputLength"), 60, 64);
    }

    [Fact]
    public async Task Roughness_ReportsCalibratedPhysicalMeasurement()
    {
        var points = Enumerable.Range(0, 160)
            .Select(index => new VisionPoint2D(index, Math.Sin(index * Math.PI / 8))).ToArray();
        var result = await Run(new ProfileRoughnessNode(),
            new() { ["pointList"] = VisionValue.PointList(points) },
            new { unit = "um", calibrationScale = 0.5, cutoffPhysical = 8, evaluationLengthPhysical = 20 });
        Assert.True(result.Outputs["found"].Require<bool>("found"), Convert.ToString(result.Summary["reason"]));
        Assert.Equal("calibratedPhysical", result.Outputs["measurementKind"].Require<string>("measurementKind"));
        Assert.Equal("physical", result.Outputs["cutoffSource"].Require<string>("cutoffSource"));
        Assert.Equal(8d, result.Outputs["cutoffPhysical"].Require<double>("cutoffPhysical"), 6);
        Assert.Equal(result.Outputs["ra"].Require<double>("ra") * 0.5, result.Outputs["raPhysical"].Require<double>("raPhysical"), 9);
        Assert.InRange(result.Outputs["evaluationLengthPhysical"].Require<double>("evaluationLengthPhysical"), 0, 20);
    }

    [Fact]
    public async Task Gear_EmitsFormulaAudit()
    {
        var result = await Run(new SpurGearNode(), new(), new { module = 1, teeth = 20 });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("ISO 21771 simplified involute (2D spur)", result.Outputs["formulaStandard"].Require<string>("formulaStandard"));
        Assert.Equal("gear-math-v1", result.Outputs["formulaVersion"].Require<string>("formulaVersion"));
        Assert.Equal("k=round(z*alpha/pi+0.5)", result.Outputs["spanTeethSelection"].Require<string>("spanTeethSelection"));
        Assert.False(result.Outputs["profileShiftApplied"].Require<bool>("profileShiftApplied"));
        Assert.True(result.Outputs["helixAssumedZero"].Require<bool>("helixAssumedZero"));
        using var audit = JsonDocument.Parse(result.Outputs["formulaAuditJson"].Require<string>("formulaAuditJson"));
        Assert.Equal(20, audit.RootElement.GetProperty("teeth").GetInt32());
        Assert.True(audit.RootElement.GetProperty("terms").TryGetProperty("spanLength", out _));
        Assert.Contains("\"formulaVersion\":\"gear-math-v1\"", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task ContourFeature_DistanceCcExposesAllGeometryAndPairAudit()
    {
        var result = await Run(new JLVisionContourFeatureNode(), new()
        {
            ["contour"] = VisionValue.Contours([ContourOf([new(0, 0), new(1, 0), new(2, 0)])]),
            ["contour2"] = VisionValue.Contours([ContourOf([new(0, 5), new(1, 5), new(2, 5)])])
        }, new { feature = "distanceCc" });
        using var overlay = result.Outputs["overlay"].Require<VisionImage>("overlay");
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(5d, result.Outputs["value"].Require<double>("value"), 6);
        var roles = result.Outputs["overlayRoles"].Require<string>("overlayRoles");
        Assert.Contains("second", roles);
        Assert.Contains("minPair", roles);
        Assert.Contains("maxPair", roles);
        using var audit = JsonDocument.Parse(result.Outputs["distancePairAuditJson"].Require<string>("distancePairAuditJson"));
        Assert.Equal(5d, audit.RootElement.GetProperty("min").GetProperty("distance").GetDouble(), 6);
        Assert.Equal(5d, audit.RootElement.GetProperty("max").GetProperty("distance").GetDouble(), 6);
    }

    [Fact]
    public async Task ColorDifference_Ciede2000DiffersFromCie76AndDeclaresColorContract()
    {
        using var mat = new Mat(4, 4, MatType.CV_8UC3, new Scalar(128, 128, 128));
        using var image = VisionImage.Own(mat.Clone());

        var cie76 = await Run(new ColorDifferenceNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new { referenceRed = 0, referenceGreen = 0, referenceBlue = 0 });
        using var image76 = cie76.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("CIE76", cie76.Outputs["metric"].Require<string>("metric"));
        Assert.Equal("D65", cie76.Outputs["whitePoint"].Require<string>("whitePoint"));
        Assert.Equal("CIE 1931 2-degree", cie76.Outputs["observer"].Require<string>("observer"));
        Assert.Equal("srgb-constant", cie76.Outputs["referenceSource"].Require<string>("referenceSource"));
        Assert.Contains("CIELAB", cie76.Outputs["srgbConversion"].Require<string>("srgbConversion"));
        var value76 = cie76.Outputs["deltaE"].Require<double>("deltaE");

        var ciede2000 = await Run(new ColorDifferenceNode(),
            new() { ["image"] = VisionValue.Image(image) },
            new { metric = "CIEDE2000", referenceRed = 0, referenceGreen = 0, referenceBlue = 0 });
        using var image2000 = ciede2000.Outputs["image"].Require<VisionImage>("image");
        Assert.Equal("CIEDE2000", ciede2000.Outputs["metric"].Require<string>("metric"));
        var value2000 = ciede2000.Outputs["deltaE"].Require<double>("deltaE");
        Assert.InRange(value76, 30, 80);
        Assert.InRange(value2000, 20, value76 - 1);
        Assert.InRange(ciede2000.Outputs["p50DeltaE"].Require<double>("p50DeltaE"), value2000 - 0.25, value2000 + 0.25);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new ColorDifferenceNode(),
            new() { ["image"] = VisionValue.Image(image) }, new { metric = "CIE94" }));
    }

    [Fact]
    public async Task MetrologyResult_EmitsManifestWithNameIndexAndGeometry()
    {
        VisionMetrologyResult[] results =
        [
            new(0, "hole", "circle", true, new VisionPoint2D(10, 20), new VisionCircle(10, 20, 5),
                Pose: new VisionPose2D(10, 20, 0), ResidualPx: 0.25),
            new(1, "failed", "line", false),
            new(2, "slot", "rectangle", true, Rectangle: new VisionRectangle2D(30, 40, 20, 10, 15))
        ];
        var result = await Run(new MetrologyResultNode(),
            new() { ["results"] = VisionValue.MetrologyResults(results) }, new { name = "hole" });
        using var manifest = JsonDocument.Parse(result.Outputs["resultsJson"].Require<string>("resultsJson"));
        Assert.Equal(1, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
        var items = manifest.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal(3, items.Length);
        Assert.Equal(new[] { "index", "name", "kind", "found", "status", "selected", "geometry", "failureReasons" },
            items[0].EnumerateObject().Select(property => property.Name).ToArray());
        Assert.True(items[0].GetProperty("selected").GetBoolean());
        Assert.Equal("hole", items[0].GetProperty("name").GetString());
        Assert.Equal(5, items[0].GetProperty("geometry").GetProperty("circle").GetProperty("radius").GetDouble(), 9);
        Assert.Equal("not-measured", items[1].GetProperty("status").GetString());
        Assert.False(items[1].GetProperty("selected").GetBoolean());
        Assert.Equal(20, items[2].GetProperty("geometry").GetProperty("rectangle").GetProperty("width").GetDouble(), 9);
        var diagnostics = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("\"selectedName\":\"hole\"", diagnostics);
        Assert.Contains("\"selectedIndex\":0", diagnostics);
    }

    [Fact]
    public async Task FitLine_EmitsBoundedSourceIndicesResidualsAndTruncation()
    {
        VisionPoint2D[] points = [new(0, 0), new(1, 0), new(2, 0), new(3, 0), new(4, 20)];
        var inputs = points.Select((point, index) => ($"point{index + 1}", VisionValue.Point(point)))
            .ToDictionary(item => item.Item1, item => item.Item2);
        var result = await Run(new FitLineNode(), inputs,
            new { seedInlierThresholdPx = 0.5, maxEvidencePoints = 3 });
        using var inliers = JsonDocument.Parse(result.Outputs["inlierSourceIndicesJson"].Require<string>("inlierSourceIndicesJson"));
        using var outliers = JsonDocument.Parse(result.Outputs["outlierSourceIndicesJson"].Require<string>("outlierSourceIndicesJson"));
        using var residuals = JsonDocument.Parse(result.Outputs["pointResidualsJson"].Require<string>("pointResidualsJson"));
        Assert.Equal(new[] { 1, 2, 3 }, inliers.RootElement.EnumerateArray().Select(value => value.GetInt32()));
        Assert.Equal(5, Assert.Single(outliers.RootElement.EnumerateArray()).GetInt32());
        Assert.Equal(3, residuals.RootElement.GetArrayLength());
        Assert.Equal("point3", residuals.RootElement[2].GetProperty("sourcePort").GetString());
        Assert.Equal(0, residuals.RootElement[2].GetProperty("residual").GetDouble(), 9);
        Assert.True(result.Outputs["evidenceTruncated"].Require<bool>("evidenceTruncated"));
        Assert.Contains("\"inlierSourceIndicesTruncated\":true", result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Contains("\"outlierSourceIndicesTruncated\":false", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task FitLine_SparseInputsRetainOriginalPortSlotIndices()
    {
        var result = await Run(new FitLineNode(), new()
        {
            ["point2"] = VisionValue.Point(new(0, 0)),
            ["point7"] = VisionValue.Point(new(1, 0)),
            ["point12"] = VisionValue.Point(new(2, 20))
        }, new { seedInlierThresholdPx = 0.5 });
        using var inliers = JsonDocument.Parse(result.Outputs["inlierSourceIndicesJson"].Require<string>("inlierSourceIndicesJson"));
        using var outliers = JsonDocument.Parse(result.Outputs["outlierSourceIndicesJson"].Require<string>("outlierSourceIndicesJson"));
        using var residuals = JsonDocument.Parse(result.Outputs["pointResidualsJson"].Require<string>("pointResidualsJson"));
        Assert.Equal(new[] { 2, 7 }, inliers.RootElement.EnumerateArray().Select(value => value.GetInt32()));
        Assert.Equal(12, Assert.Single(outliers.RootElement.EnumerateArray()).GetInt32());
        Assert.Equal(new[] { 2, 7, 12 }, residuals.RootElement.EnumerateArray().Select(item => item.GetProperty("sourceIndex").GetInt32()));
        Assert.Equal(new[] { "point2", "point7", "point12" }, residuals.RootElement.EnumerateArray().Select(item => item.GetProperty("sourcePort").GetString()));
    }

    [Fact]
    public async Task FitLine_DedupeEvidenceStillMapsEveryOriginalSourceSlot()
    {
        var result = await Run(new FitLineNode(), new()
        {
            ["point1"] = VisionValue.Point(new(0, 0)), ["point2"] = VisionValue.Point(new(0, 0)),
            ["point3"] = VisionValue.Point(new(1, 0))
        }, new { duplicatePointPolicy = "dedupe", seedInlierThresholdPx = 0.5 });
        using var residuals = JsonDocument.Parse(result.Outputs["pointResidualsJson"].Require<string>("pointResidualsJson"));
        Assert.Equal(new[] { 1, 2, 3 }, residuals.RootElement.EnumerateArray().Select(item => item.GetProperty("sourceIndex").GetInt32()));
        Assert.Equal(2L, result.Outputs["fitPointCount"].Require<long>("fitPointCount"));
    }

    [Fact]
    public async Task CircleSpacing_ExplicitPointCirclePolicyAndGapSemantics()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["circleA"] = VisionValue.Circle(new VisionCircle(2, 0, 0)),
            ["circleB"] = VisionValue.Circle(new VisionCircle(10, 0, 3))
        };
        var rejected = await Run(new CircleSpacingNode(), inputs, new { zeroRadiusPolicy = "reject", minGap = 1 });
        Assert.False(rejected.Outputs["gapValid"].Require<bool>("gapValid"));
        Assert.True(double.IsNaN(rejected.Outputs["gap"].Require<double>("gap")));
        Assert.Equal("gap-undefined", rejected.Outputs["reason"].Require<string>("reason"));

        var allowed = await Run(new CircleSpacingNode(), inputs, new { zeroRadiusPolicy = "allowPointCircle", minGap = 1 });
        Assert.True(allowed.Outputs["gapValid"].Require<bool>("gapValid"));
        Assert.Equal(5d, allowed.Outputs["gap"].Require<double>("gap"), 9);
        Assert.Contains("centerDistance - radiusA - radiusB", allowed.Outputs["gapDefinition"].Require<string>("gapDefinition"));

        inputs["circleA"] = VisionValue.Circle(new VisionCircle(8, 0, 0));
        var contained = await Run(new CircleSpacingNode(), inputs, new { zeroRadiusPolicy = "allowPointCircle" });
        Assert.False(contained.Outputs["gapValid"].Require<bool>("gapValid"));
        Assert.True(contained.Outputs["contained"].Require<bool>("contained"));
    }

    [Fact]
    public async Task CircleSpacing_UncertaintyBandExplainsTangencyClassificationFlip()
    {
        var parameters = new
        {
            relationTolerancePx = 0,
            centerUncertaintyPx = 0.1,
            radiusUncertaintyPx = 0.05
        };
        var near = await Run(new CircleSpacingNode(), new()
        {
            ["circleA"] = VisionValue.Circle(new VisionCircle(0, 0, 10)),
            ["circleB"] = VisionValue.Circle(new VisionCircle(20.1, 0, 10))
        }, parameters);
        var outside = await Run(new CircleSpacingNode(), new()
        {
            ["circleA"] = VisionValue.Circle(new VisionCircle(0, 0, 10)),
            ["circleB"] = VisionValue.Circle(new VisionCircle(20.3, 0, 10))
        }, parameters);

        Assert.Equal("tangent", near.Outputs["relation"].Require<string>("relation"));
        Assert.Equal("separate", outside.Outputs["relation"].Require<string>("relation"));
        using var nearDiagnostics = JsonDocument.Parse(near.Outputs["diagnostics"].Require<string>("diagnostics"));
        using var outsideDiagnostics = JsonDocument.Parse(outside.Outputs["diagnostics"].Require<string>("diagnostics"));
        var uncertainty = near.Outputs["gapUncertaintyPx"].Require<double>("gapUncertaintyPx");
        Assert.Equal(uncertainty, outside.Outputs["gapUncertaintyPx"].Require<double>("gapUncertaintyPx"), 12);
        Assert.True(nearDiagnostics.RootElement.GetProperty("externalGap").GetDouble() <= uncertainty);
        Assert.True(outsideDiagnostics.RootElement.GetProperty("externalGap").GetDouble() > uncertainty);
        Assert.Equal(0.1 - uncertainty, near.Outputs["tangentBandLow"].Require<double>("tangentBandLow"), 12);
        Assert.Equal(0.1 + uncertainty, near.Outputs["tangentBandHigh"].Require<double>("tangentBandHigh"), 12);
    }

    [Fact]
    public async Task GrayHistogram_ReportsEightBitScaleAndRejectsSixteenBit()
    {
        using var image8 = VerticalStepImage();
        var result = await Run(new GrayHistogramNode(), new() { ["image"] = VisionValue.Image(image8) });
        Assert.Equal(8L, result.Outputs["sourceBitDepth"].Require<long>("sourceBitDepth"));
        Assert.Equal("identity-8bit", result.Outputs["scaleMode"].Require<string>("scaleMode"));

        using var image16 = VerticalStepImage(sixteenBit: true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Run(new GrayHistogramNode(), new() { ["image"] = VisionValue.Image(image16) }));
        Assert.Contains("16-bit input is rejected", error.Message);
    }

    [Theory]
    [InlineData("nearestRank")]
    [InlineData("linear")]
    public async Task GrayHistogram_ConstantImageHasDegenerateQuantilesAndZeroVariation(string method)
    {
        using var image = VisionImage.Own(new Mat(4, 4, MatType.CV_8UC1, Scalar.All(37)));
        var result = await Run(new GrayHistogramNode(), new() { ["image"] = VisionValue.Image(image) },
            new { lowPercent = 0, highPercent = 100, percentileMethod = method });
        Assert.Equal(37d, result.Outputs["minGray"].Require<double>("minGray"), 12);
        Assert.Equal(37d, result.Outputs["maxGray"].Require<double>("maxGray"), 12);
        Assert.Equal(37d, result.Outputs["median"].Require<double>("median"), 12);
        Assert.Equal(37d, result.Outputs["percentileLow"].Require<double>("percentileLow"), 12);
        Assert.Equal(37d, result.Outputs["percentileHigh"].Require<double>("percentileHigh"), 12);
        Assert.Equal(37d, result.Outputs["mean"].Require<double>("mean"), 12);
        Assert.Equal(0d, result.Outputs["stdDev"].Require<double>("stdDev"), 12);
        Assert.Equal(0d, result.Outputs["entropy"].Require<double>("entropy"), 12);
    }

    [Fact]
    public async Task GrayHistogram_LinearPercentilesInterpolateKnownOrderStatistics()
    {
        using var image = VisionImage.Own(new Mat(2, 2, MatType.CV_8UC1, Scalar.All(0)));
        image.Mat.Set(0, 0, (byte)0); image.Mat.Set(0, 1, (byte)10);
        image.Mat.Set(1, 0, (byte)20); image.Mat.Set(1, 1, (byte)30);
        var result = await Run(new GrayHistogramNode(), new() { ["image"] = VisionValue.Image(image) },
            new { lowPercent = 25, highPercent = 75, percentileMethod = "linear" });
        Assert.Equal(15d, result.Outputs["median"].Require<double>("median"), 12);
        Assert.Equal(7.5d, result.Outputs["percentileLow"].Require<double>("percentileLow"), 12);
        Assert.Equal(22.5d, result.Outputs["percentileHigh"].Require<double>("percentileHigh"), 12);
        Assert.Equal(15d, result.Outputs["mean"].Require<double>("mean"), 12);
        Assert.Equal(Math.Sqrt(125), result.Outputs["stdDev"].Require<double>("stdDev"), 12);
        Assert.Equal(2d, result.Outputs["entropy"].Require<double>("entropy"), 12);
    }

    [Fact]
    public async Task PointLineDistance_ConventionPortFlipsSignWithEndpoints()
    {
        var inputs = new Dictionary<string, VisionValue> { ["point"] = VisionValue.Point(new(5, 5)) };
        inputs["line"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0)));
        var forward = await Run(new PointLineDistanceNode(), inputs);
        inputs["line"] = VisionValue.Line(new VisionLine2D(new(10, 0), new(0, 0)));
        var reversed = await Run(new PointLineDistanceNode(), inputs);
        Assert.Equal("StartToEndLeftNormalImageYDown", forward.Outputs["signedConvention"].Require<string>("signedConvention"));
        Assert.Equal(reversed.Outputs["signedConvention"].Require<string>("signedConvention"), forward.Outputs["signedConvention"].Require<string>("signedConvention"));
        Assert.Equal(-5d, forward.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        Assert.Equal(5d, reversed.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        Assert.Equal(forward.Outputs["distance"].Require<double>("distance"), reversed.Outputs["distance"].Require<double>("distance"), 9);
    }

    [Fact]
    public async Task LineSpacing_DistinguishesSkippedRaysInOverlay()
    {
        var result = await Run(new LineSpacingNode(), new()
        {
            ["a"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))),
            ["b"] = VisionValue.Line(new VisionLine2D(new(0, 5), new(2, 5)))
        }, new { sampleCount = 3, direction = "normal" });
        using var json = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson"));
        var skipped = json.RootElement.EnumerateArray()
            .Where(sample => sample.GetProperty("SkipReason").ValueKind != JsonValueKind.Null).ToArray();
        Assert.Equal(2, skipped.Length);
        Assert.All(skipped, sample => Assert.Equal("outside-b-segment", sample.GetProperty("SkipReason").GetString()));
        Assert.Contains(result.Overlays!, overlay => overlay.Id == "spacing-skip-1");
        Assert.Contains(result.Overlays!, overlay => overlay.Id == "spacing-skip-2");
    }
}
