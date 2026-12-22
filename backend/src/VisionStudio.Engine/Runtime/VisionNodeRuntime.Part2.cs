using System.Collections;
using System.Diagnostics;
using System.Text.Json;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Engine.Runtime;

public sealed partial class VisionNodeRuntime
{

    private static object?[] SampleRoiPoints(IReadOnlyList<VisionRoiPoint> points, int maximum)
    {
        if (points.Count == 0) return [];
        var count = Math.Min(points.Count, maximum);
        return Enumerable.Range(0, count).Select(index =>
        {
            var pointIndex = count == points.Count ? index : (int)Math.Round(index * (points.Count - 1d) / (count - 1));
            var point = points[pointIndex];
            return point is null ? null : (object)new { point.X, point.Y };
        }).ToArray();
    }
}
