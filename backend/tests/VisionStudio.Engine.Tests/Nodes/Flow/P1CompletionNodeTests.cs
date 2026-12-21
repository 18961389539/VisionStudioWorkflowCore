using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// P1 补全批次契约：defect.cluster / defect.classify / image.fuse / calibration.conveyor / tolerance.profile。
/// </summary>
public sealed class P1CompletionNodeTests
{
    // ------------------------------------------------------------ defect.cluster

    [Fact]
    public async Task Cluster_JoinsNearbyBoxesAndKeepsTheMergedExtent()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections([
                Detection(0, 0, 0, 10, 10, 100),
                Detection(1, 12, 0, 10, 10, 100),   // 与第 1 个间隔 2px
                Detection(2, 200, 200, 10, 10, 100) // 孤立
            ])
        };
        var result = await Run(new DefectClusterNode(), "defect.cluster", inputs, """{"linkDistancePx":5}""");

        var merged = result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");
        Assert.Equal(2L, result.Outputs["count"].Require<long>("count"));
        Assert.Equal(1L, result.Outputs["mergedCount"].Require<long>("mergedCount"));
        Assert.Equal(2, merged.Count);
        var big = merged.OrderByDescending(d => d.Area).First();
        Assert.Equal(200d, big.Area, 6);
        Assert.Equal(0d, big.BoundingBox.X, 6);
        Assert.Equal(22d, big.BoundingBox.Width, 6);
    }

    [Fact]
    public async Task Cluster_WithZeroDistanceOnlyMergesOverlapsAndRejectsOversizedInput()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections([
                Detection(0, 0, 0, 10, 10, 100),
                Detection(1, 12, 0, 10, 10, 100)
            ])
        };
        var separate = await Run(new DefectClusterNode(), "defect.cluster", inputs, """{"linkDistancePx":0}""");
        Assert.Equal(2L, separate.Outputs["count"].Require<long>("count"));

        var tooMany = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new DefectClusterNode(), "defect.cluster", inputs, """{"maxDetections":1}"""));
        Assert.Contains("maxDetections", tooMany.Message);
    }

    // ------------------------------------------------------------ defect.classify

    [Fact]
    public async Task Classify_GradesByRuleOrderAndCountsNg()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections([
                Detection(0, 0, 0, 300, 10, 3000, circularity: 0.2),  // 长宽比 30 → 划痕
                Detection(1, 0, 0, 10, 10, 100, circularity: 0.9),    // 圆形小点 → 凹坑
                Detection(2, 0, 0, 100, 100, 6000, circularity: 0.5), // 大面积 → 脏污
                Detection(3, 0, 0, 20, 10, 60, circularity: 0.35)     // 不匹配任何规则
            ])
        };
        var result = await Run(new DefectClassifyNode(), "defect.classify", inputs, "{}");
        var graded = result.Outputs["detections"].Require<IReadOnlyList<VisionDetection>>("detections");

        Assert.Equal(1, graded[0].ClassId);
        Assert.Equal(2, graded[1].ClassId);
        Assert.Equal(3, graded[2].ClassId);
        Assert.Equal(0, graded[3].ClassId);
        Assert.Equal(1L, result.Outputs["unclassifiedCount"].Require<long>("unclassifiedCount"));
        Assert.Equal(4L, result.Outputs["ngCount"].Require<long>("ngCount"));
        Assert.False(result.Outputs["ok"].Require<bool>("ok"));
        Assert.Contains("\"name\":\"scratch\"", result.Outputs["classCountsJson"].Require<string>("classCountsJson"));
    }

    [Fact]
    public async Task Classify_CanIgnoreUnclassifiedAndValidatesRules()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections([
                Detection(0, 0, 0, 300, 10, 3000, circularity: 0.2),
                Detection(1, 0, 0, 20, 10, 60, circularity: 0.35)
            ])
        };
        var relaxed = await Run(new DefectClassifyNode(), "defect.classify", inputs,
            """{"rejectUnclassified":false}""");
        Assert.Equal(1L, relaxed.Outputs["ngCount"].Require<long>("ngCount"));

        var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new DefectClassifyNode(), "defect.classify", inputs,
                """{"rulesJson":"[{\"name\":\"a\"},{\"name\":\"a\"}]"}"""));
        Assert.Contains("duplicated", duplicate.Message);

        var inverted = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new DefectClassifyNode(), "defect.classify", inputs,
                """{"rulesJson":"[{\"name\":\"a\",\"minArea\":100,\"maxArea\":10}]"}"""));
        Assert.Contains("minArea > maxArea", inverted.Message);
    }

    // ------------------------------------------------------------ image.fuse

    [Fact]
    public async Task Fuse_ComputesMeanMinMaxAndMedian()
    {
        using var first = Constant(120, 100);
        using var second = Constant(120, 200);
        var mean = await Run(new ImageFuseNode(), "image.fuse",
            Inputs(("image1", first), ("image2", second)), """{"mode":"mean"}""");
        using var meanImage = Result(mean);
        Assert.Equal(150, meanImage.Mat.At<byte>(0, 0));
        Assert.Equal(2L, mean.Outputs["inputCount"].Require<long>("inputCount"));

        var minimum = await Run(new ImageFuseNode(), "image.fuse",
            Inputs(("image1", first), ("image2", second)), """{"mode":"min"}""");
        using var minImage = Result(minimum);
        Assert.Equal(100, minImage.Mat.At<byte>(0, 0));

        var maximum = await Run(new ImageFuseNode(), "image.fuse",
            Inputs(("image1", first), ("image2", second)), """{"mode":"max"}""");
        using var maxImage = Result(maximum);
        Assert.Equal(200, maxImage.Mat.At<byte>(0, 0));
    }

    [Theory]
    [InlineData(1e100)]
    [InlineData(1e-200)]
    [InlineData(1e308)]
    public async Task Fuse_MeanPreservesDoubleRange(double value)
    {
        using var first = VisionImage.Own(new Mat(8, 8, MatType.CV_64FC1, Scalar.All(value)));
        using var second = VisionImage.Own(new Mat(8, 8, MatType.CV_64FC1, Scalar.All(value)));
        var result = await Run(new ImageFuseNode(), "image.fuse", ImagePorts(first, second), """{"mode":"mean"}""");
        using var image = Result(result);
        Assert.InRange(image.Mat.At<double>(0, 0) / value, 1 - 1e-14, 1 + 1e-14);
    }

    [Fact]
    public async Task Fuse_MeanPreservesThirtyTwoBitIntegerPrecision()
    {
        using var first = VisionImage.Own(new Mat(8, 8, MatType.CV_32SC1, Scalar.All(2_000_000_000)));
        using var second = VisionImage.Own(new Mat(8, 8, MatType.CV_32SC1, Scalar.All(2_000_000_064)));
        var result = await Run(new ImageFuseNode(), "image.fuse", ImagePorts(first, second), """{"mode":"mean"}""");
        using var image = Result(result);
        Assert.Equal(2_000_000_032, image.Mat.At<int>(0, 0));
    }

    [Fact]
    public async Task Fuse_MeanAvoidsFloatAccumulationOverflow()
    {
        using var first = VisionImage.Own(new Mat(8, 8, MatType.CV_32FC1, Scalar.All(3e38)));
        using var second = VisionImage.Own(new Mat(8, 8, MatType.CV_32FC1, Scalar.All(3e38)));
        var result = await Run(new ImageFuseNode(), "image.fuse", ImagePorts(first, second), """{"mode":"mean"}""");
        using var image = Result(result);
        Assert.Equal(first.Mat.At<float>(0, 0), image.Mat.At<float>(0, 0));
    }

    [Theory]
    [InlineData("""{"sourceMode":"frameSet","mode":"mean"}""", "legacy", "unchecked")]
    [InlineData("""{"sourceMode":"frameSet","mode":"mean","alignmentPolicy":"prealigned","referenceGrid":"grid-12"}""", "prealigned", "operatorConfirmed")]
    public async Task Fuse_ReportsCamerasAndAlignmentForASynchronizedFrameSet(string parameters, string policy, string status)
    {
        using var frameSet = SynchronizedFrameSet();

        var mean = await Run(new ImageFuseNode(), "image.fuse",
            new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(frameSet) }, parameters);
        using var meanImage = Result(mean);
        Assert.Equal(160, meanImage.Mat.At<byte>(0, 0));
        Assert.Equal(2L, mean.Outputs["inputCount"].Require<long>("inputCount"));
        Assert.Equal(new[] { "cam-a", "CAM-Z" }, Assert.IsType<string[]>(mean.Summary["cameraIds"]));
        Assert.Equal(policy, mean.Summary["alignmentPolicy"]);
        Assert.Equal(status, mean.Summary["alignmentStatus"]);
        using var diagnostics = JsonDocument.Parse(mean.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(new[] { "cam-a", "CAM-Z" }, DiagnosticStrings(diagnostics, "cameraIds"));
        Assert.Equal(new[] { "cam-a", "CAM-Z" }, DiagnosticStrings(diagnostics, "inputSources"));
        Assert.Equal(new[] { "CurrentImage", "CurrentImage" }, DiagnosticStrings(diagnostics, "inputCoordinateFrames"));
        Assert.Equal(status, diagnostics.RootElement.GetProperty("alignmentStatus").GetString());
    }

    [Fact]
    public async Task Fuse_RequiresSpatialAlignmentEvenWhenTheCamerasAreSynchronized()
    {
        using var frameSet = SynchronizedFrameSet();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse",
                new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(frameSet) },
                """{"sourceMode":"frameSet","alignmentPolicy":"sameFrame"}"""));

        Assert.Contains("sameFrame", error.Message);
        Assert.Contains("cam-a", error.Message);
        Assert.Contains("CAM-Z", error.Message);
        Assert.Contains("CurrentImage", error.Message);
    }

    [Fact]
    public async Task Fuse_RejectsFrameSetMemberCountAndTotalPixelBudgetBeforeCloning()
    {
        using var frameSet = new VisionFrameSet("sync-3", "host", 12, true,
            new Dictionary<string, IVisionImage>
            {
                ["cam-a"] = VisionImage.Own(Constant(64, 120)),
                ["cam-b"] = VisionImage.Own(Constant(64, 130)),
                ["cam-c"] = VisionImage.Own(Constant(64, 140))
            },
            new Dictionary<string, VisionFrameSetFrameInfo>());

        var members = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse",
                new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(frameSet) },
                """{"sourceMode":"frameSet","maxFrameSetMembers":2}"""));
        Assert.Contains("frameSetMembersExceeded", members.Message);

        using var two = SynchronizedFrameSet();
        var pixels = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse",
                new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(two) },
                """{"sourceMode":"frameSet","maxTotalPixels":1000}"""));
        Assert.Contains("pixelBudgetExceeded", pixels.Message);
    }

    [Fact]
    public async Task Fuse_RejectsAnImagePortAlongsideAFrameSet()
    {
        using var frameSet = SynchronizedFrameSet();
        using var extra = VisionImage.Own(Constant(64, 120));
        var both = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse",
                new Dictionary<string, VisionValue>
                {
                    ["frameSet"] = VisionValue.FrameSet(frameSet),
                    ["image1"] = VisionValue.Image(extra)
                },
                """{"sourceMode":"frameSet","mode":"mean"}"""));
        Assert.Contains("ignores image1", both.Message);
    }

    [Theory]
    [InlineData("image:camera-a:source", "image:camera-b:source")]
    [InlineData("CurrentImage", "CurrentImage")]
    [InlineData("ReferenceImage", "ReferenceImage")]
    public async Task Fuse_RequiresTheSameKnownFrameOnIndividualImagePorts(string firstFrame, string secondFrame)
    {
        using var first = FramedImage(120, firstFrame);
        using var second = FramedImage(200, secondFrame);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse", ImagePorts(first, second), """{"alignmentPolicy":"sameFrame"}"""));

        Assert.Contains("sameFrame", error.Message);
        Assert.Contains("image1", error.Message);
        Assert.Contains("image2", error.Message);
        Assert.Contains(firstFrame, error.Message);
        Assert.Contains(secondFrame, error.Message);
    }

    [Fact]
    public async Task Fuse_AcceptsAnAffineWarpOntoTheReferenceFrameThroughTheDispatcher()
    {
        using var registry = new VisionNodeRegistry();
        registry.Register(BuiltInNodeCatalog.Require("image.warpAffine"), new ImageWarpAffineNode(), "builtin");
        registry.Register(BuiltInNodeCatalog.Require("image.fuse"), new ImageFuseNode(), "builtin");
        var dispatcher = new VisionNodeDispatcher(registry);
        using var reference = FramedImage(120, "image:reference:source");
        using var candidate = FramedImage(200, "image:camera-b:source");
        var warp = await dispatcher.ExecuteAsync(new NodeDefinition("warp", "image.warpAffine", null, null, null),
            new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(candidate),
                ["transform"] = VisionValue.Transform(new VisionTransform2D(
                    candidate.CoordinateFrame, reference.CoordinateFrame, "px", 1, 0, 2, 0, 1, 1, 0, 0, 1))
            }, null, CancellationToken.None);
        using var warped = Result(warp);
        Assert.Equal(reference.CoordinateFrame, warped.CoordinateFrame);

        var fuse = await dispatcher.ExecuteAsync(Definition("image.fuse", """{"alignmentPolicy":"sameFrame"}"""),
            ImagePorts(reference, warped), null, CancellationToken.None);
        using var fused = Result(fuse);
        Assert.Equal(160, fused.Mat.At<byte>(10, 10));
        Assert.Equal("sameFrame", fuse.Summary["alignmentPolicy"]);
        Assert.Equal("frameVerified", fuse.Summary["alignmentStatus"]);
        using var diagnostics = JsonDocument.Parse(fuse.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(new[] { "image1", "image2" }, DiagnosticStrings(diagnostics, "inputSources"));
        Assert.Equal(new[] { reference.CoordinateFrame, reference.CoordinateFrame }, DiagnosticStrings(diagnostics, "inputCoordinateFrames"));
    }

    [Fact]
    public async Task Fuse_MedianRejectsASpeckPresentInOneFrameOnly()
    {
        using var clean1 = Constant(64, 100);
        using var clean2 = Constant(64, 100);
        using var specked = Constant(64, 100);
        specked.Set(10, 10, (byte)255); // 只有这一帧有亮点
        var median = await Run(new ImageFuseNode(), "image.fuse",
            Inputs(("image1", clean1), ("image2", specked), ("image3", clean2)), """{"mode":"median"}""");
        using var medianImage = Result(median);
        Assert.Equal(100, medianImage.Mat.At<byte>(10, 10));
    }

    [Fact]
    public async Task Fuse_MedianEvenCountUsesIntegerAverageOfMiddlePair()
    {
        using var low = Constant(16, 100);
        using var high = Constant(16, 101);
        var median = await Run(new ImageFuseNode(), "image.fuse",
            Inputs(("image1", low), ("image2", high)), """{"mode":"median"}""");
        using var medianImage = Result(median);
        Assert.Equal(100, medianImage.Mat.At<byte>(5, 5));
    }

    [Fact]
    public async Task Fuse_RejectsMismatchedStacksAndMedianOnSixteenBit()
    {
        using var small = Constant(64, 100);
        using var large = Constant(128, 100);
        var size = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse", Inputs(("image1", small), ("image2", large)), "{}"));
        Assert.Contains("same size", size.Message);

        var single = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse", Inputs(("image1", small)), "{}"));
        Assert.Contains("at least two", single.Message);

        using var wide1 = new Mat(8, 8, MatType.CV_16UC1, Scalar.All(1000));
        using var wide2 = new Mat(8, 8, MatType.CV_16UC1, Scalar.All(2000));
        var depth = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse", Inputs(("image1", wide1), ("image2", wide2)),
                """{"mode":"median"}"""));
        Assert.Contains("8-bit", depth.Message);
    }

    [Fact]
    public async Task Fuse_SupportsWeightedDiffOverflowMaskAutoConvertAndTimestampCheck()
    {
        using var a = Constant(16, 200);
        using var b = Constant(16, 100);
        using var maskMat = new Mat(16, 16, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Rectangle(maskMat, new Rect(0, 0, 8, 8), Scalar.All(255), -1);

        // Weighted with unnormalized weights causing overflow & mask zeroing outside ROI
        var weighted = await Run(new ImageFuseNode(), "image.fuse",
            Inputs(("image1", a), ("image2", b), ("mask", maskMat)),
            """{"mode":"weighted","weightsJson":"[1.0, 1.0]","normalizeWeights":false}""");
        using var wImg = Result(weighted);
        Assert.Equal(255, wImg.Mat.At<byte>(2, 2)); // 200+100=300 saturated to 255
        Assert.Equal(0, wImg.Mat.At<byte>(12, 12)); // masked out
        Assert.Equal(256L, weighted.Outputs["overflowPixelCount"].Require<long>("overflowPixelCount"));
        Assert.Equal(1.0, weighted.Outputs["clippedRatio"].Require<double>("clippedRatio"), 6);
        Assert.Equal("[1,1]", weighted.Outputs["weightsJson"].Require<string>("weightsJson"));
        Assert.True(weighted.Outputs.ContainsKey("validMask"));

        // Diff mode (abs)
        var diff = await Run(new ImageFuseNode(), "image.fuse",
            Inputs(("image1", b), ("image2", a)), """{"mode":"diff","diffMode":"abs"}""");
        using var dImg = Result(diff);
        Assert.Equal(100, dImg.Mat.At<byte>(0, 0));

        // AutoConvert mixed 8U 1ch + 16U 3ch
        using var g8 = new Mat(8, 8, MatType.CV_8UC1, Scalar.All(255));
        using var c16 = new Mat(8, 8, MatType.CV_16UC3, Scalar.All(65535));
        var auto = await Run(new ImageFuseNode(), "image.fuse",
            Inputs(("image1", g8), ("image2", c16)), """{"mode":"mean","depthColorPolicy":"autoConvert"}""");
        using var autoImg = Result(auto);
        Assert.Equal(MatType.CV_16U, autoImg.Mat.Depth());
        Assert.Equal(3, autoImg.Mat.Channels());
        Assert.Equal(65535, autoImg.Mat.At<Vec3w>(0, 0).Item0);

        // Timestamp skew check on FrameSet
        using var badSync = new VisionFrameSet("sync-bad", "host", 2500, false,
            new Dictionary<string, IVisionImage>
            {
                ["cam-a"] = VisionImage.Own(Constant(16, 120)),
                ["cam-b"] = VisionImage.Own(Constant(16, 140))
            },
            new Dictionary<string, VisionFrameSetFrameInfo>());
        var skewErr = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ImageFuseNode(), "image.fuse",
                new Dictionary<string, VisionValue> { ["frameSet"] = VisionValue.FrameSet(badSync) },
                """{"sourceMode":"frameSet","timestampPolicy":"fail","maxTimestampSkewUs":1000}"""));
        Assert.Contains("timestampSkewExceeded", skewErr.Message);
    }

    // ------------------------------------------------------------ calibration.conveyor

    [Fact]
    public async Task Conveyor_ConvertsCountsAndCompensatesTriggerDelay()
    {
        var inputs = new Dictionary<string, VisionValue> { ["encoder"] = VisionValue.Double(2500) };
        var add = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", inputs,
            """{"countsPerUnit":1000,"lineSpeedUnitPerSec":100,"triggerDelayMs":50,"lineDirection":"forward","speedDirection":"forward","motionState":"steady"}""");
        Assert.Equal(2.5d, add.Outputs["position"].Require<double>("position"), 9);
        Assert.Equal(5d, add.Outputs["triggerOffset"].Require<double>("triggerOffset"), 9);
        Assert.Equal(7.5d, add.Outputs["compensatedPosition"].Require<double>("compensatedPosition"), 9);
        Assert.Equal("mm", add.Outputs["unit"].Require<string>("unit"));

        var subtract = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", inputs,
            """{"countsPerUnit":1000,"lineSpeedUnitPerSec":100,"triggerDelayMs":50,"compensationSign":"subtract","lineDirection":"reverse","speedDirection":"reverse","motionState":"steady"}""");
        Assert.Equal(-2.5d, subtract.Outputs["compensatedPosition"].Require<double>("compensatedPosition"), 9);
    }

    [Fact]
    public async Task Conveyor_RejectsZeroScale()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ConveyorCalibrationNode(), "calibration.conveyor",
                new Dictionary<string, VisionValue> { ["encoder"] = VisionValue.Double(10) },
                """{"countsPerUnit":0}"""));
        Assert.Contains("countsPerUnit", error.Message);
    }

    [Fact]
    public async Task Conveyor_RejectsNonFiniteCompensatedPosition()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ConveyorCalibrationNode(), "calibration.conveyor",
                new Dictionary<string, VisionValue> { ["encoder"] = VisionValue.Double(10) },
                """{"countsPerUnit":1e-310,"lineSpeedUnitPerSec":1e6,"triggerDelayMs":60000,"lineDirection":"forward","speedDirection":"forward","motionState":"steady"}"""));
        Assert.Contains("nonFiniteTarget", error.Message);
    }

    // ------------------------------------------------------------ calibration.conveyor · 可靠性回放

    [Fact]
    public async Task Conveyor_TimelineAlignsLatchTriggerAndCompensationAndReportsSampleAge()
    {
        // 锁存 10:00:00.000，触发 10:00:00.020，延迟 50ms → 补偿 10:00:00.070。
        // encoderAge=20ms，sampleAge=70ms（抓取那一刻样本已经 70ms 旧）。
        var inputs = new Dictionary<string, VisionValue>
        {
            ["encoder"] = VisionValue.Double(2500),
            ["encoderLatchedAt"] = VisionValue.String("2026-12-17T10:00:00.000Z"),
            ["triggeredAt"] = VisionValue.String("2026-12-17T10:00:00.020Z")
        };
        var result = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", inputs,
            """{"countsPerUnit":1000,"lineSpeedUnitPerSec":100,"triggerDelayMs":50,"lineDirection":"forward","speedDirection":"forward","motionState":"steady"}""");

        Assert.Equal(20d, result.Outputs["encoderAgeMs"].Require<double>("encoderAgeMs"), 6);
        Assert.Equal(70d, result.Outputs["sampleAgeMs"].Require<double>("sampleAgeMs"), 6);
        var compensatedAt = DateTimeOffset.Parse(result.Outputs["compensatedAt"].Require<string>("compensatedAt"));
        Assert.Equal(DateTimeOffset.Parse("2026-12-17T10:00:00.070Z"), compensatedAt);
        using var timeline = JsonDocument.Parse(result.Outputs["timelineJson"].Require<string>("timelineJson"));
        Assert.Equal(DateTimeOffset.Parse("2026-12-17T10:00:00.000Z"),
            DateTimeOffset.Parse(timeline.RootElement.GetProperty("latchedAt").GetString()!));
        Assert.Equal(compensatedAt, DateTimeOffset.Parse(timeline.RootElement.GetProperty("compensatedAt").GetString()!));
        Assert.Equal(70d, timeline.RootElement.GetProperty("sampleAgeMs").GetDouble(), 6);
    }

    [Fact]
    public async Task Conveyor_MaxSampleAgeBlocksTargetWhenSampleTooOldAtCompensation()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["encoderLatchedAt"] = VisionValue.String("2026-12-17T10:00:00.000Z"),
            ["triggeredAt"] = VisionValue.String("2026-12-17T10:00:00.020Z")
        };
        var blocked = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", inputs,
            """{"lineDirection":"forward","speedDirection":"forward","motionState":"steady","triggerDelayMs":50,"maxSampleAgeMs":50}""");
        Assert.False(blocked.Outputs["targetAllowed"].Require<bool>("targetAllowed"));
        Assert.Contains("sample age", blocked.Outputs["reason"].Require<string>("reason"));
        Assert.False(blocked.Outputs.ContainsKey("compensatedPosition"));

        var allowed = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", inputs,
            """{"lineDirection":"forward","speedDirection":"forward","motionState":"steady","triggerDelayMs":50,"maxSampleAgeMs":100}""");
        Assert.True(allowed.Outputs["targetAllowed"].Require<bool>("targetAllowed"));
    }

    [Fact]
    public async Task Conveyor_StrictPolicyStillFailsOnSampleIdRollback()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["encoderSampleId"] = VisionValue.Integer(10),
            ["previousEncoderSampleId"] = VisionValue.Integer(11)
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ConveyorCalibrationNode(), "calibration.conveyor", inputs,
                """{"lineDirection":"forward","speedDirection":"forward","motionState":"steady"}"""));
        Assert.Contains("re-latch", error.Message);
    }

    [Fact]
    public async Task Conveyor_WrapPolicyDistinguishesRolloverFromDeviceReset()
    {
        var safe = """{"lineDirection":"forward","speedDirection":"forward","motionState":"steady","counterPolicy":"wrap","counterModulus":100,"wrapGuard":5}""";
        // 正常回绕：previous=98 接近量程 100（>=100-5），current=2 落在低端（<=5）→ wrap，放行，delta=100-(98-2)=4。
        var wrapInputs = new Dictionary<string, VisionValue>
        {
            ["encoderSampleId"] = VisionValue.Integer(2),
            ["previousEncoderSampleId"] = VisionValue.Integer(98)
        };
        var wrap = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", wrapInputs, safe);
        Assert.Equal("wrap", wrap.Outputs["counterEvent"].Require<string>("counterEvent"));
        Assert.Equal(4L, wrap.Outputs["sampleDelta"].Require<long>("sampleDelta"));
        Assert.True(wrap.Outputs["targetAllowed"].Require<bool>("targetAllowed"));

        // 设备重置：previous=50 不在量程高端、current=3，不符合回绕形态 → reset，阻断。
        var resetInputs = new Dictionary<string, VisionValue>
        {
            ["encoderSampleId"] = VisionValue.Integer(3),
            ["previousEncoderSampleId"] = VisionValue.Integer(50)
        };
        var reset = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", resetInputs, safe);
        Assert.Equal("reset", reset.Outputs["counterEvent"].Require<string>("counterEvent"));
        Assert.False(reset.Outputs["targetAllowed"].Require<bool>("targetAllowed"));
        Assert.Contains("reset", reset.Outputs["reason"].Require<string>("reason"));
        Assert.False(reset.Outputs.ContainsKey("compensatedPosition"));

        // 迟到样本：id 未前进 → stale，阻断。
        var staleInputs = new Dictionary<string, VisionValue>
        {
            ["encoderSampleId"] = VisionValue.Integer(50),
            ["previousEncoderSampleId"] = VisionValue.Integer(50)
        };
        var stale = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", staleInputs, safe);
        Assert.Equal("stale", stale.Outputs["counterEvent"].Require<string>("counterEvent"));
        Assert.False(stale.Outputs["targetAllowed"].Require<bool>("targetAllowed"));
    }

    [Fact]
    public async Task Conveyor_IgnorePolicyReportsCounterEventButNeverBlocks()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["encoderSampleId"] = VisionValue.Integer(3),
            ["previousEncoderSampleId"] = VisionValue.Integer(50)
        };
        var result = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", inputs,
            """{"lineDirection":"forward","speedDirection":"forward","motionState":"steady","counterPolicy":"ignore"}""");
        Assert.Equal("reset", result.Outputs["counterEvent"].Require<string>("counterEvent"));
        Assert.True(result.Outputs["targetAllowed"].Require<bool>("targetAllowed"));
    }

    [Fact]
    public async Task Conveyor_OffsetBracketAndSpeedChangeGate()
    {
        var baseParams = """{"lineDirection":"forward","speedDirection":"forward","motionState":"steady","lineSpeedUnitPerSec":100,"triggerDelayMs":100,"speedToleranceRatio":0.1}""";
        // 无目标速度：恒速推算，offsetBasis=constant-speed-estimate，不确定度 0。
        var constant = await Run(new ConveyorCalibrationNode(), "calibration.conveyor",
            new Dictionary<string, VisionValue>(), baseParams);
        Assert.Equal("constant-speed-estimate", constant.Outputs["offsetBasis"].Require<string>("offsetBasis"));
        Assert.Equal(0d, constant.Outputs["offsetUncertainty"].Require<double>("offsetUncertainty"), 6);

        // 目标速度 110（+10% 等于容差）：区间 [10, 11]，不确定度 1，判定稳定，放行。
        var stableInputs = new Dictionary<string, VisionValue> { ["lineSpeedAtTarget"] = VisionValue.Double(110) };
        var stable = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", stableInputs, baseParams);
        Assert.Equal("speed-bracketed", stable.Outputs["offsetBasis"].Require<string>("offsetBasis"));
        Assert.Equal(1d, stable.Outputs["offsetUncertainty"].Require<double>("offsetUncertainty"), 6);
        Assert.True(stable.Outputs["speedStable"].Require<bool>("speedStable"));
        Assert.True(stable.Outputs["targetAllowed"].Require<bool>("targetAllowed"));

        // 目标速度 140（+40% 超过容差）：速度突变，阻断目标，绝不把推算当实测。
        var jumpInputs = new Dictionary<string, VisionValue> { ["lineSpeedAtTarget"] = VisionValue.Double(140) };
        var jump = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", jumpInputs, baseParams);
        Assert.Equal("speed-change-unstable", jump.Outputs["offsetBasis"].Require<string>("offsetBasis"));
        Assert.False(jump.Outputs["speedStable"].Require<bool>("speedStable"));
        Assert.False(jump.Outputs["targetAllowed"].Require<bool>("targetAllowed"));
        Assert.Contains("speed changed", jump.Outputs["reason"].Require<string>("reason"));
        Assert.False(jump.Outputs.ContainsKey("compensatedPosition"));
    }

    [Theory]
    [InlineData("forward", "add", "steady", 100, true)]      // 正转 + 稳态 → 放行
    [InlineData("reverse", "subtract", "steady", 100, true)] // 反转 + 相减 → 放行
    [InlineData("forward", "subtract", "steady", 100, false)] // 符号与方向冲突 → 阻断
    [InlineData("forward", "add", "stopped", 0, true)]        // 零速停止 → 放行（offset=0）
    [InlineData("reverse", "subtract", "reversing", 100, false)] // 换向中 → 阻断
    [InlineData("unconfirmed", "add", "steady", 100, false)] // 方向未确认 → 阻断
    public async Task Conveyor_ReplayMotionConditionsGateTargetAllowed(
        string direction, string sign, string motion, double speed, bool allowed)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["encoder"] = VisionValue.Double(1000),
            ["speedDirection"] = VisionValue.String(direction == "unconfirmed" ? "forward" : direction)
        };
        var pars = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["countsPerUnit"] = 1000, ["lineSpeedUnitPerSec"] = speed, ["triggerDelayMs"] = 50,
            ["compensationSign"] = sign, ["lineDirection"] = direction, ["motionState"] = motion
        });
        var result = await Run(new ConveyorCalibrationNode(), "calibration.conveyor", inputs, pars);
        Assert.Equal(allowed, result.Outputs["targetAllowed"].Require<bool>("targetAllowed"));
        Assert.Equal(allowed, result.Outputs.ContainsKey("compensatedPosition"));
    }

    // ------------------------------------------------------------ tolerance.profile

    [Fact]
    public async Task Profile_BilateralReportsTheFullBandWidth()
    {
        var samples = new List<VisionPoint2D>();
        for (var index = 0; index < 11; index++)
            samples.Add(new VisionPoint2D(10 * index, 100 + (index % 2 == 0 ? 2 : -2)));

        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList(samples),
            ["nominalLine"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 100), new VisionPoint2D(100, 100)))
        };
        var result = await Run(new ProfileToleranceNode(), "tolerance.profile", inputs,
            """{"tolerance":5}""");

        Assert.Equal(4d, result.Outputs["profile"].Require<double>("profile"), 6);
        Assert.Equal(2d, result.Outputs["maxDeviation"].Require<double>("maxDeviation"), 6);
        Assert.Equal(-2d, result.Outputs["minDeviation"].Require<double>("minDeviation"), 6);
        Assert.Equal(2d, result.Outputs["rmsDeviation"].Require<double>("rmsDeviation"), 6);
        Assert.True(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal(0L, result.Outputs["crossedSampleCount"].Require<long>("crossedSampleCount"));
    }

    [Fact]
    public async Task Profile_PhysicalUnitLabelWithoutCalibrationCannotGate()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList([new VisionPoint2D(0, 0), new VisionPoint2D(10, 0), new VisionPoint2D(20, 0)]),
            ["nominalLine"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(20, 0)))
        };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ProfileToleranceNode(), "tolerance.profile", inputs, """{"tolerance":0.1,"unit":"mm"}"""));
        Assert.Contains("unit-not-calibrated", error.Message);

        var measurementOnly = await Run(new ProfileToleranceNode(), "tolerance.profile", inputs,
            """{"tolerance":0,"unit":"mm","measurementOnly":true}""");
        Assert.True(measurementOnly.Outputs["found"].Require<bool>("found"));
    }

    [Fact]
    public async Task Profile_MeasurementOnlyNeverPublishesAPass()
    {
        // measurementOnly=true 是"只报告不判定"：即使 tolerance>0 且样本合格，也不得输出 pass。
        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList([new VisionPoint2D(0, 0), new VisionPoint2D(10, 0), new VisionPoint2D(20, 0)]),
            ["nominalLine"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(20, 0)))
        };
        var result = await Run(new ProfileToleranceNode(), "tolerance.profile", inputs,
            """{"tolerance":5,"measurementOnly":true}""");
        Assert.False(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("not-evaluated", result.Outputs["evaluationState"].Require<string>("evaluationState"));
        Assert.Equal("measurement-only", result.Outputs["reason"].Require<string>("reason"));
    }

    [Fact]
    public async Task Profile_CalibrationTransformIsRealCalibrationEvidence()
    {
        // mm 判定必须接真实 px→mm 标定变换（来源/尺度/坐标系）；标定来源不再是 unit 标签的同义词。
        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList([new VisionPoint2D(0, 0), new VisionPoint2D(10, 0), new VisionPoint2D(20, 0)]),
            ["nominalLine"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(20, 0))),
            ["calibration"] = VisionValue.Transform(new VisionTransform2D("camera-px", "part-mm", "mm",
                0.1, 0, 0, 0, 0.1, 0, 0, 0, 1, "px"))
        };
        var result = await Run(new ProfileToleranceNode(), "tolerance.profile", inputs,
            """{"tolerance":0.5,"unit":"mm"}""");
        Assert.True(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.Equal("ok", result.Outputs["reason"].Require<string>("reason"));
        Assert.Equal("transform:camera-px->part-mm", result.Outputs["calibrationSource"].Require<string>("calibrationSource"));

        // 标定目标单位与 unit 标签不一致：标定证据对不上声明单位，直接拒绝。
        var mismatch = new Dictionary<string, VisionValue>(inputs)
        {
            ["calibration"] = VisionValue.Transform(new VisionTransform2D("camera-px", "part-mil", "mil",
                0.1, 0, 0, 0, 0.1, 0, 0, 0, 1, "px"))
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ProfileToleranceNode(), "tolerance.profile", mismatch, """{"tolerance":0.5,"unit":"mm"}"""));
    }

    [Fact]
    public async Task Profile_UnilateralFlagsCrossedSamples()
    {
        var samples = new List<VisionPoint2D>
        {
            new(0, 101), new(10, 102), new(20, -1) // 第三点跑到材料内侧
        };
        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList(samples),
            ["nominalLine"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(100, 0)))
        };
        var result = await Run(new ProfileToleranceNode(), "tolerance.profile", inputs,
            """{"mode":"unilateralOutside","tolerance":5}""");

        Assert.Equal(1L, result.Outputs["crossedSampleCount"].Require<long>("crossedSampleCount"));
        Assert.False(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        // 基准线在 y=0，三个样本偏差为 101 / 102 / -1：单侧带只取正值侧，跨侧的那一点另计。
        Assert.Equal(102d, result.Outputs["profile"].Require<double>("profile"), 6);
    }

    [Fact]
    public async Task Profile_SupportsCirclesAndRequiresExactlyOneNominal()
    {
        var samples = new List<VisionPoint2D>();
        for (var index = 0; index < 12; index++)
        {
            var angle = Math.PI * 2 * index / 12;
            var radius = index % 2 == 0 ? 10.5 : 9.5;
            samples.Add(new VisionPoint2D(radius * Math.Cos(angle), radius * Math.Sin(angle)));
        }
        var inputs = new Dictionary<string, VisionValue>
        {
            ["samples"] = VisionValue.PointList(samples),
            ["nominalCircle"] = VisionValue.Circle(new VisionCircle(0, 0, 10))
        };
        var result = await Run(new ProfileToleranceNode(), "tolerance.profile", inputs,
            """{"tolerance":1.5}""");
        Assert.Equal(1d, result.Outputs["profile"].Require<double>("profile"), 6);
        Assert.True(result.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.True(result.Outputs["samplingDensitySufficient"].Require<bool>("samplingDensitySufficient"));
        Assert.InRange(result.Outputs["samplingErrorBoundPx"].Require<double>("samplingErrorBoundPx"), 0.34, 0.35);

        // 12 点圆、5px 采样间距对 1.2px 公差不够密：偏差虽合格也必须要求加密复测。
        var sparse = await Run(new ProfileToleranceNode(), "tolerance.profile", inputs,
            """{"tolerance":1.2}""");
        Assert.False(sparse.Outputs["withinTolerance"].Require<bool>("withinTolerance"));
        Assert.False(sparse.Outputs["samplingDensitySufficient"].Require<bool>("samplingDensitySufficient"));
        Assert.Equal("dense-resample-required", sparse.Outputs["reason"].Require<string>("reason"));

        var both = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ProfileToleranceNode(), "tolerance.profile", new Dictionary<string, VisionValue>
            {
                ["samples"] = VisionValue.PointList(samples),
                ["nominalCircle"] = VisionValue.Circle(new VisionCircle(0, 0, 10)),
                ["nominalLine"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(1, 0)))
            }, "{}"));
        Assert.Contains("exactly one nominal", both.Message);

        var none = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run(new ProfileToleranceNode(), "tolerance.profile",
                new Dictionary<string, VisionValue> { ["samples"] = VisionValue.PointList(samples) }, "{}"));
        Assert.Contains("exactly one nominal", none.Message);
    }

    // ------------------------------------------------------------ 辅助

    private static VisionDetection Detection(
        int index, double x, double y, double width, double height, double area, double circularity = 0.5)
        => new(index, x + width / 2, y + height / 2, width, height, area,
            4 * (width + height), circularity,
            new VisionCircle(x + width / 2, y + height / 2, Math.Max(width, height) / 2),
            new VisionRectangle2D(x, y, width, height), 0.9, null);

    private static async Task<NodeExecutorResult> Run(
        IVisionNodeExecutor executor, string type, Dictionary<string, VisionValue> inputs, string json)
        => await executor.ExecuteAsync(new NodeExecutionContext(inputs), Definition(type, json), CancellationToken.None);

    private static NodeDefinition Definition(string type, string json)
        => new("n1", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static VisionFrameSet SynchronizedFrameSet()
        => new("sync-1", "host", 12, true,
            new Dictionary<string, IVisionImage>
            {
                ["CAM-Z"] = VisionImage.Own(Constant(64, 200)),
                ["cam-a"] = VisionImage.Own(Constant(64, 120))
            },
            new Dictionary<string, VisionFrameSetFrameInfo>());

    private static VisionImage FramedImage(byte value, string frame)
    {
        var image = VisionImage.Own(Constant(64, value));
        image.SetCoordinateFrame(frame);
        return image;
    }

    private static Dictionary<string, VisionValue> ImagePorts(VisionImage first, VisionImage second)
        => new() { ["image1"] = VisionValue.Image(first), ["image2"] = VisionValue.Image(second) };

    private static string?[] DiagnosticStrings(JsonDocument diagnostics, string property)
        => diagnostics.RootElement.GetProperty(property).EnumerateArray().Select(item => item.GetString()).ToArray();

    private static Dictionary<string, VisionValue> Inputs(params (string Port, Mat Image)[] images)
    {
        var inputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var (port, image) in images) inputs[port] = VisionValue.Image(VisionImage.Own(image.Clone()));
        return inputs;
    }

    private static VisionImage Result(NodeExecutorResult result)
        => result.Outputs["image"].Require<VisionImage>("image");

    private static Mat Constant(int size, byte value)
        => new(size, size, MatType.CV_8UC1, Scalar.All(value));
}
