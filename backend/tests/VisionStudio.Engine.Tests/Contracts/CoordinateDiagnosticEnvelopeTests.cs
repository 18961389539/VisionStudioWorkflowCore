using System.Collections.Immutable;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 坐标节点统一异常与诊断输出契约（2026-12-18）：
/// 所有 coordinate.* 节点统一输出 valid / found / errorCode / warningCount / sourceFrame / targetFrame /
/// unit / transformPath / conditionNumber / residual / diagnosticsJson；失败统一以
/// <c>{nodeType} errorCode={code}: …</c> 并附结构化诊断抛出（仍是 InvalidOperationException）。
/// frameTree 没有单一 sourceFrame/targetFrame，刻意不声明这两个端口。
/// </summary>
public sealed class CoordinateDiagnosticEnvelopeTests
{
    private static readonly Dictionary<string, VisionDataType> UnifiedTypes = new(StringComparer.Ordinal)
    {
        ["valid"] = VisionDataType.Boolean,
        ["found"] = VisionDataType.Boolean,
        ["errorCode"] = VisionDataType.String,
        ["warningCount"] = VisionDataType.Integer,
        ["sourceFrame"] = VisionDataType.String,
        ["targetFrame"] = VisionDataType.String,
        ["unit"] = VisionDataType.String,
        ["transformPath"] = VisionDataType.String,
        ["conditionNumber"] = VisionDataType.Double,
        ["residual"] = VisionDataType.Double,
        ["diagnosticsJson"] = VisionDataType.String
    };

    private static readonly string[] FrameTreePorts =
        ["valid", "found", "errorCode", "warningCount", "unit", "transformPath", "conditionNumber", "residual", "diagnosticsJson"];

    private const string TreeParams = """{"transformsJson":"[{\"sourceFrame\":\"Workpiece\",\"targetFrame\":\"Fixture\",\"unit\":\"mm\",\"x\":100,\"y\":0,\"angleDeg\":0},{\"sourceFrame\":\"Fixture\",\"targetFrame\":\"RobotBase\",\"unit\":\"mm\",\"x\":50,\"y\":0,\"angleDeg\":0}]"}""";

    private static NodeDefinition Def(string type, string json = "{}")
        => new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static VisionTransform2D Rigid(string source = "Workpiece", string target = "RobotBase")
        => VisionTransform2DMath.Rigid(source, target, "mm", 10, 20, 0);

    private static VisionFrameTree2D Tree() => new(
    [
        VisionTransform2DMath.Rigid("Workpiece", "Fixture", "mm", 100, 0, 0),
        VisionTransform2DMath.Rigid("Fixture", "RobotBase", "mm", 50, 0, 0)
    ]);

    private static VisionTransform3D Identity3D(string source, string target) => new(source, target, "mm",
        ImmutableArray.Create(1d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1));

    private static IVisionNodeExecutor[] Executors() =>
    [
        new TransformPointNode(), new TransformCoordinatePoint3DNode(), new TransformLineNode(), new TransformPoseNode(),
        new CoordinatePointNode(), new CoordinatePoint3DNode(), new CoordinateDistanceNode(),
        new ConstantTransformNode(), new InverseTransformNode(), new ComposeTransformNode(), new FrameTreeNode(),
        new ResolveFrameTransformNode(), new CoordinatePoseNode(), new PoseToTransformNode(),
        new TransformCoordinatePointNode(), new TransformCoordinatePoseNode(), new AffineTransformNode()
    ];

