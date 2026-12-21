using System.Collections.Immutable;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class TransformPose3DTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("pose-node", "coordinate.transformPose", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static async Task<NodeExecutorResult> Execute(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new TransformPoseNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);
    private static Task<InvalidOperationException> Fail(Dictionary<string, VisionValue> inputs, string json = "{}")
        => Assert.ThrowsAsync<InvalidOperationException>(() => Execute(inputs, json));
    private static void AssertClose(double expected, double actual, double tolerance = 1e-9) => Assert.InRange(Math.Abs(expected - actual), 0, tolerance);

    private static CameraCalibrationModel Pinhole()
        => new(1280, 720, [[1000, 0, 640], [0, 1000, 360], [0, 0, 1]], [0, 0, 0, 0, 0], 0.25, LensModel: "brown_conrady");

    private static VisionTransform3D PlaneToCamera()
        => new("Plane", "Camera", "mm", ImmutableArray.Create(1d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 1000, 0, 0, 0, 1));

    private static VisionTransform3D PnpPose()
        => new("Object", "Camera", "mm", ImmutableArray.Create(0d, -1, 0, 100, 1, 0, 0, 50, 0, 0, 1, 200, 0, 0, 0, 1));

    private static VisionTransform3D CameraToRobot()
        => new("Camera", "RobotBase", "mm", ImmutableArray.Create(1d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 500, 0, 0, 0, 1));

    [Fact]
    public async Task TransformPose_PlaneConstraint_LiftsPixelPoseToPlanePose3DWithCalibrationBinding()
    {
        var wrapper = JsonSerializer.Serialize(new Dictionary<string, object?> { ["assetId"] = "cam-intr-01", ["version"] = "1", ["model"] = Pinhole() });
        var result = await Execute(new()
        {
            ["pose"] = VisionValue.Pose(new VisionPose2D(740, 360, 90)),
            ["calibrationJson"] = VisionValue.String(wrapper),
            ["extrinsics"] = VisionValue.Transform3D(PlaneToCamera())
        }, """
            {"poseSource":"match.template:7","calibrationAsset":"cam-intr-01","calibrationVersion":"1","emitRobotTarget":true,"tcpOffsetX":10,
             "enforceWorkspace":true,"workspaceMinX":0,"workspaceMaxX":200,"workspaceMinY":-50,"workspaceMaxY":50,"workspaceMinZ":-10,"workspaceMaxZ":10}
            """);
        Assert.Equal("Pose2D-planeConstraint", result.Outputs["inputPoseType"].Require<string>("inputPoseType"));
        Assert.Equal("templateMatch", result.Outputs["poseSourceKind"].Require<string>("poseSourceKind"));
        AssertClose(100, result.Outputs["x"].Require<double>("x"));
        AssertClose(0, result.Outputs["y"].Require<double>("y"));
        AssertClose(0, result.Outputs["z"].Require<double>("z"));
        AssertClose(Math.Sqrt(0.5), result.Outputs["qw"].Require<double>("qw"), 1e-12);
        AssertClose(Math.Sqrt(0.5), result.Outputs["qz"].Require<double>("qz"), 1e-12);
        AssertClose(90, result.Outputs["eulerZDeg"].Require<double>("eulerZDeg"), 1e-9);
        AssertClose(90, result.Outputs["thetaDeg"].Require<double>("thetaDeg"));
        Assert.Equal("ZYX", result.Outputs["eulerOrder"].Require<string>("eulerOrder"));
        Assert.Equal("intrinsic", result.Outputs["eulerConvention"].Require<string>("eulerConvention"));
        Assert.Equal("Plane", result.Outputs["frame"].Require<string>("frame"));
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("Camera", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("Camera -> Plane", result.Outputs["transformChain"].Require<string>("transformChain"));
        Assert.True(result.Outputs["extrinsicsUsed"].Require<bool>("extrinsicsUsed"));
        AssertClose(1000, result.Outputs["rayScale"].Require<double>("rayScale"));
        AssertClose(740, result.Outputs["calibrationPixelX"].Require<double>("calibrationPixelX"));
        AssertClose(740, result.Outputs["undistortedPixelX"].Require<double>("undistortedPixelX"));
        Assert.Equal("brown_conrady", result.Outputs["distortionModel"].Require<string>("distortionModel"));
        Assert.True(result.Outputs["distortionApplied"].Require<bool>("distortionApplied"));
        Assert.Equal("bound", result.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("cam-intr-01", result.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));
        Assert.Equal("1", result.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
        Assert.NotEmpty(result.Outputs["calibrationHash"].Require<string>("calibrationHash"));
        Assert.False(result.Outputs.ContainsKey("pose"));
        Assert.False(result.Outputs.ContainsKey("robotTarget"));
        Assert.True(result.Outputs["workspaceChecked"].Require<bool>("workspaceChecked"));
        Assert.True(result.Outputs["workspaceValid"].Require<bool>("workspaceValid"));
        using var robot = JsonDocument.Parse(result.Outputs["robotTargetJson"].Require<string>("robotTargetJson"));
        Assert.Equal("Pose3D", robot.RootElement.GetProperty("poseType").GetString());
        AssertClose(100, robot.RootElement.GetProperty("x").GetDouble());
        AssertClose(10, robot.RootElement.GetProperty("y").GetDouble());
        AssertClose(0, robot.RootElement.GetProperty("z").GetDouble());
        Assert.Equal("Plane", robot.RootElement.GetProperty("baseFrame").GetString());
        Assert.Equal("Camera", robot.RootElement.GetProperty("toolFrame").GetString());
        Assert.Equal("bound", robot.RootElement.GetProperty("calibrationStatus").GetString());
        var pose3D = result.Outputs["pose3D"].Require<VisionCoordinatePose3D>("pose3D");
        AssertClose(100, pose3D.X); AssertClose(90, pose3D.Qw * 0 + Math.Acos(Math.Min(1, pose3D.Qw)) * 180 / Math.PI * 2, 1e-6);
    }

    [Fact]
    public async Task TransformPose_PlaneConstraint_RefusesRobotTargetWithoutBoundCalibration()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, object?> { ["poseSource"] = "match.template:7", ["emitRobotTarget"] = true });
        var error = await Fail(new()
        {
            ["pose"] = VisionValue.Pose(new VisionPose2D(740, 360, 0)),
            ["calibrationJson"] = VisionValue.String(JsonSerializer.Serialize(Pinhole())),
            ["extrinsics"] = VisionValue.Transform3D(PlaneToCamera())
        }, json);
        Assert.Contains("errorCode=robotTargetRequiresCalibration", error.Message);
    }

    [Fact]
    public async Task TransformPose_Pnp_ReportsQuaternionEulerConfidenceAndCalibration()
    {
        var wrapper = JsonSerializer.Serialize(new Dictionary<string, object?> { ["assetId"] = "intr-9", ["version"] = "4", ["model"] = Pinhole() });
        var result = await Execute(new()
        {
            ["pnpPose"] = VisionValue.Transform3D(PnpPose()),
            ["calibrationJson"] = VisionValue.String(wrapper),
            ["poseSource"] = VisionValue.String("match.pose3d:3"),
            ["confidence"] = VisionValue.Double(0.9),
            ["reprojectionRms"] = VisionValue.Double(0.8)
        }, """
            {"calibrationAsset":"intr-9","calibrationVersion":"4","emitRobotTarget":true,"tcpOffsetZ":5,"guidanceMode":"EyeInHand",
             "enforceWorkspace":true,"workspaceMinX":0,"workspaceMaxX":200,"workspaceMinY":0,"workspaceMaxY":100,"workspaceMinZ":0,"workspaceMaxZ":300}
            """);
        Assert.Equal("Transform3D-PnP", result.Outputs["inputPoseType"].Require<string>("inputPoseType"));
        Assert.Equal("pnp", result.Outputs["poseSourceKind"].Require<string>("poseSourceKind"));
        AssertClose(100, result.Outputs["x"].Require<double>("x"));
        AssertClose(50, result.Outputs["y"].Require<double>("y"));
        AssertClose(200, result.Outputs["z"].Require<double>("z"));
        AssertClose(Math.Sqrt(0.5), result.Outputs["qw"].Require<double>("qw"), 1e-12);
        AssertClose(Math.Sqrt(0.5), result.Outputs["qz"].Require<double>("qz"), 1e-12);
        AssertClose(90, result.Outputs["eulerZDeg"].Require<double>("eulerZDeg"), 1e-9);
        AssertClose(90, result.Outputs["thetaDeg"].Require<double>("thetaDeg"));
        Assert.Equal("Camera", result.Outputs["frame"].Require<string>("frame"));
        Assert.Equal("Object -> Camera", result.Outputs["transformChain"].Require<string>("transformChain"));
        Assert.Equal("bound", result.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("intr-9", result.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));
        Assert.Equal("4", result.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
        Assert.True(result.Outputs["confidenceKnown"].Require<bool>("confidenceKnown"));
        AssertClose(0.9, result.Outputs["poseConfidence"].Require<double>("poseConfidence"));
        AssertClose(0.8, result.Outputs["reprojectionRmsPx"].Require<double>("reprojectionRmsPx"));
        Assert.False(result.Outputs.ContainsKey("pose"));
        Assert.False(result.Outputs.ContainsKey("robotTarget"));
        using var robot = JsonDocument.Parse(result.Outputs["robotTargetJson"].Require<string>("robotTargetJson"));
        AssertClose(100, robot.RootElement.GetProperty("x").GetDouble());
        AssertClose(50, robot.RootElement.GetProperty("y").GetDouble());
        AssertClose(205, robot.RootElement.GetProperty("z").GetDouble());
        Assert.Equal("Camera", robot.RootElement.GetProperty("baseFrame").GetString());
        Assert.Equal("Object", robot.RootElement.GetProperty("toolFrame").GetString());
        Assert.True(result.Outputs["workspaceChecked"].Require<bool>("workspaceChecked"));
    }

    [Fact]
    public async Task TransformPose_Pnp_ComposesCameraToTargetAndValidatesProvenance()
    {
        var model = JsonSerializer.Serialize(Pinhole());
        var composed = await Execute(new()
        {
            ["pnpPose"] = VisionValue.Transform3D(PnpPose()),
            ["calibrationJson"] = VisionValue.String(model),
            ["cameraToTarget"] = VisionValue.Transform3D(CameraToRobot()),
            ["poseSource"] = VisionValue.String("match.pose3d:3")
        });
        AssertClose(100, composed.Outputs["x"].Require<double>("x"));
        AssertClose(50, composed.Outputs["y"].Require<double>("y"));
        AssertClose(700, composed.Outputs["z"].Require<double>("z"));
        Assert.Equal("RobotBase", composed.Outputs["frame"].Require<string>("frame"));
        Assert.Equal("Object -> Camera -> RobotBase", composed.Outputs["transformChain"].Require<string>("transformChain"));
        Assert.True(composed.Outputs["extrinsicsUsed"].Require<bool>("extrinsicsUsed"));
        Assert.False(composed.Outputs["workspaceChecked"].Require<bool>("workspaceChecked"));

        var mismatchSource = await Fail(new()
        {
            ["pnpPose"] = VisionValue.Transform3D(PnpPose()),
            ["calibrationJson"] = VisionValue.String(model)
        }, """{"poseSource":"manual"}""");
        Assert.Contains("poseSourceMismatch", mismatchSource.Message);

        var noCalibration = await Fail(new()
        {
            ["pnpPose"] = VisionValue.Transform3D(PnpPose()),
            ["poseSource"] = VisionValue.String("match.pose3d:3")
        });
        Assert.Contains("calibrationRequired", noCalibration.Message);
    }
}
