using System.Collections;

namespace VisionStudio.Engine.Runtime;

/// <summary>
/// Builds node run reports, failure summaries, and lightweight value/ROI/contour snapshots.
/// </summary>
public sealed class NodeDiagnosticReporter
{
    internal static readonly IReadOnlyDictionary<string, VisionValue> EmptyNodeInputs =
        new Dictionary<string, VisionValue>(0, StringComparer.OrdinalIgnoreCase);

    internal static readonly IReadOnlyDictionary<string, VisionValueSnapshot> EmptySnapshotValues =
        new Dictionary<string, VisionValueSnapshot>(0, StringComparer.OrdinalIgnoreCase);

    internal static void RecordSuccessReport(
        VisionWorkflowData data,
        NodeDefinition node,
        (long Sequence, double StartOffsetMs) observation,
        NodeExecutionPhase phase,
        double elapsedMs,
        IReadOnlyDictionary<string, object?> summary,
        IReadOnlyDictionary<string, VisionValue> inputs,
        IReadOnlyDictionary<string, VisionValue> outputs,
        ExecutionSample sample)
    {
        data.AddReport(new NodeRunReport(
            node.Id,
            node.Type,
            true,
            elapsedMs,
            summary,
            Phase: phase,
            Inputs: SnapshotValues(inputs),
            Outputs: SnapshotValues(outputs),
            ExecutionSequence: observation.Sequence,
            StartOffsetMs: observation.StartOffsetMs,
            EndOffsetMs: observation.StartOffsetMs + elapsedMs), sample);
    }

    internal static void RecordForEachContinuedReport(
        VisionWorkflowData data,
        NodeDefinition node,
        (long Sequence, double StartOffsetMs) observation,
        NodeExecutionPhase phase,
        double elapsedMs,
        string forEachLoopId,
        int index,
        int? sourceIndex,
        string continuedError,
        IReadOnlyDictionary<string, VisionValue> inputs,
        ExecutionSample sample)
    {
        data.AddReport(new NodeRunReport(
            node.Id,
            node.Type,
            false,
            elapsedMs,
            new Dictionary<string, object?>
            {
                ["loopId"] = forEachLoopId,
                ["index"] = index,
                ["sourceIndex"] = sourceIndex,
                ["continuedOnError"] = true,
                ["diagnostics"] = continuedError
            },
            continuedError,
            phase,
            SnapshotValues(inputs),
            EmptySnapshotValues,
            observation.Sequence,
            observation.StartOffsetMs,
            observation.StartOffsetMs + elapsedMs), sample);
    }

    internal static void RecordFailureReport(
        VisionWorkflowData data,
        NodeDefinition node,
        (long Sequence, double StartOffsetMs) observation,
        NodeExecutionPhase phase,
        double elapsedMs,
        IReadOnlyDictionary<string, object?> failureSummary,
        string errorMessage,
        IReadOnlyDictionary<string, VisionValue> inputs,
        ExecutionSample sample)
    {
        data.AddReport(new NodeRunReport(
            node.Id,
            node.Type,
            false,
            elapsedMs,
            failureSummary,
            errorMessage,
            phase,
            SnapshotValues(inputs),
            EmptySnapshotValues,
            observation.Sequence,
            observation.StartOffsetMs,
            observation.StartOffsetMs + elapsedMs), sample);
    }

    internal static string ForEachFailureText(string loopId, int index, int? sourceIndex, string nodeId, Exception exception)
        => $"[flow.forEach {loopId} index={index} sourceIndex={(sourceIndex?.ToString() ?? "unknown")} node={nodeId}] {exception.Message}";

