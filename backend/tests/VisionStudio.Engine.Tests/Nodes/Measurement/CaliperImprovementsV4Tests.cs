using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Algorithms.OpenCv.Measurement;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class CaliperImprovementsV4Tests
{
    [Fact]
    public async Task LocalExposureAnomaly_DetectsUnderexposureAndCollapsedDynamicRange()
    {
        // Underexposed dark-clipped region around the edge
        using var matUnder = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(1));
        for (var x = 64; x < 128; x++)
            for (var y = 0; y < 64; y++)
                matUnder.Set(y, x, (byte)45);
        using var imgUnder = VisionImage.Own(matUnder.Clone());

        var underRes = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(imgUnder) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":5,"edgeThreshold":10,"polarity":"rising","refine":"parabolic"}"""),
            CancellationToken.None);
        DisposeImage(underRes);

        Assert.True(underRes.Outputs["found"].Require<bool>("found"));
        Assert.True(underRes.Outputs["exposureAnomalyDetected"].Require<bool>("exposureAnomalyDetected"));
        Assert.True(underRes.Outputs["underexposedRatio"].Require<double>("underexposedRatio") > 0.25);
        Assert.Equal(SubpixelEdgeRefinement.EdgeFailureCategories.UnderexposedDark, underRes.Outputs["failureCategory"].Require<string>("failureCategory"));
        Assert.True(underRes.Outputs["confidence"].Require<double>("confidence") < 0.5);
        Assert.True(underRes.Outputs["requiresManualReview"].Require<bool>("requiresManualReview"));

        // Collapsed dynamic range (low-contrast flat profile)
        var flatProfile = Enumerable.Repeat(100.0, 40).ToArray();
        flatProfile[20] = 104.0;
        var flatExposure = SubpixelEdgeRefinement.AnalyzeLocalExposure(flatProfile);
        Assert.True(flatExposure.HasExposureAnomaly);
        Assert.Equal("collapsed-dynamic-range", flatExposure.AnomalyReason);
    }

    [Fact]
    public async Task CalibrationPortAndFallback_ConvertAllCaliperNodesToPhysicalMm()
    {
        const double mmPerPx = 0.05;
        var transform = new VisionTransform2D(
            "ImagePixel", "Workpiece", "mm",
            mmPerPx, 0, 0,
            0, mmPerPx, 0,
            0, 0, 1);

        // 1. measure.caliper with calibration port
        using var stepMat = CreateStepImage(128, 64, 64.0, 20, 220);
        using var stepImg = VisionImage.Own(stepMat.Clone());
        var calRes = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(stepImg),
                ["calibration"] = VisionValue.Transform(transform)
            }),
            Node("measure.caliper", """{"startX":14,"startY":32,"endX":114,"endY":32,"sampleWidth":5,"edgeThreshold":20,"polarity":"rising","refine":"parabolic","calibrationId":"cal-2026-001"}"""),
            CancellationToken.None);
        DisposeImage(calRes);

        Assert.True(calRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("mm", calRes.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("cal-2026-001", calRes.Outputs["calibrationId"].Require<string>("calibrationId"));
        Assert.InRange(calRes.Outputs["value"].Require<double>("value"), 2.40, 2.60); // (64 - 14) * 0.05 = 2.50 mm
        Assert.True(calRes.Outputs["uncertainty"].Require<double>("uncertainty") > 0);
        Assert.InRange(calRes.Outputs["edgeStrength"].Require<double>("edgeStrength"), 0.5, 1.0);
        Assert.True(calRes.Outputs["candidateCount"].Require<long>("candidateCount") >= 1);
        Assert.True(calRes.Outputs["selectedCandidate"].Require<long>("selectedCandidate") >= 1);

        // 2. measure.caliperWidth with mmPerPixel fallback
        using var widthMat = CreateStripImage(160, 64, 40.0, 100.0, 20, 220);
        using var widthImg = VisionImage.Own(widthMat.Clone());
        var widthRes = await new CaliperWidthNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(widthImg) }),
            Node("measure.caliperWidth", """{"startX":10,"startY":32,"endX":150,"endY":32,"sampleWidth":5,"edgeThreshold":20,"polarity":"bright","mmPerPixel":0.05,"physicalUnit":"mm","calibrationId":"cal-2026-001"}"""),
            CancellationToken.None);
        DisposeImage(widthRes);

        Assert.True(widthRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("mm", widthRes.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("cal-2026-001", widthRes.Outputs["calibrationId"].Require<string>("calibrationId"));
        Assert.InRange(widthRes.Outputs["value"].Require<double>("value"), 2.90, 3.10); // 60 px * 0.05 = 3.00 mm
        Assert.True(widthRes.Outputs["selectedCandidate"].Require<long>("selectedCandidate") >= 1);

        // 3. measure.caliperLine with calibration port
        using var lineImg = VisionImage.Own(stepMat.Clone());
        var lineRes = await new CaliperLineNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(lineImg),
                ["calibration"] = VisionValue.Transform(transform)
            }),
            Node("measure.caliperLine", """{"startX":14,"startY":32,"endX":114,"endY":32,"edgeLength":36,"caliperCount":5,"sampleWidth":3,"minContrast":20,"calibrationId":"cal-2026-001"}"""),
            CancellationToken.None);
        DisposeImage(lineRes);

        Assert.True(lineRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("mm", lineRes.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("cal-2026-001", lineRes.Outputs["calibrationId"].Require<string>("calibrationId"));
        Assert.True(lineRes.Outputs["value"].Require<double>("value") > 0);
        Assert.True(lineRes.Outputs["selectedCandidate"].Require<long>("selectedCandidate") >= 1);

        // 4. measure.caliperArray with mmPerPixel fallback
        using var arrImg = VisionImage.Own(widthMat.Clone());
        var arrRes = await new CaliperArrayNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(arrImg) }),
            Node("measure.caliperArray", """{"startX":10,"startY":32,"endX":150,"endY":32,"edgeLength":30,"caliperCount":5,"minValidCalipers":3,"sampleWidth":3,"edgeThreshold":20,"polarity":"bright","mmPerPixel":0.05,"calibrationId":"cal-2026-001"}"""),
            CancellationToken.None);
        DisposeImage(arrRes);

        Assert.True(arrRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("mm", arrRes.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("cal-2026-001", arrRes.Outputs["calibrationId"].Require<string>("calibrationId"));
        Assert.InRange(arrRes.Outputs["value"].Require<double>("value"), 2.90, 3.10);
        Assert.True(arrRes.Outputs["selectedCandidate"].Require<long>("selectedCandidate") >= 1);

        // 5. measure.caliperCircle with calibration port
        using var circleMat = new Mat(128, 128, MatType.CV_8UC1, Scalar.All(20));
        Cv2.Circle(circleMat, new Point(64, 64), 35, Scalar.All(220), -1);
        using var circleImg = VisionImage.Own(circleMat.Clone());
        var circleRes = await new CaliperCircleNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(circleImg),
                ["calibration"] = VisionValue.Transform(transform)
            }),
            Node("measure.caliperCircle", """{"centerX":64,"centerY":64,"radius":35,"radialBand":10,"caliperCount":24,"minContrast":20,"calibrationId":"cal-2026-001"}"""),
            CancellationToken.None);
        DisposeImage(circleRes);

        Assert.True(circleRes.Outputs["found"].Require<bool>("found"));
        Assert.Equal("mm", circleRes.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("cal-2026-001", circleRes.Outputs["calibrationId"].Require<string>("calibrationId"));
        Assert.InRange(circleRes.Outputs["value"].Require<double>("value"), 1.65, 1.85); // 35 * 0.05 = 1.75 mm
        Assert.True(circleRes.Outputs["selectedCandidate"].Require<long>("selectedCandidate") >= 1);
    }

    [Fact]
    public async Task MeasurementContract_PreservesPhysicalUnitAndCalibrationIdThroughDispatcher()
    {
        using var stepMat = CreateStepImage(128, 64, 64.0, 20, 220);
        using var stepImg = VisionImage.Own(stepMat.Clone());
        var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require("measure.caliper"), new CaliperNode(), "builtin");
        var dispatcher = new VisionNodeDispatcher(registry);
        var node = Node("measure.caliper", """{"startX":14,"startY":32,"endX":114,"endY":32,"sampleWidth":5,"edgeThreshold":20,"polarity":"rising","refine":"parabolic","mmPerPixel":0.1,"physicalUnit":"mm","calibrationId":"cal-2026-001"}""");

        var result = await dispatcher.ExecuteAsync(
            node,
            new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(stepImg) },
            "test-scope",
            CancellationToken.None);
        DisposeImage(result);

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("cal-2026-001", result.Outputs["calibrationId"].Require<string>("calibrationId"));
        Assert.InRange(result.Outputs["value"].Require<double>("value"), 4.9, 5.1); // 50 px * 0.1 = 5.0 mm
        Assert.True(result.Outputs["selectedCandidate"].Require<long>("selectedCandidate") >= 1);
        Assert.True(result.Outputs.ContainsKey("edgeStrength"));
        Assert.True(result.Outputs.ContainsKey("uncertainty"));
    }

    [Fact]
    public async Task MissingEdge_ReturnsFailureStateAndOmitsValue()
    {
        using var blankMat = new Mat(64, 128, MatType.CV_8UC1, Scalar.All(120));
        using var blankImg = VisionImage.Own(blankMat.Clone());

        var res = await new CaliperNode().ExecuteAsync(
            new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(blankImg) }),
            Node("measure.caliper", """{"startX":10,"startY":32,"endX":118,"endY":32,"sampleWidth":5,"edgeThreshold":20,"polarity":"rising"}"""),
            CancellationToken.None);
        DisposeImage(res);

        Assert.False(res.Outputs["found"].Require<bool>("found"));
        Assert.False(res.Outputs.ContainsKey("value"));
        Assert.Equal(0L, res.Outputs["selectedCandidate"].Require<long>("selectedCandidate"));
        Assert.Equal(0.0, res.Outputs["confidence"].Require<double>("confidence"));
        Assert.False(string.IsNullOrWhiteSpace(res.Outputs["failureReason"].Require<string>("failureReason")));
        Assert.Equal("Skipped", res.Outputs["verdict"].Require<string>("verdict"));
    }

    [Fact]
    public async Task MultiConditionAcceptanceMatrix_RecordsAccuracyRepeatabilityAndRuntime()
    {
        var conditions = new (string Name, double Low, double High, double BlurSigma, bool AddGlare, double AngleDeg, double TrueX)[]
        {
            ("normal-batch-1", 30, 210, 0.8, false, 0, 64.35),
            ("low-brightness-batch-2", 15, 95, 1.0, false, 0, 64.35),
            ("high-brightness-batch-3", 120, 245, 1.0, false, 0, 64.35),
            ("moderate-blur", 25, 215, 2.2, false, 0, 64.35),
            ("specular-glare", 30, 210, 1.0, true, 0, 64.35),
            ("angled-edge-25deg", 30, 210, 1.0, false, 25, 64.35),
        };

        var errors = new List<double>();
        var uncertainties = new List<double>();
        var runtimesMs = new List<double>();
        var repeatSpreads = new List<double>();
        var missCount = 0;

        foreach (var cond in conditions)
        {
            using var mat = new Mat(96, 128, MatType.CV_8UC1, Scalar.All(cond.Low));
            var rad = cond.AngleDeg * Math.PI / 180.0;
            var sin = Math.Sin(rad);
            var cos = Math.Cos(rad);
            for (var y = 0; y < 96; y++)
            {
                for (var x = 0; x < 128; x++)
                {
                    var d = (x - cond.TrueX) * cos + (y - 48.0) * sin;
                    var val = cond.Low + (cond.High - cond.Low) * 0.5 * (1.0 + JointEsfEdgeFitter.Erf(d / (Math.Sqrt(2.0) * cond.BlurSigma)));
                    mat.Set(y, x, (byte)Math.Clamp(Math.Round(val), 0, 255));
                }
            }
            if (cond.AddGlare)
            {
                // Narrow specular glare spike away from the true edge
                for (var y = 0; y < 96; y++)
                    for (var x = 30; x <= 32; x++)
                        mat.Set(y, x, (byte)255);
            }

            var runValues = new List<double>();
            for (var r = 0; r < 3; r++)
            {
                using var img = VisionImage.Own(mat.Clone());
                var sw = Stopwatch.StartNew();
                var res = await new CaliperNode().ExecuteAsync(
                    new NodeExecutionContext(new Dictionary<string, VisionValue> { ["image"] = VisionValue.Image(img) }),
                    Node("measure.caliper", """{"startX":14,"startY":48,"endX":114,"endY":48,"sampleWidth":5,"edgeThreshold":15,"polarity":"rising","refine":"esf"}"""),
                    CancellationToken.None);
                sw.Stop();
                DisposeImage(res);

                runtimesMs.Add(sw.Elapsed.TotalMilliseconds);
                var found = res.Outputs["found"].Require<bool>("found");
                if (!found) { missCount++; continue; }

                var pt = res.Outputs["point"].Require<VisionPoint2D>("point");
                var err = Math.Abs(pt.X - cond.TrueX);
                errors.Add(err);
                runValues.Add(pt.X);
                uncertainties.Add(res.Outputs["uncertainty"].Require<double>("uncertainty"));
            }

            if (runValues.Count > 1)
                repeatSpreads.Add(runValues.Max() - runValues.Min());
        }

        Assert.Equal(0, missCount);
        Assert.True(errors.Average() < 0.35, $"Mean error {errors.Average():F4} px exceeded 0.35 px");
        Assert.True(errors.Max() < 0.80, $"Max error {errors.Max():F4} px exceeded 0.80 px");
        Assert.True(repeatSpreads.Max() < 0.05, $"Repeatability spread {repeatSpreads.Max():F4} px exceeded 0.05 px");
        Assert.All(uncertainties, u => Assert.True(u > 0 && u < 5.0));
        Assert.True(runtimesMs.Average() < 200.0);
    }

    private static Mat CreateStepImage(int width, int height, double edgeX, byte low, byte high)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(low));
        for (var x = 0; x < width; x++)
        {
            var val = low + (high - low) * 0.5 * (1.0 + JointEsfEdgeFitter.Erf((x - edgeX) / (Math.Sqrt(2.0) * 0.8)));
            for (var y = 0; y < height; y++)
                mat.Set(y, x, (byte)Math.Clamp(Math.Round(val), 0, 255));
        }
        return mat;
    }

    private static Mat CreateStripImage(int width, int height, double leftX, double rightX, byte bg, byte fg)
    {
        var mat = new Mat(height, width, MatType.CV_8UC1, Scalar.All(bg));
        for (var x = 0; x < width; x++)
        {
            var rise = 0.5 * (1.0 + JointEsfEdgeFitter.Erf((x - leftX) / (Math.Sqrt(2.0) * 0.8)));
            var fall = 0.5 * (1.0 - JointEsfEdgeFitter.Erf((x - rightX) / (Math.Sqrt(2.0) * 0.8)));
            var val = bg + (fg - bg) * Math.Min(rise, fall);
            for (var y = 0; y < height; y++)
                mat.Set(y, x, (byte)Math.Clamp(Math.Round(val), 0, 255));
        }
        return mat;
    }

    private static NodeDefinition Node(string type, string json)
        => new("test-node", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!);

    private static void DisposeImage(NodeExecutorResult result)
    {
        if (result.Outputs.TryGetValue("image", out var val) && val.Value is VisionImage img)
            img.Dispose();
    }
}
