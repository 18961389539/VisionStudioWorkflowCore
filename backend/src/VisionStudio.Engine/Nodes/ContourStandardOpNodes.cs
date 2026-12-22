using VisionStudio.Abstractions;
using VisionStudio.Algorithms;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Portable OpenCV/managed implementations for cross-platform contour operations,
/// shared by the dedicated standard contour nodes and <see cref="JLVisionContourOpNode"/>'s managed fallback.
/// 实现已下沉到算法层 PortableContourAlgorithms，节点层仅保留委托入口。
/// </summary>
internal static class PortableContourOps
{
    public const string ScopeCrossPlatform = PortableContourAlgorithms.ScopeCrossPlatform;
    public const string ScopeWindowsOnly = PortableContourAlgorithms.ScopeWindowsOnly;

    public static string GetPlatformScope(string operatorKey) =>
        PortableContourAlgorithms.GetPlatformScope(operatorKey);

    public static IReadOnlyList<VisionContour> Smooth(IReadOnlyList<VisionContour> contours, int regressionPoints, CancellationToken ct) =>
        PortableContourAlgorithms.Smooth(contours, regressionPoints, ct);

    public static IReadOnlyList<VisionContour> Close(IReadOnlyList<VisionContour> contours, CancellationToken ct) =>
        PortableContourAlgorithms.Close(contours, ct);

    public static IReadOnlyList<VisionContour> SegmentLines(IReadOnlyList<VisionContour> contours, int smoothCount, double maxLineDist1, double maxLineDist2, CancellationToken ct) =>
        PortableContourAlgorithms.SegmentLines(contours, smoothCount, maxLineDist1, maxLineDist2, ct);

    public static IReadOnlyList<VisionContour> Parallel(IReadOnlyList<VisionContour> contours, double distance, CancellationToken ct) =>
        PortableContourAlgorithms.Parallel(contours, distance, ct);

    public static IReadOnlyList<VisionContour> ClipRect(IReadOnlyList<VisionContour> contours, double x, double y, double width, double height, bool closeClipped, CancellationToken ct) =>
        PortableContourAlgorithms.ClipRect(contours, x, y, width, height, closeClipped, ct);

    public static IReadOnlyList<VisionContour> BooleanOp(
        IReadOnlyList<VisionContour> first,
        IReadOnlyList<VisionContour> second,
        string operation,
        CancellationToken ct) =>
        PortableContourAlgorithms.BooleanOp(first, second, operation, ct);

    public static IReadOnlyList<VisionContour> ShapeTrans(IReadOnlyList<VisionContour> contours, string mode, CancellationToken ct) =>
        PortableContourAlgorithms.ShapeTrans(contours, mode, ct);

    public static IReadOnlyList<VisionContour> SelectByBound(IReadOnlyList<VisionContour> contours, string feature, double min, double max, CancellationToken ct) =>
        PortableContourAlgorithms.SelectByBound(contours, feature, min, max, ct);

    public static IReadOnlyList<VisionContour> Sort(IReadOnlyList<VisionContour> contours, string mode, CancellationToken ct) =>
        PortableContourAlgorithms.Sort(contours, mode, ct);

    public static VisionContour Rebuild(VisionContour template, IReadOnlyList<VisionPoint2D> points, bool isClosed, int index, CancellationToken ct) =>
        PortableContourAlgorithms.Rebuild(template, points, isClosed, index, ct);

    public static NodeExecutorResult BuildStandardResult(
        string nodeType,
        IReadOnlyList<VisionContour> output,
        int inputCount,
        string backendUsed,
        string platformScope,
        params (string Key, object? Value)[] extraDiag) =>
        PortableContourAlgorithms.BuildStandardResult(nodeType, output, inputCount, backendUsed, platformScope, extraDiag);
}

public sealed class ContourSmoothNode : IVisionNodeExecutor
{
    public string Type => "contour.smooth";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var regressionPoints = node.GetInt("regressionPoints", 5);
        if (regressionPoints is < 1 or > 1001)
            throw new InvalidOperationException("contour.smooth regressionPoints must be within 1..1001.");
        var output = PortableContourOps.Smooth(contours, regressionPoints, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "managed", PortableContourOps.ScopeCrossPlatform,
            ("regressionPoints", regressionPoints)));
    }
}

public sealed class ContourCloseNode : IVisionNodeExecutor
{
    public string Type => "contour.close";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var output = PortableContourOps.Close(contours, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "managed", PortableContourOps.ScopeCrossPlatform));
    }
}

public sealed class ContourSegmentNode : IVisionNodeExecutor
{
    public string Type => "contour.segment";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var smoothCount = node.GetInt("smoothCount", 3);
        var maxLineDist1 = node.GetDouble("maxLineDist1", 4d);
        var maxLineDist2 = node.GetDouble("maxLineDist2", 2d);
        var output = PortableContourOps.SegmentLines(contours, smoothCount, maxLineDist1, maxLineDist2, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "opencv", PortableContourOps.ScopeCrossPlatform,
            ("smoothCount", smoothCount), ("maxLineDist1", maxLineDist1), ("maxLineDist2", maxLineDist2)));
    }
}

public sealed class ContourParallelNode : IVisionNodeExecutor
{
    public string Type => "contour.parallel";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var distance = node.GetDouble("distance", 5d);
        var output = PortableContourOps.Parallel(contours, distance, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "managed", PortableContourOps.ScopeCrossPlatform,
            ("distance", distance)));
    }
}

public sealed class ContourClipNode : IVisionNodeExecutor
{
    public string Type => "contour.clip";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var contours = ContourNodesHelper.ReadContours(context, cancellationToken);
        var x = node.GetDouble("x", 0d);
        var y = node.GetDouble("y", 0d);
        var width = node.GetDouble("width", 100d);
        var height = node.GetDouble("height", 100d);
        var closeClipped = node.GetBool("closeClipped", true);
        var output = PortableContourOps.ClipRect(contours, x, y, width, height, closeClipped, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, contours.Count, "managed", PortableContourOps.ScopeCrossPlatform,
            ("x", x), ("y", y), ("width", width), ("height", height), ("closeClipped", closeClipped)));
    }
}

public sealed class ContourBooleanNode : IVisionNodeExecutor
{
    public string Type => "contour.boolean";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var first = context.Require<IReadOnlyList<VisionContour>>("contour1");
        var second = context.Require<IReadOnlyList<VisionContour>>("contour2");
        var operation = node.GetString("operation", "union").Trim().ToLowerInvariant();
        if (first.Count == 0 || second.Count == 0)
            throw new InvalidOperationException("contour.boolean requires non-empty contour1 and contour2.");
        if (!string.Equals(first[0].CoordinateFrame, second[0].CoordinateFrame, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(first[0].Unit, second[0].Unit, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("contour.boolean contour1 and contour2 must share coordinateFrame and unit.");

        var output = PortableContourOps.BooleanOp(first, second, operation, cancellationToken);
        return ValueTask.FromResult(PortableContourOps.BuildStandardResult(
            Type, output, first.Count, "opencv", PortableContourOps.ScopeCrossPlatform,
            ("operation", operation), ("contour2Count", second.Count)));
    }
}
