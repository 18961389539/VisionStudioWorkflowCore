using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>Prepares a bounded DetectionList for the structured workflow ForEach primitive.</summary>
public sealed class DetectionForEachNode : IVisionNodeExecutor
{
    public string Type => "flow.forEach";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var maximum = DetectionListInput.ReadIntegerParameter(node, "maxItems", 100, 1, 500);
        var detections = DetectionListInput.Read(context, cancellationToken);
        if (detections.Count > maximum) throw new InvalidOperationException($"flow.forEach received {detections.Count} detections, exceeding maxItems={maximum}.");
        var step = node.GetInt("step", 1);
        if (step is < 1 or > 1000) throw new InvalidOperationException("flow.forEach step must be within 1..1000.");
        var minConfidence = node.GetDouble("minConfidence", 0);
        if (!double.IsFinite(minConfidence) || minConfidence is < 0 or > 1)
            throw new InvalidOperationException("flow.forEach minConfidence must be within 0..1 (0 disables the filter).");
        var classIdFilter = node.GetInt("classIdFilter", -1);
        if (classIdFilter is < -1 or > 1_000_000)
            throw new InvalidOperationException("flow.forEach classIdFilter must be -1 (all) or within 0..1000000.");
        var filterByPosition = node.GetBool("filterByPosition", false);
        var minX = node.GetDouble("minX", 0); var maxX = node.GetDouble("maxX", 0);
        var minY = node.GetDouble("minY", 0); var maxY = node.GetDouble("maxY", 0);
        if (filterByPosition && (!double.IsFinite(minX) || !double.IsFinite(maxX) || !double.IsFinite(minY) || !double.IsFinite(maxY) || minX > maxX || minY > maxY))
            throw new InvalidOperationException("flow.forEach position filter requires finite minX<=maxX and minY<=maxY.");

        var filtered = detections.Where(detection =>
            (minConfidence <= 0 || detection.Confidence is { } confidence && confidence >= minConfidence) &&
            (classIdFilter < 0 || detection.ClassId == classIdFilter) &&
            (!filterByPosition || detection.Circle.X >= minX && detection.Circle.X <= maxX && detection.Circle.Y >= minY && detection.Circle.Y <= maxY))
            .Where((_, index) => index % step == 0)
            .Select((detection, index) => detection with { Index = index })
            .ToArray();
        var skippedCount = detections.Count - filtered.Length;
        var continueOnError = node.GetBool("continueOnError", false);
        var diag = CoordinateValidation.Diagnostics(Type, ("count", filtered.Length), ("maxItems", maximum), ("empty", filtered.Length == 0),
            ("order", "input"), ("continueOnError", continueOnError), ("inputCount", detections.Count),
            ("skippedCount", skippedCount), ("step", step), ("minConfidence", minConfidence),
            ("classIdFilter", classIdFilter), ("filterByPosition", filterByPosition));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["detections"] = VisionValue.Detections(filtered),
                ["count"] = VisionValue.Integer(filtered.Length),
                ["inputCount"] = VisionValue.Integer(detections.Count),
                ["skippedCount"] = VisionValue.Integer(skippedCount),
                ["processedCount"] = VisionValue.Integer(0),
                ["exitSource"] = VisionValue.String("not-started"),
                ["isEmpty"] = VisionValue.Boolean(filtered.Length == 0),
                // 空集合必须在进入循环前显式置为无效值：节点在同一运行中可能被多个循环执行，
                // 不能把上一轮最后一个检测残留给 done 路径或后续调用。
                ["index"] = VisionValue.Integer(-1),
                ["sourceIndex"] = VisionValue.Integer(-1),
                ["center"] = VisionValue.Point(new VisionPoint2D(0, 0)),
                ["circle"] = VisionValue.Circle(new VisionCircle(0, 0, 0)),
                ["rectangle"] = VisionValue.Rectangle(new VisionRectangle2D(0, 0, 0, 0)),
                ["x"] = VisionValue.Double(0),
                ["y"] = VisionValue.Double(0),
                ["itemValid"] = VisionValue.Boolean(false),
                ["failedCount"] = VisionValue.Integer(0),
                ["failed"] = VisionValue.Integer(0),
                ["attempted"] = VisionValue.Integer(0),
                ["succeeded"] = VisionValue.Integer(0),
                ["failedItemsJson"] = VisionValue.String("[]"),
                ["failedItemsTruncated"] = VisionValue.Boolean(false),
                ["failedItemsBytes"] = VisionValue.Integer(2),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?>
            {
                ["count"] = filtered.Length, ["inputCount"] = detections.Count, ["skippedCount"] = skippedCount,
                ["maxItems"] = maximum, ["order"] = "input", ["step"] = step,
                ["continueOnError"] = continueOnError, ["failedCount"] = 0,
                ["attempted"] = 0, ["succeeded"] = 0, ["failed"] = 0, ["diagnostics"] = diag
            }));
    }
}

/// <summary>Explicit visual loop-body boundary; Workflow Core repeats it once per DetectionList item.</summary>
public sealed class LoopEndNode : IVisionNodeExecutor
{
    public string Type => "flow.loopEnd";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        cancellationToken.ThrowIfCancellationRequested();
        if (context is null) throw new ArgumentNullException(nameof(context));

if (node is null) throw new InvalidOperationException("flow.loopEnd requires a node definition.");
        if (string.IsNullOrWhiteSpace(node.Id)) throw new InvalidOperationException("flow.loopEnd requires a node id.");
        if (node.Id.Length > 128) throw new InvalidOperationException("flow.loopEnd node id must be at most 128 characters.");
        var id = node.Id.Trim();
        var emitIndex = node.GetBool("emitIterationHint", false);
        var loopId = context.EnclosingLoopId ?? string.Empty;
        var iteration = context.LoopIteration ?? -1;
        var total = context.LoopTotal ?? 0;
        var elapsedMs = context.LoopElapsedMs ?? 0;
        var diag = CoordinateValidation.Diagnostics(Type, ("boundary", "loopEnd"), ("marker", "loopEnd"), ("nodeId", id),
            ("emitIterationHint", emitIndex), ("loopId", loopId), ("loopIteration", iteration), ("loopTotal", total),
            ("loopElapsedMs", elapsedMs), ("runId", context.RunId));
        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>
            {
                ["boundary"] = VisionValue.String("loopEnd"),
                ["marker"] = VisionValue.String("loopEnd"),
                ["nodeId"] = VisionValue.String(id),
                ["diagnostics"] = VisionValue.String(diag)
            },
            new Dictionary<string, object?> { ["boundary"] = "loopEnd", ["marker"] = "loopEnd", ["nodeId"] = id, ["emitIterationHint"] = emitIndex, ["diagnostics"] = diag }));
    }
}
