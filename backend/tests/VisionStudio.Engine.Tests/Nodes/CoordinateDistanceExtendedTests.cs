using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// coordinate.distance 扩展契约（2026-12-18）：2D/3D 类型检查、欧氏/曼哈顿/X/Y/Z、点到线、点到平面、
/// 有符号距离、显式投影模式、同坐标系单位自动换算、跨坐标系拒绝、一阶不确定度传播。
/// </summary>
public sealed class CoordinateDistanceExtendedTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("test", "coordinate.distance", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Run(Dictionary<string, VisionValue> inputs, string parameters = "{}")
        => await new CoordinateDistanceNode().ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None);

    private static async Task<InvalidOperationException> Fail(Dictionary<string, VisionValue> inputs, string expectedCode, string parameters = "{}")
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new CoordinateDistanceNode().ExecuteAsync(Ctx(inputs), Def(parameters), CancellationToken.None));
        Assert.StartsWith($"coordinate.distance errorCode={expectedCode}:", error.Message);
        return error;
    }

    private static VisionValue P2(double x, double y, string frame = "Workpiece", string unit = "mm", VisionCoordinateUncertainty? uncertainty = null)
        => VisionValue.CoordinatePoint(new VisionCoordinatePoint2D(x, y, frame, unit, 0, null, true, uncertainty));

    private static VisionValue P3(double x, double y, double z, string frame = "Base", string unit = "mm", VisionCoordinateUncertainty? uncertainty = null)
        => VisionValue.CoordinatePoint3D(new VisionCoordinatePoint3D(x, y, z, frame, unit, null, true, uncertainty));

    private static Dictionary<string, VisionValue> Pair2D(VisionCoordinatePoint2D a, VisionCoordinatePoint2D b)
        => new() { ["pointA"] = VisionValue.CoordinatePoint(a), ["pointB"] = VisionValue.CoordinatePoint(b) };

    [Fact]
    public async Task PointToPoint_SupportsEuclideanManhattanAndAxisMetrics2DAnd3D()
    {
        var twoD = Pair2D(new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm"), new VisionCoordinatePoint2D(3, 4, "Workpiece", "mm"));
        var euclidean = await Run(twoD);
        Assert.Equal(5d, euclidean.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(3d, euclidean.Outputs["dx"].Require<double>("dx"), 9);
        Assert.Equal(4d, euclidean.Outputs["dy"].Require<double>("dy"), 9);
        Assert.Equal(0d, euclidean.Outputs["dz"].Require<double>("dz"), 9);
        Assert.Equal("2D", euclidean.Outputs["dimension"].Require<string>("dimension"));
        Assert.Equal("euclidean", euclidean.Outputs["metric"].Require<string>("metric"));
        Assert.Equal("none", euclidean.Outputs["projectionMode"].Require<string>("projectionMode"));

        Assert.Equal(7d, (await Run(twoD, """{"metric":"manhattan"}""")).Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(3d, (await Run(twoD, """{"metric":"x"}""")).Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(4d, (await Run(twoD, """{"metric":"y"}""")).Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(0d, (await Run(twoD, """{"metric":"z"}""")).Outputs["distance"].Require<double>("distance"), 9);

        var threeD = new Dictionary<string, VisionValue>
        {
            ["pointA3D"] = P3(0, 0, 0),
            ["pointB3D"] = P3(2, 3, 6)
        };
        var e3 = await Run(threeD);
        Assert.Equal(7d, e3.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(6d, e3.Outputs["dz"].Require<double>("dz"), 9);
        Assert.Equal("3D", e3.Outputs["dimension"].Require<string>("dimension"));
        Assert.Equal(11d, (await Run(threeD, """{"metric":"manhattan"}""")).Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(6d, (await Run(threeD, """{"metric":"z"}""")).Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(2d, (await Run(threeD, """{"metric":"x"}""")).Outputs["distance"].Require<double>("distance"), 9);
    }

    [Fact]
    public async Task TypeChecks_RejectMixedDimensionsPartialPairsAndUnusedInputs()
    {
        await Fail(new() { ["pointA"] = P2(0, 0), ["pointB3D"] = P3(1, 1, 1) }, "typeMismatch");
        await Fail(new() { ["pointA"] = P2(0, 0) }, "missingInput");
        await Fail(new() { ["pointA3D"] = P3(0, 0, 0) }, "missingInput");
        await Fail(new() { ["pointA"] = P2(0, 0), ["pointB"] = P2(1, 1), ["line"] = VisionValue.CoordinateLine(new VisionCoordinateLine2D(new(0, 0, "Workpiece", "mm"), new(10, 0, "Workpiece", "mm"))) }, "conflictingInputs");
        await Fail(Pair2D(new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm"), new VisionCoordinatePoint2D(1, 1, "Workpiece", "mm")), "invalidParameter", """{"signed":true}""");
        await Fail(new() { ["pointA3D"] = P3(0, 0, 0) }, "invalidParameter", """{"projectionMode":"segment","distanceMode":"pointToPlane","planeJson":"{\"normal\":[0,0,1],\"point\":[0,0,0],\"frame\":\"Base\",\"unit\":\"mm\"}"}""");
    }

    [Fact]
    public async Task UnitHandling_ConvertsCompatibleUnitsButNeverMixesFramesOrPixels()
    {
        // B in cm converts to A's mm: (0.1, 0.2) cm -> (1, 2) mm; difference = (-2, -2).
        var converted = await Run(Pair2D(new VisionCoordinatePoint2D(3, 4, "Workpiece", "mm"), new VisionCoordinatePoint2D(0.1, 0.2, "Workpiece", "cm")));
        Assert.True(converted.Outputs["unitConversionApplied"].Require<bool>("unitConversionApplied"));
        Assert.Equal("mm", converted.Outputs["unit"].Require<string>("unit"));
        Assert.Equal(-2d, converted.Outputs["dx"].Require<double>("dx"), 9);
        Assert.Equal(-2d, converted.Outputs["dy"].Require<double>("dy"), 9);
        Assert.Equal(Math.Sqrt(8), converted.Outputs["distance"].Require<double>("distance"), 9);

        var pixelMixed = await Fail(Pair2D(new VisionCoordinatePoint2D(0, 0, "ImagePixel", "px"), new VisionCoordinatePoint2D(1, 1, "ImagePixel", "mm")), "unitMismatch");
        Assert.Contains("mismatch (unit)", pixelMixed.Message);

        var frameError = await Fail(Pair2D(new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm"), new VisionCoordinatePoint2D(3, 4, "RobotBase", "mm")), "frameMismatch");
        Assert.Contains("mismatch (frame)", frameError.Message);
        Assert.Contains("not allowed", frameError.Message);

        var both = await Fail(Pair2D(new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm"), new VisionCoordinatePoint2D(1, 1, "RobotBase", "cm")), "frameMismatch");
        _ = both;

        var unit3D = await Run(new()
        {
            ["pointA3D"] = P3(0, 0, 0, "Base", "mm"),
            ["pointB3D"] = P3(1, 2, 3, "Base", "cm")
        }, """{"metric":"z"}""");
        Assert.Equal(30d, unit3D.Outputs["distance"].Require<double>("distance"), 9);
        Assert.True(unit3D.Outputs["unitConversionApplied"].Require<bool>("unitConversionApplied"));
    }

    [Fact]
    public async Task PointToLine_SupportsSignedOrthogonalAndSegmentProjectionModes()
    {
        const string lineParams = """{"distanceMode":"pointToLine"}""";
        var lineAtZero = VisionValue.CoordinateLine(new VisionCoordinateLine2D(
            new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm"), new VisionCoordinatePoint2D(10, 0, "Workpiece", "mm")));
        var above = new Dictionary<string, VisionValue> { ["pointA"] = P2(5, 3), ["line"] = lineAtZero };
        var orthogonal = await Run(above, lineParams);
        Assert.Equal(3d, orthogonal.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(3d, orthogonal.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        Assert.Equal(5d, orthogonal.Outputs["projectedX"].Require<double>("projectedX"), 9);
        Assert.Equal(0d, orthogonal.Outputs["projectedY"].Require<double>("projectedY"), 9);
        Assert.Equal("orthogonal", orthogonal.Outputs["projectionMode"].Require<string>("projectionMode"));
        Assert.True(orthogonal.Outputs["projectionApplied"].Require<bool>("projectionApplied"));
        Assert.Equal("point-line", orthogonal.Outputs["dimension"].Require<string>("dimension"));

        var below = await Run(new Dictionary<string, VisionValue> { ["pointA"] = P2(5, -3), ["line"] = lineAtZero }, """{"distanceMode":"pointToLine","signed":true}""");
        Assert.Equal(-3d, below.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(-3d, below.Outputs["signedDistance"].Require<double>("signedDistance"), 9);

        var unsignedBelow = await Run(new Dictionary<string, VisionValue> { ["pointA"] = P2(5, -3), ["line"] = lineAtZero }, lineParams);
        Assert.Equal(3d, unsignedBelow.Outputs["distance"].Require<double>("distance"), 9);

        // Reversed line direction flips the signed side.
        var reversedLine = VisionValue.CoordinateLine(new VisionCoordinateLine2D(
            new VisionCoordinatePoint2D(10, 0, "Workpiece", "mm"), new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm")));
        var reversed = await Run(new Dictionary<string, VisionValue> { ["pointA"] = P2(5, 3), ["line"] = reversedLine }, lineParams);
        Assert.Equal(-3d, reversed.Outputs["signedDistance"].Require<double>("signedDistance"), 9);

        // Segment clamping: point (15,4) beyond the end -> nearest point (10,0), distance sqrt(25+16).
        var beyond = await Run(new Dictionary<string, VisionValue> { ["pointA"] = P2(15, 4), ["line"] = lineAtZero }, """{"distanceMode":"pointToLine","projectionMode":"segment"}""");
        Assert.Equal(Math.Sqrt(41), beyond.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(10d, beyond.Outputs["projectedX"].Require<double>("projectedX"), 9);
        Assert.Equal(0d, beyond.Outputs["projectedY"].Require<double>("projectedY"), 9);
        Assert.Equal("segment", beyond.Outputs["projectionMode"].Require<string>("projectionMode"));

        var beyondSigned = await Run(new Dictionary<string, VisionValue> { ["pointA"] = P2(15, -4), ["line"] = lineAtZero }, """{"distanceMode":"pointToLine","projectionMode":"segment","signed":true}""");
        Assert.Equal(-Math.Sqrt(41), beyondSigned.Outputs["distance"].Require<double>("distance"), 9);

        // Line in cm converts into point unit mm: 1 cm segment -> 10 mm, same distance 3 mm.
        var cmLine = VisionValue.CoordinateLine(new VisionCoordinateLine2D(
            new VisionCoordinatePoint2D(0, 0, "Workpiece", "cm"), new VisionCoordinatePoint2D(1, 0, "Workpiece", "cm")));
        var converted = await Run(new Dictionary<string, VisionValue> { ["pointA"] = P2(5, 3), ["line"] = cmLine }, lineParams);
        Assert.Equal(3d, converted.Outputs["distance"].Require<double>("distance"), 9);
        Assert.True(converted.Outputs["unitConversionApplied"].Require<bool>("unitConversionApplied"));

        await Fail(new Dictionary<string, VisionValue>
        {
            ["pointA"] = P2(5, 3, "Workpiece", "mm"),
            ["line"] = VisionValue.CoordinateLine(new VisionCoordinateLine2D(
                new VisionCoordinatePoint2D(0, 0, "RobotBase", "mm"), new VisionCoordinatePoint2D(10, 0, "RobotBase", "mm")))
        }, "frameMismatch", lineParams);
    }

    [Fact]
    public async Task PointToPlane_SupportsSignedDistanceUnitConversionAndValidation()
    {
        var plane = """{"normal":[0,0,2],"point":[0,0,0],"frame":"Base","unit":"mm"}""";
        var point = new Dictionary<string, VisionValue> { ["pointA3D"] = P3(5, 5, 3, "Base", "mm") };
        var parameters = $$"""{"distanceMode":"pointToPlane","planeJson":{{JsonSerializer.Serialize(plane)}}}""";
        var positive = await Run(point, parameters);
        Assert.Equal(3d, positive.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(3d, positive.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        Assert.Equal(5d, positive.Outputs["projectedX"].Require<double>("projectedX"), 9);
        Assert.Equal(5d, positive.Outputs["projectedY"].Require<double>("projectedY"), 9);
        Assert.Equal(0d, positive.Outputs["projectedZ"].Require<double>("projectedZ"), 9);
        Assert.Equal("point-plane", positive.Outputs["dimension"].Require<string>("dimension"));
        Assert.Equal("orthogonal", positive.Outputs["projectionMode"].Require<string>("projectionMode"));

        var negativePoint = new Dictionary<string, VisionValue> { ["pointA3D"] = P3(5, 5, -2, "Base", "mm") };
        var unsigned = await Run(negativePoint, parameters);
        Assert.Equal(2d, unsigned.Outputs["distance"].Require<double>("distance"), 9);
        Assert.Equal(-2d, unsigned.Outputs["signedDistance"].Require<double>("signedDistance"), 9);
        var signed = await Run(negativePoint, $$"""{"distanceMode":"pointToPlane","signed":true,"planeJson":{{JsonSerializer.Serialize(plane)}}}""");
        Assert.Equal(-2d, signed.Outputs["distance"].Require<double>("distance"), 9);

        // Plane point in cm converts into point unit mm: plane z = 0.1 cm = 1 mm; point z = 4 mm -> signed 3 mm.
        var cmPlane = """{"normal":[0,0,1],"point":[0,0,0.1],"frame":"Base","unit":"cm"}""";
        var converted = await Run(new Dictionary<string, VisionValue> { ["pointA3D"] = P3(0, 0, 4, "Base", "mm") },
            $$"""{"distanceMode":"pointToPlane","planeJson":{{JsonSerializer.Serialize(cmPlane)}}}""");
        Assert.Equal(3d, converted.Outputs["distance"].Require<double>("distance"), 9);
        Assert.True(converted.Outputs["unitConversionApplied"].Require<bool>("unitConversionApplied"));

        await Fail(point, "frameMismatch", $$"""{"distanceMode":"pointToPlane","planeJson":{{JsonSerializer.Serialize("""{"normal":[0,0,1],"point":[0,0,0],"frame":"Other","unit":"mm"}""")}}}""");
        await Fail(point, "planeInvalid", $$"""{"distanceMode":"pointToPlane","planeJson":{{JsonSerializer.Serialize("""{"normal":[0,0,0],"point":[0,0,0],"frame":"Base","unit":"mm"}""")}}}""");
        await Fail(point, "planeInvalid", """{"distanceMode":"pointToPlane"}""");
        await Fail(new Dictionary<string, VisionValue>
        {
            ["pointA"] = P2(0, 0),
            ["pointA3D"] = P3(5, 5, 3, "Base", "mm")
        }, "conflictingInputs", parameters);
    }

    [Fact]
    public async Task Uncertainty_IsPropagatedFirstOrderForPointsLinesAndPlanes()
    {
        var a = new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm", 0, null, true, new VisionCoordinateUncertainty(0.3, 0.4, 0));
        var bExact = new VisionCoordinatePoint2D(3, 4, "Workpiece", "mm");
        var single = await Run(Pair2D(a, bExact));
        Assert.True(single.Outputs["uncertaintyKnown"].Require<bool>("uncertaintyKnown"));
        Assert.Equal(Math.Sqrt(0.36 * 0.09 + 0.64 * 0.16), single.Outputs["distanceUncertainty"].Require<double>("distanceUncertainty"), 9);

        var bNoisy = new VisionCoordinatePoint2D(3, 4, "Workpiece", "mm", 0, null, true, new VisionCoordinateUncertainty(0.5, 0, 0));
        var both = await Run(Pair2D(a, bNoisy));
        Assert.Equal(Math.Sqrt(0.36 * (0.09 + 0.25) + 0.64 * 0.16), both.Outputs["distanceUncertainty"].Require<double>("distanceUncertainty"), 9);

        var axis = await Run(Pair2D(a, bNoisy), """{"metric":"x"}""");
        Assert.Equal(Math.Sqrt(0.09 + 0.25), axis.Outputs["distanceUncertainty"].Require<double>("distanceUncertainty"), 9);

        var noUncertainty = await Run(Pair2D(new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm"), new VisionCoordinatePoint2D(1, 0, "Workpiece", "mm")));
        Assert.False(noUncertainty.Outputs["uncertaintyKnown"].Require<bool>("uncertaintyKnown"));
        Assert.Equal(0d, noUncertainty.Outputs["distanceUncertainty"].Require<double>("distanceUncertainty"), 9);

        // Line: horizontal line -> gradient normal (0,1), sigma 0.2 -> 0.2 mm.
        var line = VisionValue.CoordinateLine(new VisionCoordinateLine2D(
            new VisionCoordinatePoint2D(0, 0, "Workpiece", "mm"), new VisionCoordinatePoint2D(10, 0, "Workpiece", "mm")));
        var lineResult = await Run(new Dictionary<string, VisionValue>
        {
            ["pointA"] = P2(5, 3, uncertainty: new VisionCoordinateUncertainty(0.1, 0.2, 0)),
            ["line"] = line
        }, """{"distanceMode":"pointToLine"}""");
        Assert.Equal(0.2d, lineResult.Outputs["distanceUncertainty"].Require<double>("distanceUncertainty"), 9);

        // Plane: normal (0,0,1), sigmaZ 0.2 -> 0.2 mm.
        var plane = """{"normal":[0,0,1],"point":[0,0,0],"frame":"Base","unit":"mm"}""";
        var planeResult = await Run(new Dictionary<string, VisionValue>
        {
            ["pointA3D"] = P3(0, 0, 3, uncertainty: new VisionCoordinateUncertainty(0.4, 0.5, 0.2))
        }, $$"""{"distanceMode":"pointToPlane","planeJson":{{JsonSerializer.Serialize(plane)}}}""");
        Assert.Equal(0.2d, planeResult.Outputs["distanceUncertainty"].Require<double>("distanceUncertainty"), 9);
    }
}
