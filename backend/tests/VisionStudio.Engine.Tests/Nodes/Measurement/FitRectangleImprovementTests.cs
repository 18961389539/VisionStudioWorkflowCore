using System.Text.Json;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// measure.fitRectangle 增强回归：最小外接矩形模式、长宽角度与四角点、矩形度、
/// 边缘平行/垂直度诊断以及缺角/局部遮挡报告。
/// </summary>
public sealed class FitRectangleImprovementTests
{
    [Fact]
    public async Task MinAreaRectMode_RecoversRotatedGeometryAngleAndCorners()
    {
        var points = RotatedRectContour(150, 120, 80, 30, 25);
        var result = await Run([new VisionContour(1, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))],
            """{"mode":"minAreaRect"}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("minAreaRect", result.Outputs["mode"].Require<string>("mode"));
        Assert.Equal("minAreaRect", result.Outputs["fitMethod"].Require<string>("fitMethod"));
        Assert.False(result.Outputs["robustFitApplied"].Require<bool>("robustFitApplied"));
        Assert.InRange(result.Outputs["width"].Require<double>("width"), 79.9, 80.1);
        Assert.InRange(result.Outputs["height"].Require<double>("height"), 29.9, 30.1);
        Assert.InRange(result.Outputs["length"].Require<double>("length"), 79.9, 80.1);
        Assert.InRange(result.Outputs["breadth"].Require<double>("breadth"), 29.9, 30.1);
        Assert.InRange(result.Outputs["aspectRatio"].Require<double>("aspectRatio"), 2.65, 2.68);
        Assert.InRange(result.Outputs["angle"].Require<double>("angle"), 24.9, 25.1);
        Assert.InRange(result.Outputs["angleMod180"].Require<double>("angleMod180"), 24.9, 25.1);
        Assert.Contains("image-y-down", result.Outputs["angleDirection"].Require<string>("angleDirection"));
        Assert.InRange(result.Outputs["centerX"].Require<double>("centerX"), 149.9, 150.1);
        Assert.InRange(result.Outputs["centerY"].Require<double>("centerY"), 119.9, 120.1);
        Assert.InRange(result.Outputs["rectangularity"].Require<double>("rectangularity"), 0.99, 1.0);
        Assert.True(result.Outputs["isRectangleLike"].Require<bool>("isRectangleLike"));
        Assert.True(result.Outputs["edgeGeometryValid"].Require<bool>("edgeGeometryValid"));
        Assert.InRange(result.Outputs["edgeParallelismErrorDeg"].Require<double>("edgeParallelismErrorDeg"), 0, 2);
        Assert.InRange(result.Outputs["edgePerpendicularityErrorDeg"].Require<double>("edgePerpendicularityErrorDeg"), 0, 2);

        var corners = result.Outputs["corners"].Require<IReadOnlyList<VisionPoint2D>>("corners");
        Assert.Equal(4, corners.Count);
        var meanX = corners.Average(point => point.X);
        var meanY = corners.Average(point => point.Y);
        Assert.InRange(meanX, 149.9, 150.1);
        Assert.InRange(meanY, 119.9, 120.1);
        var side01 = Distance(corners[0], corners[1]);
        var side12 = Distance(corners[1], corners[2]);
        Assert.InRange(Math.Max(side01, side12), 79.9, 80.1);
        Assert.InRange(Math.Min(side01, side12), 29.9, 30.1);
        using var cornersJson = JsonDocument.Parse(result.Outputs["cornersJson"].Require<string>("cornersJson"));
        Assert.Equal(4, cornersJson.RootElement.GetArrayLength());
        Assert.Contains("clockwise", result.Outputs["cornerOrder"].Require<string>("cornerOrder"));
    }

    [Fact]
    public async Task MinAreaRectMode_AcceptsTriangleButEdgeFitStillRequiresFivePoints()
    {
        var triangle = new[] { new VisionPoint2D(0, 0), new(60, 0), new(20, 30) };
        var result = await Run([new VisionContour(1, triangle, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))],
            """{"mode":"minAreaRect"}""");
        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(1L, result.Outputs["count"].Require<long>("count"));
        Assert.True(result.Outputs["rectangle"].Require<VisionRectangle2D>("rectangle").Width > 0);
        Assert.InRange(result.Outputs["rectangularity"].Require<double>("rectangularity"), 0.3, 1.0);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Run([new VisionContour(1, triangle, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))], "{}"));
        Assert.Contains("insufficientPoints", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingCornerAndPartialOcclusionAreReportedWhileKeepingRectangle()
    {
        // 80x30 矩形去掉右上角局部点（缺角/局部遮挡）。
        var points = RotatedRectContour(100, 100, 80, 30, 0)
            .Where(point => !(point.X > 112 && point.Y < 88)).ToArray();
        var result = await Run([new VisionContour(1, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))],
            """{"mode":"minAreaRect","minEdgeCoverage":0.9,"minRectangularity":0.98}""");

        Assert.True(result.Outputs.ContainsKey("rectangle"));
        Assert.True(result.Outputs["partialOcclusion"].Require<bool>("partialOcclusion"));
        Assert.True(result.Outputs["missingCornerCount"].Require<long>("missingCornerCount") >= 1);
        Assert.True(result.Outputs["rectangularity"].Require<double>("rectangularity") < 1);
        Assert.False(result.Outputs["rectangularityPassed"].Require<bool>("rectangularityPassed"));
        Assert.False(result.Outputs["isRectangleLike"].Require<bool>("isRectangleLike"));
        Assert.Contains("top", result.Outputs["underCoveredEdgesJson"].Require<string>("underCoveredEdgesJson"));
        using var corners = JsonDocument.Parse(result.Outputs["missingCornersJson"].Require<string>("missingCornersJson"));
        Assert.True(corners.RootElement.GetArrayLength() >= 1);
        Assert.Contains("corner", corners.RootElement[0].EnumerateObject().Select(property => property.Name));
    }

    [Fact]
    public async Task SkewedQuadrilateral_ReportsEdgeParallelismAndPerpendicularityErrors()
    {
        // 梯形：上下边平行，左右边各倾斜 14°，对边不平行且邻边不垂直。
        var corners = new[] { new VisionPoint2D(0, 0), new(100, 0), new(90, 40), new(10, 40) };
        var points = new List<VisionPoint2D>();
        for (var side = 0; side < 4; side++)
        {
            var start = corners[side]; var end = corners[(side + 1) % 4];
            for (var k = 0; k <= 8; k++)
                points.Add(new VisionPoint2D(start.X + (end.X - start.X) * k / 8.0,
                    start.Y + (end.Y - start.Y) * k / 8.0));
        }
        var result = await Run([new VisionContour(1, points.ToArray(), -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))],
            """{"mode":"minAreaRect"}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.True(result.Outputs["edgeGeometryValid"].Require<bool>("edgeGeometryValid"));
        Assert.True(result.Outputs["edgeParallelismErrorDeg"].Require<double>("edgeParallelismErrorDeg") > 5);
        Assert.True(result.Outputs["edgePerpendicularityErrorDeg"].Require<double>("edgePerpendicularityErrorDeg") > 5);
        Assert.InRange(result.Outputs["rectangularity"].Require<double>("rectangularity"), 0.7, 0.95);
        using var directions = JsonDocument.Parse(result.Outputs["edgeDirectionsJson"].Require<string>("edgeDirectionsJson"));
        Assert.Equal(4, directions.RootElement.GetArrayLength());
        Assert.All(directions.RootElement.EnumerateArray(), item => Assert.True(item.GetProperty("valid").GetBoolean()));
    }

