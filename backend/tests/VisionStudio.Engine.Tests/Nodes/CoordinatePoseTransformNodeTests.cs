using System.Collections.Immutable;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class CoordinatePoseTransformNodeTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("test", "coordinate.transformCoordinatePose", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Execute(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new TransformCoordinatePoseNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);

    private static Task<InvalidOperationException> Fail(Dictionary<string, VisionValue> inputs, string json = "{}")
        => Assert.ThrowsAsync<InvalidOperationException>(() => Execute(inputs, json));

    private static VisionTransform3D Transform3D(double angleZDeg, double tx, double ty, double tz)
    {
        var r = angleZDeg * Math.PI / 180.0;
        var c = Math.Cos(r); var s = Math.Sin(r);
        return new VisionTransform3D("Workpiece", "RobotBase", "mm",
            ImmutableArray.Create(c, -s, 0, tx, s, c, 0, ty, 0, 0, 1, tz, 0, 0, 0, 1));
    }

    private static void AssertClose(double expected, double actual, double tolerance = 1e-9)
        => Assert.InRange(Math.Abs(expected - actual), 0, tolerance);

    [Fact]
    public async Task TransformCoordinatePose_2D_ComposesRobotTargetPathAndWorkspace()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["pose"] = VisionValue.CoordinatePose(new VisionCoordinatePose2D(10, 20, 30, "Workpiece", "mm")),
            ["transform"] = VisionValue.Transform(VisionTransform2DMath.Rigid("Workpiece", "RobotBase", "mm", 150, 0, 0)),
            ["tree"] = VisionValue.FrameTree(new VisionFrameTree2D(
            [
                VisionTransform2DMath.Rigid("Workpiece", "Fixture", "mm", 100, 0, 0),
                VisionTransform2DMath.Rigid("Fixture", "RobotBase", "mm", 50, 0, 0)
            ]))
        };
        var result = await Execute(inputs, """{"robot":"ABB","guidanceMode":"EyeToHand","tcpOffsetX":5,"enforceWorkspace":true,"workspaceMinX":160,"workspaceMaxX":165,"workspaceMinY":0,"workspaceMaxY":30}""");

        Assert.Equal("Pose2D", result.Outputs["poseType"].Require<string>("poseType"));
        var pose = result.Outputs["pose"].Require<VisionCoordinatePose2D>("pose");
        AssertClose(160, pose.X); AssertClose(20, pose.Y); AssertClose(30, pose.ThetaDeg, 1e-9);
        Assert.Equal("Workpiece -> Fixture -> RobotBase", result.Outputs["path"].Require<string>("path"));
        Assert.Equal(2L, result.Outputs["hopCount"].Require<long>("hopCount"));
        Assert.True(result.Outputs["resolvedFromTree"].Require<bool>("resolvedFromTree"));
        AssertClose(150, result.Outputs["positionError"].Require<double>("positionError"));
        AssertClose(0, result.Outputs["orientationErrorDeg"].Require<double>("orientationErrorDeg"));
        Assert.Equal("deg", result.Outputs["angleUnit"].Require<string>("angleUnit"));
        Assert.Equal("CCW-positive", result.Outputs["angleDirection"].Require<string>("angleDirection"));
        Assert.Equal("transformAfterPose", result.Outputs["rotationCompositionOrder"].Require<string>("rotationCompositionOrder"));
        AssertClose(160 + 5 * Math.Cos(Math.PI / 6), result.Outputs["robotTcpX"].Require<double>("robotTcpX"));
        AssertClose(20 + 5 * Math.Sin(Math.PI / 6), result.Outputs["robotTcpY"].Require<double>("robotTcpY"));
        AssertClose(0, result.Outputs["robotTcpZ"].Require<double>("robotTcpZ"));
        var target = result.Outputs["robotTarget"].Require<VisionRobotTarget2D>("robotTarget");
        Assert.Equal("ABB", target.Robot); Assert.Equal("EyeToHand", target.GuidanceMode);
        Assert.Equal("RobotBase", result.Outputs["baseFrame"].Require<string>("baseFrame"));
        Assert.Equal("Workpiece", result.Outputs["toolFrame"].Require<string>("toolFrame"));
        Assert.True(result.Outputs["workspaceChecked"].Require<bool>("workspaceChecked"));
        Assert.True(result.Outputs["workspaceValid"].Require<bool>("workspaceValid"));
        Assert.Equal("unbound", result.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.False(result.Outputs.ContainsKey("pose3D"));
        Assert.Contains("Pose2D", result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Contains("coordinate.transformCoordinatePose", result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
    }

    [Fact]
    public async Task TransformCoordinatePose_3D_ComposesRotationAppliesTcpAndReportsComparison()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["pose3D"] = VisionValue.CoordinatePose3D(new VisionCoordinatePose3D(10, 0, 0, 1, 0, 0, 0, "Workpiece", "mm")),
            ["transform3D"] = VisionValue.Transform3D(Transform3D(90, 100, 20, 30))
        };
        var result = await Execute(inputs, """{"eulerOrder":"ZYX","eulerConvention":"intrinsic","tcpOffsetZ":5,"calibrationAsset":"calib-1","calibrationVersion":"v2"}""");

        Assert.Equal("Pose3D", result.Outputs["poseType"].Require<string>("poseType"));
        var pose = result.Outputs["pose3D"].Require<VisionCoordinatePose3D>("pose3D");
        AssertClose(100, pose.X); AssertClose(30, pose.Y); AssertClose(30, pose.Z);
        AssertClose(Math.Sqrt(0.5), pose.Qw, 1e-12); AssertClose(0, pose.Qx, 1e-12); AssertClose(0, pose.Qy, 1e-12); AssertClose(Math.Sqrt(0.5), pose.Qz, 1e-12);
        Assert.Equal("quaternion", result.Outputs["rotationRepresentation"].Require<string>("rotationRepresentation"));
        Assert.Equal("ZYX", result.Outputs["eulerOrder"].Require<string>("eulerOrder"));
        Assert.Equal("intrinsic", result.Outputs["eulerConvention"].Require<string>("eulerConvention"));
        Assert.Contains("R = Rz * Ry * Rx (intrinsic ZYX)", result.Outputs["eulerComposition"].Require<string>("eulerComposition"));
        AssertClose(0, result.Outputs["eulerXDeg"].Require<double>("eulerXDeg"), 1e-9);
        AssertClose(0, result.Outputs["eulerYDeg"].Require<double>("eulerYDeg"), 1e-9);
        AssertClose(90, result.Outputs["eulerZDeg"].Require<double>("eulerZDeg"), 1e-9);
        AssertClose(100, result.Outputs["robotTcpX"].Require<double>("robotTcpX"));
        AssertClose(30, result.Outputs["robotTcpY"].Require<double>("robotTcpY"));
        AssertClose(35, result.Outputs["robotTcpZ"].Require<double>("robotTcpZ"));
        AssertClose(Math.Sqrt(9900), result.Outputs["positionError"].Require<double>("positionError"), 1e-9);
        AssertClose(90, result.Outputs["orientationErrorDeg"].Require<double>("orientationErrorDeg"), 1e-9);
        Assert.Equal(1, result.Outputs["determinant"].Require<double>("determinant"));
        Assert.Equal("bound", result.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("RobotBase", result.Outputs["baseFrame"].Require<string>("baseFrame"));
        Assert.False(result.Outputs.ContainsKey("robotTarget"));
        Assert.False(result.Outputs.ContainsKey("thetaDeg"));
        Assert.True(result.Outputs.ContainsKey("quaternionJson"));
        using var comparison = JsonDocument.Parse(result.Outputs["comparisonJson"].Require<string>("comparisonJson"));
        Assert.Equal("Pose3D", comparison.RootElement.GetProperty("poseType").GetString());
        AssertClose(90, comparison.RootElement.GetProperty("delta").GetProperty("orientationErrorDeg").GetDouble(), 1e-9);
    }

    [Fact]
    public async Task TransformCoordinatePose_RejectsConflictingInvalidAndOutOfWorkspaceInputs()
    {
        var pose = VisionValue.CoordinatePose(new VisionCoordinatePose2D(10, 20, 30, "Workpiece", "mm"));
        var transform = VisionValue.Transform(VisionTransform2DMath.Rigid("Workpiece", "RobotBase", "mm", 10, 0, 0));
        var conflicting = await Fail(new() { ["pose"] = pose, ["pose3D"] = VisionValue.CoordinatePose3D(new VisionCoordinatePose3D(0, 0, 0, 1, 0, 0, 0, "Workpiece", "mm")), ["transform"] = transform });
        Assert.Contains("errorCode=conflictingInputs", conflicting.Message);
        var missing = await Fail(new());
        Assert.Contains("poseRequired", missing.Message);
        var missingTransform = await Fail(new() { ["pose"] = pose });
        Assert.Contains("transformRequired", missingTransform.Message);

        var scaled = new VisionTransform3D("Workpiece", "RobotBase", "mm",
            ImmutableArray.Create(2d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1));
        var nonRigid = await Fail(new()
        {
            ["pose3D"] = VisionValue.CoordinatePose3D(new VisionCoordinatePose3D(0, 0, 0, 1, 0, 0, 0, "Workpiece", "mm")),
            ["transform3D"] = VisionValue.Transform3D(scaled)
        });
        Assert.Contains("errorCode=invalidRigidTransform", nonRigid.Message);

        var calibration = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """{"calibrationAsset":"calib-1"}""");
        Assert.Contains("calibrationAssetIncomplete", calibration.Message);
        var workspace = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """{"enforceWorkspace":true,"workspaceMinX":0,"workspaceMaxX":15,"workspaceMinY":0,"workspaceMaxY":30}""");
        Assert.Contains("errorCode=outOfRange", workspace.Message);
        var baseFrame = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """{"baseFrame":"Fixture"}""");
        Assert.Contains("errorCode=frameMismatch", baseFrame.Message);
    }
}
