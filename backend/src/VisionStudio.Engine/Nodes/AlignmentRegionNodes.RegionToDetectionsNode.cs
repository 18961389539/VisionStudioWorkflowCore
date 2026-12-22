using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionToDetectionsNode : IVisionNodeExecutor
{
    public string Type => "region.toDetections";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

        var emptyPolicy = (node.GetString("emptyPolicy", "empty") ?? "empty").Trim().ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail"))
            throw new InvalidOperationException(Type + " emptyPolicy must be empty or fail.");

var region = context.Require<VisionRegion>("region");
        if (region.Width < 1 || region.Height < 1) throw new InvalidOperationException("region.toDetections requires a non-empty region canvas.");
        var maxCount = node.GetInt("maxCount", 0);
        if (maxCount < 0 || maxCount > 100000) throw new InvalidOperationException("region.toDetections maxCount must be 0 (unlimited) or 1..100000.");
        var truncationPolicy = node.GetString("truncationPolicy", "truncate").Trim().ToLowerInvariant();
        if (truncationPolicy is not ("truncate" or "fail")) throw new InvalidOperationException("region.toDetections truncationPolicy must be truncate or fail.");
        var sortBy = node.GetString("sortBy", "area").Trim().ToLowerInvariant();
        if (sortBy is not ("area" or "x" or "y"))
            throw new InvalidOperationException("region.toDetections sortBy must be area, x, or y.");
        var properties = RegionMeasurements.Read(region, cancellationToken);
        var ordered = sortBy switch
        {
            "x" => properties.OrderBy(p => p.Center.X).ThenBy(p => p.Center.Y).ThenBy(p => p.Index),
            "y" => properties.OrderBy(p => p.Center.Y).ThenBy(p => p.Center.X).ThenBy(p => p.Index),
            _ => properties.OrderByDescending(p => p.Area).ThenBy(p => p.Center.X).ThenBy(p => p.Center.Y).ThenBy(p => p.Index)
        };
        var truncated = maxCount > 0 && properties.Count > maxCount;
        if (truncated && truncationPolicy == "fail")
            throw new InvalidOperationException($"region.toDetections sourceCount={properties.Count} exceeds maxCount={maxCount}; truncationPolicy=fail.");
        var selected = (maxCount > 0 ? ordered.Take(maxCount) : ordered).ToArray();
        var detections = selected.Select(p => new VisionDetection(p.Index, p.Center.X, p.Center.Y, p.Rectangle.Width, p.Rectangle.Height,
            p.Area, p.Perimeter, p.Circularity, p.Circle, p.Rectangle,
            CoordinateFrame: region.CoordinateSystem, SourceIndex: p.Index)).ToArray();
        if (detections.Length == 0 && emptyPolicy == "fail")
            throw new InvalidOperationException("region.toDetections produced no detections and emptyPolicy=fail.");
        var diag = CoordinateValidation.Diagnostics(Type, ("count", detections.Length), ("sourceCount", properties.Count),
            ("truncated", truncated), ("truncationPolicy", truncationPolicy),
            ("found", detections.Length > 0), ("maxCount", maxCount), ("sortBy", sortBy), ("emptyPolicy", emptyPolicy), ("width", region.Width), ("height", region.Height),
            ("anchor", "X/Y are the pixel centroid; BoundingBox is the axis-aligned top-left/size rectangle"),
            ("sourceIndexRule", "Detection.SourceIndex keeps the pre-sort region object index so truncation remains traceable"),
            ("coordinateSystem", region.CoordinateSystem));
        // 截断必须可见：maxCount 会静默丢弃多余连通域，调用方需要 truncated 才能把"只有 3 个"和"被裁到 3 个"区分开。
        var emittedArea = 0d;
        foreach (var detection in detections) emittedArea += detection.Area;
        return ValueTask.FromResult(new NodeExecutorResult(new Dictionary<string, VisionValue>
        {
            ["detections"] = VisionValue.Detections(detections),
            ["count"] = VisionValue.Integer(detections.Length),
            ["sourceCount"] = VisionValue.Integer(properties.Count),
            ["found"] = VisionValue.Boolean(detections.Length > 0),
            ["emitted"] = VisionValue.Integer(detections.Length),
            ["truncated"] = VisionValue.Boolean(truncated),
            ["totalArea"] = VisionValue.Double(emittedArea),
            ["diagnostics"] = VisionValue.String(diag)
        },
            new Dictionary<string, object?> { ["count"] = detections.Length, ["found"] = detections.Length > 0, ["sourceCount"] = properties.Count, ["truncated"] = truncated, ["truncationPolicy"] = truncationPolicy, ["totalArea"] = emittedArea, ["diagnostics"] = diag }));
    }
}
