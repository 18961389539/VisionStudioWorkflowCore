using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class WallContourThicknessImprovementTests
{
    // ---------- wallThickness (circular rings / tubes) ----------

    [Fact]
    public async Task WallThickness_RadialAndDiametralModesAreDistinct()
    {
        var radial = await RunWall(new(0, 0, 5), new(0, 0, 10), new { sampleCount = 72 });
        Assert.True(radial.Outputs["found"].Require<bool>("found"));
        Assert.Equal("radial", radial.Outputs["thicknessMode"].Require<string>("thicknessMode"));
        Assert.Equal("px", radial.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(5d, radial.Outputs["minThickness"].Require<double>("minThickness"), 6);
        Assert.Equal(5d, radial.Outputs["maxThickness"].Require<double>("maxThickness"), 6);
        Assert.Equal(5d, radial.Outputs["meanThickness"].Require<double>("meanThickness"), 6);
        Assert.Equal(5d, radial.Outputs["medianThickness"].Require<double>("medianThickness"), 6);
        Assert.Equal(5d, radial.Outputs["p01Thickness"].Require<double>("p01Thickness"), 6);
        Assert.Equal(5d, radial.Outputs["p99Thickness"].Require<double>("p99Thickness"), 6);
        Assert.Equal(0d, radial.Outputs["stdDev"].Require<double>("stdDev"), 6);
        Assert.Equal(5d, radial.Outputs["radialThickness"].Require<double>("radialThickness"), 6);
        Assert.Equal(10d, radial.Outputs["diametralThickness"].Require<double>("diametralThickness"), 6);
        Assert.Equal(10d, radial.Outputs["outerRadius"].Require<double>("outerRadius"), 6);
        Assert.Equal(5d, radial.Outputs["innerRadius"].Require<double>("innerRadius"), 6);
        Assert.Equal(0d, radial.Outputs["concentricity"].Require<double>("concentricity"), 6);
        Assert.True(radial.Outputs["qualityPassed"].Require<bool>("qualityPassed"));

        var diametral = await RunWall(new(0, 0, 5), new(0, 0, 10), new { sampleCount = 72, thicknessMode = "diametral" });
        Assert.Equal("diametral", diametral.Outputs["thicknessMode"].Require<string>("thicknessMode"));
        Assert.Equal(10d, diametral.Outputs["minThickness"].Require<double>("minThickness"), 6);
        Assert.Equal(10d, diametral.Outputs["maxThickness"].Require<double>("maxThickness"), 6);
        Assert.Equal(10d, diametral.Outputs["meanThickness"].Require<double>("meanThickness"), 6);
        Assert.Equal(5d, diametral.Outputs["radialThickness"].Require<double>("radialThickness"), 6);
        Assert.Equal(10d, diametral.Outputs["diametralThickness"].Require<double>("diametralThickness"), 6);
    }

    [Fact]
    public async Task WallThickness_EccentricRingAnalyticExtremaAnglesAndOffsets()
    {
        var radial = await RunWall(new(2, 0, 5), new(0, 0, 10), new { sampleCount = 72 });
        Assert.Equal(3d, radial.Outputs["minThickness"].Require<double>("minThickness"), 6);
        Assert.Equal(7d, radial.Outputs["maxThickness"].Require<double>("maxThickness"), 6);
        Assert.Equal(4d, radial.Outputs["variation"].Require<double>("variation"), 6);
        Assert.Equal(0d, radial.Outputs["minAngleDeg"].Require<double>("minAngleDeg"), 6);
        Assert.Equal(180d, radial.Outputs["maxAngleDeg"].Require<double>("maxAngleDeg"), 6);
        Assert.Equal(-2d, radial.Outputs["centerOffsetX"].Require<double>("centerOffsetX"), 6);
        Assert.Equal(0d, radial.Outputs["centerOffsetY"].Require<double>("centerOffsetY"), 6);
        Assert.Equal(2d, radial.Outputs["centerDistance"].Require<double>("centerDistance"), 6);
        Assert.InRange(radial.Outputs["concentricity"].Require<double>("concentricity"), 0.39, 0.41);

        var diametral = await RunWall(new(2, 0, 5), new(0, 0, 10), new { sampleCount = 360, thicknessMode = "diametral" });
        var expectedMin = 2 * (Math.Sqrt(100 - 4) - 5);
        Assert.InRange(diametral.Outputs["minThickness"].Require<double>("minThickness"), expectedMin - 1e-5, expectedMin + 1e-5);
        Assert.InRange(diametral.Outputs["maxThickness"].Require<double>("maxThickness"), 10 - 1e-6, 10 + 1e-6);
        Assert.True(Math.Abs(Math.Abs(diametral.Outputs["minAngleDeg"].Require<double>("minAngleDeg") % 180) - 90) < 1e-4);
        Assert.InRange(Math.Abs(diametral.Outputs["maxAngleDeg"].Require<double>("maxAngleDeg") % 180), 0, 1e-4);
    }

    [Fact]
    public async Task WallThickness_QualityGatesReportFoundSeparatelyFromQualityPassed()
    {
        var radial = await RunWall(new(2, 0, 5), new(0, 0, 10),
            new { sampleCount = 360, maxThicknessVariation = 3 });
        Assert.True(radial.Outputs["found"].Require<bool>("found"));
        Assert.False(radial.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.False(radial.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("thickness-variation-exceeded", radial.Outputs["reason"].Require<string>("reason"));

        var std = await RunWall(new(2, 0, 5), new(0, 0, 10),
            new { sampleCount = 360, maxStdThickness = 0.1 });
        Assert.True(std.Outputs["found"].Require<bool>("found"));
        Assert.False(std.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("std-thickness-exceeded", std.Outputs["reason"].Require<string>("reason"));

        var nominal = await RunWall(new(0, 0, 5), new(0, 0, 10),
            new { sampleCount = 72, nominalThickness = 4, tolerance = 0.5 });
        Assert.False(nominal.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("mean-thickness-exceeded", nominal.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task WallThickness_CalibrationSimilarityConvertsUnitsOffsetsAndUncertainty()
    {
        var calibration = new VisionTransform2D("Image", "World", "mm",
            0.1, 0, 10,
            0, 0.1, 20,
            0, 0, 1, "px");
        var result = await RunWall(new(2, 0, 5), new(0, 0, 10),
            new { sampleCount = 360, calibrationUncertainty = 0.02 }, calibration);
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.InRange(result.Outputs["minThickness"].Require<double>("minThickness"), 0.299, 0.301);
        Assert.InRange(result.Outputs["maxThickness"].Require<double>("maxThickness"), 0.699, 0.701);
        Assert.InRange(result.Outputs["radialThickness"].Require<double>("radialThickness"), 0.499, 0.501);
        Assert.InRange(result.Outputs["diametralThickness"].Require<double>("diametralThickness"), 0.999, 1.001);
        Assert.InRange(result.Outputs["outerRadius"].Require<double>("outerRadius"), 0.999, 1.001);
        Assert.InRange(result.Outputs["innerRadius"].Require<double>("innerRadius"), 0.499, 0.501);
        Assert.InRange(result.Outputs["centerOffsetX"].Require<double>("centerOffsetX"), -0.201, -0.199);
        Assert.InRange(result.Outputs["centerDistance"].Require<double>("centerDistance"), 0.199, 0.201);
        Assert.InRange(result.Outputs["concentricity"].Require<double>("concentricity"), 0.399, 0.401);
        var innerU = result.Outputs["innerContourUncertainty"].Require<double>("innerContourUncertainty");
        var outerU = result.Outputs["outerContourUncertainty"].Require<double>("outerContourUncertainty");
        var samplingU = result.Outputs["samplingUncertainty"].Require<double>("samplingUncertainty");
        var calU = result.Outputs["calibrationUncertainty"].Require<double>("calibrationUncertainty");
        var totalU = result.Outputs["thicknessUncertainty"].Require<double>("thicknessUncertainty");
        Assert.InRange(innerU, 0.0499, 0.0501);
        Assert.InRange(outerU, 0.0499, 0.0501);
        Assert.InRange(calU, 0.0199, 0.0201);
        Assert.Equal(Math.Sqrt(innerU * innerU + outerU * outerU + samplingU * samplingU + calU * calU), totalU, 9);
        Assert.Equal(1.959963984540054 * totalU, result.Outputs["confidenceInterval95"].Require<double>("confidenceInterval95"), 9);
    }

    [Fact]
    public async Task WallThickness_NonUniformCalibrationUsesSampledExtremaAndPerspectiveIsAllowed()
    {
        var nonUniform = new VisionTransform2D("Image", "World", "mm",
            0.1, 0, 0,
            0, 0.2, 0,
            0, 0, 1, "px");
        var result = await RunWall(new(0, 0, 10), new(0, 0, 20), new { sampleCount = 360 }, nonUniform);
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("calibrated-samples", result.Outputs["minMaxSource"].Require<string>("minMaxSource"));
        Assert.InRange(result.Outputs["minThickness"].Require<double>("minThickness"), 0.99, 1.011);
        Assert.InRange(result.Outputs["maxThickness"].Require<double>("maxThickness"), 1.989, 2.011);
        Assert.True(result.Outputs["found"].Require<bool>("found"));
    }

    // ---------- contourThickness (complex contours) ----------

    [Fact]
    public async Task ContourThickness_AllMethodsMeasureConcentricRing()
    {
        var inner = Circle(100, 100, 10, 72);
        var outer = Circle(100, 100, 15, 72);
        foreach (var method in new[] { "radial", "normal", "minimumDistance", "pairedPoint" })
        {
            var result = await RunContour(inner, outer, new { thicknessMethod = method, sampleStep = 1 });
            Assert.True(result.Outputs["found"].Require<bool>("found"), method + ": " + result.Summary["reason"]);
            Assert.Equal(method, result.Outputs["thicknessMethod"].Require<string>("thicknessMethod"));
            Assert.Equal("px", result.Outputs["unit"].Require<string>("unit"));
            Assert.InRange(result.Outputs["minThickness"].Require<double>("minThickness"), 4.9, 5.1);
            Assert.InRange(result.Outputs["maxThickness"].Require<double>("maxThickness"), 4.9, 5.1);
            Assert.InRange(result.Outputs["meanThickness"].Require<double>("meanThickness"), 4.9, 5.1);
            Assert.InRange(result.Outputs["medianThickness"].Require<double>("medianThickness"), 4.9, 5.1);
            Assert.InRange(result.Outputs["p01Thickness"].Require<double>("p01Thickness"), 4.9, 5.1);
            Assert.InRange(result.Outputs["p99Thickness"].Require<double>("p99Thickness"), 4.9, 5.1);
            Assert.True(result.Outputs["outerContourValid"].Require<bool>("outerContourValid"));
            Assert.True(result.Outputs["innerContourValid"].Require<bool>("innerContourValid"));
            Assert.True(result.Outputs["nestedValid"].Require<bool>("nestedValid"));
            Assert.Equal(0L, result.Outputs["intersectionCount"].Require<long>("intersectionCount"));
            Assert.InRange(result.Outputs["correspondenceScore"].Require<double>("correspondenceScore"), 0.99, 1.0);
            Assert.True(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
            using var samples = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson"));
            Assert.True(samples.RootElement.GetArrayLength() > 0);
            var first = samples.RootElement[0];
            Assert.True(first.TryGetProperty("AngleDeg", out _));
            Assert.True(first.TryGetProperty("ContourPosition", out _));
            Assert.True(first.TryGetProperty("Valid", out _));
            Assert.True(first.TryGetProperty("Confidence", out _));
            Assert.True(first.TryGetProperty("RawThickness", out _));
            Assert.True(first.TryGetProperty("FilteredThickness", out _));
        }
    }

    [Fact]
    public async Task ContourThickness_RadialAndNormalDifferOnAsymmetricContour()
    {
        var inner = Rectangle(20, 40, 80, 60);
        var outer = Rectangle(0, 0, 100, 100);
        var radial = await RunContour(inner, outer, new { thicknessMethod = "radial", sampleStep = 4 });
        var normal = await RunContour(inner, outer, new { thicknessMethod = "normal", sampleStep = 4 });
        var shortest = await RunContour(inner, outer, new { thicknessMethod = "minimumDistance", sampleStep = 4 });
        var paired = await RunContour(inner, outer, new { thicknessMethod = "pairedPoint", sampleStep = 4 });
        Assert.True(radial.Outputs["found"].Require<bool>("found"));
        Assert.True(normal.Outputs["found"].Require<bool>("found"));
        Assert.True(shortest.Outputs["found"].Require<bool>("found"));
        Assert.True(paired.Outputs["found"].Require<bool>("found"));
        Assert.NotEqual(radial.Outputs["meanThickness"].Require<double>("meanThickness"),
            normal.Outputs["meanThickness"].Require<double>("meanThickness"), 3);
        Assert.InRange(normal.Outputs["minThickness"].Require<double>("minThickness"), 19.9, 20.1);
        Assert.InRange(shortest.Outputs["minThickness"].Require<double>("minThickness"), 19.9, 20.1);
    }

    [Fact]
    public async Task ContourThickness_StatisticsAreOrderedAndSamplesAreFull()
    {
        var result = await RunContour(Circle(100, 100, 10, 72), Circle(100, 100, 15, 72),
            new { sampleStep = 2, thicknessMethod = "normal" });
        var min = result.Outputs["minThickness"].Require<double>("minThickness");
        var p01 = result.Outputs["p01Thickness"].Require<double>("p01Thickness");
        var median = result.Outputs["medianThickness"].Require<double>("medianThickness");
        var p99 = result.Outputs["p99Thickness"].Require<double>("p99Thickness");
        var max = result.Outputs["maxThickness"].Require<double>("maxThickness");
        Assert.True(min <= p01 + 1e-9 && p01 <= median + 1e-9 && median <= p99 + 1e-9 && p99 <= max + 1e-9);
        Assert.Equal(result.Outputs["stdDev"].Require<double>("stdDev"),
            result.Outputs["stdThickness"].Require<double>("stdThickness"), 9);
        Assert.Equal(result.Outputs["stdThickness"].Require<double>("stdThickness"),
            result.Outputs["thicknessStdDev"].Require<double>("thicknessStdDev"), 9);
        Assert.InRange(result.Outputs["minAngleDeg"].Require<double>("minAngleDeg"), 0, 360);
        Assert.InRange(result.Outputs["maxAngleDeg"].Require<double>("maxAngleDeg"), 0, 360);
        Assert.InRange(result.Outputs["minContourPosition"].Require<double>("minContourPosition"), 0, 1);
        Assert.InRange(result.Outputs["maxContourPosition"].Require<double>("maxContourPosition"), 0, 1);
        using var samples = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson"));
        Assert.Equal(144, samples.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task ContourThickness_CorrespondenceChecksReportFlagsAndReasons()
    {
        var outer = Rectangle(0, 0, 100, 100);
        var openInner = Rectangle(30, 30, 70, 70);
        var inputs = Inputs(openInner, outer);
        inputs["innerContours"] = VisionValue.Contours([Contour(openInner) with { Closed = false }]);
        var open = await ExecuteContour(inputs);
        Assert.False(open.Outputs["found"].Require<bool>("found"));
        Assert.Equal("open-contour", open.Outputs["reason"].Require<string>("reason"));
        Assert.False(open.Outputs["innerContourValid"].Require<bool>("innerContourValid"));

        var crossing = await RunContour(Rectangle(90, 30, 110, 70), outer);
        Assert.Equal("contours-intersect-or-touch", crossing.Outputs["reason"].Require<string>("reason"));
        Assert.True(crossing.Outputs["intersectionCount"].Require<long>("intersectionCount") >= 1);
        Assert.False(crossing.Outputs["nestedValid"].Require<bool>("nestedValid"));
        Assert.True(crossing.Outputs["correspondenceScore"].Require<double>("correspondenceScore") < 0.9);

        var outside = await RunContour(Rectangle(120, 30, 140, 70), outer);
        Assert.Equal("inner-contour-not-contained", outside.Outputs["reason"].Require<string>("reason"));
        Assert.True(outside.Outputs["innerContourValid"].Require<bool>("innerContourValid"));
        Assert.True(outside.Outputs["outerContourValid"].Require<bool>("outerContourValid"));
        Assert.False(outside.Outputs["nestedValid"].Require<bool>("nestedValid"));

        var self = await RunContour([new(30, 30), new(70, 70), new(30, 70), new(70, 30)], outer);
        Assert.Equal("self-intersecting-contour", self.Outputs["reason"].Require<string>("reason"));
        Assert.False(self.Outputs["innerContourValid"].Require<bool>("innerContourValid"));
    }

    [Fact]
    public async Task ContourThickness_QualityGatesKeepFoundTrueAndReportQualityPassedFalse()
    {
        var inner = Circle(100, 100, 10, 72);
        var outer = Circle(100, 100, 15, 72);
        var minFail = await RunContour(inner, outer, new { sampleStep = 2, minThickness = 6 });
        Assert.True(minFail.Outputs["found"].Require<bool>("found"));
        Assert.True(minFail.Outputs["measurementValid"].Require<bool>("measurementValid"));
        Assert.False(minFail.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.False(minFail.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("min-thickness-below-limit", minFail.Outputs["reason"].Require<string>("reason"));

        var maxFail = await RunContour(inner, outer, new { sampleStep = 2, maxThickness = 4 });
        Assert.False(maxFail.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("max-thickness-above-limit", maxFail.Outputs["reason"].Require<string>("reason"));

        var variationFail = await RunContour(inner, outer, new { sampleStep = 2, maxThicknessVariation = 0.0001 });
        Assert.True(variationFail.Outputs["found"].Require<bool>("found"));
        Assert.False(variationFail.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("thickness-variation-exceeded", variationFail.Outputs["reason"].Require<string>("reason"));

        var stdFail = await RunContour(inner, outer, new { sampleStep = 2, maxStdThickness = 1e-6 });
        Assert.False(stdFail.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("std-thickness-exceeded", stdFail.Outputs["reason"].Require<string>("reason"));

        var pass = await RunContour(inner, outer,
            new { sampleStep = 2, minValidSampleRatio = 0.99, maxInvalidSampleRatio = 0.05, minContourCoverage = 0.99 });
        Assert.True(pass.Outputs["found"].Require<bool>("found"));
        Assert.True(pass.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
    }

    [Fact]
    public async Task ContourThickness_PartialInvalidSamplesRequireRatioPolicyToReportFound()
    {
        var inner = new VisionPoint2D[] { new(20, 20), new(80, 20), new(80, 80), new(60, 80), new(60, 40), new(40, 40), new(40, 80), new(20, 80) };
        var outer = Rectangle(0, 0, 100, 100);
        var strict = await RunContour(inner, outer, new { thicknessMethod = "normal", sampleStep = 10 });
        Assert.False(strict.Outputs["found"].Require<bool>("found"));
        Assert.Equal("normal-pairing-failed", strict.Outputs["reason"].Require<string>("reason"));
        Assert.True(strict.Outputs["invalidSamples"].Require<long>("invalidSamples") > 0);

        var partial = await RunContour(inner, outer, new
        {
            thicknessMethod = "normal",
            sampleStep = 10,
            maxInvalidSampleRatio = 1
        });
        Assert.True(partial.Outputs["found"].Require<bool>("found"));
        Assert.True(partial.Outputs["invalidSamples"].Require<long>("invalidSamples") > 0);
        Assert.True(partial.Outputs["qualityPassed"].Require<bool>("qualityPassed"));

        var rejected = await RunContour(inner, outer, new
        {
            thicknessMethod = "normal",
            sampleStep = 10,
            maxInvalidSampleRatio = 0.01
        });
        Assert.True(rejected.Outputs["found"].Require<bool>("found"));
        Assert.False(rejected.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("invalid-sample-ratio-exceeded", rejected.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task ContourThickness_GapDoesNotBecomeFalseThinWall()
    {
        var outerFull = Circle(100, 100, 20, 180);
        var outer = outerFull.Where((_, index) => index >= 30).ToArray(); // 62-degree missing arc -> long closing chord
        var inner = Circle(100, 100, 10, 180);
        var result = await RunContour(inner, outer, new
        {
            thicknessMethod = "minimumDistance",
            sampleStep = 1,
            gapSegmentRatio = 4
        });
        Assert.True(result.Outputs["found"].Require<bool>("found"),
            $"{result.Summary["reason"]} inv={result.Summary["invalidSamples"]} idx={result.Summary["invalidSampleIndicesJson"]} contained={result.Summary["contained"]}");
        Assert.True(result.Outputs["gapDetected"].Require<bool>("gapDetected"));
        Assert.True(result.Outputs["gapSegmentCount"].Require<long>("gapSegmentCount") >= 1);
        Assert.InRange(result.Outputs["minThickness"].Require<double>("minThickness"), 9.4, 10.2);
        Assert.False(result.Outputs["minimumExact"].Require<bool>("minimumExact"));
        Assert.True(Convert.ToBoolean(result.Summary["gapAffectedMinimum"]));
        Assert.True(result.Outputs["invalidSamples"].Require<long>("invalidSamples") > 0);
        var intervals = result.Outputs["invalidIntervalsJson"].Require<string>("invalidIntervalsJson");
        Assert.Contains("gapIntervals", intervals);
        Assert.Contains("invalidSampleRanges", intervals);

        var gapGate = await RunContour(inner, outer, new
        {
            thicknessMethod = "minimumDistance",
            sampleStep = 1,
            gapSegmentRatio = 4,
            maxGapBetweenContours = 5
        });
        Assert.True(gapGate.Outputs["found"].Require<bool>("found"));
        Assert.False(gapGate.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("contour-gap-exceeded", gapGate.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task ContourThickness_AdjacentJumpAndContinuousLengthGates()
    {
        var inner = Circle(100, 100, 10, 180);
        inner[0] = new VisionPoint2D(114, 100);
        var outer = Circle(100, 100, 20, 180);
        var jump = await RunContour(inner, outer, new
        {
            thicknessMethod = "normal",
            sampleStep = 1,
            maxAdjacentThicknessJump = 0.05
        });
        Assert.True(jump.Outputs["found"].Require<bool>("found"));
        Assert.False(jump.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("adjacent-thickness-jump-exceeded", jump.Outputs["reason"].Require<string>("reason"));
        Assert.Contains("adjacent-thickness-jump", jump.Outputs["anomaliesJson"].Require<string>("anomaliesJson"));

        var continuous = await RunContour(Circle(100, 100, 10, 180), Circle(100, 100, 20, 180),
            new { thicknessMethod = "minimumDistance", sampleStep = 2, minValidContinuousLength = 100000 });
        Assert.True(continuous.Outputs["found"].Require<bool>("found"));
        Assert.False(continuous.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        Assert.Equal("continuous-valid-length-below-minimum", continuous.Outputs["reason"].Require<string>("reason"));
    }

    [Theory]
    [InlineData("mad")]
    [InlineData("huber")]
    [InlineData("medianWindow")]
    public async Task ContourThickness_RobustFiltersExposeRawAndFilteredValues(string filter)
    {
        var inner = Circle(100, 100, 10, 180);
        inner[0] = new VisionPoint2D(114, 100);
        var outer = Circle(100, 100, 20, 180);
        var result = await RunContour(inner, outer, new
        {
            thicknessMethod = "normal",
            sampleStep = 1,
            outlierFilter = filter,
            outlierThreshold = 1.5,
            medianWindowSize = 5
        });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        var rawMin = result.Outputs["rawMinThickness"].Require<double>("rawMinThickness");
        var filteredMin = result.Outputs["minThickness"].Require<double>("minThickness");
        Assert.InRange(rawMin, 5.5, 6.2);
        Assert.True(filteredMin > rawMin + 0.5, $"{filter}: raw={rawMin}, filtered={filteredMin}");
        Assert.True(result.Outputs["outlierCount"].Require<long>("outlierCount") >= 1);
        var anomalies = result.Outputs["anomaliesJson"].Require<string>("anomaliesJson");
        Assert.Contains("rawThickness", anomalies);
        Assert.Contains("reason", anomalies);
        using var samples = JsonDocument.Parse(result.Outputs["samplesJson"].Require<string>("samplesJson"));
        Assert.Contains(samples.RootElement.EnumerateArray(), sample =>
            sample.TryGetProperty("Outlier", out var outlier) && outlier.GetBoolean());
    }

    [Fact]
    public async Task ContourThickness_CalibrationConvertsThicknessButKeepsPixelGeometryAndUncertainty()
    {
        var calibration = new VisionTransform2D("Image", "World", "mm",
            0.05, 0, 10,
            0, 0.05, 20,
            0, 0, 1, "px");
        var inner = Circle(100, 100, 10, 72);
        var outer = Circle(100, 100, 15, 72);
        var result = await RunContour(inner, outer, new
        {
            sampleStep = 2,
            minThickness = 0.24,
            innerUncertaintyPx = 0.2,
            outerUncertaintyPx = 0.2,
            calibrationUncertainty = 0.01
        }, calibration);
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.InRange(result.Outputs["minThickness"].Require<double>("minThickness"), 0.24, 0.26);
        Assert.InRange(result.Outputs["meanThickness"].Require<double>("meanThickness"), 0.24, 0.26);
        Assert.True(result.Outputs["qualityPassed"].Require<bool>("qualityPassed"));
        var line = result.Outputs["minLine"].Require<VisionLine2D>("minLine");
        Assert.InRange(line.Length, 4.9, 5.1);
        Assert.InRange(result.Outputs["innerContourUncertainty"].Require<double>("innerContourUncertainty"), 0.0099, 0.0101);
        Assert.InRange(result.Outputs["outerContourUncertainty"].Require<double>("outerContourUncertainty"), 0.0099, 0.0101);
        Assert.InRange(result.Outputs["calibrationUncertainty"].Require<double>("calibrationUncertainty"), 0.0099, 0.0101);
        var samplingU = result.Outputs["samplingUncertainty"].Require<double>("samplingUncertainty");
        var totalU = result.Outputs["thicknessUncertainty"].Require<double>("thicknessUncertainty");
        Assert.Equal(Math.Sqrt(0.01 * 0.01 + 0.01 * 0.01 + samplingU * samplingU + 0.01 * 0.01), totalU, 9);
        Assert.Equal(1.959963984540054 * totalU, result.Outputs["confidenceInterval95"].Require<double>("confidenceInterval95"), 9);

        var failGate = await RunContour(inner, outer, new { sampleStep = 2, minThickness = 0.30 }, calibration);
        Assert.True(failGate.Outputs["found"].Require<bool>("found"));
        Assert.False(failGate.Outputs["qualityPassed"].Require<bool>("qualityPassed"));

        var innerUncertainty = result.Outputs["innerContourUncertainty"].Require<double>("innerContourUncertainty");
        Assert.True(innerUncertainty > 0);
    }

    [Fact]
    public async Task ContourThickness_NonUniformCalibrationProducesDirectionalPhysicalThickness()
    {
        var calibration = new VisionTransform2D("Image", "World", "mm",
            0.1, 0, 0,
            0, 0.2, 0,
            0, 0, 1, "px");
        var result = await RunContour(Circle(100, 100, 10, 72), Circle(100, 100, 15, 72), new
        {
            thicknessMethod = "radial",
            sampleStep = 1
        }, calibration);
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.InRange(result.Outputs["minThickness"].Require<double>("minThickness"), 0.49, 0.52);
        Assert.InRange(result.Outputs["maxThickness"].Require<double>("maxThickness"), 0.98, 1.02);
        Assert.True(result.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task ContourThickness_RejectsInvalidCalibrationTransform()
    {
        var badUnit = new VisionTransform2D("Image", "World", "px", 1, 0, 0, 0, 1, 0, 0, 0, 1, "px");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunContour(Circle(100, 100, 10, 72), Circle(100, 100, 15, 72), new { sampleStep = 2 }, badUnit));
        var badSource = new VisionTransform2D("World", "Image", "mm", 1, 0, 0, 0, 1, 0, 0, 0, 1, "mm");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunContour(Circle(100, 100, 10, 72), Circle(100, 100, 15, 72), new { sampleStep = 2 }, badSource));
    }

    [Fact]
    public async Task ContourThickness_PairedPointResamplingIsRotationTranslationInvariantAndRepeatable()
    {
        var inner = Circle(100, 100, 12, 40);
        var outer = Circle(100, 100, 20, 55);
        var baseline = await RunContour(inner, outer, new { thicknessMethod = "pairedPoint", sampleStep = 1.5 });
        var repeat = await RunContour(inner, outer, new { thicknessMethod = "pairedPoint", sampleStep = 1.5 });
        Assert.Equal(baseline.Outputs["minThickness"].Require<double>("minThickness"),
            repeat.Outputs["minThickness"].Require<double>("minThickness"), 12);
        Assert.Equal(baseline.Outputs["meanThickness"].Require<double>("meanThickness"),
            repeat.Outputs["meanThickness"].Require<double>("meanThickness"), 12);
        var rotatedInner = Transform(inner, 37, 25, -40);
        var rotatedOuter = Transform(outer, 37, 25, -40);
        var rotated = await RunContour(rotatedInner, rotatedOuter, new { thicknessMethod = "pairedPoint", sampleStep = 1.5 });
        Assert.True(rotated.Outputs["found"].Require<bool>("found"));
        Assert.Equal(baseline.Outputs["minThickness"].Require<double>("minThickness"),
            rotated.Outputs["minThickness"].Require<double>("minThickness"), 6);
        Assert.Equal(baseline.Outputs["meanThickness"].Require<double>("meanThickness"),
            rotated.Outputs["meanThickness"].Require<double>("meanThickness"), 6);
    }

    [Fact]
    public async Task ContourThickness_HandlesDifferentPointCountsAndNonUniformSampling()
    {
        var inner = Circle(100, 100, 10, 12);
        var outer = Circle(100, 100, 15, 200);
        foreach (var method in new[] { "radial", "normal", "minimumDistance", "pairedPoint" })
        {
            var result = await RunContour(inner, outer, new { thicknessMethod = method, sampleStep = 1 });
            Assert.True(result.Outputs["found"].Require<bool>("found"), method + ": " + result.Summary["reason"]);
            Assert.InRange(result.Outputs["minThickness"].Require<double>("minThickness"), 4.7, 5.6);
            Assert.InRange(result.Outputs["meanThickness"].Require<double>("meanThickness"), 4.7, 5.6);
        }
        var dense = new List<VisionPoint2D>();
        for (var x = 30; x < 70; x++) dense.Add(new(x, 30));
        dense.AddRange(Rectangle(30, 30, 70, 70).Skip(1));
        var a = await RunContour(Rectangle(30, 30, 70, 70), Rectangle(20, 20, 90, 90),
            new { measurementMode = "innernormal", sampleStep = 1 });
        var b = await RunContour(dense.ToArray(), Rectangle(20, 20, 90, 90),
            new { measurementMode = "innernormal", sampleStep = 1 });
        Assert.Equal(a.Outputs["meanThickness"].Require<double>("meanThickness"),
            b.Outputs["meanThickness"].Require<double>("meanThickness"), 6);
        Assert.True(a.Outputs["found"].Require<bool>("found"));
        Assert.True(b.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task ContourThickness_MultiRegionMeasuresAllHolesAndSortsByMinimumThickness()
    {
        var outer = Circle(100, 100, 50, 180);
        var holes = new[]
        {
            Circle(80, 100, 5, 120),
            Circle(120, 100, 5, 120),
            Circle(100, 100, 8, 120)
        };
        var result = await RunContourMultiple(holes, outer, new
        {
            regionMode = "allInnerPairs",
            outerIndex = 0,
            sampleStep = 3
        });
        Assert.True(result.Outputs["found"].Require<bool>("found"),
            $"{result.Summary["reason"]} inv={result.Summary["invalidSamples"]} idx={result.Summary["invalidSampleIndicesJson"]} regions={result.Outputs["regionsJson"].Require<string>("regionsJson")}");
        Assert.Equal(3L, result.Outputs["regionCount"].Require<long>("regionCount"));
        Assert.False(result.Outputs["regionsTruncated"].Require<bool>("regionsTruncated"));
        using var regions = JsonDocument.Parse(result.Outputs["regionsJson"].Require<string>("regionsJson"));
        var array = regions.RootElement.EnumerateArray().ToArray();
        Assert.Equal(3, array.Length);
        var mins = array.Select(item => item.GetProperty("minThickness").GetDouble()).ToArray();
        Assert.True(mins[0] <= mins[1] + 1e-9 && mins[1] <= mins[2] + 1e-9);
        Assert.InRange(mins[0], 24.5, 25.5);
        Assert.InRange(mins[2], 41.5, 42.5);
        Assert.Equal(mins[0], result.Outputs["minThickness"].Require<double>("minThickness"), 6);
        Assert.Equal(0L, result.Outputs["failedRegionCount"].Require<long>("failedRegionCount"));

        var truncated = await RunContourMultiple(holes, outer, new
        {
            regionMode = "allInnerPairs",
            outerIndex = 0,
            sampleStep = 3,
            maxRegions = 1
        });
        Assert.True(truncated.Outputs["regionsTruncated"].Require<bool>("regionsTruncated"));
        Assert.Equal(1L, truncated.Outputs["regionCount"].Require<long>("regionCount"));
    }

    [Theory]
    [InlineData("{\"thicknessMethod\":\"invalid\"}")]
    [InlineData("{\"outlierFilter\":\"invalid\"}")]
    [InlineData("{\"regionMode\":\"invalid\"}")]
    [InlineData("{\"minValidSampleRatio\":1.5}")]
    [InlineData("{\"medianWindowSize\":4.5}")]
    [InlineData("{\"maxGapBetweenContours\":-1}")]
    public async Task ContourThickness_RejectsInvalidNewParameters(string json)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RunContour(Circle(100, 100, 10, 72), Circle(100, 100, 15, 72),
                JsonSerializer.Deserialize<JsonElement>(json)));
    }

    private static async Task<NodeExecutorResult> RunWall(
        VisionCircle inner, VisionCircle outer, object? parameters = null, VisionTransform2D? calibration = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["inner"] = VisionValue.Circle(inner),
            ["outer"] = VisionValue.Circle(outer)
        };
        if (calibration is not null) inputs["calibration"] = VisionValue.Transform(calibration);
        return await new WallThicknessNode().ExecuteAsync(new(inputs),
            Definition("measure.wallThickness", parameters ?? new { }), default);
    }

    private static async Task<NodeExecutorResult> RunContour(
        VisionPoint2D[] inner, VisionPoint2D[] outer, object? parameters = null, VisionTransform2D? calibration = null)
    {
        var inputs = Inputs(inner, outer);
        if (calibration is not null) inputs["calibration"] = VisionValue.Transform(calibration);
        return await ExecuteContour(inputs, parameters);
    }

    private static async Task<NodeExecutorResult> RunContourMultiple(
        IReadOnlyList<VisionPoint2D[]> inners, VisionPoint2D[] outer, object? parameters = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["innerContours"] = VisionValue.Contours(inners.Select(Contour).ToArray()),
            ["outerContours"] = VisionValue.Contours([Contour(outer)])
        };
        return await ExecuteContour(inputs, parameters);
    }

    private static async Task<NodeExecutorResult> ExecuteContour(Dictionary<string, VisionValue> inputs, object? parameters = null)
        => await new ContourThicknessNode().ExecuteAsync(new(inputs),
            Definition("measure.contourThickness", parameters ?? new { }), default);

    private static Dictionary<string, VisionValue> Inputs(VisionPoint2D[] inner, VisionPoint2D[] outer) => new()
    {
        ["innerContours"] = VisionValue.Contours([Contour(inner)]),
        ["outerContours"] = VisionValue.Contours([Contour(outer)])
    };

    private static VisionPoint2D[] Circle(double centerX, double centerY, double radius, int count) => Enumerable.Range(0, count)
        .Select(i => new VisionPoint2D(centerX + radius * Math.Cos(2 * Math.PI * i / count),
            centerY + radius * Math.Sin(2 * Math.PI * i / count))).ToArray();

    private static VisionPoint2D[] Rectangle(double left, double top, double right, double bottom) =>
        [new(left, top), new(right, top), new(right, bottom), new(left, bottom)];

    private static VisionPoint2D[] Transform(VisionPoint2D[] points, double angleDeg, double translateX, double translateY)
    {
        var radians = angleDeg * Math.PI / 180;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        return points.Select(point => new VisionPoint2D(
            point.X * cos - point.Y * sin + translateX,
            point.X * sin + point.Y * cos + translateY)).ToArray();
    }

    private static VisionContour Contour(VisionPoint2D[] points) =>
        new(0, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1));

    private static NodeDefinition Definition(string type, object parameters) => new("thickness", type, null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters)));
}
