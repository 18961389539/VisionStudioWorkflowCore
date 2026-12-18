using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class GeometryNumericStabilityTests
{
    private static NodeDefinition Node(string type, object? parameters = null) => new("numeric", type, null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters ?? new { })));
    private static NodeExecutionContext Inputs(params (string Name, VisionValue Value)[] values)
        => new(values.ToDictionary(value => value.Name, value => value.Value));

    [Theory]
    [InlineData(1e200)]
    [InlineData(1e-200)]
    public async Task PixelDistance_PreservesRepresentableLargeAndTinyDistances(double scale)
    {
        var result = await new DistanceNode().ExecuteAsync(Inputs(
            ("pointA", VisionValue.Point(new(0, 0))), ("pointB", VisionValue.Point(new(3 * scale, 4 * scale)))),
            Node("geometry.distance"), default);

        var distance = result.Outputs["distance"].Require<double>("distance");
        Assert.True(double.IsFinite(distance));
        Assert.InRange(distance / (5 * scale), 1 - 1e-14, 1 + 1e-14);
    }

    [Fact]
    public async Task PixelDistance_RejectsHandFilledPhysicalUnits()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new DistanceNode().ExecuteAsync(Inputs(
            ("pointA", VisionValue.Point(new(0, 0))), ("pointB", VisionValue.Point(new(3, 4)))),
            Node("geometry.distance", new { sourceFrame = "Image", sourceUnit = "mm" }), default).AsTask());
        Assert.Contains("physicalUnitRequiresProvenance", error.Message);
    }

    [Theory]
    [InlineData(1e200)]
    [InlineData(1e-200)]
    public async Task CoordinateDistance_PreservesRepresentableLargeAndTinyDistances(double scale)
    {
        var result = await new CoordinateDistanceNode().ExecuteAsync(Inputs(
            ("pointA", VisionValue.CoordinatePoint(new(0, 0, "World", "mm"))),
            ("pointB", VisionValue.CoordinatePoint(new(3 * scale, 4 * scale, "World", "mm")))),
            Node("coordinate.distance"), default);

        var distance = result.Outputs["distance"].Require<double>("distance");
        Assert.True(double.IsFinite(distance));
        Assert.InRange(distance / (5 * scale), 1 - 1e-14, 1 + 1e-14);
        Assert.Equal("mm", result.Outputs["measurement"].Require<VisionMeasurement>("measurement").Unit);
    }

    [Theory]
    [InlineData(1e308, 1.1e308)]
    [InlineData(-1e308, -1.1e308)]
    [InlineData(double.MaxValue, double.MaxValue)]
    public async Task PixelDistance_ReturnsFiniteMidpointsWithoutAddingTheEndpoints(double start, double end)
    {
        var result = await new DistanceNode().ExecuteAsync(Inputs(
            ("pointA", VisionValue.Point(new(start, start))), ("pointB", VisionValue.Point(new(end, end)))),
            Node("geometry.distance"), default);

        var midpoint = result.Outputs["midX"].Require<double>("midX");
        Assert.True(double.IsFinite(midpoint));
        Assert.InRange(midpoint, Math.Min(start, end), Math.Max(start, end));
        Assert.Equal(midpoint, result.Outputs["midY"].Require<double>("midY"));
    }

    [Theory]
    [InlineData(1e200)]
    [InlineData(1e-200)]
    public void LineLengths_UseStableNormsInPixelAndCoordinateTypes(double scale)
    {
        var pixel = new VisionLine2D(new(0, 0), new(3 * scale, 4 * scale));
        var coordinate = new VisionCoordinateLine2D(new(0, 0, "World", "mm"), new(3 * scale, 4 * scale, "World", "mm"));
        Assert.InRange(pixel.Length / (5 * scale), 1 - 1e-14, 1 + 1e-14);
        Assert.InRange(coordinate.Length / (5 * scale), 1 - 1e-14, 1 + 1e-14);
    }

    [Theory]
    [InlineData(1e12)]
    [InlineData(-1e12)]
    [InlineData(1e15)]
    public async Task Intersection_IsStableAfterLargeTranslations(double origin)
    {
        var a = new VisionLine2D(new(origin, origin), new(origin + 10, origin + 10));
        var b = new VisionLine2D(new(origin, origin + 10), new(origin + 10, origin));
        var result = await new IntersectionNode().ExecuteAsync(Inputs(
            ("lineA", VisionValue.Line(a)), ("lineB", VisionValue.Line(b))), Node("geometry.intersection", new { requireWithinSegments = true }), default);

        Assert.Equal(origin + 5, result.Outputs["x"].Require<double>("x"));
        Assert.Equal(origin + 5, result.Outputs["y"].Require<double>("y"));
        Assert.True(result.Outputs["withinSegments"].Require<bool>("withinSegments"));
    }

    [Fact]
    public async Task Intersection_InfiniteLineExtensionExposesParametersAndDistances()
    {
        var result = await Intersect(
            new(new(0, 0), new(10, 0)),
            new(new(20, -5), new(20, 5)));

        Assert.Equal(new VisionPoint2D(20, 0), result.Outputs["point"].Require<VisionPoint2D>("point"));
        Assert.Equal(2d, result.Outputs["tA"].Require<double>("tA"), 9);
        Assert.Equal(0.5d, result.Outputs["tB"].Require<double>("tB"), 9);
        Assert.Equal(10d, result.Outputs["endpointDistanceA"].Require<double>("endpointDistanceA"), 9);
        Assert.Equal(5d, result.Outputs["endpointDistanceB"].Require<double>("endpointDistanceB"), 9);
        Assert.Equal(5d, result.Outputs["endpointDistance"].Require<double>("endpointDistance"), 9);
        Assert.False(result.Outputs["withinSegments"].Require<bool>("withinSegments"));
        Assert.Equal("infiniteLines", result.Outputs["intersectionType"].Require<string>("intersectionType"));
    }

    [Fact]
    public async Task Intersection_EndpointTouchExposesZeroDistances()
    {
        var result = await Intersect(
            new(new(0, 0), new(10, 0)),
            new(new(10, 0), new(10, 10)));

        Assert.Equal(new VisionPoint2D(10, 0), result.Outputs["point"].Require<VisionPoint2D>("point"));
        Assert.Equal(1d, result.Outputs["tA"].Require<double>("tA"), 9);
        Assert.Equal(0d, result.Outputs["tB"].Require<double>("tB"), 9);
        Assert.Equal(0d, result.Outputs["endpointDistanceA"].Require<double>("endpointDistanceA"), 9);
        Assert.Equal(0d, result.Outputs["endpointDistanceB"].Require<double>("endpointDistanceB"), 9);
        Assert.Equal(0d, result.Outputs["endpointDistance"].Require<double>("endpointDistance"), 9);
        Assert.True(result.Outputs["withinSegments"].Require<bool>("withinSegments"));
        Assert.Equal("endpoint", result.Outputs["intersectionType"].Require<string>("intersectionType"));
    }

    [Fact]
    public async Task Intersection_WithinSegmentsExposesMidpointParametersAndDistances()
    {
        var result = await Intersect(
            new(new(0, 0), new(10, 0)),
            new(new(5, -5), new(5, 5)));

        Assert.Equal(new VisionPoint2D(5, 0), result.Outputs["point"].Require<VisionPoint2D>("point"));
        Assert.Equal(0.5d, result.Outputs["tA"].Require<double>("tA"), 9);
        Assert.Equal(0.5d, result.Outputs["tB"].Require<double>("tB"), 9);
        Assert.Equal(5d, result.Outputs["endpointDistanceA"].Require<double>("endpointDistanceA"), 9);
        Assert.Equal(5d, result.Outputs["endpointDistanceB"].Require<double>("endpointDistanceB"), 9);
        Assert.Equal(5d, result.Outputs["endpointDistance"].Require<double>("endpointDistance"), 9);
        Assert.True(result.Outputs["withinSegments"].Require<bool>("withinSegments"));
        Assert.Equal("withinSegments", result.Outputs["intersectionType"].Require<string>("intersectionType"));
    }

    [Fact]
    public void Intersection_DiagnosticPortsAreOptionalInCatalog()
    {
        // 原 geometry.intersection 已并入 geometry.intersections(operator=line)：
        // 直线模式特有的输出在目录中全部保持可选，避免破坏既有流程连线与校验。
        var item = BuiltInNodeCatalog.Require("geometry.intersections");
        string[] optionalPorts =
        [
            "x", "y", "tA", "tB", "withinSegments",
            "endpointDistanceA", "endpointDistanceB", "endpointDistance", "angleDeg"
        ];
        foreach (var name in optionalPorts)
        {
            var port = item.Outputs.Single(candidate => candidate.Name == name);
            Assert.False(port.Required, $"{name} must remain optional for workflow compatibility.");
        }
        Assert.Contains(item.Parameters, parameter => parameter.Name == "operator" && parameter.DefaultValue?.ToString() == "lineCircle");
        Assert.Contains(item.Parameters, parameter => parameter.Name == "parallelTolerance");
        Assert.Contains(item.Parameters, parameter => parameter.Name == "endpointTolerance");
        Assert.Contains(item.Parameters, parameter => parameter.Name == "requireWithinSegments");
        var line = item.Inputs.Single(port => port.Name == "line");
        var line2 = item.Inputs.Single(port => port.Name == "line2");
        Assert.Equal(["lineCircle", "segments", "line"], line.RequiredWhen!.Values);
        Assert.Equal(["segments", "line"], line2.RequiredWhen!.Values);
    }

    [Fact]
    public async Task Intersection_HandlesLongLinesWithoutOverflowingTheirDeterminant()
    {
        var result = await new IntersectionNode().ExecuteAsync(Inputs(
            ("lineA", VisionValue.Line(new(new(-1e200, 0), new(1e200, 0)))),
            ("lineB", VisionValue.Line(new(new(0, -1e200), new(0, 1e200))))), Node("geometry.intersection"), default);
        Assert.Equal(new VisionPoint2D(0, 0), result.Outputs["point"].Require<VisionPoint2D>("point"));
        Assert.True(result.Outputs["withinSegments"].Require<bool>("withinSegments"));
    }

    [Theory]
    [InlineData(1e-4)]
    [InlineData(1)]
    [InlineData(1e4)]
    public async Task Intersection_ParallelToleranceUsesScaleInvariantAngles(double scale)
    {
        // 夹角 2e-7° 必须大于显式给的 1e-7° 容差才算相交；默认 1e-6° 下面这条仍应判平行。
        const double angleDeg = 2e-7;
        var slope = Math.Tan(angleDeg * Math.PI / 180);
        var inputs = Inputs(("lineA", VisionValue.Line(new(new(0, 0), new(scale, 0)))),
            ("lineB", VisionValue.Line(new(new(0, 0), new(scale, scale * slope)))));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await new IntersectionNode().ExecuteAsync(
            inputs, Node("geometry.intersection"), default));
        var result = await new IntersectionNode().ExecuteAsync(
            inputs, Node("geometry.intersection", new { parallelTolerance = 1e-7 }), default);
        Assert.Equal(new VisionPoint2D(0, 0), result.Outputs["point"].Require<VisionPoint2D>("point"));
        Assert.True(result.Outputs["withinSegments"].Require<bool>("withinSegments"));
    }

    private static Task<NodeExecutorResult> Intersect(VisionLine2D lineA, VisionLine2D lineB)
        => new IntersectionNode().ExecuteAsync(Inputs(
            ("lineA", VisionValue.Line(lineA)), ("lineB", VisionValue.Line(lineB))),
            Node("geometry.intersection"), default).AsTask();

    [Fact]
    public async Task Angle_AcceptsRepresentableLongLines()
    {
        var result = await new AngleNode().ExecuteAsync(Inputs(
            ("lineA", VisionValue.Line(new(new(0, 0), new(1e200, 0)))),
            ("lineB", VisionValue.Line(new(new(0, 0), new(0, 1e200))))), Node("geometry.angle"), default);
        Assert.Equal(90d, result.Outputs["angle"].Require<double>("angle"));
    }
}
