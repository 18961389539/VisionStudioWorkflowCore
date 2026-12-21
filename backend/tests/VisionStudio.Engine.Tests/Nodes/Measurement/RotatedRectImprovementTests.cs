using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Engine.Camera;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.rotatedRect 增强回归：长/短边规范化、角度范围与跨 90° 稳定、
/// previousAngle 角度连续化、四角点顺序、外接/内接框、矩形偏差评价与方向稳定性。
/// </summary>
public sealed class RotatedRectImprovementTests
{
    private static NodeDefinition Def(string json = "{}") => new("test", "measure.rotatedRect", null, null,
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
    private static NodeExecutionContext Ctx(Dictionary<string, VisionValue> inputs) => new(inputs);
    private static VisionValue Img(Mat mat) => VisionValue.Image(VisionImage.Own(mat.Clone()));

    private static async Task<NodeExecutorResult> Run(Mat image, string json = "{}", double? previousAngle = null)
    {
        var inputs = new Dictionary<string, VisionValue> { ["image"] = Img(image) };
        if (previousAngle is { } angle) inputs["previousAngle"] = VisionValue.Double(angle);
        return await new RotatedRectangleNode().ExecuteAsync(Ctx(inputs), Def(json), CancellationToken.None);
    }

    private static Mat RenderRotated(double cx, double cy, double length, double breadth, double angleDeg, int size = 240)
    {
        var image = new Mat(size, size, MatType.CV_8UC1, Scalar.All(0));
        var radians = angleDeg * Math.PI / 180;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        var halfLength = length / 2; var halfBreadth = breadth / 2;
        Point Shifted(double lx, double ly)
        {
            var x = cx + cos * lx - sin * ly;
            var y = cy + sin * lx + cos * ly;
            return new Point((int)Math.Round(x * 16), (int)Math.Round(y * 16));
        }
        var polygon = new[]
        {
            Shifted(-halfLength, -halfBreadth), Shifted(halfLength, -halfBreadth),
            Shifted(halfLength, halfBreadth), Shifted(-halfLength, halfBreadth)
        };
        Cv2.FillPoly(image, new[] { polygon }, Scalar.All(255), LineTypes.Link8, 4);
        return image;
    }

    [Fact]
    public async Task CanonicalLongShortAndAngleRange_NoSwapOrAngleJumpAcross90()
    {
        using var horizontal = RenderRotated(120, 120, 80, 30, 0);
        var axis = await Run(horizontal, """{"minArea":100}""");
        Assert.True(axis.Outputs.ContainsKey("rectangle"));
        Assert.InRange(axis.Outputs["length"].Require<double>("length"), 78, 81);
        Assert.InRange(axis.Outputs["breadth"].Require<double>("breadth"), 28, 31);
        Assert.Equal(axis.Outputs["length"].Require<double>("length"), axis.Outputs["width"].Require<double>("width"), 6);
        Assert.Equal(axis.Outputs["breadth"].Require<double>("breadth"), axis.Outputs["height"].Require<double>("height"), 6);
        Assert.Equal(axis.Outputs["angleMod180"].Require<double>("angleMod180"), axis.Outputs["angle"].Require<double>("angle"), 6);
        Assert.Contains("image-y-down", axis.Outputs["angleConvention"].Require<string>("angleConvention"));
        Assert.Contains("[0,180)", axis.Outputs["angleConvention"].Require<string>("angleConvention"));

        // 同一长条在 85° 与 95°：长边始终是 80、短边始终是 30，角度分别保持在 85/95 附近。
        using var near90A = RenderRotated(120, 120, 80, 30, 85);
        using var near90B = RenderRotated(120, 120, 80, 30, 95);
        var a = await Run(near90A, """{"minArea":100}""");
        var b = await Run(near90B, """{"minArea":100}""");
        foreach (var result in new[] { a, b })
        {
            Assert.InRange(result.Outputs["length"].Require<double>("length"), 77, 82);
            Assert.InRange(result.Outputs["breadth"].Require<double>("breadth"), 27, 32);
            Assert.InRange(result.Outputs["aspectRatio"].Require<double>("aspectRatio"), 2.35, 3.05);
            Assert.InRange(result.Outputs["angleMod180"].Require<double>("angleMod180"), 0, 180);
        }
        Assert.InRange(a.Outputs["angleMod180"].Require<double>("angleMod180"), 82.5, 87.5);
        Assert.InRange(b.Outputs["angleMod180"].Require<double>("angleMod180"), 92.5, 97.5);
    }

    [Fact]
    public async Task PreviousAngle_UnwrapsContinuousAngleAcross180AndReportsDelta()
    {
        using var nearZero = RenderRotated(120, 120, 80, 30, 2);
        var withoutReference = await Run(nearZero, """{"minArea":100}""");
        Assert.False(withoutReference.Outputs["angleReferenceUsed"].Require<bool>("angleReferenceUsed"));
        Assert.False(withoutReference.Outputs.ContainsKey("angleDeltaDeg"));
        var wrapped = withoutReference.Outputs["angleMod180"].Require<double>("angleMod180");
        Assert.InRange(wrapped, 0, 5);

        // 上一帧 178°、本帧约 2°：连续化到 182°，而不是回绕到 2°；增量约 +4°。
        var continued = await Run(nearZero, """{"minArea":100}""", previousAngle: 178);
        Assert.True(continued.Outputs["angleReferenceUsed"].Require<bool>("angleReferenceUsed"));
        var continuous = continued.Outputs["continuousAngleDeg"].Require<double>("continuousAngleDeg");
        var delta = continued.Outputs["angleDeltaDeg"].Require<double>("angleDeltaDeg");
        Assert.InRange(continuous, 179.5, 184.5);
        Assert.Equal(continuous - 178, delta, 6);
        Assert.InRange(delta, 1.5, 6.5);

        // 上一帧 -2°、本帧约 178°：连续化到 -2° 一侧。
        using var near180 = RenderRotated(120, 120, 80, 30, 178);
        var reverse = await Run(near180, """{"minArea":100}""", previousAngle: -2);
        var reverseContinuous = reverse.Outputs["continuousAngleDeg"].Require<double>("continuousAngleDeg");
        Assert.InRange(reverseContinuous, -4.5, 0.5);
        Assert.Equal(reverseContinuous + 2, reverse.Outputs["angleDeltaDeg"].Require<double>("angleDeltaDeg"), 6);
    }

    [Fact]
    public async Task Corners_AreOrderedClockwise_AndOuterInnerBoxesAreGeometricallyConsistent()
    {
        const double length = 100, breadth = 40, angle = 30;
        using var image = RenderRotated(120, 120, length, breadth, angle);
        var result = await Run(image, """{"minArea":100}""");
        var measuredLength = result.Outputs["length"].Require<double>("length");
        var measuredBreadth = result.Outputs["breadth"].Require<double>("breadth");
        Assert.InRange(measuredLength, 97, 103);
        Assert.InRange(measuredBreadth, 37, 43);

        var corners = result.Outputs["corners"].Require<IReadOnlyList<VisionPoint2D>>("corners");
        Assert.Equal(4, corners.Count);
        var center = result.Outputs["center"].Require<VisionPoint2D>("center");
        Assert.InRange(corners.Average(p => p.X), center.X - 0.01, center.X + 0.01);
        Assert.InRange(corners.Average(p => p.Y), center.Y - 0.01, center.Y + 0.01);
        for (var index = 0; index < 4; index++)
        {
            var current = corners[index]; var next = corners[(index + 1) % 4]; var after = corners[(index + 2) % 4];
            var cross = (next.X - current.X) * (after.Y - next.Y) - (next.Y - current.Y) * (after.X - next.X);
            Assert.True(cross > 0, $"corner turn {index} must be clockwise in image coordinates");
        }
        // 0->1 沿长边，1->2 沿短边。
        var side01 = Math.Sqrt(Math.Pow(corners[1].X - corners[0].X, 2) + Math.Pow(corners[1].Y - corners[0].Y, 2));
        var side12 = Math.Sqrt(Math.Pow(corners[2].X - corners[1].X, 2) + Math.Pow(corners[2].Y - corners[1].Y, 2));
        Assert.InRange(side01, measuredLength - 0.01, measuredLength + 0.01);
        Assert.InRange(side12, measuredBreadth - 0.01, measuredBreadth + 0.01);
        Assert.Contains("clockwise", result.Outputs["cornerOrder"].Require<string>("cornerOrder"));
        using var cornersJson = JsonDocument.Parse(result.Outputs["cornersJson"].Require<string>("cornersJson"));
        Assert.Equal(4, cornersJson.RootElement.GetArrayLength());
        Assert.Equal(0, cornersJson.RootElement[0].GetProperty("index").GetInt32());
        Assert.Equal(3, cornersJson.RootElement[3].GetProperty("index").GetInt32());

        var outer = result.Outputs["outerBox"].Require<VisionRectangle2D>("outerBox");
        Assert.Equal(0, outer.AngleDeg, 6);
        var minX = corners.Min(p => p.X); var maxX = corners.Max(p => p.X);
        var minY = corners.Min(p => p.Y); var maxY = corners.Max(p => p.Y);
        Assert.Equal((minX + maxX) / 2, outer.X, 4);
        Assert.Equal((minY + maxY) / 2, outer.Y, 4);
        Assert.Equal(maxX - minX, outer.Width, 4);
        Assert.Equal(maxY - minY, outer.Height, 4);
        var measuredAngleDeg = result.Outputs["angleMod180"].Require<double>("angleMod180");
        var radians = measuredAngleDeg * Math.PI / 180;
        Assert.Equal(measuredLength * Math.Abs(Math.Cos(radians)) + measuredBreadth * Math.Abs(Math.Sin(radians)), outer.Width, 2);
        Assert.Equal(measuredLength * Math.Abs(Math.Sin(radians)) + measuredBreadth * Math.Abs(Math.Cos(radians)), outer.Height, 2);

        var inner = result.Outputs["innerBox"].Require<VisionRectangle2D>("innerBox");
        Assert.Equal(0, inner.AngleDeg, 6);
        Assert.Equal(center.X, inner.X, 6);
        Assert.Equal(center.Y, inner.Y, 6);
        Assert.True(inner.Width > 0 && inner.Height > 0);
        Assert.True(inner.Width < outer.Width && inner.Height < outer.Height);
        // 30° 长 100 宽 40 的最大中心轴对齐内接框：短边约束最优 40 × (40/(2cos30°)) ≈ 40 × 23.09。
        var measuredAngle = result.Outputs["angleMod180"].Require<double>("angleMod180") * Math.PI / 180;
        var cos = Math.Cos(measuredAngle); var sin = Math.Sin(measuredAngle);
        Assert.InRange(inner.Width, 36, 42);
        Assert.InRange(inner.Height, 20, 28);
        foreach (var sx in new[] { -1, 1 })
        foreach (var sy in new[] { -1, 1 })
        {
            var dx = sx * inner.Width / 2; var dy = sy * inner.Height / 2;
            var localX = dx * cos + dy * sin;
            var localY = -dx * sin + dy * cos;
            Assert.True(Math.Abs(localX) <= measuredLength / 2 + 1e-6, "inner box must stay inside the rotated rectangle");
            Assert.True(Math.Abs(localY) <= measuredBreadth / 2 + 1e-6, "inner box must stay inside the rotated rectangle");
        }
        // 最优内接框至少贴住一组对边（短边约束）：max |localY| 等于 breadth/2。
        var maxLocalY = new[] { -1, 1 }.SelectMany(sx => new[] { -1, 1 }.Select(sy =>
        {
            var dx = sx * inner.Width / 2; var dy = sy * inner.Height / 2;
            return Math.Abs(-dx * sin + dy * cos);
        })).Max();
        Assert.Equal(measuredBreadth / 2, maxLocalY, 3);
    }

    [Fact]
    public async Task DeviationEvaluationAndDirectionStability_SeparateRectangleFromTriangle()
    {
        using var rectangle = RenderRotated(120, 120, 90, 40, 20);
        var rect = await Run(rectangle, """{"minArea":100,"deviationTolerancePx":2.5}""");
        Assert.True(rect.Outputs["isRectangleLike"].Require<bool>("isRectangleLike"));
        Assert.InRange(rect.Outputs["rectangularity"].Require<double>("rectangularity"), 0.93, 1.0);
        Assert.InRange(rect.Outputs["deviationRms"].Require<double>("deviationRms"), 0, 1.5);
        Assert.Equal(2.5, rect.Outputs["deviationTolerancePx"].Require<double>("deviationTolerancePx"), 6);
        Assert.InRange(rect.Outputs["inlierRatio"].Require<double>("inlierRatio"), 0.9, 1.0);
        Assert.True(rect.Outputs["edgeGeometryValid"].Require<bool>("edgeGeometryValid"));
        Assert.InRange(rect.Outputs["edgeDirectionDeviationDeg"].Require<double>("edgeDirectionDeviationDeg"), 0, 5);
        Assert.InRange(rect.Outputs["minEdgeCoverage"].Require<double>("minEdgeCoverage"), 0.75, 1.0);
        Assert.InRange(rect.Outputs["directionStability"].Require<double>("directionStability"), 0.7, 1.0);
        Assert.Contains("\"top\"", rect.Outputs["edgeCoverageJson"].Require<string>("edgeCoverageJson"));
        Assert.Contains("deviationDeg", rect.Outputs["edgeDirectionsJson"].Require<string>("edgeDirectionsJson"));

        // 直角三角形明显不是矩形：矩形度低、边界偏差大、方向稳定性下降。
        using var triangle = new Mat(240, 240, MatType.CV_8UC1, Scalar.All(0));
        Cv2.FillPoly(triangle, new[] { new[] { new Point(60, 180), new Point(180, 180), new Point(60, 60) } }, Scalar.All(255));
        var tri = await Run(triangle, """{"minArea":100,"deviationTolerancePx":1}""");
        Assert.False(tri.Outputs["isRectangleLike"].Require<bool>("isRectangleLike"));
        Assert.InRange(tri.Outputs["rectangularity"].Require<double>("rectangularity"), 0.3, 0.7);
        Assert.True(tri.Outputs["deviationMax"].Require<double>("deviationMax") > 3);
        Assert.True(tri.Outputs["inlierRatio"].Require<double>("inlierRatio") < 0.9);
        Assert.True(tri.Outputs["directionStability"].Require<double>("directionStability") <
            rect.Outputs["directionStability"].Require<double>("directionStability"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(rectangle, """{"minArea":100,"deviationTolerancePx":-1}"""));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await Run(rectangle, """{"minArea":100}""", previousAngle: double.NaN));
    }
}
