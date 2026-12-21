using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Tests;

/// <summary>
/// defect.geometry 契约升级（2026-12-18）：面积/周长/长宽/长宽比、圆度/矩形度/凸度、
/// 主方向、骨架长度、最大内接圆与外接矩形、像素/毫米单位、几何不确定度、
/// 类型专用特征、边界接触标记。
/// </summary>
public sealed class DefectGeometryUpgradeTests : IDisposable
{
    private readonly List<IDisposable> _outputs = new();
    public void Dispose() { foreach (var output in _outputs) output.Dispose(); }

    private async Task<NodeExecutorResult> Run(
        IReadOnlyList<VisionDetection> detections, string parametersJson = "{}",
        IReadOnlyList<VisionContour>? contours = null)
    {
        var inputs = new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections)
        };
        if (contours is not null)
            inputs["contours"] = VisionValue.Contours(contours);

        var node = new NodeDefinition("t", "defect.geometry", null, null,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(parametersJson));
        var result = await new DefectGeometryNode().ExecuteAsync(new(inputs), node, CancellationToken.None);
        _outputs.AddRange(result.Outputs.Values.Select(v => v.Value).OfType<IDisposable>());
        return result;
    }

    private static VisionDetection Det(
        double x = 10, double y = 10, double w = 40, double h = 5,
        double area = 200, double perimeter = 90)
        => new(0, x, y, w, h, area, perimeter, 0.2,
            new VisionCircle(x + w / 2, y + h / 2, Math.Max(w, h) / 2),
            new VisionRectangle2D(x, y, w, h), Confidence: 0.9);

    private static VisionContour SquareContour(double x = 10, double y = 10, double size = 20)
    {
        var points = new[]
        {
            new VisionPoint2D(x, y),
            new VisionPoint2D(x + size, y),
            new VisionPoint2D(x + size, y + size),
            new VisionPoint2D(x, y + size)
        };
        return new VisionContour(0, points, -1, false, size * size, 4 * size, 1.0,
            new VisionRectangle2D(x, y, size, size), new VisionCircle(x + size / 2, y + size / 2, size / 2));
    }

    [Fact]
    public async Task EmitsShapeMetricsAndTypeFeatures()
    {
        var result = await Run([Det()]);

        var geometry = JsonDocument.Parse(result.Outputs["geometryJson"].Require<string>("geometryJson")).RootElement;
        Assert.Equal(1, geometry.GetArrayLength());
        var entry = geometry[0];
        Assert.True(entry.TryGetProperty("area", out _));
        Assert.True(entry.TryGetProperty("perimeter", out _));
        Assert.True(entry.TryGetProperty("length", out _));
        Assert.True(entry.TryGetProperty("width", out _));
        Assert.True(entry.TryGetProperty("aspect", out _));
        Assert.True(entry.TryGetProperty("circularity", out _));
        Assert.True(entry.TryGetProperty("rectangularity", out _));
        Assert.True(entry.TryGetProperty("convexity", out _));
        Assert.True(entry.TryGetProperty("angleDeg", out _));
        Assert.True(entry.TryGetProperty("skeletonLength", out _));
        Assert.True(entry.TryGetProperty("maxInscribedCircle", out _));
        Assert.True(entry.TryGetProperty("minAreaRect", out _));
        Assert.True(entry.TryGetProperty("uncertainty", out _));
        Assert.True(entry.TryGetProperty("typeHint", out _));
        // 长条 40x5 → scratch-like
        Assert.Equal("scratch-like", entry.GetProperty("typeHint").GetString());
    }

    [Fact]
    public async Task MillimetreUnit_ScalesLengthWidthArea()
    {
        var result = await Run([Det(w: 40, h: 5, area: 200)],
            """{"measurementUnit":"mm","scale":0.01}""");

        Assert.Equal("mm", result.Outputs["measurementUnit"].Require<string>("measurementUnit"));
        Assert.Equal(0.01, result.Outputs["scale"].Require<double>("scale"), 6);
        // 40 px * 0.01 = 0.4 mm
        Assert.Equal(0.4, result.Outputs["maxLength"].Require<double>("maxLength"), 3);
        // 200 px² * 0.0001 = 0.02 mm²
        Assert.InRange(result.Outputs["totalArea"].Require<double>("totalArea"), 0.019, 0.021);

        var geometry = JsonDocument.Parse(result.Outputs["geometryJson"].Require<string>("geometryJson")).RootElement;
        Assert.Equal("mm", geometry[0].GetProperty("unit").GetString());
        Assert.True(geometry[0].TryGetProperty("lengthPx", out _));
        Assert.True(geometry[0].TryGetProperty("length", out _));
    }

    [Fact]
    public async Task BoundaryTouching_IsFlaggedSeparately()
    {
        // 贴左边界
        var touching = Det(x: 0, y: 50, w: 10, h: 10, area: 100, perimeter: 40);
        var interior = Det(x: 50, y: 50, w: 10, h: 10, area: 100, perimeter: 40);
        var result = await Run([touching, interior],
            """{"canvasWidth":200,"canvasHeight":200,"edgeMarginPx":5}""");

        Assert.Equal(1L, result.Outputs["boundaryTouchingCount"].Require<long>("boundaryTouchingCount"));
        var geometry = JsonDocument.Parse(result.Outputs["geometryJson"].Require<string>("geometryJson")).RootElement;
        Assert.True(geometry[0].GetProperty("boundaryTouching").GetBoolean());
        Assert.False(geometry[1].GetProperty("boundaryTouching").GetBoolean());
    }

    [Fact]
    public async Task Uncertainty_ReportsSigma()
    {
        var result = await Run([Det()]);

        var geometry = JsonDocument.Parse(result.Outputs["geometryJson"].Require<string>("geometryJson")).RootElement;
        var uncertainty = geometry[0].GetProperty("uncertainty");
        Assert.True(uncertainty.GetProperty("lengthSigma").GetDouble() > 0);
        Assert.True(uncertainty.GetProperty("widthSigma").GetDouble() > 0);
        Assert.True(uncertainty.TryGetProperty("angleSigmaDeg", out _));
        Assert.True(uncertainty.TryGetProperty("basis", out _));
    }

    [Fact]
    public async Task ContourBacked_ReportsConvexityAndMinAreaRect()
    {
        var contour = SquareContour();
        var det = Det(x: 10, y: 10, w: 20, h: 20, area: 400, perimeter: 80);
        var result = await Run([det], """{"pairingMode":"positional"}""", [contour]);

        var geometry = JsonDocument.Parse(result.Outputs["geometryJson"].Require<string>("geometryJson")).RootElement;
        Assert.Equal("contour", geometry[0].GetProperty("measurementSource").GetString());
        Assert.True(geometry[0].TryGetProperty("minAreaRect", out _));
        Assert.True(geometry[0].TryGetProperty("convexity", out _));
        // 正方形：矩形度应接近 1
        Assert.True(geometry[0].GetProperty("rectangularity").GetDouble() > 0.8);
    }

    [Fact]
    public async Task SummaryOutputs_ShapeAndBoundaryScalars()
    {
        var result = await Run(
            [Det(x: 0, y: 0, w: 40, h: 5), Det(x: 50, y: 50, w: 8, h: 8, area: 64, perimeter: 32)],
            """{"canvasWidth":100,"canvasHeight":100,"edgeMarginPx":2}""");

        Assert.True(result.Outputs.ContainsKey("maxCircularity"));
        Assert.True(result.Outputs.ContainsKey("maxRectangularity"));
        Assert.True(result.Outputs.ContainsKey("maxConvexity"));
        Assert.True(result.Outputs.ContainsKey("maxSkeletonLength"));
        Assert.True(result.Outputs.ContainsKey("maxInscribedRadius"));
        Assert.True(result.Outputs.ContainsKey("totalPerimeter"));
        Assert.True(result.Outputs["scratchLikeCount"].Require<long>("scratchLikeCount") >= 1);
    }

    [Fact]
    public async Task EmptyDetections_ReturnsFoundFalse()
    {
        var result = await Run([]);

        Assert.False(result.Outputs["found"].Require<bool>("found"));
        Assert.Equal(0L, result.Outputs["count"].Require<long>("count"));
        Assert.Equal(0d, result.Outputs["totalArea"].Require<double>("totalArea"));
    }
}
