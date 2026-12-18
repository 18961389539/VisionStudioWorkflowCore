using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using VisionStudio.Engine;

namespace VisionStudio.Engine.Diagnostics;

/// <summary>
/// 统一观测信号。引擎只使用 BCL 的 <see cref="Meter"/> / <see cref="System.Diagnostics.ActivitySource"/>，
/// 不引用 OpenTelemetry 包；宿主在 <c>OpenTelemetry:OtlpEnabled</c> 打开时把本 Meter 与
/// <see cref="EngineTelemetry.SourceName"/> 导出到 OTLP。没有导出器时记录仍留在进程内快照里，
/// 供 Prometheus 文本与现场排障接口读取。任何记录失败都吞掉，不改变执行语义。
/// </summary>
public static class ObservabilitySignals
{
    public const string MeterName = "VisionStudio.Observability";

    private static readonly Meter Meter = new(MeterName, "1.0.0");
    private static readonly Counter<long> WorkflowCounter = Meter.CreateCounter<long>(
        "visionstudio.workflow.executions",
        description: "Workflow executions persisted since process start.");
    private static readonly Counter<long> NodeExecutionCounter = Meter.CreateCounter<long>(
        "visionstudio.node.executions",
        description: "Node executions since process start.");
    private static readonly Counter<long> NodeFailureCounter = Meter.CreateCounter<long>(
        "visionstudio.node.failures",
        description: "Node executions that failed or timed out.");
    private static readonly Histogram<double> NodeDuration = Meter.CreateHistogram<double>(
        "visionstudio.node.duration",
        unit: "ms",
        description: "Node execution duration in milliseconds.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [1, 5, 10, 25, 50, 100, 250, 500, 1000, 2500, 5000, 15000, 60000]
        });
    private static readonly Histogram<double> PlcDuration = Meter.CreateHistogram<double>(
        "visionstudio.plc.duration",
        unit: "ms",
        description: "PLC and industrial protocol round-trip duration in milliseconds.",
        advice: new InstrumentAdvice<double>
        {
            HistogramBucketBoundaries = [1, 2, 5, 10, 20, 50, 100, 250, 500, 1000, 2500, 5000]
        });
    private static readonly Counter<long> PlcCounter = Meter.CreateCounter<long>(
        "visionstudio.plc.transactions",
        description: "PLC and industrial protocol transactions.");
    private static readonly Counter<long> RecipeCounter = Meter.CreateCounter<long>(
        "visionstudio.recipe.publishes",
        description: "Recipe publication and rollback actions.");
    private static readonly Counter<long> BackendCounter = Meter.CreateCounter<long>(
        "visionstudio.algorithm.backend.executions",
        description: "Node executions grouped by algorithm backend.");
    private static readonly Counter<long> FalsePositiveCounter = Meter.CreateCounter<long>(
        "visionstudio.quality.false_positives",
        description: "Operator overturns of an NG disposition to OK (false alarms).");
    private static readonly Counter<long> ManualReviewCounter = Meter.CreateCounter<long>(
        "visionstudio.quality.manual_reviews",
        description: "Runs that entered or were moved to manual review.");

    private static readonly ConcurrentDictionary<string, long> Workflows = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> NodeExecutions = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> NodeFailures = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, double> NodeLastDuration = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> Backends = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> Recipes = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, long> PlcTransactions = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte> SeenRuns = new(StringComparer.Ordinal);
    private static long _falsePositives;
    private static long _manualReviews;

    public static void RecordWorkflow(string runId, string? disposition, string? executionStatus, string? source)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(runId))
            {
                if (!SeenRuns.TryAdd(runId, 0)) return;
                if (SeenRuns.Count > 16384) SeenRuns.Clear();
            }

            var dispositionLabel = Token(disposition, "UNKNOWN").ToUpperInvariant();
            var statusLabel = Token(executionStatus, "Unknown");
            var sourceLabel = Token(source, "Unknown");
            Increment(Workflows, $"{dispositionLabel}|{statusLabel}|{sourceLabel}");
            WorkflowCounter.Add(1,
                new KeyValuePair<string, object?>("disposition", dispositionLabel),
                new KeyValuePair<string, object?>("status", statusLabel),
                new KeyValuePair<string, object?>("source", sourceLabel));
            if (dispositionLabel == "REVIEW") RecordManualReview();
        }
        catch
        {
            // 观测失败不得影响追溯落库。
        }
    }

    public static void RecordNode(string? nodeType, double elapsedMs, bool failed, bool timedOut)
    {
        try
        {
            var type = Token(nodeType, "unknown");
            if (!double.IsFinite(elapsedMs) || elapsedMs < 0) elapsedMs = 0;
            var failedNow = failed || timedOut;
            Increment(NodeExecutions, type);
            NodeLastDuration[type] = elapsedMs;
            var backend = Token(NodeContractCatalog.ResolveBackend(type), "unspecified");
            Increment(Backends, backend);
            NodeExecutionCounter.Add(1, new KeyValuePair<string, object?>("node_type", type));
            NodeDuration.Record(elapsedMs,
                new KeyValuePair<string, object?>("node_type", type),
                new KeyValuePair<string, object?>("status", failedNow ? "error" : "ok"));
            BackendCounter.Add(1, new KeyValuePair<string, object?>("backend", backend));
            if (!failedNow) return;
            Increment(NodeFailures, type);
            NodeFailureCounter.Add(1,
                new KeyValuePair<string, object?>("node_type", type),
                new KeyValuePair<string, object?>("timed_out", timedOut ? "true" : "false"));
        }
        catch
        {
            // 观测失败不得影响节点执行。
        }
    }

    public static void RecordPlc(string? deviceId, string? protocol, double elapsedMs, bool success)
    {
        try
        {
            var device = Token(deviceId, "unknown");
            var protocolLabel = Token(protocol, "plc");
            if (!double.IsFinite(elapsedMs) || elapsedMs < 0) elapsedMs = 0;
            var result = success ? "ok" : "error";
            Increment(PlcTransactions, $"{device}|{protocolLabel}|{result}");
            PlcCounter.Add(1,
                new KeyValuePair<string, object?>("device", device),
                new KeyValuePair<string, object?>("protocol", protocolLabel),
                new KeyValuePair<string, object?>("result", result));
            PlcDuration.Record(elapsedMs,
                new KeyValuePair<string, object?>("device", device),
                new KeyValuePair<string, object?>("protocol", protocolLabel),
                new KeyValuePair<string, object?>("result", result));
        }
        catch
        {
            // 观测失败不得影响协议事务。
        }
    }

    public static void RecordRecipePublish(string? action)
    {
        try
        {
            var label = string.Equals(action, "Rollback", StringComparison.OrdinalIgnoreCase) ? "Rollback" : "Publish";
            Increment(Recipes, label);
            RecipeCounter.Add(1, new KeyValuePair<string, object?>("action", label));
        }
        catch
        {
            // 观测失败不得影响配方发布。
        }
    }

    public static void RecordDispositionReview(string? previous, string? next)
    {
        try
        {
            var from = Token(previous, "").ToUpperInvariant();
            var to = Token(next, "").ToUpperInvariant();
            if (to == "REVIEW" && from != "REVIEW") RecordManualReview();
            if (from == "NG" && to == "OK")
            {
                Interlocked.Increment(ref _falsePositives);
                FalsePositiveCounter.Add(1);
            }
        }
        catch
        {
            // 观测失败不得影响处置修改。
        }
    }

    public static ObservabilitySignalSnapshot Snapshot() => new(
        Copy(Workflows),
        Copy(NodeExecutions),
        Copy(NodeFailures),
        CopyDouble(NodeLastDuration),
        Copy(Backends),
        Copy(Recipes),
        Interlocked.Read(ref _falsePositives),
        Interlocked.Read(ref _manualReviews),
        Copy(PlcTransactions));

    private static void RecordManualReview()
    {
        Interlocked.Increment(ref _manualReviews);
        ManualReviewCounter.Add(1);
    }

    private static void Increment(ConcurrentDictionary<string, long> map, string key)
        => map.AddOrUpdate(key, 1, static (_, current) => current + 1);

    private static Dictionary<string, long> Copy(ConcurrentDictionary<string, long> map)
        => map.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);

    private static Dictionary<string, double> CopyDouble(ConcurrentDictionary<string, double> map)
        => map.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);

    private static string Token(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var trimmed = value.Trim();
        var length = Math.Min(trimmed.Length, 80);
        var buffer = new char[length];
        for (var i = 0; i < length; i++)
        {
            var c = trimmed[i];
            buffer[i] = c is '\r' or '\n' or '"' or '|' or '{' or '}' ? '_' : c;
        }
        return new string(buffer);
    }
}

public sealed record ObservabilitySignalSnapshot(
    IReadOnlyDictionary<string, long> Workflows,
    IReadOnlyDictionary<string, long> NodeExecutions,
    IReadOnlyDictionary<string, long> NodeFailures,
    IReadOnlyDictionary<string, double> NodeLastDurationMs,
    IReadOnlyDictionary<string, long> AlgorithmBackends,
    IReadOnlyDictionary<string, long> RecipePublishes,
    long FalsePositives,
    long ManualReviews,
    IReadOnlyDictionary<string, long> PlcTransactions);