    internal static IReadOnlyDictionary<string, object?> FailureSummary(VisionWorkflowData data, Exception exception, CancellationToken cancellationToken)
    {
        var summary = new Dictionary<string, object?>();
        // 主动失败必须与运行时异常可区分：监控按 intentional/failureCode 分组，不会把计划内停机当缺陷。
        if (FindIntentionalFailure(exception) is { } intentional)
        {
            summary["intentional"] = true;
            summary["failureCode"] = intentional.Code;
            if (intentional.DetailsJson is { } details) summary["details"] = details;
        }
        // Device write recovery evidence must survive flow.try routing: the workflow can succeed
        // while the failed node report is the only durable proof that a physical write needs review.
        string[] recoveryKeys = ["writeOutcome", "retryAllowed", "reconciliationRequired", "recoveryAction", "commandId"];
        for (var walked = exception; walked is not null; walked = walked.InnerException)
        {
            foreach (var key in recoveryKeys)
            {
                if (!summary.ContainsKey(key) && walked.Data.Contains(key))
                    summary[key] = walked.Data[key];
            }
        }
        if (data.CurrentTryAttempt is { } current)
        {
            summary["handledByTry"] = !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);
            summary["tryNodeId"] = current.NodeId;
            summary["tryAttempt"] = current.Attempt;
        }
        return summary;
    }

    private static IntentionalWorkflowFailureException? FindIntentionalFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
            if (current is IntentionalWorkflowFailureException intentional) return intentional;
        if (exception is AggregateException aggregate)
            foreach (var inner in aggregate.Flatten().InnerExceptions)
                if (inner is IntentionalWorkflowFailureException intentional) return intentional;
        return null;
    }

    internal static IReadOnlyDictionary<string, VisionValueSnapshot> SnapshotValues(IReadOnlyDictionary<string, VisionValue> values)
    {
        if (values.Count == 0) return EmptySnapshotValues;
        var snapshots = new Dictionary<string, VisionValueSnapshot>(values.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in values) snapshots[pair.Key] = SnapshotValue(pair.Value);
        return snapshots;
    }

    internal static VisionValueSnapshot SnapshotValue(VisionValue value)
    {
        if (value.Value is null) return new VisionValueSnapshot(value.Type.ToString(), "null");
        if (value.Type == VisionDataType.Roi && value.Value is VisionRoi roi)
            return SnapshotRoi(roi);
        if (value.Value is IVisionDomainImage scoped)
            return new VisionValueSnapshot(value.Type.ToString(), $"DomainImage {scoped.Width}x{scoped.Height}", new { scoped.Width, scoped.Height, scoped.Domain });
        if (value.Value is IVisionImage image)
            return new VisionValueSnapshot(value.Type.ToString(), $"Image {image.Width}x{image.Height}", new { image.Width, image.Height });
        if (value.Value is IReadOnlyList<VisionContour> contours)
            return new VisionValueSnapshot(value.Type.ToString(), $"Contours {contours.Count}", new LazyContourSnapshot(contours));
        if (value.Value is IVisionFrameSet frameSet)
            return new VisionValueSnapshot(value.Type.ToString(), $"FrameSet {frameSet.GroupId} · {frameSet.Images.Count} cameras · {frameSet.TriggerSkewUs:0.###} us", new
            {
                frameSet.GroupId,
                frameSet.TimestampBasis,
                frameSet.TriggerSkewUs,
                frameSet.WithinTolerance,
                cameraCount = frameSet.Images.Count,
                cameras = frameSet.Frames.Values.Select(x => new { x.CameraId, x.Sequence, x.DeviceTimestampNs, x.TriggerId }).ToArray()
            });

        object? payload = value.Type switch
        {
            VisionDataType.Double or VisionDataType.Integer or VisionDataType.Boolean or VisionDataType.String or
            VisionDataType.Point2D or VisionDataType.Line2D or VisionDataType.Pose2D or VisionDataType.Rectangle2D or
            VisionDataType.Circle or VisionDataType.Transform2D or VisionDataType.CoordinatePoint2D or
            VisionDataType.CoordinateLine2D or VisionDataType.CoordinateLine3D or VisionDataType.CoordinatePose2D or VisionDataType.CoordinatePose3D or VisionDataType.RobotTarget2D or
            VisionDataType.DeviceTagValue or VisionDataType.Measurement or VisionDataType.DetectionList or
            VisionDataType.Contour or VisionDataType.ContourProperties or VisionDataType.Region or VisionDataType.MetrologyResults or
            VisionDataType.StringList or VisionDataType.Table or VisionDataType.Json => value.Value,
            _ => value.Value.ToString()
        };
        return new VisionValueSnapshot(value.Type.ToString(), value.Value.ToString() ?? value.Type.ToString(), payload);
    }

    private sealed class LazyContourSnapshot(IReadOnlyList<VisionContour> source) : IReadOnlyList<VisionContour>
    {
        private VisionContour[]? _materialized;

        public int Count => source.Count;
        public VisionContour this[int index] => Materialize()[index];

        public IEnumerator<VisionContour> GetEnumerator() => ((IEnumerable<VisionContour>)Materialize()).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private VisionContour[] Materialize()
        {
            var existing = Volatile.Read(ref _materialized);
            if (existing is not null) return existing;
            var copy = new VisionContour[source.Count];
            for (var index = 0; index < copy.Length; index++)
                copy[index] = source[index] with { NativeSnapshot = null };
            return Interlocked.CompareExchange(ref _materialized, copy, null) ?? copy;
        }
    }

    private static VisionValueSnapshot SnapshotRoi(VisionRoi roi)
    {
        const int maxPolygonSamples = 32;
        const int maxFullPolygonPoints = 256;
        const int maxBrushStrokeSamples = 16;
        const int maxBrushPointsPerStroke = 8;
        const int maxFullBrushPoints = 256;
        var type = roi.Type.ToString();
        object? payload;
        string display;
        switch (roi.Type)
        {
            case VisionRoiType.Rectangle:
            {
                var x = roi.X ?? 0;
                var y = roi.Y ?? 0;
                var width = roi.Width ?? 0;
                var height = roi.Height ?? 0;
                payload = roi;
                display = FormattableString.Invariant($"ROI Rectangle · x={x:0.##}, y={y:0.##}, {width:0.##}×{height:0.##}");
                break;
            }
            case VisionRoiType.Circle:
            {
                var x = roi.X ?? 0;
                var y = roi.Y ?? 0;
                var radius = roi.Radius ?? 0;
                payload = roi;
                display = FormattableString.Invariant($"ROI Circle · center=({x:0.##}, {y:0.##}), r={radius:0.##}");
                break;
            }
            case VisionRoiType.Polygon:
            {
                var points = roi.Points ?? [];
                var bounds = GetRoiBounds(points);
                payload = points.Count <= maxFullPolygonPoints
                    ? roi
                    : new { type, vertexCount = points.Count, bounds, samplePoints = SampleRoiPoints(points, maxPolygonSamples) };
                display = $"ROI Polygon · {points.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} vertices"
                    + (bounds is { } box ? FormattableString.Invariant($" · bounds=({box.MinX:0.##}, {box.MinY:0.##})–({box.MaxX:0.##}, {box.MaxY:0.##})") : string.Empty);
                break;
            }
            case VisionRoiType.Brush:
            {
                var strokes = roi.Strokes ?? [];
                long pointCount = 0;
                foreach (var stroke in strokes) pointCount += stroke?.Points?.Count ?? 0;
                var addStrokeCount = strokes.Count(stroke => stroke?.Mode == VisionRoiStrokeMode.Add);
                var eraseStrokeCount = strokes.Count(stroke => stroke?.Mode == VisionRoiStrokeMode.Erase);
                var bounds = GetRoiBounds(strokes.Where(stroke => stroke is not null).SelectMany(stroke => stroke.Points ?? []));
                var strokeSamples = strokes.Take(maxBrushStrokeSamples).Select(stroke => stroke is null ? null : new
                {
                    mode = stroke.Mode.ToString(),
                    stroke.Width,
                    pointCount = stroke.Points?.Count ?? 0,
                    samplePoints = SampleRoiPoints(stroke.Points ?? [], maxBrushPointsPerStroke)
                }).ToArray();
                payload = pointCount <= maxFullBrushPoints && strokes.Count <= maxBrushStrokeSamples
                    ? roi
                    : new { type, strokeCount = strokes.Count, addStrokeCount, eraseStrokeCount, pointCount, bounds, sampleStrokes = strokeSamples };
                display = $"ROI Brush · {strokes.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} strokes"
                    + FormattableString.Invariant($" ({addStrokeCount:N0} add, {eraseStrokeCount:N0} erase) · {pointCount:N0} points");
                break;
            }
            default:
                payload = new { type };
                display = $"ROI {type}";
                break;
        }
        return new VisionValueSnapshot(VisionDataType.Roi.ToString(), display, payload);
    }

    private readonly record struct RoiBoundsSnapshot(double MinX, double MinY, double MaxX, double MaxY);

    private static RoiBoundsSnapshot? GetRoiBounds(IEnumerable<VisionRoiPoint?> points)
    {
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        foreach (var point in points)
        {
            if (point is null || !double.IsFinite(point.X) || !double.IsFinite(point.Y)) continue;
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
        }
        return double.IsFinite(minX) ? new RoiBoundsSnapshot(minX, minY, maxX, maxY) : null;
    }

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
