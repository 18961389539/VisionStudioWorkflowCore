using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>docs/04 测量与公差 P1 的可复核验收：新增诊断端口/门限/预算必须真实生效。</summary>
public sealed class Doc04P1ContractTests
{
    private static async Task<NodeExecutorResult> Run(IVisionNodeExecutor executor,
        Dictionary<string, VisionValue> inputs, object? parameters = null, CancellationToken token = default)
        => await executor.ExecuteAsync(new NodeExecutionContext(inputs),
            new("test", executor.Type, null, null,
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters ?? new { }))),
            token);

    private static VisionContour Contour(VisionPoint2D[] points, bool closed = false)
        => new(0, points, -1, closed, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1));

    private static VisionPoint2D[] Arc(double radius, double startDeg, double endDeg, int count)
        => Enumerable.Range(0, count).Select(i =>
        {
            var angle = (startDeg + (endDeg - startDeg) * i / (count - 1)) * Math.PI / 180;
            return new VisionPoint2D(radius * Math.Cos(angle), radius * Math.Sin(angle));
        }).ToArray();

    [Fact]
    public async Task ProfileFilter_EmitsPhysicalResidualsAndRejectsReflectTruncation()
    {
        var points = Enumerable.Range(0, 40).Select(i => new VisionPoint2D(i, Math.Sin(i * 0.5))).ToArray();
        var physical = await Run(new ProfileFilterNode(),
            new() { ["contours"] = VisionValue.Contours([Contour(points)]) },
            new { sampleStep = 1, cutoffWavelength = 8, unit = "mm", calibrationScale = 0.1 });
        Assert.True(physical.Outputs["found"].Require<bool>("found"));
        Assert.Equal("mm", physical.Outputs["physicalUnit"].Require<string>("physicalUnit"));
        Assert.Equal(physical.Outputs["residualPeak"].Require<double>("residualPeak") * 0.1,
            physical.Outputs["residualPeakPhysical"].Require<double>("residualPeakPhysical"), 9);
        Assert.Equal(physical.Outputs["residualRms"].Require<double>("residualRms") * 0.1,
            physical.Outputs["residualRmsPhysical"].Require<double>("residualRmsPhysical"), 9);
        Assert.Equal(physical.Outputs["usableLength"].Require<double>("usableLength") * 0.1,
            physical.Outputs["usableLengthPhysical"].Require<double>("usableLengthPhysical"), 9);

        var rejected = await Run(new ProfileFilterNode(),
            new() { ["contours"] = VisionValue.Contours([Contour(Enumerable.Range(0, 8).Select(i => new VisionPoint2D(i, 0)).ToArray())]) },
            new { sampleStep = 1, cutoffWavelength = 40, reflectTruncationPolicy = "fail" });
        Assert.False(rejected.Outputs["found"].Require<bool>("found"));
        Assert.Equal("kernel-truncated-reflect", rejected.Summary["reason"]);
    }

    [Fact]
    public async Task Roughness_RzOnlyGateIsReportedEnabled()
    {
        var points = Enumerable.Range(0, 200).Select(i => new VisionPoint2D(i, i % 3 * 0.1)).ToArray();
        var result = await Run(new ProfileRoughnessNode(),
            new() { ["pointList"] = VisionValue.PointList(points) },
            new { sampleStep = 1, cutoffWavelength = 20, maxRz = 0.001 });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["gateEnabled"].Require<bool>("gateEnabled"));
        Assert.Equal("rz-not-ratable-or-exceeded", result.Outputs["reason"].Require<string>("reason"));
        Assert.True(result.Outputs.ContainsKey("samplesPerCutoff"));
        Assert.True(result.Outputs.ContainsKey("nyquistOk"));
        Assert.True(result.Outputs.ContainsKey("undersampledRisk"));
    }

    [Fact]
    public async Task ContourDistance_ConservativeUpperBoundBlocksNearLimit()
    {
        VisionPoint2D[] a = Enumerable.Range(0, 51).Select(i => new VisionPoint2D(i * 2, 0)).ToArray();
        VisionPoint2D[] b = Enumerable.Range(0, 51).Select(i => new VisionPoint2D(i * 2, 0.4)).ToArray();
        var result = await Run(new ContourDistanceNode(),
            new() { ["contours"] = VisionValue.Contours([Contour(a)]), ["referenceContours"] = VisionValue.Contours([Contour(b)]) },
            new { mode = "gap", direction = "aToB", sampleStep = 2, limit = 0.6 });
        Assert.False(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("dense-resample-required", result.Outputs["reason"].Require<string>("reason"));
        Assert.True(result.Outputs["denseResampleRequired"].Require<bool>("denseResampleRequired"));
        Assert.True(result.Outputs["conservativeDistance"].Require<double>("conservativeDistance")
            > result.Outputs["distance"].Require<double>("distance"));
        Assert.True(result.Outputs["segmentComparisons"].Require<long>("segmentComparisons") > 0);
    }

    [Fact]
    public async Task BestFitAlign_ResidualGateUsesTwoWayMetrics()
    {
        var reference = new[] { new VisionPoint2D(0, 0), new VisionPoint2D(50, 0), new VisionPoint2D(50, 40), new VisionPoint2D(0, 40) };
        var measured = reference.Select((p, i) => i == 2 ? new VisionPoint2D(51, 41) : p).ToArray();
        var result = await Run(new BestFitAlignNode(),
            new() { ["measured"] = VisionValue.PointList(measured), ["reference"] = VisionValue.PointList(reference) },
            new { maxRmsError = 1e-6, maxIterations = 20, autoInitialRotation = false });
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("residual-gate-exceeded", result.Summary["reason"]);
        Assert.True(result.Outputs["residualGateEnabled"].Require<bool>("residualGateEnabled"));
        Assert.True(result.Outputs.ContainsKey("reverseRmsError"));
        Assert.True(result.Outputs.ContainsKey("symmetricMaxError"));
        Assert.True(result.Outputs["nearestEvaluations"].Require<double>("nearestEvaluations") > 0);
    }

    [Fact]
    public async Task FixedRadiusAndEllipse_RespectCoverageAndEccentricityGates()
    {
        var arc = Arc(50, 0, 20, 20);
        var fixedRadius = await Run(new FixedRadiusCircleFitNode(),
            new() { ["points"] = VisionValue.PointList(arc) },
            new { radius = 50, minArcCoverageDeg = 60 });
        Assert.False(fixedRadius.Outputs["found"].Require<bool>("found"));
        Assert.False(fixedRadius.Outputs["arcCoverageOk"].Require<bool>("arcCoverageOk"));
        Assert.True(fixedRadius.Outputs.ContainsKey("centerUncertaintyPx"));

        var ellipse = Enumerable.Range(0, 72).Select(i =>
        {
            var angle = 2 * Math.PI * i / 72;
            return new VisionPoint2D(20 * Math.Cos(angle), 5 * Math.Sin(angle));
        }).ToArray();
        var ellipseResult = await Run(new FitEllipseNode(),
            new() { ["contours"] = VisionValue.Contours([Contour(ellipse, true)]) },
            new { maxEccentricity = 0.1 });
        Assert.False(ellipseResult.Outputs["found"].Require<bool>("found"));
        Assert.False(ellipseResult.Outputs["eccentricityPassed"].Require<bool>("eccentricityPassed"));
        Assert.True(ellipseResult.Outputs["eccentricity"].Require<double>("eccentricity") > 0.1);
    }

    [Fact]
    public async Task Concentricity_PropagatesFitUncertaintyIntoTheGate()
    {
        var result = await Run(new ConcentricityNode(),
            new()
            {
                ["circleA"] = VisionValue.Circle(new VisionCircle(0, 0, 10)),
                ["circleB"] = VisionValue.Circle(new VisionCircle(0.01, 0, 10)),
                ["qualityA"] = VisionValue.String("""{"fitError":0.5,"coverageDeg":180}"""),
                ["qualityB"] = VisionValue.String("""{"fitError":0.5,"coverageDeg":180}""")
            },
            new { maxCenterDistance = 100, maxCenterUncertainty = 0.001 });
        Assert.Equal("center-uncertainty-exceeded", result.Outputs["reason"].Require<string>("reason"));
        Assert.False(result.Outputs["uncertaintyOk"].Require<bool>("uncertaintyOk"));
        Assert.False(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.True(result.Outputs["centerUncertaintyPx"].Require<double>("centerUncertaintyPx") > 0);
        Assert.Contains("clockwise", result.Outputs["angleDirection"].Require<string>("angleDirection"));
    }

    [Fact]
    public async Task Runout_IndependentAngularGapGateRejectsAnUnsampledArc()
    {
        var samples = Enumerable.Range(0, 24)
            .Where(i => i < 18)
            .Select(i => { var a = i * 15 * Math.PI / 180; return new VisionPoint2D(100 + 10 * Math.Cos(a), 100 + 10 * Math.Sin(a)); })
            .ToArray();
        var result = await Run(new RunoutToleranceNode(),
            new() { ["samples"] = VisionValue.PointList(samples), ["datum"] = VisionValue.Pose(new VisionPose2D(0, 0, 0)) },
            new { mode = "radial", minCoverageDeg = 0, maxAngularGapDeg = 10 });
        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.False(result.Outputs["samplingPlanValid"].Require<bool>("samplingPlanValid"));
        Assert.Equal("insufficient-angular-coverage", result.Summary["reason"]);
    }

    [Fact]
    public async Task Datum_RejectsAnOriginExtrapolatedBeyondTheMeasuredSegment()
    {
        var result = await Run(new DatumFrameNode(),
            new()
            {
                ["primary"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(100, 0))),
                ["secondary"] = VisionValue.Point(new VisionPoint2D(500, 10))
            },
            new { datumName = "A", allowOriginExtrapolation = false });
        Assert.True(result.Outputs["outsideSupport"].Require<bool>("outsideSupport"));
        Assert.False(result.Outputs["datumValid"].Require<bool>("datumValid"));
        Assert.True(result.Outputs["projectionT"].Require<double>("projectionT") > 1);
        Assert.True(result.Outputs["originUncertainty"].Require<double>("originUncertainty") >= 0);
    }

    [Fact]
    public async Task LineSpacing_ReportsSpanCoverageAndSignedDistances()
    {
        var a = new VisionLine2D(new(0, 0), new(100, 0));
        var b = new VisionLine2D(new(0, 10), new(100, 10));
        var result = await Run(new LineSpacingNode(),
            new() { ["a"] = VisionValue.Line(a), ["b"] = VisionValue.Line(b) },
            new { minCoverageRatio = 0.5 });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["coveragePassed"].Require<bool>("coveragePassed"));
        Assert.Equal(1d, result.Outputs["spanCoverageRatio"].Require<double>("spanCoverageRatio"), 6);
        Assert.InRange(result.Outputs["maxGapPx"].Require<double>("maxGapPx"), 0, 100);
        Assert.Equal(0d, result.Outputs["signedSlope"].Require<double>("signedSlope"), 6);
        Assert.True(result.Outputs.ContainsKey("signedDistancesJson"));
    }

    [Fact]
    public async Task PointLineDistance_RejectsUncalibratedPixelsOutsideImageFrame()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new PointLineDistanceNode(),
            new() { ["point"] = VisionValue.Point(new(1, 1)), ["line"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))) },
            new { sourceFrame = "RobotBase", sourceUnit = "px", pixelUnitPolicy = "reject" }));
        Assert.Contains("pixelUnitPolicy", error.Message);

        var defaultPolicyError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new PointLineDistanceNode(),
            new() { ["point"] = VisionValue.Point(new(1, 1)), ["line"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))) },
            new { sourceFrame = "RobotBase" }));
        Assert.Contains("pixelUnitPolicy", defaultPolicyError.Message);

        var promotionError = await Assert.ThrowsAsync<InvalidOperationException>(() => Run(new PointLineDistanceNode(),
            new() { ["point"] = VisionValue.Point(new(1, 1)), ["line"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0))) },
            new { sourceFrame = "Workpiece", sourceUnit = "mm" }));
        Assert.Contains("physicalUnitRequiresProvenance", promotionError.Message);
    }

    [Fact]
    public async Task ColorDifference_DistinguishesMeasuredZeroDifference()
    {
        using var current = new Mat(16, 16, MatType.CV_8UC3, new Scalar(30, 20, 10));
        using var reference = current.Clone();
        var currentImage = VisionImage.Own(current.Clone());
        var referenceImage = VisionImage.Own(reference.Clone());
        try
        {
            var result = await Run(new ColorDifferenceNode(),
                new() { ["image"] = VisionValue.Image(currentImage), ["reference"] = VisionValue.Image(referenceImage) },
                new { referenceRegistered = true, metric = "CIE76", deltaEThreshold = 1 });
            Assert.True(result.Outputs["allZeroDifference"].Require<bool>("allZeroDifference"));
            Assert.Equal("zero", result.Outputs["differenceState"].Require<string>("differenceState"));
            Assert.True(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
            Assert.Equal("histogram-upper-bin-bound", result.Outputs["percentileDefinition"].Require<string>("percentileDefinition"));
        }
        finally { currentImage.Dispose(); referenceImage.Dispose(); }
    }

    [Fact]
    public async Task ColorDifference_DeclaredRegistrationWithoutEvidenceIsRejected()
    {
        // 两图 CoordinateFrame 空白时只剩 referenceRegistered + 手填残差：没有任何真实配准证据，
        // 不得按"已配准"放行。
        using var current = new Mat(16, 16, MatType.CV_8UC3, new Scalar(30, 20, 10));
        using var reference = new Mat(16, 16, MatType.CV_8UC3, new Scalar(40, 30, 20));
        var currentImage = VisionImage.Own(current.Clone());
        var referenceImage = VisionImage.Own(reference.Clone());
        ClearCoordinateFrame(currentImage);
        ClearCoordinateFrame(referenceImage);
        try
        {
            var result = await Run(new ColorDifferenceNode(),
                new() { ["image"] = VisionValue.Image(currentImage), ["reference"] = VisionValue.Image(referenceImage) },
                new { referenceRegistered = true, registrationResidualPx = 0, metric = "CIE76", deltaEThreshold = 1 });
            Assert.False(result.Outputs["found"].Require<bool>("found"));
            Assert.False(result.Outputs["alignmentValid"].Require<bool>("alignmentValid"));
            Assert.Equal("registration-evidence-required", result.Summary["reason"]);
            Assert.Equal("declared-registration", result.Summary["registrationEvidence"]);
        }
        finally { currentImage.Dispose(); referenceImage.Dispose(); }
    }

    [Fact]
    public async Task ColorDifference_RegistrationTransformIsAppliedAsRealEvidence()
    {
        // 参考图内容相对当前图右移 2px；真实单应 registrationTransform（x' = x - 2）把参考拉回当前帧。
        // 变换本身才是配准证据，且必须真正作用到参考图上（否则差异不为零）。
        using var current = new Mat(32, 32, MatType.CV_8UC3);
        using var reference = new Mat(32, 32, MatType.CV_8UC3);
        Cv2.Rectangle(current, new Rect(0, 0, 16, 32), new Scalar(200, 50, 30), -1);
        Cv2.Rectangle(current, new Rect(16, 0, 16, 32), new Scalar(40, 180, 60), -1);
        Cv2.Rectangle(reference, new Rect(0, 0, 18, 32), new Scalar(200, 50, 30), -1);
        Cv2.Rectangle(reference, new Rect(18, 0, 14, 32), new Scalar(40, 180, 60), -1);
        var transform = new VisionTransform2D("ref-cam", "cur-cam", "px",
            1, 0, -2, 0, 1, 0, 0, 0, 1, "px");
        var runs = new List<VisionRegionRun>();
        for (var row = 4; row <= 27; row++) runs.Add(new VisionRegionRun(row, 4, 27));   // 避开单应重采样的边界填充
        var inner = new VisionRegion(32, 32, [new VisionRegionComponent(runs)]);
        var currentImage = VisionImage.Own(current.Clone());
        var referenceImage = VisionImage.Own(reference.Clone());
        try
        {
            var result = await Run(new ColorDifferenceNode(),
                new()
                {
                    ["image"] = VisionValue.Image(currentImage), ["reference"] = VisionValue.Image(referenceImage),
                    ["registrationTransform"] = VisionValue.Transform(transform),
                    ["region"] = VisionValue.Region(inner)
                },
                new { referenceRegistered = true, metric = "CIE76", deltaEThreshold = 1 });
            Assert.True(result.Outputs["found"].Require<bool>("found"));
            Assert.Equal("transform-evidence", result.Summary["registrationEvidence"]);
            Assert.True(result.Outputs["allZeroDifference"].Require<bool>("allZeroDifference"),
                "the homography must actually warp the reference into the current frame");
        }
        finally { currentImage.Dispose(); referenceImage.Dispose(); }
    }

    /// <summary>清掉默认坐标帧，构造"坐标帧空白"的参考/当前图（工厂默认都是 CurrentImage）。</summary>
    private static void ClearCoordinateFrame(VisionImage image)
        => typeof(VisionImage).GetProperty(nameof(VisionImage.CoordinateFrame),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(image, "");

    [Fact]
    public async Task RoiTransform_ZeroCoverageInvalidatesThePose()
    {
        using var debug = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(0));
        var image = VisionImage.Own(debug.Clone());
        try
        {
            var result = await Run(new RoiTransformNode(),
                new() { ["debugImage"] = VisionValue.Image(image) },
                new { roi = new { type = "Rectangle", x = 200, y = 200, width = 10, height = 10 } });
            Assert.False(result.Outputs["poseValid"].Require<bool>("poseValid"));
            Assert.Equal("roi-outside-image", result.Outputs["poseValidityReason"].Require<string>("poseValidityReason"));
            Assert.Equal(0d, result.Outputs["imageCoverage"].Require<double>("imageCoverage"));
            Assert.Equal(0L, result.Outputs["roiPixelCount"].Require<long>("roiPixelCount"));
        }
        finally { image.Dispose(); }
    }

    [Fact]
    public async Task MetrologyResult_PropagatesUnknownQualityInsteadOfGeometryPass()
    {
        var results = new[]
        {
            new VisionMetrologyResult(0, "ellipse-1", "ellipse", true,
                Center: new VisionPoint2D(10, 20), Rectangle: new VisionRectangle2D(10, 20, 8, 4, 15),
                QualityStatus: "unknown", QualityKnown: false)
        };
        var result = await Run(new MetrologyResultNode(),
            new() { ["results"] = VisionValue.MetrologyResults(results) }, new { index = 0 });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("unknown", result.Outputs["qualityStatus"].Require<string>("qualityStatus"));
        Assert.False(result.Outputs["qualityKnown"].Require<bool>("qualityKnown"));
        using var manifest = JsonDocument.Parse(result.Outputs["resultsJson"].Require<string>("resultsJson"));
        Assert.Equal(1, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
        var selectedManifestItem = manifest.RootElement.GetProperty("results")[0];
        Assert.Equal("unknown", selectedManifestItem.GetProperty("qualityStatus").GetString());
        Assert.False(selectedManifestItem.GetProperty("qualityKnown").GetBoolean());
        Assert.Contains("quality-unknown", selectedManifestItem.GetProperty("failureReasons").EnumerateArray().Select(value => value.GetString()));
    }

    [Fact]
    public async Task RegionFeature_EmitsComponentValueUnitAndKind()
    {
        var region = new VisionRegion(16, 16, [new VisionRegionComponent([new VisionRegionRun(3, 3, 6)])]);
        var result = await Run(new JLVisionRegionFeatureNode(),
            new() { ["region"] = VisionValue.Region(region) }, new { feature = "area" });
        using var details = JsonDocument.Parse(result.Outputs["componentDetails"].Require<string>("componentDetails"));
        var area = details.RootElement.EnumerateArray().First(item => item.GetProperty("name").GetString() == "area");
        Assert.Equal("px²", area.GetProperty("unit").GetString());
        Assert.Equal("area", area.GetProperty("kind").GetString());
        Assert.True(result.Summary.ContainsKey("allComponentsFinite") || result.Outputs.ContainsKey("componentDetails"));
    }

    [Fact]
    public async Task Gear_InverseInvoluteReportsConvergenceAndDomain()
    {
        var result = await Run(new SpurGearNode(), new(), new { module = 1, teeth = 20, pressureAngleDeg = 20 });
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["inverseInvoluteConverged"].Require<bool>("inverseInvoluteConverged"));
        Assert.True(result.Outputs["pinAngleWithinDomain"].Require<bool>("pinAngleWithinDomain"));
        Assert.True(result.Outputs["inverseInvoluteResidual"].Require<double>("inverseInvoluteResidual") < 1e-9);
        Assert.True(result.Outputs["alphaPinDeg"].Require<double>("alphaPinDeg") > 20);
    }

    [Fact]
    public async Task ToleranceProfile_MarksSamplesOutsideTheNominalSegment()
    {
        var result = await Run(new ProfileToleranceNode(),
            new()
            {
                ["samples"] = VisionValue.PointList([new VisionPoint2D(5, 0), new VisionPoint2D(15, 0), new VisionPoint2D(20, 0)]),
                ["nominalLine"] = VisionValue.Line(new VisionLine2D(new(0, 0), new(10, 0)))
            },
            new { mode = "bilateral", tolerance = 1 });
        Assert.False(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("outside-nominal-extent", result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal(2L, result.Outputs["outsideNominalExtentCount"].Require<long>("outsideNominalExtentCount"));
        Assert.True(result.Outputs["sampleOrderValid"].Require<bool>("sampleOrderValid"));
    }

    [Fact]
    public async Task Measure1d_PublishesPartialValidityAndProfileContract()
    {
        using var image = new Mat(96, 96, MatType.CV_8UC1, Scalar.All(20));
        Cv2.Rectangle(image, new Rect(30, 0, 36, 96), Scalar.All(230), -1);
        var visionImage = VisionImage.Own(image.Clone());
        try
        {
            var result = await Run(new JLVisionMeasure1dNode(),
                new() { ["image"] = VisionValue.Image(visionImage) },
                new
                {
                    shape = "rectangle", method = "measurePos", row = 48, column = 48,
                    measureLength1 = 40, measureLength2 = 2, sigma = 1, threshold = 20
                });
            Assert.True(result.Outputs["found"].Require<bool>("found"));
            Assert.True(result.Outputs["validCount"].Require<long>("validCount") > 0);
            Assert.True(result.Outputs["measurementValid"].Require<bool>("measurementValid"));
            Assert.Equal("edge-position", result.Outputs["valueKind"].Require<string>("valueKind"));
            Assert.Equal("px", result.Outputs["profileUnit"].Require<string>("profileUnit"));
        }
        finally { visionImage.Dispose(); }
    }
}
