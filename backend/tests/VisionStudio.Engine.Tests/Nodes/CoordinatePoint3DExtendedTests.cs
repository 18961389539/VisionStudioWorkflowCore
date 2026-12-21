using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// coordinate.point3D 扩展契约（2026-12-18）：右手约定、深度无效值/负值/工作空间检查、
/// 深度质量与置信度、点云批量、3D 刚性变换链与协方差传播。
/// </summary>
public sealed class CoordinatePoint3DExtendedTests
{
    private static NodeDefinition Def(string json)
        => new("test", "coordinate.point3D", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue>? inputs = null) => new(inputs ?? new());

    private static async Task<NodeExecutorResult> Run(string parameters, Dictionary<string, VisionValue>? inputs = null)
        => await new CoordinatePoint3DNode().ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None);

    private static async Task<InvalidOperationException> Fail(string parameters, string expectedCode, Dictionary<string, VisionValue>? inputs = null)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(parameters, inputs));
        Assert.StartsWith($"coordinate.point3D errorCode={expectedCode}:", error.Message);
        return error;
    }

    private static string Chain(params object[] transforms) => JsonSerializer.Serialize(transforms);

    private static object Rigid(string sourceFrame, string targetFrame, double tx = 0, double ty = 0, double tz = 0, double angleZ = 0, string unit = "mm")
    {
        var c = Math.Cos(angleZ * Math.PI / 180); var s = Math.Sin(angleZ * Math.PI / 180);
        return new
        {
            sourceFrame,
            targetFrame,
            unit,
            matrix = new[]
            {
                c, -s, 0, tx,
                s, c, 0, ty,
                0, 0, 1, tz,
                0, 0, 0, 1
            }
        };
    }

    private static string WithChain(object chain) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["frame"] = "Camera",
        ["unit"] = "mm",
        ["transformChainJson"] = JsonSerializer.Serialize(chain)
    });

    [Fact]
    public async Task Handedness_IsExplicitAndConsistentWithFramesAndContract()
    {
        var result = await Run("""{"x":10,"y":20,"z":30,"frame":"Camera","unit":"mm"}""");
        Assert.Equal("rightHanded", result.Outputs["handedness"].Require<string>("handedness"));
        Assert.Equal(30d, result.Outputs["z"].Require<double>("z"), 9);
        Assert.True(result.Outputs["depthValid"].Require<bool>("depthValid"));
        Assert.False(result.Outputs["depthQualityKnown"].Require<bool>("depthQualityKnown"));
        Assert.Equal(-1d, result.Outputs["depthQuality"].Require<double>("depthQuality"), 9);

        var left = await Run("""{"x":1,"y":2,"z":3,"frame":"Custom","unit":"mm","handedness":"leftHanded"}""");
        Assert.Equal("leftHanded", left.Outputs["handedness"].Require<string>("handedness"));
        Assert.Contains("left-handed-frame", left.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));

        await Fail("""{"z":1,"frame":"RobotBase","unit":"mm","handedness":"leftHanded"}""", "handednessConflict");
        await Fail("""{"z":1,"frame":"Workpiece","unit":"mm","handedness":"leftHanded","frameContractJson":"{\"name\":\"Workpiece\",\"unit\":\"mm\",\"origin\":\"o\",\"xAxis\":\"X\",\"yAxis\":\"Y\",\"zAxis\":\"Z\",\"handedness\":\"RightHanded\"}"}""", "handednessMismatch");
        await Fail("""{"z":1,"frame":"Workpiece","unit":"mm","handedness":"rightHanded","frameContractJson":"{\"name\":\"Workpiece\",\"unit\":\"mm\",\"origin\":\"o\",\"xAxis\":\"X\",\"yAxis\":\"Y\",\"zAxis\":\"Z\",\"handedness\":\"LeftHanded\"}"}""", "handednessMismatch");
    }

    [Fact]
    public async Task Depth_InvalidSentinelsNegativeZWorkspaceAndQualityAreChecked()
    {
        // Negative Z rejected by default, allowed explicitly.
        await Fail("""{"x":1,"y":2,"z":-1,"frame":"Camera","unit":"mm"}""", "negativeDepth");
        var negativeAllowed = await Run("""{"x":1,"y":2,"z":-1,"frame":"Camera","unit":"mm","allowNegativeZ":true}""");
        Assert.Equal(-1d, negativeAllowed.Outputs["z"].Require<double>("z"), 9);

        // Invalid depth sentinel: fail vs markInvalid.
        await Fail("""{"x":1,"y":2,"z":0,"frame":"Camera","unit":"mm","invalidDepthValuesJson":"[0,-1]"}""", "invalidDepth");
        var marked = await Run("""{"x":1,"y":2,"z":0,"frame":"Camera","unit":"mm","invalidDepthValuesJson":"[0,-1]","invalidDepthPolicy":"markInvalid"}""");
        Assert.False(marked.Outputs["depthValid"].Require<bool>("depthValid"));
        Assert.False(marked.Outputs["valid"].Require<bool>("valid"));
        Assert.Contains("invalid-depth", marked.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));

        // Workspace Z bounds.
        var inRange = await Run("""{"x":1,"y":2,"z":50,"frame":"Camera","unit":"mm","minZ":0,"maxZ":100}""");
        Assert.Equal(50d, inRange.Outputs["z"].Require<double>("z"), 9);
        await Fail("""{"x":1,"y":2,"z":150,"frame":"Camera","unit":"mm","minZ":0,"maxZ":100}""", "outOfWorkspace");
        await Fail("""{"x":1,"y":2,"z":50,"frame":"Camera","unit":"mm","minZ":100,"maxZ":0}""", "invalidParameter");

        // Depth quality & confidence.
        var quality = await Run("""{"x":1,"y":2,"z":3,"frame":"Camera","unit":"mm","depthQuality":0.85,"confidence":0.7}""");
        Assert.Equal(0.85d, quality.Outputs["depthQuality"].Require<double>("depthQuality"), 9);
        Assert.True(quality.Outputs["depthQualityKnown"].Require<bool>("depthQualityKnown"));
        Assert.Equal(0.7d, quality.Outputs["confidence"].Require<double>("confidence"), 9);
        Assert.True(quality.Outputs["confidenceKnown"].Require<bool>("confidenceKnown"));
        var coordinate = VisionCoordinate.Parse(quality.Outputs["coordinateJson"].Require<string>("coordinateJson"));
        Assert.Equal(0.7d, coordinate.Uncertainty.Confidence ?? 0d, 9);
        await Fail("""{"z":3,"depthQuality":1.2}""", "invalidParameter");
        await Fail("""{"z":3,"confidence":0}""", "invalidParameter");
    }

    [Fact]
    public async Task PointCloudBatch_ValidatesPerPointAndEmitsUnifiedArrayAndDetails()
    {
        var batch = await Run("""{"frame":"Camera","unit":"mm","pointsJson":"[[0,0,0],[1,2,3]]"}""");
        Assert.Equal(2L, batch.Outputs["pointCount"].Require<long>("pointCount"));
        using (var cloud = JsonDocument.Parse(batch.Outputs["pointCloudJson"].Require<string>("pointCloudJson")))
        {
            Assert.Equal(2, cloud.RootElement.GetArrayLength());
            Assert.Equal("Camera", cloud.RootElement[1].GetProperty("frame").GetString());
            Assert.Equal(3d, cloud.RootElement[1].GetProperty("z").GetDouble(), 9);
        }
        using (var detailDoc = JsonDocument.Parse(batch.Outputs["pointCloudDetailsJson"].Require<string>("pointCloudDetailsJson")))
        {
            Assert.Equal(2, detailDoc.RootElement.GetArrayLength());
            Assert.Equal(1, detailDoc.RootElement[1].GetProperty("index").GetInt32());
            Assert.True(detailDoc.RootElement[1].GetProperty("valid").GetBoolean());
        }
        Assert.True(batch.Outputs["valid"].Require<bool>("valid"));
        Assert.False(batch.Outputs.ContainsKey("point"));

        // Mark invalid depth only affects matching points; envelope valid becomes false.
        var marked = await Run("""{"frame":"Camera","unit":"mm","pointsJson":"[[0,0,0],[1,2,3]]","invalidDepthValuesJson":"[0]","invalidDepthPolicy":"markInvalid"}""");
        Assert.False(marked.Outputs["valid"].Require<bool>("valid"));
        using (var cloud = JsonDocument.Parse(marked.Outputs["pointCloudJson"].Require<string>("pointCloudJson")))
        {
            Assert.False(cloud.RootElement[0].GetProperty("valid").GetBoolean());
            Assert.True(cloud.RootElement[1].GetProperty("valid").GetBoolean());
        }
        await Fail("""{"frame":"Camera","unit":"mm","pointsJson":"[[0,0,0]]","invalidDepthValuesJson":"[0]"}""", "invalidDepth");
        await Fail("""{"frame":"Camera","unit":"mm","pointsJson":"[[1,2,-1]]"}""", "negativeDepth");

        // Object entries with per-point depthQuality/confidence/valid.
        var objects = await Run("""{"frame":"Camera","unit":"mm","pointsJson":"[{\"x\":1,\"y\":2,\"z\":3,\"depthQuality\":0.5,\"confidence\":0.8,\"valid\":false}]"}""");
        Assert.False(objects.Outputs["valid"].Require<bool>("valid"));
        using var details2 = JsonDocument.Parse(objects.Outputs["pointCloudDetailsJson"].Require<string>("pointCloudDetailsJson"));
        Assert.Equal(0.5d, details2.RootElement[0].GetProperty("depthQuality").GetDouble(), 9);
        Assert.Equal(0.8d, details2.RootElement[0].GetProperty("confidence").GetDouble(), 9);
        Assert.False(details2.RootElement[0].GetProperty("valid").GetBoolean());

        await Fail("""{"frame":"Camera","unit":"mm","pointsJson":"not-json"}""", "invalidCloud");
        await Fail("""{"frame":"Camera","unit":"mm","pointsJson":"[[1,2]]"}""", "invalidCloud");
    }

    [Fact]
    public async Task TransformChain_ChainsRigidTransformsWithStrictContinuity()
    {
        var chainJson = Chain(
            Rigid("Camera", "Workpiece", 10, 0, 0),
            Rigid("Workpiece", "RobotBase", 0, 20, 0));
        var parameters = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["x"] = 1, ["y"] = 2, ["z"] = 3, ["frame"] = "Camera", ["unit"] = "mm", ["transformChainJson"] = chainJson
        });
        var result = await Run(parameters);
        Assert.Equal(11d, result.Outputs["x"].Require<double>("x"), 9);
        Assert.Equal(22d, result.Outputs["y"].Require<double>("y"), 9);
        Assert.Equal(3d, result.Outputs["z"].Require<double>("z"), 9);
        Assert.Equal("RobotBase", result.Outputs["frame"].Require<string>("frame"));
        Assert.Equal("Camera", result.Outputs["inputFrame"].Require<string>("inputFrame"));
        Assert.Equal("Camera -> Workpiece -> RobotBase", result.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal("Camera", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("RobotBase", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.True(result.Outputs["chainApplied"].Require<bool>("chainApplied"));
        Assert.Equal(2L, result.Outputs["chainStepCount"].Require<long>("chainStepCount"));
        Assert.True(result.Outputs["residual"].Require<double>("residual") < 1e-12);
        Assert.Equal("RobotBase", result.Outputs["point"].Require<VisionCoordinatePoint3D>("point").Frame);

        await Fail(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["x"] = 1, ["y"] = 2, ["z"] = 3, ["frame"] = "Camera", ["unit"] = "mm",
            ["transformChainJson"] = Chain(Rigid("Other", "RobotBase", 1, 0, 0))
        }), "chainFrameMismatch");
        await Fail(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["x"] = 1, ["y"] = 2, ["z"] = 3, ["frame"] = "Camera", ["unit"] = "mm",
            ["transformChainJson"] = Chain(Rigid("Camera", "Workpiece", 1, 0, 0, unit: "cm"))
        }), "chainUnitMismatch");
        await Fail(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["x"] = 1, ["y"] = 2, ["z"] = 3, ["frame"] = "Camera", ["unit"] = "mm",
            ["transformChainJson"] = Chain(Rigid("Camera", "Workpiece", 1, 0, 0), Rigid("Other", "RobotBase", 1, 0, 0))
        }), "chainFrameMismatch");
        await Fail(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["x"] = 1, ["y"] = 2, ["z"] = 3, ["frame"] = "Camera", ["unit"] = "mm",
            ["transformChainJson"] = JsonSerializer.Serialize(new[]
            {
                new { sourceFrame = "Camera", targetFrame = "RobotBase", unit = "mm", matrix = new[] { 2d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 } }
            })
        }), "invalidChain");
    }

    [Fact]
    public async Task Covariance_IsParsedValidatedAndPropagatedThroughRotation()
    {
        var covariance = """{"x":1,"y":2,"z":3,"frame":"Camera","unit":"mm","covarianceJson":"[0.04,0,0,0,0.09,0,0,0,0.16]"}""";
        var plain = await Run(covariance);
        Assert.True(plain.Outputs["covarianceKnown"].Require<bool>("covarianceKnown"));
        var point = plain.Outputs["point"].Require<VisionCoordinatePoint3D>("point");
        Assert.Equal(0.2d, point.Uncertainty!.Value.SigmaX, 9);
        Assert.Equal(0.3d, point.Uncertainty!.Value.SigmaY, 9);
        Assert.Equal(0.4d, point.Uncertainty!.Value.SigmaZ, 9);
        using (var matrix = JsonDocument.Parse(plain.Outputs["covarianceJson"].Require<string>("covarianceJson")))
        {
            Assert.Equal(0.04d, matrix.RootElement[0][0].GetDouble(), 9);
            Assert.Equal(0.16d, matrix.RootElement[2][2].GetDouble(), 9);
        }

        // Rotate 90° about Z then translate: R*C*R^T swaps X/Y variances (off-diagonals remain 0).
        var parameters = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["x"] = 1, ["y"] = 2, ["z"] = 3, ["frame"] = "Camera", ["unit"] = "mm",
            ["covarianceJson"] = "[0.04,0,0,0,0.09,0,0,0,0.16]",
            ["transformChainJson"] = Chain(Rigid("Camera", "RobotBase", 10, 20, 0, 90))
        });
        var rotated = await Run(parameters);
        var rotatedPoint = rotated.Outputs["point"].Require<VisionCoordinatePoint3D>("point");
        Assert.Equal(0.3d, rotatedPoint.Uncertainty!.Value.SigmaX, 9);
        Assert.Equal(0.2d, rotatedPoint.Uncertainty!.Value.SigmaY, 9);
        Assert.Equal(0.4d, rotatedPoint.Uncertainty!.Value.SigmaZ, 9);
        using var rotatedCov = JsonDocument.Parse(rotated.Outputs["covarianceJson"].Require<string>("covarianceJson"));
        Assert.Equal(0.09d, rotatedCov.RootElement[0][0].GetDouble(), 9);
        Assert.Equal(0.04d, rotatedCov.RootElement[1][1].GetDouble(), 9);

        // Sigma-only input expands into a diagonal covariance.
        var sigma = await Run("""{"x":1,"y":2,"z":3,"frame":"Camera","unit":"mm","sigmaX":0.3,"sigmaY":0.4}""");
        Assert.True(sigma.Outputs["covarianceKnown"].Require<bool>("covarianceKnown"));
        using (var cov = JsonDocument.Parse(sigma.Outputs["covarianceJson"].Require<string>("covarianceJson")))
        {
            Assert.Equal(0.09d, cov.RootElement[0][0].GetDouble(), 9);
            Assert.Equal(0.16d, cov.RootElement[1][1].GetDouble(), 9);
        }
        var unknown = await Run("""{"x":1,"y":2,"z":3,"frame":"Camera","unit":"mm"}""");
        Assert.False(unknown.Outputs["covarianceKnown"].Require<bool>("covarianceKnown"));

        await Fail("""{"z":3,"frame":"Camera","unit":"mm","covarianceJson":"[0.04,0.01,0,0,0.09,0,0,0,0.16]"}""", "covarianceInvalid");
        await Fail("""{"z":3,"frame":"Camera","unit":"mm","covarianceJson":"[0.04,0.01,0,0.01,0.09,0,0,0,-1]"}""", "covarianceInvalid");
        await Fail("""{"z":3,"frame":"Camera","unit":"mm","covarianceJson":"[0.04,0,0,0,0.09]"}""", "covarianceInvalid");
        await Fail("""{"z":3,"frame":"Camera","unit":"mm","sigmaX":0.2,"covarianceJson":"[1,0,0,0,1,0,0,0,1]"}""", "conflictingInputs");

        // Batch mode applies the chain and covariance as well.
        var batch = await Run(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["frame"] = "Camera", ["unit"] = "mm", ["pointsJson"] = "[[1,2,3]]",
            ["transformChainJson"] = Chain(Rigid("Camera", "RobotBase", 10, 0, 0))
        }));
        using var cloud = JsonDocument.Parse(batch.Outputs["pointCloudJson"].Require<string>("pointCloudJson"));
        Assert.Equal(11d, cloud.RootElement[0].GetProperty("x").GetDouble(), 9);
        Assert.Equal("RobotBase", cloud.RootElement[0].GetProperty("frame").GetString());
    }
}
