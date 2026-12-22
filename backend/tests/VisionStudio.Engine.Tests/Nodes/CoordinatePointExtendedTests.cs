using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// coordinate.point 扩展契约（2026-12-18）：valid/confidence/label 输入、coordinateSpace 明确像素/物理、
/// 坐标范围限制、批量点列表、检测/轮廓/区域中心生成，以及原点 (0,0) 必须由 valid 明确确认。
/// </summary>
public sealed class CoordinatePointExtendedTests
{
    private static NodeDefinition Def(string json)
        => new("test", "coordinate.point", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue>? inputs = null) => new(inputs ?? new());

    private static async Task<NodeExecutorResult> Run(string parameters, Dictionary<string, VisionValue>? inputs = null)
        => await new CoordinatePointNode().ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None);

    private static async Task<InvalidOperationException> Fail(string parameters, string expectedCode, Dictionary<string, VisionValue>? inputs = null)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(parameters, inputs));
        Assert.StartsWith($"coordinate.point errorCode={expectedCode}:", error.Message);
        return error;
    }

    private static VisionContour Contour(params VisionPoint2D[] points) => new(
        0, points, -1, false, 16, 16, 1,
        new VisionRectangle2D(0, 0, 4, 4), new VisionCircle(2, 2, 2))
    {
        Unit = "px",
        CoordinateFrame = "ImagePixel"
    };

    private static VisionRegion Region(params VisionRegionComponent[] components) => new(8, 8, components);

    private static VisionDetection Detection(double x, double y) => new(
        0, x, y, 10, 10, 100, 40, 0.9, new VisionCircle(x, y, 5), new VisionRectangle2D(x - 5, y - 5, 10, 10),
        Confidence: 0.92, ClassId: 7, CoordinateFrame: "Camera");

    [Fact]
    public async Task MetadataInputs_ValidConfidenceLabelAndCoordinateSpaceAreExplicit()
    {
        var result = await Run("""{"x":3,"y":4,"frame":"Workpiece","unit":"mm","confidence":0.8,"label":"fixture-a"}""");
        Assert.Equal("fixture-a", result.Outputs["label"].Require<string>("label"));
        Assert.Equal(0.8d, result.Outputs["confidence"].Require<double>("confidence"), 9);
        Assert.True(result.Outputs["confidenceKnown"].Require<bool>("confidenceKnown"));
        Assert.Equal("physical", result.Outputs["coordinateSpace"].Require<string>("coordinateSpace"));
        Assert.Equal("manual", result.Outputs["sourceMode"].Require<string>("sourceMode"));
        Assert.Equal(1L, result.Outputs["pointCount"].Require<long>("pointCount"));
        var coordinate = VisionCoordinate.Parse(result.Outputs["coordinateJson"].Require<string>("coordinateJson"));
        Assert.Equal(0.8d, (double)(coordinate.Uncertainty.Confidence ?? 0d), 9);

        // 输入端口覆盖参数：valid/confidence/label。
        var overridden = await Run("""{"x":3,"y":4,"frame":"Workpiece","unit":"mm","valid":false,"confidence":0.8,"label":"param"}""",
            new()
            {
                ["valid"] = VisionValue.Boolean(true),
                ["confidence"] = VisionValue.Double(0.5),
                ["label"] = VisionValue.String("port")
            });
        Assert.True(overridden.Outputs["point"].Require<VisionCoordinatePoint2D>("point").Valid);
        Assert.Equal(0.5d, overridden.Outputs["confidence"].Require<double>("confidence"), 9);
        Assert.Equal("port", overridden.Outputs["label"].Require<string>("label"));

        var invalid = await Run("""{"x":3,"y":4,"frame":"Workpiece","unit":"mm","valid":false}""");
        Assert.False(invalid.Outputs["valid"].Require<bool>("valid"));
        Assert.Contains("invalid-coordinate", invalid.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"));

        await Fail("""{"x":3,"y":4,"confidence":0}""", "invalidParameter");
        await Fail("""{"x":3,"y":4,"confidence":1.2}""", "invalidParameter");

        var pixel = await Run("""{"x":10,"y":20,"frame":"ImagePixel","unit":"px","coordinateSpace":"pixel"}""");
        Assert.Equal("pixel", pixel.Outputs["coordinateSpace"].Require<string>("coordinateSpace"));
        Assert.Equal("px", pixel.Outputs["unit"].Require<string>("unit"));
        await Fail("""{"x":10,"y":20,"frame":"CamLeft","unit":"mm","coordinateSpace":"pixel"}""", "coordinateSpaceMismatch");
        await Fail("""{"x":10,"y":20,"frame":"CamLeft","unit":"px","coordinateSpace":"physical"}""", "coordinateSpaceMismatch");
        await Fail("""{"x":10,"y":20,"frame":"RobotBase","unit":"px"}""", "implicitCoordinateGuess");
    }

    [Fact]
    public async Task Origin_IsNeverAutoValid_RequiresExplicitValidField()
    {
        var error = await Fail("""{"x":0,"y":0,"frame":"Workpiece","unit":"mm"}""", "originValidityUnconfirmed");
        Assert.Contains("(0,0)", error.Message);

        // 只写 0（x=0，y 非零）不受原点规则影响。
        var axis = await Run("""{"x":0,"y":3,"frame":"Workpiece","unit":"mm"}""");
        Assert.True(axis.Outputs["point"].Require<VisionCoordinatePoint2D>("point").Valid);

        var confirmed = await Run("""{"x":0,"y":0,"frame":"Workpiece","unit":"mm","valid":true}""");
        Assert.True(confirmed.Outputs["valid"].Require<bool>("valid"));

        var rejected = await Run("""{"x":0,"y":0,"frame":"Workpiece","unit":"mm","valid":false}""",
            new() { ["valid"] = VisionValue.Boolean(false) });
        Assert.False(rejected.Outputs["valid"].Require<bool>("valid"));
    }

    [Fact]
    public async Task RangeLimits_RejectOutOfBoundsPoints()
    {
        var ok = await Run("""{"x":10,"y":10,"minX":0,"maxX":10,"minY":0,"maxY":10}""");
        Assert.Equal(10d, ok.Outputs["x"].Require<double>("x"), 9);
        var error = await Fail("""{"x":11,"y":5,"minX":0,"maxX":10,"minY":0,"maxY":10}""", "outOfRange");
        Assert.Contains("x[0,10]", error.Message);
        var input = new Dictionary<string, VisionValue> { ["x"] = VisionValue.Double(-1) };
        await Fail("""{"x":5,"y":5,"minX":0,"maxX":10,"minY":0,"maxY":10}""", "outOfRange", input);
        await Fail("""{"x":5,"y":5,"minX":10,"maxX":0}""", "invalidParameter");
    }

    [Fact]
    public async Task BatchPoints_ConvertPointListWithOriginRuleLabelsAndExplicitSpace()
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["points"] = VisionValue.PointList([new VisionPoint2D(0, 0), new VisionPoint2D(3, 4)]),
            ["labels"] = VisionValue.StringList(["origin", "target"])
        };
        var result = await Run("""{"sourceMode":"points","coordinateSpace":"pixel","frame":"ImagePixel"}""", inputs);
        Assert.Equal("points", result.Outputs["sourceMode"].Require<string>("sourceMode"));
        Assert.Equal("pixel", result.Outputs["coordinateSpace"].Require<string>("coordinateSpace"));
        Assert.Equal("px", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(2L, result.Outputs["pointCount"].Require<long>("pointCount"));
        Assert.Equal(new[] { "origin", "target" }, result.Outputs["labels"].Require<IReadOnlyList<string>>("labels").ToArray());
        Assert.False(result.Outputs["valid"].Require<bool>("valid"));
        var diagnosticsJson = result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson");
        Assert.Contains("origin-unconfirmed", diagnosticsJson);
        using var batch = JsonDocument.Parse(result.Outputs["pointsJson"].Require<string>("pointsJson"));
        Assert.Equal(2, batch.RootElement.GetArrayLength());
        Assert.False(batch.RootElement[0].GetProperty("valid").GetBoolean());
        Assert.True(batch.RootElement[1].GetProperty("valid").GetBoolean());
        Assert.Equal("px", batch.RootElement[1].GetProperty("unit").GetString());
        Assert.Equal("ImagePixel", batch.RootElement[1].GetProperty("frame").GetString());

        // 显式 valid=true 后原点条目也有效；物理坐标批次使用 mechanical 单位。
        var physical = await Run("""{"sourceMode":"points","coordinateSpace":"physical","frame":"Base","unit":"cm","valid":true}""",
            new() { ["points"] = VisionValue.PointList([new VisionPoint2D(0, 0)]) });
        Assert.True(physical.Outputs["valid"].Require<bool>("valid"));
        Assert.Equal("cm", physical.Outputs["unit"].Require<string>("unit"));
        using (var one = JsonDocument.Parse(physical.Outputs["pointsJson"].Require<string>("pointsJson")))
            Assert.True(one.RootElement[0].GetProperty("valid").GetBoolean());

        await Fail("""{"sourceMode":"points"}""", "invalidParameter", new() { ["points"] = VisionValue.PointList([new VisionPoint2D(1, 2)]) });
        await Fail("""{"sourceMode":"points","coordinateSpace":"pixel"}""", "labelCountMismatch", new()
        {
            ["points"] = VisionValue.PointList([new VisionPoint2D(1, 2), new VisionPoint2D(3, 4)]),
            ["labels"] = VisionValue.StringList(["only-one"])
        });
        await Fail("""{"sourceMode":"points","coordinateSpace":"pixel"}""", "missingInput");
        await Fail("""{"sourceMode":"points","coordinateSpace":"pixel"}""", "conflictingInputs", new()
        {
            ["points"] = VisionValue.PointList([new VisionPoint2D(1, 2)]),
            ["x"] = VisionValue.Double(5)
        });
        await Fail("""{"sourceMode":"points","coordinateSpace":"pixel","minX":0,"maxX":5,"minY":0,"maxY":5}""", "outOfRange",
            new() { ["points"] = VisionValue.PointList([new VisionPoint2D(1, 2), new VisionPoint2D(9, 2)]) });
    }

    [Fact]
    public async Task DetectionSource_DerivesCenterLabelConfidenceAndPixelSpace()
    {
        var inputs = new Dictionary<string, VisionValue> { ["detections"] = VisionValue.Detections([Detection(100, 50)]) };
        var result = await Run("""{"sourceMode":"detection","detectionIndex":0}""", inputs);
        var point = result.Outputs["point"].Require<VisionCoordinatePoint2D>("point");
        Assert.Equal(100d, point.X, 9);
        Assert.Equal(50d, point.Y, 9);
        Assert.Equal("Camera", point.Frame);
        Assert.Equal("px", point.Unit);
        Assert.True(point.Valid);
        Assert.Equal("class:7", result.Outputs["label"].Require<string>("label"));
        Assert.Equal(0.92d, result.Outputs["confidence"].Require<double>("confidence"), 9);
        Assert.Equal("pixel", result.Outputs["coordinateSpace"].Require<string>("coordinateSpace"));
        Assert.Equal("detection", result.Outputs["sourceMode"].Require<string>("sourceMode"));

        var labeled = await Run("""{"sourceMode":"detection","label":"hole-3","frame":"CamLeft"}""", inputs);
        Assert.Equal("hole-3", labeled.Outputs["label"].Require<string>("label"));
        Assert.Equal("CamLeft", labeled.Outputs["point"].Require<VisionCoordinatePoint2D>("point").Frame);

        await Fail("""{"sourceMode":"detection","detectionIndex":2}""", "outOfRange", inputs);
        await Fail("""{"sourceMode":"detection"}""", "missingInput");
        await Fail("""{"sourceMode":"detection","coordinateSpace":"physical"}""", "coordinateSpaceMismatch", inputs);
        await Fail("""{"sourceMode":"detection"}""", "conflictingInputs", new()
        {
            ["detections"] = VisionValue.Detections([Detection(100, 50)]),
            ["contour"] = VisionValue.Contours([Contour(new VisionPoint2D(0, 0), new VisionPoint2D(4, 0), new VisionPoint2D(4, 4))])
        });
    }

    [Fact]
    public async Task ContourAndRegionSources_UseCentroidAndRespectValidityRules()
    {
        var contourInputs = new Dictionary<string, VisionValue>
        {
            ["contour"] = VisionValue.Contours([Contour(new VisionPoint2D(0, 0), new VisionPoint2D(4, 0), new VisionPoint2D(4, 4), new VisionPoint2D(0, 4))])
        };
        var contourResult = await Run("""{"sourceMode":"contour","contourIndex":0,"confidence":0.75}""", contourInputs);
        var contourPoint = contourResult.Outputs["point"].Require<VisionCoordinatePoint2D>("point");
        Assert.Equal(2d, contourPoint.X, 9);
        Assert.Equal(2d, contourPoint.Y, 9);
        Assert.Equal("px", contourPoint.Unit);
        Assert.Equal("ImagePixel", contourPoint.Frame);
        Assert.True(contourPoint.Valid);
        Assert.Equal(0.75d, contourResult.Outputs["confidence"].Require<double>("confidence"), 9);
        Assert.Equal("contour", contourResult.Outputs["sourceMode"].Require<string>("sourceMode"));

        // 轮廓来源不自动判定有效性：显式 valid=false 时结果无效但仍有坐标。
        var invalidResult = await Run("""{"sourceMode":"contour","valid":false}""", contourInputs);
        Assert.False(invalidResult.Outputs["valid"].Require<bool>("valid"));
        Assert.Equal("ImagePixel", invalidResult.Outputs["point"].Require<VisionCoordinatePoint2D>("point").Frame);

        // 轮廓质心恰为原点且无显式 valid：拒绝自动有效。
        var originContour = new VisionContour(0, [new VisionPoint2D(-2, -2), new VisionPoint2D(2, -2), new VisionPoint2D(2, 2), new VisionPoint2D(-2, 2)],
            -1, false, 16, 16, 1, new VisionRectangle2D(-2, -2, 4, 4), new VisionCircle(0, 0, 2))
        { Unit = "px", CoordinateFrame = "ImagePixel" };
        await Fail("""{"sourceMode":"contour"}""", "originValidityUnconfirmed", new() { ["contour"] = VisionValue.Contours([originContour]) });
        var originAllowed = await Run("""{"sourceMode":"contour","valid":true}""", new() { ["contour"] = VisionValue.Contours([originContour]) });
        Assert.Equal(0d, originAllowed.Outputs["x"].Require<double>("x"), 9);
        Assert.True(originAllowed.Outputs["valid"].Require<bool>("valid"));

        await Fail("""{"sourceMode":"contour","contourIndex":5}""", "outOfRange", contourInputs);
        await Fail("""{"sourceMode":"contour","coordinateSpace":"physical"}""", "coordinateSpaceMismatch", contourInputs);

        // 区域质心：面积加权像素质心（run 闭区间，像素质心按整数索引）。
        var component = new VisionRegionComponent(
        [
            new VisionRegionRun(1, 0, 3),   // 4 px at y=1
            new VisionRegionRun(3, 2, 3)    // 2 px at y=3
        ]);
        var regionInputs = new Dictionary<string, VisionValue> { ["region"] = VisionValue.Region(Region(component)) };
        var regionResult = await Run("""{"sourceMode":"region","regionIndex":0}""", regionInputs);
        var regionPoint = regionResult.Outputs["point"].Require<VisionCoordinatePoint2D>("point");
        Assert.Equal(11d / 6d, regionPoint.X, 9);
        Assert.Equal(10d / 6d, regionPoint.Y, 9);
        Assert.Equal("px", regionPoint.Unit);
        Assert.Equal("ImagePixel", regionPoint.Frame);
        Assert.True(regionPoint.Valid);

        await Fail("""{"sourceMode":"region","regionIndex":3}""", "outOfRange", regionInputs);
        await Fail("""{"sourceMode":"region"}""", "missingInput");
        await Fail("""{"sourceMode":"region"}""", "missingInput", new() { ["region"] = VisionValue.Region(Region()) });
        await Fail("""{"sourceMode":"region","regionIndex":-1}""", "missingInput", new() { ["region"] = VisionValue.Region(Region()) });

        // 原点像素 (0,0) 且无显式 valid / 来源有效性：拒绝自动有效。
        var originRegion = new VisionRegion(4, 4, [new VisionRegionComponent([new VisionRegionRun(0, 0, 0)])]);
        await Fail("""{"sourceMode":"region"}""", "originValidityUnconfirmed", new() { ["region"] = VisionValue.Region(originRegion) });
        var originConfirmed = await Run("""{"sourceMode":"region","valid":true}""", new() { ["region"] = VisionValue.Region(originRegion) });
        Assert.True(originConfirmed.Outputs["valid"].Require<bool>("valid"));

        // 手动模式不接受批量/来源输入。
        await Fail("""{}""", "conflictingInputs", new() { ["points"] = VisionValue.PointList([new VisionPoint2D(1, 2)]) });
    }

    [Fact]
    public async Task PixelSources_RejectMechanicalOrRobotFrameWithPixelUnit()
    {
        // 检测/轮廓/区域来源恒产出 unit=px；把已知机器人帧配成像素坐标必须失败（implicitCoordinateGuess），
        // 防止"界面标了工件/机器人坐标系、实际按像素执行"的语义污染。
        var detectionInputs = new Dictionary<string, VisionValue> { ["detections"] = VisionValue.Detections([Detection(100, 50)]) };
        await Fail("""{"sourceMode":"detection","frame":"RobotBase"}""", "implicitCoordinateGuess", detectionInputs);

        var contourInputs = new Dictionary<string, VisionValue>
        {
            ["contour"] = VisionValue.Contours([Contour(new VisionPoint2D(0, 0), new VisionPoint2D(4, 0), new VisionPoint2D(4, 4))])
        };
        await Fail("""{"sourceMode":"contour","frame":"RobotBase"}""", "implicitCoordinateGuess", contourInputs);

        // 核心缺陷：界面默认把 frame 写成工件坐标系 Workpiece，而 detection 实际产出像素坐标。
        // 像素来源 + 物理帧名必须失败（coordinateSpaceMismatch），不得产出 Workpiece + px 的污染点。
        await Fail("""{"sourceMode":"detection","frame":"Workpiece"}""", "coordinateSpaceMismatch", detectionInputs);
        await Fail("""{"sourceMode":"contour","frame":"World"}""", "coordinateSpaceMismatch", contourInputs);
        await Fail("""{"sourceMode":"points","coordinateSpace":"pixel","frame":"Workpiece"}""", "coordinateSpaceMismatch",
            new() { ["points"] = VisionValue.PointList([new VisionPoint2D(1, 2)]) });
    }
}
