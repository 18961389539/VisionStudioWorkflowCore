using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class RoiFromGeometryNode : IVisionNodeExecutor
{
    public string Type => "roi.fromGeometry";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var shape = node.GetString("shape", "rectangle").Trim().ToLowerInvariant();
        if (shape is not ("rectangle" or "circle" or "polygon"))
            throw new InvalidOperationException($"roi.fromGeometry shape '{shape}' is not supported (rectangle | circle | polygon).");
        var expand = node.GetDouble("expand", 0);
        if (!double.IsFinite(expand) || expand is < -1000 or > 1000) throw new InvalidOperationException("roi.fromGeometry expand must be within -1000..1000 px.");
        var geometryPorts = new[] { "rectangle", "circle", "pointList" }
            .Where(port => context.TryGetValue(port, out _)).ToArray();
        if (geometryPorts.Length > 1)
            throw new InvalidOperationException($"roi.fromGeometry shape '{shape}' conflicts with connected geometry ports: {string.Join(", ", geometryPorts)}. Connect only the port matching shape.");
        var expectedPort = shape == "rectangle" ? "rectangle" : shape == "circle" ? "circle" : "pointList";
        if (geometryPorts.Length == 1 && geometryPorts[0] != expectedPort)
            throw new InvalidOperationException($"roi.fromGeometry shape '{shape}' conflicts with port '{geometryPorts[0]}'; expected '{expectedPort}'.");
        var source = geometryPorts.Length == 1 ? $"port:{geometryPorts[0]}" : shape == "polygon" ? "pointsJson" : "numeric-parameters";

        VisionRoi roi; double x; double y; double width; double height; double radius; long pointCount;
        switch (shape)
        {
            case "rectangle":
            {
                var anchorCentre = node.GetString("rectangleAnchor", "topLeft").Trim().ToLowerInvariant() == "center";
                var rotation = 0.0;
                if (context.TryGetValue("rectangle", out var rectangleValue))
                {
                    var rectangle = rectangleValue.Require<VisionRectangle2D>("rectangle");
                    width = rectangle.Width; height = rectangle.Height; rotation = rectangle.AngleDeg;
                    (x, y) = anchorCentre
                        ? (rectangle.X - width / 2, rectangle.Y - height / 2)
                        : (rectangle.X, rectangle.Y);
                }
                else
                {
                    x = node.GetDouble("x", 0); y = node.GetDouble("y", 0);
                    width = node.GetDouble("width", 100); height = node.GetDouble("height", 100);
                }
                ToleranceGeometry.Finite(x, y, width, height);
                if (width <= 0 || height <= 0) throw new InvalidOperationException("roi.fromGeometry rectangle width and height must be positive.");
                // 旋转矩形取轴对齐外接框：ROI 本身没有角度概念，宁可放大也不漏检
                if (Math.Abs(rotation) > 1e-9)
                {
                    var radians = Math.Abs(rotation) * Math.PI / 180;
                    var cos = Math.Abs(Math.Cos(radians)); var sin = Math.Abs(Math.Sin(radians));
                    var cx = x + width / 2; var cy = y + height / 2;
                    var rotatedWidth = width * cos + height * sin; var rotatedHeight = width * sin + height * cos;
                    x = cx - rotatedWidth / 2; y = cy - rotatedHeight / 2;
                    width = rotatedWidth; height = rotatedHeight;
                }
                x -= expand; y -= expand; width += 2 * expand; height += 2 * expand;
                if (width <= 0 || height <= 0) throw new InvalidOperationException("roi.fromGeometry expand shrank the rectangle to nothing.");
                roi = new VisionRoi(VisionRoiType.Rectangle, x, y, width, height);
                radius = 0; pointCount = 4;
                break;
            }
            case "circle":
            {
                double cx; double cy;
                if (context.TryGetValue("circle", out var circleValue))
                {
                    var circle = circleValue.Require<VisionCircle>("circle");
                    cx = circle.X; cy = circle.Y; radius = circle.Radius;
                }
                else
                {
                    cx = node.GetDouble("centerX", 0); cy = node.GetDouble("centerY", 0); radius = node.GetDouble("radius", 50);
                }
                ToleranceGeometry.Finite(cx, cy, radius);
                radius += expand;
                if (radius <= 0) throw new InvalidOperationException("roi.fromGeometry circle radius must stay positive after expand.");
                roi = new VisionRoi(VisionRoiType.Circle, cx, cy, Radius: radius);
                x = cx; y = cy; width = radius * 2; height = radius * 2; pointCount = 1;
                break;
            }
            default:
            {
                VisionRoiPoint[] points;
                if (context.TryGetValue("pointList", out var pointListValue))
                {
                    var list = pointListValue.Require<IReadOnlyList<VisionPoint2D>>("pointList");
                    if (list.Count is < 3 or > RegionGapMath.MaxPolygonPoints)
                        throw new InvalidOperationException($"A polygon needs 3..{RegionGapMath.MaxPolygonPoints} points.");
                    points = list.Select(p => new VisionRoiPoint(p.X, p.Y)).ToArray();
                }
                else points = RegionGapMath.PolygonPoints(node.GetString("pointsJson", "[[20,20],[120,20],[120,120]]"));
                RegionGapMath.ValidatePolygon(points);
                points = RegionGapMath.ScalePolygon(points, expand);
                // expand 可能把点推到坐标上限外，或让负 expand 压出零面积；缩放后必须重新校验。
                RegionGapMath.ValidatePolygon(points);
                roi = new VisionRoi(VisionRoiType.Polygon, Points: points);
                thePolygonBounds(points, out x, out y, out width, out height);
                radius = 0; pointCount = points.Length;
                break;
            }
        }

        var diagnostics = CoordinateValidation.Diagnostics(Type, ("shape", shape), ("geometrySource", source),
            ("maxRasterizablePolygonPoints", RegionGapMath.MaxPolygonPoints), ("x", x), ("y", y),
            ("width", width), ("height", height), ("radius", radius), ("expand", expand), ("pointCount", pointCount));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["roi"] = VisionValue.Roi(roi), ["shape"] = VisionValue.String(shape),
                ["x"] = VisionValue.Double(x), ["y"] = VisionValue.Double(y),
                ["width"] = VisionValue.Double(width), ["height"] = VisionValue.Double(height),
                ["radius"] = VisionValue.Double(radius), ["pointCount"] = VisionValue.Integer(pointCount),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["shape"] = shape, ["geometrySource"] = source, ["x"] = x, ["y"] = y, ["width"] = width, ["height"] = height,
                ["radius"] = radius, ["expand"] = expand, ["pointCount"] = pointCount,
                ["unit"] = "px", ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));

        static void thePolygonBounds(VisionRoiPoint[] points, out double left, out double top, out double w, out double h)
        {
            var minX = points.Min(p => p.X); var maxX = points.Max(p => p.X);
            var minY = points.Min(p => p.Y); var maxY = points.Max(p => p.Y);
            left = minX; top = minY; w = maxX - minX; h = maxY - minY;
        }
    }
}