    private static (Dictionary<string, VisionValue> Inputs, string Parameters) Sample(string type) => type switch
    {
        "coordinate.transformPoint" => (new() { ["point"] = VisionValue.Point(new VisionPoint2D(1, 2)), ["transform"] = VisionValue.Transform(Rigid("ImagePixel", "Workpiece")) }, """{"sourceImageId":"cam-1"}"""),
        "coordinate.transformPoint3D" => (new() { ["point"] = VisionValue.CoordinatePoint3D(new VisionCoordinatePoint3D(1, 2, 3, "Workpiece", "mm")), ["transform"] = VisionValue.Transform3D(Identity3D("Workpiece", "RobotBase")) }, """{"sourceImageId":"cam-1"}"""),
        "coordinate.transformLine" => (new() { ["line"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(3, 4))), ["transform"] = VisionValue.Transform(Rigid()) }, "{}"),
        "coordinate.transformPose" => (new() { ["pose"] = VisionValue.Pose(new VisionPose2D(1, 2, 15)), ["transform"] = VisionValue.Transform(Rigid()) }, "{}"),
        "coordinate.point" => (new(), """{"x":3,"y":4}"""),
        "coordinate.point3D" => (new(), """{"x":3,"y":4,"z":5}"""),
        "coordinate.distance" => (new()
        {
            ["pointA"] = VisionValue.CoordinatePoint(new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm")),
            ["pointB"] = VisionValue.CoordinatePoint(new VisionCoordinatePoint2D(3, 4, "Workpiece", "mm"))
        }, "{}"),
        "coordinate.transformConstant" => (new(), "{}"),
        "coordinate.transformInverse" => (new() { ["transform"] = VisionValue.Transform(Rigid()) }, "{}"),
        "coordinate.transformCompose" => (new()
        {
            ["transformA"] = VisionValue.Transform(VisionTransform2DMath.Rigid("Workpiece", "Fixture", "mm", 100, 0, 0)),
            ["transformB"] = VisionValue.Transform(VisionTransform2DMath.Rigid("Fixture", "RobotBase", "mm", 50, 0, 0))
        }, "{}"),
        "coordinate.frameTree" => (new(), TreeParams),
        "coordinate.frameResolve" => (new() { ["tree"] = VisionValue.FrameTree(Tree()) }, """{"sourceFrame":"Workpiece","targetFrame":"RobotBase"}"""),
        "coordinate.pose" => (new(), """{"x":1,"y":2,"thetaDeg":30}"""),
        "coordinate.poseToTransform" => (new() { ["pose"] = VisionValue.CoordinatePose(new VisionCoordinatePose2D(5, 6, 30, "RobotBase", "mm")) }, "{}"),
        "coordinate.transformCoordinatePoint" => (new() { ["point"] = VisionValue.CoordinatePoint(new VisionCoordinatePoint2D(1, 2, "Workpiece", "mm")), ["transform"] = VisionValue.Transform(Rigid()) }, "{}"),
        "coordinate.transformCoordinatePose" => (new() { ["pose"] = VisionValue.CoordinatePose(new VisionCoordinatePose2D(1, 2, 10, "Workpiece", "mm")), ["transform"] = VisionValue.Transform(Rigid()) }, "{}"),
        "coordinate.transformAffine" => (new(), "{}"),
        _ => throw new InvalidOperationException($"No sample inputs for {type}.")
    };

    [Fact]
    public void Catalog_CoordinateNodesDeclareTheUnifiedEnvelope()
    {
        var items = BuiltInNodeCatalog.Items.Where(item => item.Category == "Coordinate").ToArray();
        // 新增坐标节点（如 coordinate.pose3D）同样必须带信封；只锁定下界，避免每加一个节点就改测试。
        Assert.True(items.Length >= 17, $"Coordinate 分类节点数 {items.Length} 少于基线 17。");
        foreach (var item in items)
        {
            var outputs = item.Outputs.ToDictionary(port => port.Name, StringComparer.OrdinalIgnoreCase);
            var expected = item.Type == "coordinate.frameTree" ? FrameTreePorts : UnifiedTypes.Keys.ToArray();
            foreach (var name in expected)
            {
                Assert.True(outputs.ContainsKey(name), $"{item.Type} 缺少统一输出端口 '{name}'。");
                Assert.Equal(UnifiedTypes[name], outputs[name].DataType);
            }
            if (item.Type == "coordinate.frameTree")
            {
                Assert.False(outputs.ContainsKey("sourceFrame"));
                Assert.False(outputs.ContainsKey("targetFrame"));
            }
        }
    }

    [Fact]
    public async Task Dispatcher_EveryCoordinateNodeEmitsTheEnvelope()
    {
        using var registry = new VisionNodeRegistry();
        foreach (var executor in Executors())
            registry.Register(BuiltInNodeCatalog.Require(executor.Type), executor, "test");
        var dispatcher = new VisionNodeDispatcher(registry);

        foreach (var executor in Executors())
        {
            var (inputs, parameters) = Sample(executor.Type);
            var result = await dispatcher.ExecuteAsync(Def(executor.Type, parameters), inputs, null, CancellationToken.None);

            var expected = executor.Type == "coordinate.frameTree" ? FrameTreePorts : UnifiedTypes.Keys.ToArray();
            foreach (var name in expected)
            {
                Assert.True(result.Outputs.ContainsKey(name), $"{executor.Type} 没有输出 '{name}'。");
                Assert.Equal(UnifiedTypes[name], result.Outputs[name].Type);
            }

            Assert.True(result.Outputs["valid"].Require<bool>("valid"), executor.Type);
            Assert.True(result.Outputs["found"].Require<bool>("found"), executor.Type);
            Assert.Equal("none", result.Outputs["errorCode"].Require<string>("errorCode"));
            Assert.True(result.Outputs["warningCount"].Require<long>("warningCount") >= 0);
            Assert.True(result.Outputs["conditionNumber"].Require<double>("conditionNumber") >= 0);
            Assert.True(result.Outputs["residual"].Require<double>("residual") >= 0);

            var diagnosticsJson = result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson");
            Assert.Equal(diagnosticsJson, result.Outputs["diagnostics"].Require<string>("diagnostics"));
            using var document = JsonDocument.Parse(diagnosticsJson);
            var root = document.RootElement;
            Assert.Equal(executor.Type, root.GetProperty("node").GetString());
            Assert.True(root.GetProperty("valid").GetBoolean());
            Assert.True(root.GetProperty("found").GetBoolean());
            Assert.Equal("none", root.GetProperty("errorCode").GetString());
            Assert.Equal(result.Outputs["warningCount"].Require<long>("warningCount"), root.GetProperty("warningCount").GetInt64());
            Assert.Equal(result.Outputs["conditionNumber"].Require<double>("conditionNumber"), root.GetProperty("conditionNumber").GetDouble(), 9);
            Assert.Equal(result.Outputs["residual"].Require<double>("residual"), root.GetProperty("residual").GetDouble(), 9);
            Assert.Equal(result.Outputs["transformPath"].Require<string>("transformPath"), root.GetProperty("transformPath").GetString());
            Assert.True(root.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array);
        }
    }

