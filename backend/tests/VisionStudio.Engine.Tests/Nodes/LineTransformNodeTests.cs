using System.Collections.Immutable;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

public sealed class LineTransformNodeTests
{
    private static NodeDefinition Def(string json = "{}")
        => new("test", "coordinate.transformLine", null, null, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);

    private static async Task<NodeExecutorResult> Execute(Dictionary<string, VisionValue> inputs, string json = "{}")
        => await new TransformLineNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);

    private static Task<InvalidOperationException> Fail(Dictionary<string, VisionValue> inputs, string json = "{}")
        => Assert.ThrowsAsync<InvalidOperationException>(() => Execute(inputs, json));

    private static VisionTransform2D Rigid(double angleDeg = 0, double tx = 0, double ty = 0)
        => VisionTransform2DMath.Rigid("A", "B", "mm", tx, ty, angleDeg);

    private static VisionTransform3D Transform3D(double zTranslation)
        => new("A", "B", "mm", ImmutableArray.Create(1d, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, zTranslation, 0, 0, 0, 1));

    private static void AssertClose(double expected, double actual, double tolerance = 1e-9)
        => Assert.InRange(Math.Abs(expected - actual), 0, tolerance);

    [Fact]
    public async Task TransformLine_2D_Segment_EmitsUnifiedFormDirectionLengthAndAngles()
    {
        var result = await Execute(new()
        {
            ["line"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(3, 4))),
            ["transform"] = VisionValue.Transform(Rigid(0, 10, 0))
        });

        Assert.Equal("segment", result.Outputs["lineKind"].Require<string>("lineKind"));
        Assert.Equal(2L, result.Outputs["dimension"].Require<long>("dimension"));
        AssertClose(5, result.Outputs["lengthValue"].Require<double>("lengthValue"));
        AssertClose(5, result.Outputs["inputLength"].Require<double>("inputLength"));
        AssertClose(1, result.Outputs["lengthScale"].Require<double>("lengthScale"));
        Assert.False(result.Outputs["lengthChanged"].Require<bool>("lengthChanged"));
        AssertClose(0.6, result.Outputs["directionX"].Require<double>("directionX"));
        AssertClose(0.8, result.Outputs["directionY"].Require<double>("directionY"));
        AssertClose(1, result.Outputs["directionLength"].Require<double>("directionLength"));
        AssertClose(5, result.Outputs["inputDirectionLength"].Require<double>("inputDirectionLength"));
        Assert.True(result.Outputs["directionNormalized"].Require<bool>("directionNormalized"));
        AssertClose(53.13010235415598, result.Outputs["angleDeg"].Require<double>("angleDeg"), 1e-9);
        AssertClose(0, result.Outputs["angleChangeDeg"].Require<double>("angleChangeDeg"));
        Assert.False(result.Outputs["nonRigidLineDistortion"].Require<bool>("nonRigidLineDistortion"));
        Assert.Equal("notRequested", result.Outputs["intersectionStatus"].Require<string>("intersectionStatus"));
        var interval = JsonSerializer.Deserialize<JsonElement>(result.Outputs["effectiveIntervalJson"].Require<string>("effectiveIntervalJson"));
        Assert.Equal("finite", interval.GetProperty("kind").GetString());
        AssertClose(0, interval.GetProperty("min").GetDouble());
        AssertClose(5, interval.GetProperty("max").GetDouble());
        var form = JsonSerializer.Deserialize<JsonElement>(result.Outputs["lineFormJson"].Require<string>("lineFormJson"));
        Assert.Equal("segment", form.GetProperty("kind").GetString());
        Assert.Equal("pointDirection+standardForm", form.GetProperty("form").GetString());
        AssertClose(0.6, form.GetProperty("direction").GetProperty("x").GetDouble());
        Assert.True(form.GetProperty("directionNormalized").GetBoolean());
        var line = result.Outputs["line"].Require<VisionCoordinateLine2D>("line");
        AssertClose(10, line.Start.X); AssertClose(0, line.Start.Y); AssertClose(13, line.End.X); AssertClose(4, line.End.Y);
        Assert.True(result.Outputs["valid"].Require<bool>("valid"));
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("none", result.Outputs["errorCode"].Require<string>("errorCode"));
        Assert.Equal(result.Outputs["diagnosticsJson"].Require<string>("diagnosticsJson"), result.Outputs["diagnostics"].Require<string>("diagnostics"));
        Assert.Equal("A", result.Outputs["sourceFrame"].Require<string>("sourceFrame"));
        Assert.Equal("B", result.Outputs["targetFrame"].Require<string>("targetFrame"));
        Assert.Equal("mm", result.Outputs["unit"].Require<string>("unit"));
        Assert.Equal("A -> B", result.Outputs["transformPath"].Require<string>("transformPath"));
    }

    [Fact]
    public async Task TransformLine_2D_NonRigidAffine_ReportsDirectionAndLengthChange()
    {
        var scaleX = new VisionTransform2D("A", "B", "mm", 2, 0, 0, 0, 1, 0, 0, 0, 1, "mm");
        var result = await Execute(new()
        {
            ["line"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(1, 1))),
            ["transform"] = VisionValue.Transform(scaleX)
        });

        AssertClose(Math.Sqrt(5), result.Outputs["lengthValue"].Require<double>("lengthValue"));
        AssertClose(Math.Sqrt(2), result.Outputs["inputLength"].Require<double>("inputLength"));
        AssertClose(Math.Sqrt(5 / 2d), result.Outputs["lengthScale"].Require<double>("lengthScale"));
        Assert.True(result.Outputs["lengthChanged"].Require<bool>("lengthChanged"));
        Assert.True(result.Outputs["nonRigidTransform"].Require<bool>("nonRigidTransform"));
        Assert.True(result.Outputs["nonRigidLineDistortion"].Require<bool>("nonRigidLineDistortion"));
        AssertClose(-18.43494882292201, result.Outputs["angleChangeDeg"].Require<double>("angleChangeDeg"), 1e-9);
        Assert.True(result.Outputs["directionChanged"].Require<bool>("directionChanged"));
        var diag = result.Outputs["diagnostics"].Require<string>("diagnostics");
        Assert.Contains("non-rigid-line-distortion", diag);
        Assert.Contains("distortionNote", diag);
        Assert.True(result.Outputs["warningCount"].Require<long>("warningCount") >= 3);
    }

    [Fact]
    public async Task TransformLine_2D_Infinite_IntersectsCircleAndComputesLineLineDistance()
    {
        var circleResult = await Execute(new()
        {
            ["line"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(10, 0))),
            ["transform"] = VisionValue.Transform(Rigid()),
            ["circle"] = VisionValue.Circle(new VisionCircle(5, 0, 2))
        }, """{"lineKind":"infiniteLine"}""");

        Assert.Equal("infiniteLine", circleResult.Outputs["lineKind"].Require<string>("lineKind"));
        Assert.False(circleResult.Outputs.ContainsKey("length"));
        Assert.False(circleResult.Outputs.ContainsKey("startX"));
        var interval = JsonSerializer.Deserialize<JsonElement>(circleResult.Outputs["effectiveIntervalJson"].Require<string>("effectiveIntervalJson"));
        Assert.Equal("unbounded", interval.GetProperty("kind").GetString());
        Assert.Equal("intersecting", circleResult.Outputs["intersectionStatus"].Require<string>("intersectionStatus"));
        Assert.Equal(2L, circleResult.Outputs["intersectionCount"].Require<long>("intersectionCount"));
        using var intersections = JsonDocument.Parse(circleResult.Outputs["intersectionsJson"].Require<string>("intersectionsJson"));
        var xs = intersections.RootElement.EnumerateArray().Select(e => e.GetProperty("x").GetDouble()).OrderBy(x => x).ToArray();
        AssertClose(3, xs[0]); AssertClose(7, xs[1]);
        Assert.All(intersections.RootElement.EnumerateArray(), e => Assert.Equal("line-circle", e.GetProperty("kind").GetString()));

        var other = VisionValue.CoordinateLine(new VisionCoordinateLine2D(
            new VisionCoordinatePoint2D(0, 3, "B", "mm"), new VisionCoordinatePoint2D(10, 3, "B", "mm")));
        var distanceResult = await Execute(new()
        {
            ["line"] = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(10, 0))),
            ["transform"] = VisionValue.Transform(Rigid()),
            ["otherLine"] = other
        }, """{"lineKind":"infiniteLine"}""");
        AssertClose(3, distanceResult.Outputs["lineDistance"].Require<double>("lineDistance"));
        Assert.Equal("parallel", distanceResult.Outputs["intersectionStatus"].Require<string>("intersectionStatus"));
        Assert.Equal(0L, distanceResult.Outputs["intersectionCount"].Require<long>("intersectionCount"));
    }

    [Fact]
    public async Task TransformLine_2D_StandardFormLineJson_IntersectsContour()
    {
        var contour = new VisionContour(7, [new VisionPoint2D(0, 0), new VisionPoint2D(10, 0), new VisionPoint2D(10, 4), new VisionPoint2D(0, 4)],
            -1, false, 40, 28, 0.6, new VisionRectangle2D(0, 0, 10, 4), new VisionCircle(5, 2, 5));
        var result = await Execute(new()
        {
            ["transform"] = VisionValue.Transform(Rigid()),
            ["contour"] = VisionValue.Contours([contour])
        }, """{"lineJson":"{\"a\":0,\"b\":1,\"c\":-2}"}""");

        Assert.Equal("infiniteLine", result.Outputs["lineKind"].Require<string>("lineKind"));
        AssertClose(2, result.Outputs["pointY"].Require<double>("pointY"));
        AssertClose(-1, result.Outputs["directionX"].Require<double>("directionX"));
        Assert.Equal("intersecting", result.Outputs["intersectionStatus"].Require<string>("intersectionStatus"));
        Assert.Equal(2L, result.Outputs["intersectionCount"].Require<long>("intersectionCount"));
        using var intersections = JsonDocument.Parse(result.Outputs["intersectionsJson"].Require<string>("intersectionsJson"));
        Assert.All(intersections.RootElement.EnumerateArray(), e =>
        {
            Assert.Equal("line-contour", e.GetProperty("kind").GetString());
            AssertClose(2, e.GetProperty("y").GetDouble());
            Assert.Equal(7L, e.GetProperty("contourIndex").GetInt64());
        });
    }

    [Fact]
    public async Task TransformLine_3D_InteractsWithPlaneAndOtherLine3D()
    {
        var line3D = VisionValue.CoordinateLine3D(new VisionCoordinateLine3D(
            new VisionCoordinatePoint3D(0, 0, 0, "A", "mm"), new VisionCoordinatePoint3D(0, 0, 10, "A", "mm")));
        var result = await Execute(new()
        {
            ["line3D"] = line3D,
            ["transform3D"] = VisionValue.Transform3D(Transform3D(5)),
            ["planeJson"] = VisionValue.String("""{"nx":0,"ny":0,"nz":1,"d":-10}"""),
            ["otherLine3D"] = VisionValue.CoordinateLine3D(new VisionCoordinateLine3D(
                new VisionCoordinatePoint3D(5, 0, 0, "B", "mm"), new VisionCoordinatePoint3D(5, 0, 20, "B", "mm")))
        }, """{"otherLineKind":"infiniteLine"}""");

        Assert.Equal("segment", result.Outputs["lineKind"].Require<string>("lineKind"));
        Assert.Equal(3L, result.Outputs["dimension"].Require<long>("dimension"));
        var transformed = result.Outputs["line3D"].Require<VisionCoordinateLine3D>("line3D");
        AssertClose(5, transformed.Start.Z); AssertClose(15, transformed.End.Z); AssertClose(10, transformed.Length);
        AssertClose(1, result.Outputs["directionZ"].Require<double>("directionZ"));
        AssertClose(90, result.Outputs["elevationDeg"].Require<double>("elevationDeg"));
        AssertClose(0, result.Outputs["azimuthDeg"].Require<double>("azimuthDeg"));
        AssertClose(5, result.Outputs["lineDistance"].Require<double>("lineDistance"));
        AssertClose(0, result.Outputs["planeDistance"].Require<double>("planeDistance"));
        Assert.Equal("intersecting", result.Outputs["intersectionStatus"].Require<string>("intersectionStatus"));
        Assert.Equal(1L, result.Outputs["intersectionCount"].Require<long>("intersectionCount"));
        using var intersections = JsonDocument.Parse(result.Outputs["intersectionsJson"].Require<string>("intersectionsJson"));
        var hit = intersections.RootElement.EnumerateArray().Single(e => e.GetProperty("kind").GetString() == "line-plane");
        AssertClose(10, hit.GetProperty("z").GetDouble());
        var form = JsonSerializer.Deserialize<JsonElement>(result.Outputs["lineFormJson"].Require<string>("lineFormJson"));
        Assert.Equal(2, form.GetProperty("standardForm").GetArrayLength());
        Assert.Equal(3, form.GetProperty("dimension").GetInt32());
    }

    [Fact]
    public async Task TransformLine_RejectsConflictingAndInvalidLines()
    {
        var transform = VisionValue.Transform(Rigid());
        var line = VisionValue.Line(new VisionLine2D(new VisionPoint2D(0, 0), new VisionPoint2D(1, 0)));
        var line3D = VisionValue.CoordinateLine3D(new VisionCoordinateLine3D(
            new VisionCoordinatePoint3D(0, 0, 0, "A", "mm"), new VisionCoordinatePoint3D(1, 0, 0, "A", "mm")));
        var missing = await Fail(new() { ["transform"] = transform });
        Assert.Contains("errorCode=missingInput", missing.Message);
        var conflict = await Fail(new() { ["line"] = line, ["line3D"] = line3D, ["transform"] = transform, ["transform3D"] = VisionValue.Transform3D(Transform3D(0)) });
        Assert.Contains("errorCode=conflictingInputs", conflict.Message);
        var noTransform = await Fail(new() { ["line"] = line });
        Assert.Contains("transformRequired", noTransform.Message);
        var badJson = await Fail(new() { ["transform"] = transform }, """{"lineJson":"{\"point\":[0,0],\"direction\":[0,0]}"}""");
        Assert.Contains("directionInvalid", badJson.Message);
        var planeIn2D = await Fail(new() { ["line"] = line, ["transform"] = transform }, """{"planeJson":"{\"a\":0,\"b\":0,\"c\":1,\"d\":0}"}""");
        Assert.Contains("conflictingInputs", planeIn2D.Message);
        var badCircle = await Fail(new()
        {
            ["line"] = line,
            ["transform"] = transform,
            ["circle"] = VisionValue.Circle(new VisionCircle(0, 0, 0))
        });
        Assert.Contains("invalidParameter", badCircle.Message);
    }
}
