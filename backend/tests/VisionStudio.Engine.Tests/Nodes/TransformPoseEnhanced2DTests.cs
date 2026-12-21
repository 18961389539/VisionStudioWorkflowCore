using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

public sealed class TransformPoseEnhanced2DTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("pose-node", "coordinate.transformPose", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static async Task<NodeExecutorResult> Execute(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new TransformPoseNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);
    private static Task<InvalidOperationException> Fail(Dictionary<string, VisionValue> inputs, string json = "{}")
        => Assert.ThrowsAsync<InvalidOperationException>(() => Execute(inputs, json));
    private static VisionTransform2D Translate(double x, double y) => VisionTransform2DMath.Rigid("ImagePixel", "Workpiece", "mm", x, y, 0);
    private static void AssertClose(double expected, double actual, double tolerance = 1e-9) => Assert.InRange(Math.Abs(expected - actual), 0, tolerance);

    [Fact]
    public async Task TransformPose_Planar_LegacyCompatibleWithSourceConfidenceAndChain()
    {
        var result = await Execute(new()
        {
            ["pose"] = VisionValue.Pose(new VisionPose2D(1, 2, 15)),
            ["transform"] = VisionValue.Transform(Translate(10, 20)),
            ["poseSource"] = VisionValue.String("match.template:7"),
            ["confidence"] = VisionValue.Double(0.85)
        }, """{"minConfidence":0.5,"tcpOffsetX":0,"emitRobotTarget":false}""");
        AssertClose(11, result.Outputs["x"].Require<double>("x"));
        AssertClose(22, result.Outputs["y"].Require<double>("y"));
        AssertClose(15, result.Outputs["thetaDeg"].Require<double>("thetaDeg"));
        Assert.Equal("Workpiece", result.Outputs["frame"].Require<string>("frame"));
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("match.template:7", result.Outputs["poseSource"].Require<string>("poseSource"));
        Assert.Equal("templateMatch", result.Outputs["poseSourceKind"].Require<string>("poseSourceKind"));
        Assert.Equal("Pose2D", result.Outputs["inputPoseType"].Require<string>("inputPoseType"));
        Assert.True(result.Outputs["confidenceKnown"].Require<bool>("confidenceKnown"));
        AssertClose(0.85, result.Outputs["poseConfidence"].Require<double>("poseConfidence"));
        Assert.Equal("ImagePixel -> Workpiece", result.Outputs["transformChain"].Require<string>("transformChain"));
        Assert.Equal("unbound", result.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("ccw", result.Outputs["rotationDirection"].Require<string>("rotationDirection"));
        Assert.Equal("signed180", result.Outputs["angleRange"].Require<string>("angleRange"));
        var pose = result.Outputs["pose"].Require<VisionCoordinatePose2D>("pose");
        AssertClose(11, pose.X); AssertClose(22, pose.Y); AssertClose(15, pose.ThetaDeg); Assert.Equal("Workpiece", pose.Frame);
        Assert.False(result.Outputs.ContainsKey("pose3D"));
        Assert.False(result.Outputs.ContainsKey("robotTarget"));
        Assert.Contains("transformChain", result.Outputs["diagnostics"].Require<string>("diagnostics"));
    }

    [Fact]
    public async Task TransformPose_RotationDirectionAndAngleRangeControlReportedTheta()
    {
        var result = await Execute(new()
        {
            ["pose"] = VisionValue.Pose(new VisionPose2D(0, 0, -30)),
            ["transform"] = VisionValue.Transform(Translate(0, 0))
        }, """{"poseSource":"manual","rotationDirection":"cw","angleRange":"unsigned360"}""");
        AssertClose(330, result.Outputs["thetaDeg"].Require<double>("thetaDeg"));
        Assert.Equal("cw", result.Outputs["rotationDirection"].Require<string>("rotationDirection"));
        Assert.Equal("unsigned360", result.Outputs["angleRange"].Require<string>("angleRange"));
        var pose = result.Outputs["pose"].Require<VisionCoordinatePose2D>("pose");
        AssertClose(30, pose.ThetaDeg);
        var diag = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("geometricThetaDeg", diag);
        Assert.Contains("unsigned360", diag);
        Assert.Contains("[0,360)", diag);
    }

    [Fact]
    public async Task TransformPose_ConfidenceGateAndSourceMismatch()
    {
        var pose = VisionValue.Pose(new VisionPose2D(1, 2, 0));
        var transform = VisionValue.Transform(Translate(0, 0));
        var low = await Fail(new() { ["pose"] = pose, ["transform"] = transform, ["confidence"] = VisionValue.Double(0.4) }, """{"minConfidence":0.5}""");
        Assert.Contains("errorCode=invalidParameter", low.Message);
        Assert.Contains("confidenceTooLow", low.Message);
        var invalid = await Fail(new() { ["pose"] = pose, ["transform"] = transform, ["confidence"] = VisionValue.Double(1.5) });
        Assert.Contains("confidenceInvalid", invalid.Message);
        var mismatch = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """{"poseSource":"match.pose3d:3"}""");
        Assert.Contains("poseSourceMismatch", mismatch.Message);
        var empty = await Fail(new() { ["pose"] = pose, ["transform"] = transform, ["poseSource"] = VisionValue.String("  ") });
        Assert.Contains("errorCode=missingInput", empty.Message);
    }

    [Fact]
    public async Task TransformPose_RobotTargetRequiresBoundCalibrationAndAppliesTcpWorkspace()
    {
        var pose = VisionValue.Pose(new VisionPose2D(10, 20, 30));
        var transform = VisionValue.Transform(Translate(100, 0));
        var refused = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """{"emitRobotTarget":true}""");
        Assert.Contains("errorCode=robotTargetRequiresCalibration", refused.Message);

        var result = await Execute(new() { ["pose"] = pose, ["transform"] = transform }, """
            {"poseSource":"match.feature:1","calibrationAsset":"cam-ext-01","calibrationVersion":"2","emitRobotTarget":true,
             "robot":"ABB","guidanceMode":"EyeToHand","tcpOffsetX":5,"enforceWorkspace":true,
             "workspaceMinX":100,"workspaceMaxX":200,"workspaceMinY":0,"workspaceMaxY":50}
            """);
        Assert.Equal("bound", result.Outputs["calibrationStatus"].Require<string>("calibrationStatus"));
        Assert.Equal("cam-ext-01", result.Outputs["calibrationAsset"].Require<string>("calibrationAsset"));
        Assert.Equal("2", result.Outputs["calibrationVersion"].Require<string>("calibrationVersion"));
        AssertClose(110 + 5 * Math.Cos(Math.PI / 6), result.Outputs["robotTcpX"].Require<double>("robotTcpX"));
        AssertClose(20 + 5 * Math.Sin(Math.PI / 6), result.Outputs["robotTcpY"].Require<double>("robotTcpY"));
        var target = result.Outputs["robotTarget"].Require<VisionRobotTarget2D>("robotTarget");
        Assert.Equal("ABB", target.Robot); Assert.Equal("EyeToHand", target.GuidanceMode);
        AssertClose(30, target.RDeg);
        Assert.Equal("Workpiece", result.Outputs["baseFrame"].Require<string>("baseFrame"));
        Assert.Equal("ImagePixel", result.Outputs["toolFrame"].Require<string>("toolFrame"));
        Assert.True(result.Outputs["workspaceChecked"].Require<bool>("workspaceChecked"));
        Assert.True(result.Outputs["workspaceValid"].Require<bool>("workspaceValid"));
        using var json = JsonDocument.Parse(result.Outputs["robotTargetJson"].Require<string>("robotTargetJson"));
        Assert.Equal("Pose2D", json.RootElement.GetProperty("poseType").GetString());
        Assert.Equal("cam-ext-01", json.RootElement.GetProperty("calibrationAsset").GetString());
        Assert.Equal("2", json.RootElement.GetProperty("calibrationVersion").GetString());
        Assert.Equal("bound", json.RootElement.GetProperty("calibrationStatus").GetString());
        Assert.Equal("ccw", json.RootElement.GetProperty("rotationDirection").GetString());

        var outOfWorkspace = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """
            {"calibrationAsset":"cam-ext-01","calibrationVersion":"2","emitRobotTarget":true,"enforceWorkspace":true,
             "workspaceMinX":0,"workspaceMaxX":50,"workspaceMinY":0,"workspaceMaxY":50}
            """);
        Assert.Contains("errorCode=outOfRange", outOfWorkspace.Message);
        var baseMismatch = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """
            {"calibrationAsset":"cam-ext-01","calibrationVersion":"2","emitRobotTarget":true,"baseFrame":"WrongFrame"}
            """);
        Assert.Contains("errorCode=frameMismatch", baseMismatch.Message);
    }

    [Fact]
    public async Task TransformPose_RejectsMissingInputsAndFixedResourceChecks()
    {
        var pose = VisionValue.Pose(new VisionPose2D(1, 2, 0));
        var transform = VisionValue.Transform(Translate(0, 0));
        var missingPose = await Fail(new() { ["transform"] = transform });
        Assert.Contains("errorCode=missingInput", missingPose.Message);
        var missingTransform = await Fail(new() { ["pose"] = pose });
        Assert.Contains("transformRequired", missingTransform.Message);
        var both = await Fail(new()
        {
            ["pose"] = pose,
            ["transform"] = transform,
            ["pnpPose"] = VisionValue.Transform3D(new VisionTransform3D("Object", "Camera", "mm", System.Collections.Immutable.ImmutableArray.Create(1d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1)))
        }, """{"poseSource":"match.feature:1","calibrationJson":"{}"}""");
        Assert.Contains("conflictingInputs", both.Message);
        var badOptions = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """{"rotationDirection":"left"}""");
        Assert.Contains("rotationOptionsInvalid", badOptions.Message);
        var assetIncomplete = await Fail(new() { ["pose"] = pose, ["transform"] = transform }, """{"calibrationAsset":"only-id"}""");
        Assert.Contains("calibrationAssetIncomplete", assetIncomplete.Message);
    }
}