    [Fact]
    public async Task Envelope_ReportsWarningsValidityAndFramePaths()
    {
        var unverified = await new CoordinatePointNode().ExecuteAsync(
            Ctx(new()), Def("coordinate.point", """{"x":3,"y":4,"frame":"Workpiece","unit":"mm"}"""), CancellationToken.None);
        Assert.Equal(1, unverified.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Contains("unverified-frame", unverified.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.Equal("Workpiece", unverified.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("Workpiece", unverified.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.Equal("Workpiece", unverified.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal("mm", unverified.Outputs["unit"].Require<string>("unit"));

        var verified = await new CoordinatePointNode().ExecuteAsync(
            Ctx(new() { ["tree"] = VisionValue.FrameTree(Tree()) }),
            Def("coordinate.point", """{"x":3,"y":4,"frame":"Workpiece","unit":"mm"}"""), CancellationToken.None);
        Assert.Equal(0, verified.Outputs["warningCount"].Require<long>("warningCount"));

        var invalid = await new CoordinatePointNode().ExecuteAsync(
            Ctx(new() { ["tree"] = VisionValue.FrameTree(Tree()) }),
            Def("coordinate.point", """{"x":3,"y":4,"frame":"Workpiece","unit":"mm","valid":false}"""), CancellationToken.None);
        Assert.False(invalid.Outputs["valid"].Require<bool>("valid"));
        Assert.Equal(1, invalid.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Contains("invalid-coordinate", invalid.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        using (var invalidJson = JsonDocument.Parse(invalid.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson")))
            Assert.False(invalidJson.RootElement.GetProperty("valid").GetBoolean());

        var mirrored = new VisionTransform2D("ImagePixel", "RobotBase", "mm", -1, 0, 0, 0, 1, 0, 0, 0, 1, "mm");
        var reflected = await new TransformPoseNode().ExecuteAsync(
            Ctx(new() { ["pose"] = VisionValue.Pose(new VisionPose2D(2, 3, 10)), ["transform"] = VisionValue.Transform(mirrored) }),
            Def("coordinate.transformPose", """{"allowReflection":true}"""), CancellationToken.None);
        Assert.True(reflected.Outputs["handednessChanged"].Require<bool>("handednessChanged"));
        Assert.Equal("ImagePixel -> RobotBase", reflected.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Contains("handedness-changed", reflected.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));

        var resolved = await new ResolveFrameTransformNode().ExecuteAsync(
            Ctx(new() { ["tree"] = VisionValue.FrameTree(Tree()) }),
            Def("coordinate.frameResolve", """{"sourceFrame":"Workpiece","targetFrame":"RobotBase"}"""), CancellationToken.None);
        Assert.Equal("Workpiece -> Fixture -> RobotBase", resolved.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal("Workpiece", resolved.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("RobotBase", resolved.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.Equal("mm", resolved.Outputs["unit"].Require<string>("unit"));
        Assert.True(resolved.Outputs["conditionNumber"].Require<double>("conditionNumber") >= 1);

        var rigid = VisionTransform2DMath.Rigid("Workpiece", "RobotBase", "mm", 10, 20, 30);
        var inverse = await new InverseTransformNode().ExecuteAsync(
            Ctx(new() { ["transform"] = VisionValue.Transform(rigid) }), Def("coordinate.transformInverse"), CancellationToken.None);
        Assert.True(inverse.Outputs["residual"].Require<double>("residual") < 1e-9);
        Assert.Equal(CoordinateValidation.ConditionNumber(rigid), inverse.Outputs["conditionNumber"].Require<double>("conditionNumber"), 9);
        Assert.Equal("RobotBase -> Workpiece", inverse.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.Equal("mm", inverse.Outputs["unit"].Require<string>("unit"));
        Assert.Contains("inputMatrix", inverse.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
    }

    [Fact]
    public async Task FrameTree_DuplicateEdgesWarnAndOmitFramePair()
    {
        const string duplicate = """{"transformsJson":"[{\"sourceFrame\":\"A\",\"targetFrame\":\"B\",\"unit\":\"mm\",\"x\":10,\"y\":0,\"angleDeg\":0},{\"sourceFrame\":\"A\",\"targetFrame\":\"B\",\"unit\":\"mm\",\"x\":10,\"y\":0,\"angleDeg\":0}]"}""";
        var result = await new FrameTreeNode().ExecuteAsync(Ctx(new()), Def("coordinate.frameTree", duplicate), CancellationToken.None);
        Assert.Equal(1L, result.Outputs["transformCount"].Require<long>("transformCount"));
        Assert.Equal(1, result.Outputs["warningCount"].Require<long>("warningCount"));
        Assert.Contains("duplicate-edges-removed", result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(string.Empty, result.Outputs["transformPath"].Require<string>("transformPath"));
        Assert.False(result.Outputs.ContainsKey("sourceFrame"));
        Assert.False(result.Outputs.ContainsKey("targetFrame"));
        Assert.True(result.Outputs["conditionNumber"].Require<double>("conditionNumber") >= 1);
        Assert.True(result.Outputs["residual"].Require<double>("residual") >= 0);
    }

    [Fact]
    public async Task Failure_CarriesErrorCodeAndStructuredFailureDiagnostics()
    {
        var emptyFrame = await Fail(new CoordinatePointNode(), new(), """{"frame":""}""");
        Assert.Contains("errorCode=invalidFrame:", emptyFrame.Message);

        var nonFinite = await Fail(new CoordinatePointNode(), new() { ["x"] = VisionValue.Double(double.NaN) }, "{}");
        Assert.Contains("errorCode=nonFinite:", nonFinite.Message);

        var frameMismatch = await Fail(new TransformCoordinatePoint3DNode(), new()
        {
            ["point"] = VisionValue.CoordinatePoint3D(new VisionCoordinatePoint3D(1, 2, 3, "Camera", "mm")),
            ["transform"] = VisionValue.Transform3D(Identity3D("Workpiece", "RobotBase"))
        }, "{}");
        Assert.Contains("errorCode=frameMismatch:", frameMismatch.Message);

        var mirrored = await Fail(new TransformPoseNode(), new()
        {
            ["pose"] = VisionValue.Pose(new VisionPose2D(2, 3, 10)),
            ["transform"] = VisionValue.Transform(new VisionTransform2D("ImagePixel", "RobotBase", "mm", -1, 0, 0, 0, 1, 0, 0, 0, 1, "mm"))
        }, "{}");
        Assert.Contains("errorCode=handednessChanged:", mirrored.Message);

        var singular = await Fail(new InverseTransformNode(), new()
        {
            ["transform"] = VisionValue.Transform(new VisionTransform2D("A", "B", "mm", 0, 0, 0, 0, 0, 0, 0, 0, 0, "mm"))
        }, "{}");
        Assert.Contains("errorCode=degenerateTransform:", singular.Message);

        var unknownFrame = await Fail(new ResolveFrameTransformNode(),
            new() { ["tree"] = VisionValue.FrameTree(Tree()) }, """{"sourceFrame":"Workpiece","targetFrame":"Nowhere"}""");
        Assert.Contains("errorCode=unknownFrame:", unknownFrame.Message);

        var distanceMismatch = await Fail(new CoordinateDistanceNode(), new()
        {
            ["pointA"] = VisionValue.CoordinatePoint(new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm")),
            ["pointB"] = VisionValue.CoordinatePoint(new VisionCoordinatePoint2D(1, 1, "RobotBase", "cm"))
        }, "{}");
        Assert.Contains("errorCode=frameMismatch:", distanceMismatch.Message);
    }

    private static async Task<InvalidOperationException> Fail(IVisionNodeExecutor executor, Dictionary<string, VisionValue> inputs, string parameters)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await executor.ExecuteAsync(Ctx(inputs), Def(executor.Type, parameters), CancellationToken.None));
        var prefix = $"{executor.Type} errorCode=";
        Assert.StartsWith(prefix, error.Message);
        var rest = error.Message[prefix.Length..];
        var separator = rest.IndexOf(':');
        Assert.True(separator > 0, $"异常消息缺少 errorCode 分隔符：{error.Message}");
        var code = rest[..separator];
        Assert.NotEqual("none", code);
        Assert.Contains($"\"errorCode\":\"{code}\"", error.Message);
        Assert.Contains("\"valid\":false", error.Message);
        Assert.Contains("\"found\":false", error.Message);
        return error;
    }
}
