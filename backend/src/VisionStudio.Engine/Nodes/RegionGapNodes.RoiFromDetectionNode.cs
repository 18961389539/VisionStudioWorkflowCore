using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

public sealed class RoiFromDetectionNode : IVisionNodeExecutor
{
    public string Type => "roi.fromDetection";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var detections = context.Require<IReadOnlyList<VisionDetection>>("detections");
        var index = node.GetInt("index", 0);
        if (index < 0 || index > 100000) throw new InvalidOperationException("roi.fromDetection index must be 0..100000.");
        var emptyPolicy = node.GetString("emptyPolicy", "empty").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail")) throw new InvalidOperationException("roi.fromDetection emptyPolicy must be empty or fail.");
        var shape = node.GetString("shape", "rectangle").Trim().ToLowerInvariant();
        if (shape is not ("rectangle" or "circle"))
            throw new InvalidOperationException($"roi.fromDetection shape '{shape}' is not supported (rectangle | circle).");
        var expand = node.GetDouble("expand", 0);
        if (!double.IsFinite(expand) || expand is < -1000 or > 1000) throw new InvalidOperationException("roi.fromDetection expand must be within -1000..1000 px.");

        if (index >= detections.Count)
        {
            var missing = CoordinateValidation.Diagnostics(Type, ("found", false), ("requestedIndex", index),
                ("selectedIndex", -1), ("detectionCount", detections.Count), ("emptyPolicy", emptyPolicy));
            if (emptyPolicy == "fail")
                throw new InvalidOperationException($"roi.fromDetection found no ROI: requestedIndex={index}, detectionCount={detections.Count}, selectedIndex=-1.");
            return ValueTask.FromResult(new NodeExecutorResult(
                new Dictionary<string, VisionValue>
                {
                    ["found"] = VisionValue.Boolean(false), ["index"] = VisionValue.Integer(index), ["x"] = VisionValue.Double(0), ["y"] = VisionValue.Double(0),
                    ["width"] = VisionValue.Double(0), ["height"] = VisionValue.Double(0), ["radius"] = VisionValue.Double(0),
                    ["diagnostics"] = VisionValue.String(missing)
                },
                new Dictionary<string, object?>
                {
                    ["found"] = false, ["requestedIndex"] = index, ["selectedIndex"] = -1,
                    ["detectionCount"] = detections.Count, ["emptyPolicy"] = emptyPolicy, ["diagnostics"] = missing
                }));
        }

        var detection = detections[index];
        double x, y, width, height, radius;
        VisionRoi roi;
        var anchor = "bounding-box";
        if (shape == "rectangle")
        {
            var box = detection.BoundingBox;
            var boxValid = double.IsFinite(box.X) && double.IsFinite(box.Y) && double.IsFinite(box.Width) && double.IsFinite(box.Height)
                && box.Width > 0 && box.Height > 0;
            if (boxValid)
            {
                // BoundingBox 的 X/Y 是左上角；Detection.X/Y 在不同生产者中可能是质心，不能直接减半宽高。
                x = box.X - expand; y = box.Y - expand;
                width = box.Width + 2 * expand; height = box.Height + 2 * expand;
            }
            else
            {
                anchor = "detection-centre-fallback";
                ToleranceGeometry.Finite(detection.X, detection.Y, detection.Width, detection.Height);
                width = detection.Width + 2 * expand; height = detection.Height + 2 * expand;
                x = detection.X - width / 2; y = detection.Y - height / 2;
            }
            if (width <= 0 || height <= 0) throw new InvalidOperationException("roi.fromDetection expand shrank the box to nothing.");
            roi = new VisionRoi(VisionRoiType.Rectangle, x, y, width, height);
            radius = 0;
        }
        else
        {
            var circle = detection.Circle;
            var circleValid = double.IsFinite(circle.X) && double.IsFinite(circle.Y) && double.IsFinite(circle.Radius) && circle.Radius > 0;
            anchor = circleValid ? "circle-centre" : "detection-centre-fallback";
            if (!circleValid) ToleranceGeometry.Finite(detection.X, detection.Y, detection.Width, detection.Height);
            var centreX = circleValid ? circle.X : detection.X;
            var centreY = circleValid ? circle.Y : detection.Y;
            radius = (circleValid ? circle.Radius : Math.Max(detection.Width, detection.Height) / 2) + expand;
            if (radius <= 0) throw new InvalidOperationException("roi.fromDetection circle radius must stay positive after expand.");
            x = centreX; y = centreY; width = radius * 2; height = radius * 2;
            roi = new VisionRoi(VisionRoiType.Circle, x, y, Radius: radius);
        }

        var diagnostics = CoordinateValidation.Diagnostics(Type, ("found", true), ("requestedIndex", index),
            ("selectedIndex", index), ("detectionCount", detections.Count), ("shape", shape), ("anchor", anchor),
            ("x", x), ("y", y), ("width", width), ("height", height), ("radius", radius), ("expand", expand));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["roi"] = VisionValue.Roi(roi), ["found"] = VisionValue.Boolean(true), ["index"] = VisionValue.Integer(index),
                ["x"] = VisionValue.Double(x), ["y"] = VisionValue.Double(y),
                ["width"] = VisionValue.Double(width), ["height"] = VisionValue.Double(height),
                ["radius"] = VisionValue.Double(radius), ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>
            {
                ["found"] = true, ["requestedIndex"] = index, ["selectedIndex"] = index,
                ["detectionCount"] = detections.Count, ["shape"] = shape, ["x"] = x, ["y"] = y,
                ["width"] = width, ["height"] = height, ["radius"] = radius, ["expand"] = expand,
                ["unit"] = "px", ["algorithmBackend"] = "managed", ["diagnostics"] = diagnostics
            }));
    }
}
