using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Robot;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// doc02（坐标/特征/匹配/识别/几何）P1 契约：容差语义、坐标帧校验状态、
/// 条件数预算与可解释的拒绝原因。这些行为之前只有"不抛异常"级别的覆盖。
/// </summary>
public sealed class Doc02P1ContractTests
{
    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static VisionValue Points(IEnumerable<VisionPoint2D> points) => VisionValue.PointList(points.ToArray());
    private static VisionFrameTree2D Tree(params VisionTransform2D[] transforms) => new(transforms);

    [Fact]
    public async Task CoordinateDistance_CoincidenceToleranceIsExplicit()
    {
        var a = new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm");
        var b = new VisionCoordinatePoint2D(0.3, 0, "Workpiece", "mm");

        var exact = await new CoordinateDistanceNode().ExecuteAsync(
            Ctx(new() { ["pointA"] = VisionValue.CoordinatePoint(a), ["pointB"] = VisionValue.CoordinatePoint(b) }),
            Def("coordinate.distance"), CancellationToken.None);
        Assert.False(exact.Outputs["coincident"].Require<bool>("coincident"));

        var tolerant = await new CoordinateDistanceNode().ExecuteAsync(
            Ctx(new() { ["pointA"] = VisionValue.CoordinatePoint(a), ["pointB"] = VisionValue.CoordinatePoint(b) }),
            Def("coordinate.distance", """{"coincidenceTolerance":0.5}"""), CancellationToken.None);
        Assert.True(tolerant.Outputs["coincident"].Require<bool>("coincident"));
        Assert.Equal(0.3d, tolerant.Outputs["distance"].Require<double>("distance"), 9);

        var same = await new CoordinateDistanceNode().ExecuteAsync(
            Ctx(new() { ["pointA"] = VisionValue.CoordinatePoint(a), ["pointB"] = VisionValue.CoordinatePoint(a) }),
            Def("coordinate.distance"), CancellationToken.None);
        Assert.True(same.Outputs["coincident"].Require<bool>("coincident"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new CoordinateDistanceNode().ExecuteAsync(
            Ctx(new() { ["pointA"] = VisionValue.CoordinatePoint(a), ["pointB"] = VisionValue.CoordinatePoint(b) }),
            Def("coordinate.distance", """{"coincidenceTolerance":-1}"""), CancellationToken.None).AsTask());
        Assert.Contains("coincidenceTolerance", error.Message);
    }

    [Fact]
    public async Task CoordinatePointAndPoint3D_ReportFrameValidationStates()
    {
        var unverified = await new CoordinatePointNode().ExecuteAsync(
            Ctx(new()), Def("coordinate.point", """{"x":1,"y":2,"frame":"Workpiece"}"""), CancellationToken.None);
        Assert.Equal("unverified", unverified.Outputs["frameValidation"].Require<string>("frameValidation"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePointNode().ExecuteAsync(
                Ctx(new()), Def("coordinate.point", """{"frame":"Workpiece","requireVerifiedFrame":true}"""), CancellationToken.None));

        var tree = Tree(VisionTransform2DMath.Rigid("Workpiece", "RobotBase", "mm", 0, 0, 0));
        var verified = await new CoordinatePointNode().ExecuteAsync(
            Ctx(new() { ["tree"] = VisionValue.FrameTree(tree) }),
            Def("coordinate.point", """{"x":1,"y":2,"frame":"RobotBase"}"""), CancellationToken.None);
        Assert.Equal("verified", verified.Outputs["frameValidation"].Require<string>("frameValidation"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePointNode().ExecuteAsync(
                Ctx(new() { ["tree"] = VisionValue.FrameTree(tree) }),
                Def("coordinate.point", """{"frame":"Nowhere"}"""), CancellationToken.None));

        var point3D = await new CoordinatePoint3DNode().ExecuteAsync(
            Ctx(new() { ["tree"] = VisionValue.FrameTree(tree) }),
            Def("coordinate.point3D", """{"x":3,"y":4,"z":5,"frame":"Workpiece"}"""), CancellationToken.None);
        Assert.Equal("verified", point3D.Outputs["frameValidation"].Require<string>("frameValidation"));
        Assert.True(point3D.Outputs["azimuthDefined"].Require<bool>("azimuthDefined"));

        var origin = await new CoordinatePoint3DNode().ExecuteAsync(
            Ctx(new()), Def("coordinate.point3D", """{"x":0,"y":0,"z":0}"""), CancellationToken.None);
        Assert.False(origin.Outputs["azimuthDefined"].Require<bool>("azimuthDefined"));
        Assert.Equal("unverified", origin.Outputs["frameValidation"].Require<string>("frameValidation"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePoint3DNode().ExecuteAsync(
                Ctx(new()), Def("coordinate.point3D", """{"requireVerifiedFrame":true}"""), CancellationToken.None));
    }

    [Fact]
    public async Task CoordinatePose_NormalizesAnglesAndKeepsIndependentSources()
    {
        var wrapped = await new CoordinatePoseNode().ExecuteAsync(
            Ctx(new()), Def("coordinate.pose", """{"x":1,"y":2,"thetaDeg":370}"""), CancellationToken.None);
        Assert.Equal(10d, wrapped.Outputs["thetaDeg"].Require<double>("thetaDeg"), 9);

        var negative = await new CoordinatePoseNode().ExecuteAsync(
            Ctx(new()), Def("coordinate.pose", """{"thetaDeg":-180}"""), CancellationToken.None);
        Assert.Equal(180d, negative.Outputs["thetaDeg"].Require<double>("thetaDeg"), 9);

        // theta 来自端口、X/Y 来自参数：两者互不覆盖。
        var mixed = await new CoordinatePoseNode().ExecuteAsync(
            Ctx(new() { ["thetaDeg"] = VisionValue.Double(45) }),
            Def("coordinate.pose", """{"x":7,"y":8,"thetaDeg":0}"""), CancellationToken.None);
        Assert.Equal(7d, mixed.Outputs["x"].Require<double>("x"), 9);
        Assert.Equal(8d, mixed.Outputs["y"].Require<double>("y"), 9);
        Assert.Equal(45d, mixed.Outputs["thetaDeg"].Require<double>("thetaDeg"), 9);

        Assert.Equal("unverified", mixed.Outputs["frameValidation"].Require<string>("frameValidation"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePoseNode().ExecuteAsync(
                Ctx(new()), Def("coordinate.pose", """{"requireVerifiedFrame":true}"""), CancellationToken.None));
    }

    [Fact]
    public async Task TransformInverse_ReportsRoundTripResidualAndMatrices()
    {
        var rigid = VisionTransform2DMath.Rigid("Workpiece", "RobotBase", "mm", 10, 20, 30);
        var rigidResult = await new InverseTransformNode().ExecuteAsync(
            Ctx(new() { ["transform"] = VisionValue.Transform(rigid) }), Def("coordinate.transformInverse"), CancellationToken.None);
        Assert.True(rigidResult.Outputs["roundTripResidual"].Require<double>("roundTripResidual") < 1e-9);
        var diagnostics = rigidResult.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("inputMatrix", diagnostics);
        Assert.Contains("outputMatrix", diagnostics);
        Assert.Equal("RobotBase", rigidResult.Outputs["sourceFrame"].Require<string>("sourceFrame"));

        var shear = new VisionTransform2D("A", "B", "mm", 2, 0.5, 5, 0.2, 3, 7, 0, 0, 1, "mm");
        var shearResult = await new InverseTransformNode().ExecuteAsync(
            Ctx(new() { ["transform"] = VisionValue.Transform(shear) }), Def("coordinate.transformInverse"), CancellationToken.None);
        Assert.True(shearResult.Outputs["roundTripResidual"].Require<double>("roundTripResidual") < 1e-9);
    }

    [Fact]
    public async Task TransformPose_RejectsUnexpectedReflectionUnlessAllowed()
    {
        var mirrored = new VisionTransform2D("ImagePixel", "RobotBase", "mm", -1, 0, 0, 0, 1, 0, 0, 0, 1, "mm");
        var pose = VisionValue.Pose(new VisionPose2D(2, 3, 10));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new TransformPoseNode().ExecuteAsync(
            Ctx(new() { ["pose"] = pose, ["transform"] = VisionValue.Transform(mirrored) }),
            Def("coordinate.transformPose"), CancellationToken.None).AsTask());
        Assert.Contains("handednessChanged", error.Message);

        var allowed = await new TransformPoseNode().ExecuteAsync(
            Ctx(new() { ["pose"] = pose, ["transform"] = VisionValue.Transform(mirrored) }),
            Def("coordinate.transformPose", """{"allowReflection":true}"""), CancellationToken.None);
        Assert.True(allowed.Outputs["handednessChanged"].Require<bool>("handednessChanged"));
        Assert.Equal(-2d, allowed.Outputs["x"].Require<double>("x"), 9);
    }

    [Fact]
    public async Task TransformLine_RejectsProjectivePoleCrossing()
    {
        // w 在段首为 -0.5、段尾为 +0.5：线段穿过无穷远直线，端点插值无法表示完整像集。
        var projective = new VisionTransform2D("A", "B", "px", 1, 0, 0, 0, 1, 0, 1, 0, -0.5, "px");
        var line = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(1, 0)));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new TransformLineNode().ExecuteAsync(
            Ctx(new() { ["line"] = line, ["transform"] = VisionValue.Transform(projective) }),
            Def("coordinate.transformLine"), CancellationToken.None).AsTask());
        Assert.Contains("projectivePoleCrossing", error.Message);
    }

    [Fact]
    public async Task FeatureCircle_ReportsReasonCodeAndCounts()
    {
        using var blank = new Mat(120, 120, MatType.CV_8UC1, Scalar.All(0));
        var blankImage = VisionImage.Own(blank.Clone());
        var empty = await new CircleNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(blankImage) }), Def("feature.circle"), CancellationToken.None);
        Assert.False(empty.Outputs["found"].Require<bool>("found"));
        Assert.Equal("noCandidates", empty.Outputs["reasonCode"].Require<string>("reasonCode"));
        Assert.False(empty.Outputs["truncated"].Require<bool>("truncated"));

        using var ring = new Mat(160, 160, MatType.CV_8UC1, Scalar.All(0));
        Cv2.Circle(ring, new Point(80, 80), 40, Scalar.All(255), 3);
        var ringImage = VisionImage.Own(ring.Clone());
        var found = await new CircleNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(ringImage) }),
            Def("feature.circle", """{"minRadius":25,"maxRadius":55,"minDist":30,"blurSize":5}"""), CancellationToken.None);
        Assert.True(found.Outputs["found"].Require<bool>("found"), found.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal("ok", found.Outputs["reasonCode"].Require<string>("reasonCode"));
        Assert.True(found.Outputs["refinedCount"].Require<long>("refinedCount") >= 1);
        Assert.Contains("qualityRejectedCount", found.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task FeatureEdge_EnforcesPixelBudgetAndEightBitDepth()
    {
        using var budget = new Mat(100, 100, MatType.CV_8UC1, Scalar.All(0));
        var budgetImage = VisionImage.Own(budget.Clone());
        var budgetError = await Assert.ThrowsAsync<InvalidOperationException>(() => new EdgeNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(budgetImage) }),
            Def("feature.edge", """{"maxPixels":1000}"""), CancellationToken.None).AsTask());
        Assert.Contains("pixelBudgetExceeded", budgetError.Message);

        using var depth = new Mat(50, 50, MatType.CV_16UC1, Scalar.All(0));
        var depthImage = VisionImage.Own(depth.Clone());
        var depthError = await Assert.ThrowsAsync<InvalidOperationException>(() => new EdgeNode().ExecuteAsync(
            Ctx(new() { ["image"] = VisionValue.Image(depthImage) }), Def("feature.edge"), CancellationToken.None).AsTask());
        Assert.Contains("unsupportedDepth", depthError.Message);
    }

    [Fact]
    public async Task GeometryAngle_ClassifiesWithinTolerance()
    {
        var horizontal = new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(10, 0));
        // 0.1°：默认 0.01° 容差下不算平行，1° 容差下算。
        var nearly = new VisionLine2D(new VisionPoint2D(0, 5), new VisionPoint2D(10, 5 + 10 * Math.Tan(0.1 * Math.PI / 180)));

        var strict = await new AngleNode().ExecuteAsync(
            Ctx(new() { ["lineA"] = VisionValue.Line(horizontal), ["lineB"] = VisionValue.Line(nearly) }),
            Def("geometry.angle"), CancellationToken.None);
        Assert.False(strict.Outputs["parallel"].Require<bool>("parallel"));

        var relaxed = await new AngleNode().ExecuteAsync(
            Ctx(new() { ["lineA"] = VisionValue.Line(horizontal), ["lineB"] = VisionValue.Line(nearly) }),
            Def("geometry.angle", """{"angleToleranceDeg":1}"""), CancellationToken.None);
        Assert.True(relaxed.Outputs["parallel"].Require<bool>("parallel"));
        Assert.False(relaxed.Outputs["perpendicular"].Require<bool>("perpendicular"));

        var vertical = new VisionLine2D(new VisionPoint2D(5, -5), new VisionPoint2D(5, 5));
        var right = await new AngleNode().ExecuteAsync(
            Ctx(new() { ["lineA"] = VisionValue.Line(horizontal), ["lineB"] = VisionValue.Line(vertical) }),
            Def("geometry.angle", """{"angleToleranceDeg":0.5}"""), CancellationToken.None);
        Assert.True(right.Outputs["perpendicular"].Require<bool>("perpendicular"));
    }

    [Fact]
    public async Task MatrixNode_ReportsConditioningBudget()
    {
        static string Identity(int size) => "[" + string.Join(",", Enumerable.Range(0, size)
            .Select(row => "[" + string.Join(",", Enumerable.Range(0, size).Select(col => row == col ? "1" : "0")) + "]")) + "]";

        var small = await new JLVisionMatrixNode().ExecuteAsync(
            Ctx(new() { ["matrixA"] = VisionValue.String(Identity(3)) }),
            Def("jlvision.matrixOp", """{"operator":"invert","maxConditionDimension":256}"""), CancellationToken.None);
        Assert.True(small.Outputs["conditioningAvailable"].Require<bool>("conditioningAvailable"));
        Assert.Equal("available", small.Outputs["conditioningReason"].Require<string>("conditioningReason"));

        var large = await new JLVisionMatrixNode().ExecuteAsync(
            Ctx(new() { ["matrixA"] = VisionValue.String(Identity(80)) }),
            Def("jlvision.matrixOp", """{"operator":"invert","maxConditionDimension":64}"""), CancellationToken.None);
        Assert.False(large.Outputs["conditioningAvailable"].Require<bool>("conditioningAvailable"));
        Assert.Equal("dimension-exceeds-64", large.Outputs["conditioningReason"].Require<string>("conditioningReason"));
        Assert.Contains("maxConditionDimension", large.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task TextValidate_ReportsLiteralMatchEvidence()
    {
        var repeated = await new TextValidationNode().ExecuteAsync(
            Ctx(new()), Def("text.validate", """{"mode":"contains","text":"xxABAB","expected":"AB"}"""), CancellationToken.None);
        Assert.True(repeated.Outputs["pass"].Require<bool>("pass"));
        Assert.Equal(2L, repeated.Outputs["matchIndex"].Require<long>("matchIndex"));
        Assert.Equal(2L, repeated.Outputs["matchedLength"].Require<long>("matchedLength"));
        Assert.Equal("AB", repeated.Outputs["matchedText"].Require<string>("matchedText"));

        var unicode = await new TextValidationNode().ExecuteAsync(
            Ctx(new()), Def("text.validate", """{"mode":"contains","text":"αβγ","expected":"β"}"""), CancellationToken.None);
        Assert.Equal(1L, unicode.Outputs["matchIndex"].Require<long>("matchIndex"));
        Assert.Equal("β", unicode.Outputs["matchedText"].Require<string>("matchedText"));

        var missing = await new TextValidationNode().ExecuteAsync(
            Ctx(new()), Def("text.validate", """{"mode":"contains","text":"abc","expected":"z"}"""), CancellationToken.None);
        Assert.False(missing.Outputs["pass"].Require<bool>("pass"));
        Assert.Equal(string.Empty, missing.Outputs["matchedText"].Require<string>("matchedText"));
    }

    [Fact]
    public async Task Homography_ReportsAllPointStatisticsAndSourceCorners()
    {
        var source = new List<VisionPoint2D> { new(0, 0), new(100, 0), new(100, 80), new(0, 80), new(50, 40) };
        var target = source.Select(point => new VisionPoint2D(point.X * 2 + 10, point.Y * 2 + 5)).ToList();
        target[4] = new VisionPoint2D(target[4].X + 60, target[4].Y - 45);

        var result = await new HomographyRegistrationNode().ExecuteAsync(
            Ctx(new() { ["sourcePoints"] = Points(source), ["targetPoints"] = Points(target) }),
            Def("match.homography", """{"method":"ransac","ransacThresholdPx":1.5,"minInliers":4}"""), CancellationToken.None);

        Assert.True(result.Outputs["found"].Require<bool>("found"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal(4L, result.Outputs["inlierCount"].Require<long>("inlierCount"));
        Assert.True(result.Outputs["allReprojRms"].Require<double>("allReprojRms") > result.Outputs["inlierReprojRms"].Require<double>("inlierReprojRms"));
        Assert.True(result.Outputs["allMaxError"].Require<double>("allMaxError") > result.Outputs["inlierMaxError"].Require<double>("inlierMaxError"));

        var transform = result.Outputs["transform"].Require<VisionTransform2D>("transform");
        var expectedCorners = new[]
        {
            transform.Apply(new VisionPoint2D(0, 0)), transform.Apply(new VisionPoint2D(100, 0)),
            transform.Apply(new VisionPoint2D(100, 80)), transform.Apply(new VisionPoint2D(0, 80))
        };
        var corners = JsonDocument.Parse(result.Outputs["corners"].Require<string>("corners")).RootElement;
        Assert.Equal(4, corners.GetArrayLength());
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(expectedCorners[i].X, corners[i].GetProperty("x").GetDouble(), 3);
            Assert.Equal(expectedCorners[i].Y, corners[i].GetProperty("y").GetDouble(), 3);
        }
    }

    [Fact]
    public async Task TransformCoordinatePoint_RejectsLargeScaleNearDegenerate()
    {
        var point = VisionValue.CoordinatePoint(new VisionCoordinatePoint2D(1, 1, "A", "px"));

        // |det|=0.1 在旧固定阈值 1e-12 下会放行；尺度感知阈值 1e-12*scale^2=1 应拒绝。
        var nearDegenerate = new VisionTransform2D("A", "B", "px", 1e6, 1e6, 0, 1e6, 1e6 + 1e-7, 0, 0, 0, 1, "px");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new TransformCoordinatePointNode().ExecuteAsync(
            Ctx(new() { ["point"] = point, ["transform"] = VisionValue.Transform(nearDegenerate) }),
            Def("coordinate.transformCoordinatePoint"), CancellationToken.None).AsTask());
        Assert.Contains("near-degenerate", error.Message);

        var wellConditioned = new VisionTransform2D("A", "B", "px", 2e6, 0, 0, 0, 5e5, 0, 0, 0, 1, "px");
        var ok = await new TransformCoordinatePointNode().ExecuteAsync(
            Ctx(new() { ["point"] = point, ["transform"] = VisionValue.Transform(wellConditioned) }),
            Def("coordinate.transformCoordinatePoint"), CancellationToken.None);
        Assert.Equal(2e6, ok.Outputs["x"].Require<double>("x"), 3);
        Assert.Equal(5e5, ok.Outputs["y"].Require<double>("y"), 3);
    }

    [Fact]
    public void FrameTree_RejectsAmbiguousSameFrameUnits()
    {
        var tree = Tree(
            VisionTransform2DMath.Rigid("A", "B", "mm", 0, 0, 0),
            VisionTransform2DMath.Rigid("A", "C", "cm", 0, 0, 0));
        var error = Assert.Throws<InvalidOperationException>(() => tree.Resolve("A", "A"));
        Assert.Contains("ambiguous units", error.Message);
    }

    [Fact]
    public async Task ConstantTransformAndPoseToTransform_RejectOversizedAndUnknownFrames()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ConstantTransformNode().ExecuteAsync(
                Ctx(new()), Def("coordinate.transformConstant", """{"x":1e13}"""), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new ConstantTransformNode().ExecuteAsync(
                Ctx(new()), Def("coordinate.transformConstant", """{"angleDeg":1e10}"""), CancellationToken.None));

        var pose = VisionValue.CoordinatePose(new VisionCoordinatePose2D(5, 6, 30, "RobotBase", "mm"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new PoseToTransformNode().ExecuteAsync(
                Ctx(new() { ["pose"] = pose }), Def("coordinate.poseToTransform", """{"sourceFrame":"RobotBase"}"""), CancellationToken.None));

        var tree = Tree(VisionTransform2DMath.Rigid("Tool", "RobotBase", "mm", 0, 0, 0));
        var unknownPose = VisionValue.CoordinatePose(new VisionCoordinatePose2D(5, 6, 30, "Fixture", "mm"));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new PoseToTransformNode().ExecuteAsync(
                Ctx(new() { ["pose"] = unknownPose, ["tree"] = VisionValue.FrameTree(tree) }),
                Def("coordinate.poseToTransform", """{"sourceFrame":"Tool"}"""), CancellationToken.None));

        var huge = VisionValue.CoordinatePose(new VisionCoordinatePose2D(1e13, 0, 0, "RobotBase", "mm"));
        var tooLarge = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new PoseToTransformNode().ExecuteAsync(
                Ctx(new() { ["pose"] = huge }), Def("coordinate.poseToTransform", """{"sourceFrame":"Tool"}"""), CancellationToken.None));
        Assert.Contains("exceeds the allowed limit", tooLarge.Message);
    }

    [Fact]
    public async Task TransformCompose_ReportsActualIntermediateFrame()
    {
        var a = VisionTransform2DMath.Rigid("A", "B", "mm", 10, 0, 0);
        var b = VisionTransform2DMath.Rigid("B", "C", "mm", 0, 20, 0);
        var composed = await new ComposeTransformNode().ExecuteAsync(
            Ctx(new() { ["transformA"] = VisionValue.Transform(a), ["transformB"] = VisionValue.Transform(b) }),
            Def("coordinate.transformCompose"), CancellationToken.None);
        Assert.Equal("B", composed.Outputs["viaFrame"].Require<string>("viaFrame"));
        Assert.Equal("A", composed.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("C", composed.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.True(composed.Outputs["conditionNumber"].Require<double>("conditionNumber") >= 1);
    }
}
