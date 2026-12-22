using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>缺陷分析六个节点的共用部分（2026-10-28）：检测列表读取与画布尺寸推断。</summary>
internal static class DefectAnalysisHelpers
{
    internal static VisionDetection[] ReadDetections(NodeExecutionContext context, string port, string nodeType)
    {
        var detections = context.Require<IReadOnlyList<VisionDetection>>(port);
        if (detections.Count > 10000)
            throw new InvalidOperationException($"{nodeType} {port} budget exceeded (max 10000 detections).");
        foreach (var detection in detections)
        {
            if (!double.IsFinite(detection.X) || !double.IsFinite(detection.Y)
                || !double.IsFinite(detection.Width) || !double.IsFinite(detection.Height)
                || !double.IsFinite(detection.Area))
                throw new InvalidOperationException($"{nodeType} {port} contains a non-finite geometry value.");
        }
        return detections.ToArray();
    }

    /// <summary>画布尺寸：显式参数优先，其次取图像端口，最后按检测包围盒推断。</summary>
    internal static (int Width, int Height) ResolveCanvas(NodeDefinition node, VisionImage? image, VisionDetection[] detections)
    {
        var width = node.GetInt("canvasWidth", 0);
        var height = node.GetInt("canvasHeight", 0);
        if (width > 0 && height > 0) return (width, height);
        if (image is not null && !image.Mat.Empty()) return (image.Width, image.Height);
        if (detections.Length == 0) return (Math.Max(1, width), Math.Max(1, height));
        var minX = detections.Min(d => d.BoundingBox.X);
        var minY = detections.Min(d => d.BoundingBox.Y);
        var maxX = detections.Max(d => d.BoundingBox.X + d.BoundingBox.Width);
        var maxY = detections.Max(d => d.BoundingBox.Y + d.BoundingBox.Height);
        return (Math.Max(1, Math.Max(width, (int)Math.Ceiling(maxX - Math.Min(0, minX)))),
                Math.Max(1, Math.Max(height, (int)Math.Ceiling(maxY - Math.Min(0, minY)))));
    }

    internal static VisionDetection Reindex(VisionDetection detection, int index)
        => detection with { Index = index };

    internal static bool RegionContains(VisionRegion region, double x, double y)
    {
        var column = (int)Math.Round(x);
        var row = (int)Math.Round(y);
        if (column < 0 || row < 0 || column >= region.Width || row >= region.Height) return false;
        foreach (var component in region.Components)
        foreach (var run in component.Runs)
        {
            if (run.Row != row) continue;
            if (column >= run.StartColumn && column <= run.EndColumn) return true;
        }
        return false;
    }

    /// <summary>把方向折叠到 0..180：10 度和 190 度是同一道划痕。</summary>
    internal static double FoldAngle(double degrees)
    {
        var value = degrees % 180.0;
        if (value < 0) value += 180.0;
        return value;
    }
}