    [Fact]
    public async Task EdgeFitMode_ExposesRobustMethodAndCornerOutputs()
    {
        var points = RotatedRectContour(120, 80, 40, 40, 0);
        var result = await Run([new VisionContour(1, points, -1, false, 0, 0, 0, new(0, 0, 1, 1), new(0, 0, 1))],
            """{"algorithm":"huber"}""");

        Assert.True(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal("edgeFit", result.Outputs["mode"].Require<string>("mode"));
        Assert.Equal("huber", result.Outputs["fitMethod"].Require<string>("fitMethod"));
        Assert.True(result.Outputs["robustFitApplied"].Require<bool>("robustFitApplied"));
        var corners = result.Outputs["corners"].Require<IReadOnlyList<VisionPoint2D>>("corners");
        Assert.Equal(4, corners.Count);
        Assert.InRange(result.Outputs["rectangularity"].Require<double>("rectangularity"), 0.95, 1.0);
        Assert.True(result.Outputs["edgeGeometryValid"].Require<bool>("edgeGeometryValid"));
        Assert.InRange(result.Outputs["edgeParallelismErrorDeg"].Require<double>("edgeParallelismErrorDeg"), 0, 5);
        Assert.InRange(result.Outputs["edgePerpendicularityErrorDeg"].Require<double>("edgePerpendicularityErrorDeg"), 0, 5);
    }

    private static VisionPoint2D[] RotatedRectContour(double cx, double cy, double length, double breadth,
        double angleDeg, int perSide = 6)
    {
        var halfL = length / 2; var halfB = breadth / 2;
        var local = new List<VisionPoint2D>();
        for (var i = 0; i < perSide; i++) local.Add(new(-halfL + length * i / perSide, -halfB));
        for (var i = 0; i < perSide; i++) local.Add(new(halfL, -halfB + breadth * i / perSide));
        for (var i = 0; i < perSide; i++) local.Add(new(halfL - length * i / perSide, halfB));
        for (var i = 0; i < perSide; i++) local.Add(new(-halfL, halfB - breadth * i / perSide));
        var radians = angleDeg * Math.PI / 180;
        var cos = Math.Cos(radians); var sin = Math.Sin(radians);
        return local.Select(point => new VisionPoint2D(
            cx + point.X * cos - point.Y * sin,
            cy + point.X * sin + point.Y * cos)).ToArray();
    }

    private static double Distance(VisionPoint2D a, VisionPoint2D b)
    {
        var dx = a.X - b.X; var dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static async Task<NodeExecutorResult> Run(IReadOnlyList<VisionContour> contours, string json)
    {
        var inputs = new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours(contours) };
        var node = new NodeDefinition("n1", "measure.fitRectangle", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json));
        return await new JLVisionFitRectangleNode().ExecuteAsync(new NodeExecutionContext(inputs), node, CancellationToken.None);
    }
}
