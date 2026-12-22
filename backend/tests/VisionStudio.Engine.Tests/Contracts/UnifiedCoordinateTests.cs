using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine;
using VisionStudio.Engine.Nodes;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// 统一坐标契约回归：x/y/z/frame/unit/timestamp/valid/uncertainty 与坐标系定义
/// （origin/axes/handedness）必须在序列化、变换和插件 IPC 之间完整传递。
/// </summary>
public sealed class UnifiedCoordinateTests
{
    private static NodeDefinition Def(string type, string json = "{}") =>
        new("test", type, null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));

    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue>? inputs = null) =>
        new(inputs ?? new Dictionary<string, VisionValue>());

    [Fact]
    public void PublishedExample_RoundTripsThroughCanonicalJson()
    {
        var coordinate = UnifiedCoordinateContract.ParseExample();
        Assert.Equal(120.5, coordinate.X);
        Assert.Equal("camera_1", coordinate.Frame);
        Assert.Equal("px", coordinate.Unit);
        Assert.True(coordinate.Valid);
        Assert.Equal(0.02, coordinate.Uncertainty.SigmaX, 6);

        using var json = JsonDocument.Parse(coordinate.ToJson());
        var root = json.RootElement;
        foreach (var field in new[] { "x", "y", "z", "frame", "unit", "timestamp", "valid", "uncertainty" })
            Assert.True(root.TryGetProperty(field, out _), $"unified coordinate JSON must contain '{field}'");
        Assert.True(root.GetProperty("uncertainty").TryGetProperty("sigmaX", out _));
        Assert.True(root.GetProperty("uncertainty").TryGetProperty("sigmaY", out _));
        Assert.True(root.GetProperty("uncertainty").TryGetProperty("sigmaZ", out _));

        var parsed = VisionCoordinate.Parse(coordinate.ToJson());
        Assert.Equal(coordinate, parsed);
    }

    [Fact]
    public void CalibrationProvenance_IsCarriedAndOmittedWhenUnset()
    {
        var coordinate = VisionCoordinate.Create(1, 2, 0, "Workpiece", "mm")
            .WithCalibration("cam-extrinsic", "v3");
        using var json = JsonDocument.Parse(coordinate.ToJson());
        Assert.Equal("cam-extrinsic", json.RootElement.GetProperty("calibrationId").GetString());
        Assert.Equal("v3", json.RootElement.GetProperty("calibrationVersion").GetString());
        Assert.Equal("v3", VisionCoordinate.Parse(coordinate.ToJson()).CalibrationVersion);

        // 未标定的字面点不带标定字段（向后兼容：null 不序列化）。
        using var plain = JsonDocument.Parse(VisionCoordinate.Create(1, 2, 0, "Workpiece", "mm").ToJson());
        Assert.False(plain.RootElement.TryGetProperty("calibrationId", out _));
        Assert.False(plain.RootElement.TryGetProperty("calibrationVersion", out _));
    }

    [Fact]
    public void FrameContract_RequiresOriginAxesAndHandedness()
    {
        var contract = VisionFrameContract.Parse("""
            {"name":"camera_1","unit":"px","origin":"top-left pixel center",
             "xAxis":"+image right","yAxis":"+image down","zAxis":"n/a","handedness":"LeftHanded"}
            """);
        Assert.Equal("camera_1", contract.Name);
        Assert.Equal(VisionCoordinateHandedness.LeftHanded, contract.Handedness);
        Assert.Contains("origin", contract.ToJson());

        Assert.Throws<InvalidOperationException>(() => VisionFrameContract.Parse("""
            {"name":"camera_1","unit":"px","origin":"","xAxis":"+X","yAxis":"+Y","zAxis":"+Z"}
            """));
        Assert.Throws<InvalidOperationException>(() => VisionFrameContract.Parse("""
            {"name":"camera_1","unit":"px","origin":"o","xAxis":"+X","yAxis":"+Y","zAxis":"+Z","unitPerPixel":0}
            """));
    }

    [Fact]
    public void TransformApply_PreservesTimestampValidityAndPropagatesSigma()
    {
        var timestamp = DateTimeOffset.Parse("2026-12-18T10:00:00Z");
        var point = new VisionCoordinatePoint2D(1, 2, "ImagePixel", "mm", 0, timestamp, false,
            new VisionCoordinateUncertainty(0.1, 0.2, 0.3));
        var rigid = VisionTransform2DMath.Rigid("ImagePixel", "Workpiece", "mm", 10, 20, 0);
        var moved = VisionTransform2DMath.Apply(rigid, point);
        Assert.Equal(11, moved.X, 6);
        Assert.Equal(timestamp, moved.Timestamp);
        Assert.False(moved.Valid);
        Assert.Equal(0.1, moved.Uncertainty!.Value.SigmaX, 6);

        // A 2x scale doubles positional sigma through the Jacobian; sigmaZ is unchanged by a planar map.
        var scale = new VisionTransform2D("ImagePixel", "Workpiece", "mm", 2, 0, 0, 0, 2, 0, 0, 0, 1, "mm");
        var scaled = VisionTransform2DMath.Apply(scale, point);
        Assert.Equal(0.2, scaled.Uncertainty!.Value.SigmaX, 6);
        Assert.Equal(0.4, scaled.Uncertainty!.Value.SigmaY, 6);
        Assert.Equal(0.3, scaled.Uncertainty!.Value.SigmaZ, 6);
    }

    [Fact]
    public void Validation_RejectsNonUtcTimestampsAndMalformedUncertainty()
    {
        Assert.Throws<InvalidOperationException>(() => CoordinateValidation.RequireCoordinateMetadata(
            DateTimeOffset.Parse("2026-12-18T18:00:00+08:00"), true, null, "point"));
        Assert.Throws<InvalidOperationException>(() => CoordinateValidation.RequireCoordinateMetadata(
            null, true, new VisionCoordinateUncertainty(-1, 0, 0), "point"));
        var invalid = new VisionCoordinatePoint2D(1, 2, "F", "mm", 0, null, false, null);
        CoordinateValidation.RequireFinitePoint(invalid, "point"); // valid=false is a stamp, not an error
    }

    [Fact]
    public async Task CoordinatePointNode_StampsUnifiedMetadataAndFrameContract()
    {
        var parameters = """
            {"x":3,"y":4,"frame":"Workpiece","unit":"mm",
             "timestamp":"2026-12-18T10:00:00Z","valid":true,
             "sigmaX":0.01,"sigmaY":0.02,"sigmaZ":0,
             "frameContractJson":"{\"name\":\"Workpiece\",\"unit\":\"mm\",\"origin\":\"fixture datum A\",\"xAxis\":\"+X\",\"yAxis\":\"+Y\",\"zAxis\":\"n/a\",\"handedness\":\"RightHanded\"}"}
            """;
        var result = await new CoordinatePointNode().ExecuteAsync(Ctx(), Def("coordinate.point", parameters), CancellationToken.None);
        var coordinateJson = (string)result.Outputs["coordinateJson"].Value!;
        var coordinate = VisionCoordinate.Parse(coordinateJson);
        Assert.Equal(3, coordinate.X);
        Assert.Equal("Workpiece", coordinate.Frame);
        Assert.Equal(DateTimeOffset.Parse("2026-12-18T10:00:00Z"), coordinate.Timestamp);
        Assert.True(coordinate.Valid);
        Assert.Equal(0.02, coordinate.Uncertainty.SigmaY, 6);
        var contract = VisionFrameContract.Parse((string)result.Outputs["frameContractJson"].Value!);
        Assert.Equal("fixture datum A", contract.Origin);
        Assert.Equal(VisionCoordinateHandedness.RightHanded, contract.Handedness);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePointNode().ExecuteAsync(Ctx(), Def("coordinate.point",
                """{"frame":"Workpiece","unit":"mm","timestamp":"2026-12-18T10:00:00+08:00"}"""), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePointNode().ExecuteAsync(Ctx(), Def("coordinate.point",
                """{"frame":"Workpiece","unit":"mm","frameContractJson":"{\"name\":\"Other\",\"unit\":\"mm\",\"origin\":\"o\",\"xAxis\":\"X\",\"yAxis\":\"Y\",\"zAxis\":\"Z\"}"}"""), CancellationToken.None));
    }

    [Fact]
    public async Task FrameToFrameTransform_KeepsMetadataThroughNodeExecution()
    {
        var timestamp = DateTimeOffset.Parse("2026-12-18T10:00:00Z");
        var point = new VisionCoordinatePoint2D(1, 2, "Workpiece", "mm", 0, timestamp, false,
            new VisionCoordinateUncertainty(0.5, 0.25, 0));
        var transform = VisionTransform2DMath.Rigid("Workpiece", "RobotBase", "mm", 100, 0, 0);
        var result = await new TransformCoordinatePointNode().ExecuteAsync(
            Ctx(new() { ["point"] = VisionValue.CoordinatePoint(point), ["transform"] = VisionValue.Transform(transform) }),
            Def("coordinate.transformCoordinatePoint"), CancellationToken.None);
        var moved = (VisionCoordinatePoint2D)result.Outputs["point"].Value!;
        Assert.Equal(101, moved.X, 6);
        Assert.Equal(timestamp, moved.Timestamp);
        Assert.False(moved.Valid);
        Assert.Equal(0.5, moved.Uncertainty!.Value.SigmaX, 6);
        Assert.Equal(timestamp, VisionCoordinate.Parse((string)result.Outputs["coordinateJson"].Value!).Timestamp);
    }

    [Fact]
    public void RobotTarget_UsesTheSameUnifiedContract()
    {
        var timestamp = DateTimeOffset.Parse("2026-12-18T10:00:00Z");
        var target = new VisionRobotTarget2D(10, 20, 90, "RobotBase", "mm", "ABB", "guided",
            0, timestamp, true, new VisionCoordinateUncertainty(0.1, 0.2, 0));
        var unified = target.ToUnified();
        Assert.Equal(timestamp, unified.Timestamp);
        Assert.Equal("RobotBase", unified.Frame);
        Assert.Equal(0.2, unified.Uncertainty.SigmaY, 6);
        var legacy = new VisionRobotTarget2D(1, 2, 0, "F", "mm", "ABB", "guided"); // legacy constructor still valid
        Assert.Equal(0, legacy.Z);
        Assert.True(legacy.Valid);
        Assert.Null(legacy.Timestamp);
    }

    [Fact]
    public void WorkerCodec_RoundTripsUnifiedMetadata()
    {
        var timestamp = DateTimeOffset.Parse("2026-12-18T10:00:00Z");
        var point = new VisionCoordinatePoint2D(7, 8, "Workpiece", "mm", 3, timestamp, false,
            new VisionCoordinateUncertainty(0.1, 0.2, 0.3, 0.95));
        var decoded = PluginWorkerValueCodec.Decode(PluginWorkerValueCodec.Encode(VisionValue.CoordinatePoint(point)))
            .Require<VisionCoordinatePoint2D>("point");
        Assert.Equal(point, decoded);
        Assert.Equal(timestamp, decoded.Timestamp);
        Assert.False(decoded.Valid);
        Assert.Equal(0.95, decoded.Uncertainty!.Value.Confidence!.Value, 6);
    }

    [Fact]
    public void CoordinateConventions_DistinguishImageRobotAndWorldSpaces()
    {
        var image = VisionCoordinateConventions.ImageFrameContract();
        Assert.Equal("px", image.Unit);
        Assert.Equal("+X right", image.XAxis);
        Assert.Equal("+Y down", image.YAxis);
        Assert.Equal(VisionCoordinateHandedness.LeftHanded, image.Handedness);
        VisionCoordinateConventions.ValidateSpaceContract(image, VisionCoordinateSpaceKind.Image);

        var robot = VisionCoordinateConventions.RobotFrameContract();
        Assert.Equal("mm", robot.Unit);
        Assert.Equal(VisionCoordinateHandedness.RightHanded, robot.Handedness);
        VisionCoordinateConventions.ValidateSpaceContract(robot, VisionCoordinateSpaceKind.Robot);

        Assert.Throws<InvalidOperationException>(() =>
            VisionCoordinateConventions.ValidateSpaceContract(image with { Handedness = VisionCoordinateHandedness.RightHanded }, VisionCoordinateSpaceKind.Image));
        Assert.Throws<InvalidOperationException>(() =>
            VisionCoordinateConventions.ValidateSpaceContract(robot with { Handedness = VisionCoordinateHandedness.LeftHanded }, VisionCoordinateSpaceKind.Robot));
        Assert.Throws<InvalidOperationException>(() =>
            VisionCoordinateConventions.ValidateSpaceContract(robot with { Unit = "px" }, VisionCoordinateSpaceKind.Robot));
        Assert.Throws<InvalidOperationException>(() =>
            CoordinateValidation.RequireFrameAndUnitConsistent("ImagePixel", "mm", "test"));
        Assert.Throws<InvalidOperationException>(() =>
            CoordinateValidation.RequireFrameAndUnitConsistent("RobotBase", "px", "test"));
    }

    [Fact]
    public async Task CoordinatePointAndAffine_RejectImplicitCoordinateGuessing()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePointNode().ExecuteAsync(Ctx(),
                Def("coordinate.point", """{"frame":"ImagePixel","unit":"mm"}"""), CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinatePointNode().ExecuteAsync(Ctx(),
                Def("coordinate.point",
                    """{"frame":"RobotBase","unit":"mm","frameContractJson":"{\"name\":\"RobotBase\",\"unit\":\"mm\",\"origin\":\"o\",\"xAxis\":\"+X\",\"yAxis\":\"+Y\",\"zAxis\":\"+Z\",\"handedness\":\"LeftHanded\"}"}"""),
                CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new AffineTransformNode().ExecuteAsync(Ctx(),
                Def("coordinate.transformAffine", """{"sourceFrame":"ImagePixel","sourceUnit":"mm"}"""), CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new AffineTransformNode().ExecuteAsync(Ctx(),
                Def("coordinate.transformAffine", """{"targetFrame":"RobotBase","targetUnit":"px"}"""), CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new AffineTransformNode().ExecuteAsync(Ctx(),
                Def("coordinate.transformAffine", """{"targetUnit":"furlong"}"""), CancellationToken.None));
    }

    [Fact]
    public async Task PlanarCalibration_DefinesWorldFrameContractAndRejectsConflicts()
    {
        // Y-down image -> Y-up world (mirrored homography) produces a RightHanded world contract.
        const string pairs = """
            {"sourceFrame":"ImagePixel","targetFrame":"Workpiece","targetUnit":"mm",
             "pairsJson":"[{\"imageX\":0,\"imageY\":100,\"worldX\":0,\"worldY\":0},{\"imageX\":100,\"imageY\":100,\"worldX\":10,\"worldY\":0},{\"imageX\":0,\"imageY\":0,\"worldX\":0,\"worldY\":10},{\"imageX\":100,\"imageY\":0,\"worldX\":10,\"worldY\":10}]"}
            """;
        var solved = await new PlanarCalibrationNode().ExecuteAsync(Ctx(), Def("calibration.planar", pairs), CancellationToken.None);
        var contract = VisionFrameContract.Parse((string)solved.Outputs["worldFrameContractJson"].Value!);
        Assert.Equal("Workpiece", contract.Name);
        Assert.Equal("mm", contract.Unit);
        Assert.Equal(VisionCoordinateHandedness.RightHanded, contract.Handedness);
        Assert.NotNull(contract.UnitPerPixel);

        var mismatchedHandedness = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new PlanarCalibrationNode().ExecuteAsync(Ctx(), Def("calibration.planar", """
                {"sourceFrame":"ImagePixel","targetFrame":"Workpiece","targetUnit":"mm",
                 "worldFrameContractJson":"{\"name\":\"Workpiece\",\"unit\":\"mm\",\"origin\":\"datum\",\"xAxis\":\"+X\",\"yAxis\":\"+Y\",\"zAxis\":\"n/a\",\"handedness\":\"LeftHanded\"}",
                 "pairsJson":"[{\"imageX\":0,\"imageY\":100,\"worldX\":0,\"worldY\":0},{\"imageX\":100,\"imageY\":100,\"worldX\":10,\"worldY\":0},{\"imageX\":0,\"imageY\":0,\"worldX\":0,\"worldY\":10},{\"imageX\":100,\"imageY\":0,\"worldX\":10,\"worldY\":10}]"}
                """), CancellationToken.None));
        Assert.Contains("worldFrameHandednessMismatch", mismatchedHandedness.Message);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new PlanarCalibrationNode().ExecuteAsync(Ctx(), Def("calibration.planar", """
                {"sourceFrame":"Workpiece","targetFrame":"Workpiece","targetUnit":"mm",
                 "pairsJson":"[{\"imageX\":0,\"imageY\":0,\"worldX\":0,\"worldY\":0},{\"imageX\":100,\"imageY\":0,\"worldX\":10,\"worldY\":0},{\"imageX\":0,\"imageY\":100,\"worldX\":0,\"worldY\":10},{\"imageX\":100,\"imageY\":100,\"worldX\":10,\"worldY\":10}]"}
                """), CancellationToken.None));
    }

    private sealed class BadOutputStubNode(string type, Func<NodeExecutorResult> produce) : IVisionNodeExecutor
    {
        public string Type => type;
        public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
            => ValueTask.FromResult(produce());
    }

    [Fact]
    public async Task Dispatcher_RejectsNonFiniteOutputsAndEmptyCoordinateFrames()
    {
        using var registry = new VisionNodeRegistry();
        var nanCatalog = new NodeCatalogItem(
            "test.nan", "NaN Probe", "Coordinate", [],
            [new("value", VisionDataType.Double)], [], "probe", "test");
        registry.Register(nanCatalog, new BadOutputStubNode("test.nan", () =>
            new(new Dictionary<string, VisionValue> { ["value"] = VisionValue.Double(double.NaN) }, new Dictionary<string, object?>())), "test");

        var infCatalog = new NodeCatalogItem(
            "test.inf", "Inf Probe", "Coordinate", [],
            [new("point", VisionDataType.Point2D)], [], "probe", "test");
        registry.Register(infCatalog, new BadOutputStubNode("test.inf", () =>
            new(new Dictionary<string, VisionValue> { ["point"] = VisionValue.Point(new(1, double.PositiveInfinity)) }, new Dictionary<string, object?>())), "test");

        var emptyFrameCatalog = new NodeCatalogItem(
            "test.emptyFrame", "Empty Frame Probe", "Coordinate", [],
            [new("point", VisionDataType.CoordinatePoint2D)], [], "probe", "test");
        registry.Register(emptyFrameCatalog, new BadOutputStubNode("test.emptyFrame", () =>
            new(new Dictionary<string, VisionValue> { ["point"] = VisionValue.CoordinatePoint(new(1, 2, "", "mm")) }, new Dictionary<string, object?>())), "test");

        var emptyContourFrameCatalog = new NodeCatalogItem(
            "test.emptyContourFrame", "Empty Contour Frame Probe", "Coordinate", [],
            [new("contours", VisionDataType.Contour)], [], "probe", "test");
        registry.Register(emptyContourFrameCatalog, new BadOutputStubNode("test.emptyContourFrame", () =>
            new(new Dictionary<string, VisionValue>
            {
                ["contours"] = VisionValue.Contours([
                    new VisionContour(0, [new(0, 0), new(1, 0), new(1, 1)], -1, false, 0.5, 3, 0.5, new(0, 0, 1, 1), new(0.5, 0.5, 0.7))
                    {
                        CoordinateFrame = "  "
                    }
                ])
            }, new Dictionary<string, object?>())), "test");

        var dispatcher = new VisionNodeDispatcher(registry);
        var nanErr = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.ExecuteAsync(Def("test.nan"), new Dictionary<string, VisionValue>(), null, CancellationToken.None));
        Assert.Contains("NaN and Infinity cannot pass downstream", nanErr.Message);

        var infErr = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.ExecuteAsync(Def("test.inf"), new Dictionary<string, VisionValue>(), null, CancellationToken.None));
        Assert.Contains("NaN and Infinity cannot pass downstream", infErr.Message);

        var emptyFrameErr = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.ExecuteAsync(Def("test.emptyFrame"), new Dictionary<string, VisionValue>(), null, CancellationToken.None));
        Assert.Contains("Empty string cannot represent a missing coordinate frame", emptyFrameErr.Message);

        var emptyContourErr = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await dispatcher.ExecuteAsync(Def("test.emptyContourFrame"), new Dictionary<string, VisionValue>(), null, CancellationToken.None));
        Assert.Contains("empty CoordinateFrame", emptyContourErr.Message);
    }

    [Fact]
    public void Diagnostics_NeverEmitsNaNOrInfinityText()
    {
        var json = CoordinateValidation.Diagnostics("test.node", ("ok", 1.25), ("bad", double.NaN), ("inf", double.PositiveInfinity));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(1.25, doc.RootElement.GetProperty("ok").GetDouble());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("bad").ValueKind);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("inf").ValueKind);
    }
}
