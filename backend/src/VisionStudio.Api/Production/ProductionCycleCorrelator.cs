using VisionStudio.Engine;

namespace VisionStudio.Api;

/// <summary>
/// 统一检测周期快照（2026-12-22 生产控制台一致性 P0）：
/// 判定、测量、图像与追溯记录都必须绑定到同一个 RunId / CycleId / StationId / JobVersion。
/// 新周期尚未落完追溯或图片时通过 <see cref="ImagePending"/> 显式告知前端“当前图片加载中”，
/// 绝不允许用上一件工件的 Trace 冒充当前结果。
/// </summary>
public sealed record ProductionCycleSnapshot(
    string RunId,
    string CycleId,
    string? ProductSn,
    string StationId,
    string? JobId,
    int? JobVersion,
    string? CaptureId,
    string Disposition,
    string ExecutionStatus,
    string? ImageReference,
    bool ImageReady,
    bool ImagePending,
    DateTimeOffset Timestamp,
    int MeasurementCount,
    IReadOnlyList<string> DefectTypes,
    string? SessionId = null,
    VisionStudio.Engine.Device.ProductionCycleTraceLink? TraceLink = null);

/// <summary>
/// 生产周期关联的纯函数集合：运行结果快照、追溯记录与周期身份之间的唯一匹配口径。
/// 控制台快照与回归测试共用同一实现，避免“状态用一套过滤、历史用另一套过滤”再次漂移。
/// </summary>
public static class ProductionCycleCorrelator
{
    public const int RecentTraceLimit = 50;

    public static string TraceSourceFor(string? stationId)
        => ProductionRuntimeStationIds.IsDefault(stationId)
            ? "ProductionRuntime"
            : $"ProductionRuntime:{ProductionRuntimeStationIds.Normalize(stationId)}";

    /// <summary>
    /// 内存里的 latestResult 是否属于当前工位、当前配方版本、当前会话且不早于本次启动：
    /// 同时挡住换型（同 JobId 不同版本）与重复启动（同 JobId 同版本但上一会话）的旧结果。
    /// </summary>
    public static bool IsLatestResultInScope(
        ProductionStationResultSnapshot? result,
        string stationId,
        string? jobId,
        int? expectedJobVersion,
        string? sessionId,
        DateTimeOffset? sessionStartedAt)
    {
        if (result is null) return false;
        if (!string.Equals(result.StationId, stationId, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(jobId)
            && !string.Equals(result.JobId, jobId, StringComparison.OrdinalIgnoreCase)) return false;
        if (expectedJobVersion is { } version && result.JobVersion != version) return false;
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            // 旧版本结果没有会话标识时无法证明属于当前会话，保守拒绝。
            if (string.IsNullOrWhiteSpace(result.SessionId)) return false;
            if (!string.Equals(result.SessionId, sessionId, StringComparison.Ordinal)) return false;
        }
        if (sessionStartedAt is { } started && result.CompletedAt < started) return false;
        return true;
    }

    /// <summary>追溯记录是否属于当前工位来源、当前 Job 与当前版本（多工站与换型隔离的硬边界）。</summary>
    public static bool IsTraceScopeMatch(
        RunTraceRecord? trace,
        string? expectedSource,
        string? jobId,
        int? expectedJobVersion)
    {
        if (trace is null) return false;
        if (!string.IsNullOrWhiteSpace(expectedSource)
            && !string.Equals(trace.Source, expectedSource, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(jobId)
            && !string.Equals(trace.JobId, jobId, StringComparison.OrdinalIgnoreCase)) return false;
        if (expectedJobVersion is { } version && trace.JobVersion != version) return false;
        return true;
    }

    /// <summary>周期快照与其追溯记录是否严格属于同一次运行（RunId/Job/Version/来源全部一致）。</summary>
    public static bool IsCycleBound(ProductionCycleSnapshot? cycle, RunTraceRecord? trace, string? expectedSource = null)
    {
        if (cycle is null || trace is null) return false;
        if (!string.Equals(cycle.RunId, trace.RunId, StringComparison.Ordinal)) return false;
        if (!string.Equals(cycle.JobId, trace.JobId, StringComparison.OrdinalIgnoreCase)) return false;
        if (cycle.JobVersion != trace.JobVersion) return false;
        if (!string.IsNullOrWhiteSpace(expectedSource)
            && !string.Equals(trace.Source, expectedSource, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// 构造当前周期快照。传入的 trace 若与结果/范围不匹配会被丢弃并转为 ImagePending，
    /// 返回的 LatestTrace 必须与 CurrentCycle.RunId 一致（由控制台服务再次校验）。
    /// </summary>
    public static ProductionCycleSnapshot? CreateCycle(
        string stationId,
        string? jobId,
        int? expectedJobVersion,
        ProductionStationResultSnapshot? latestResult,
        RunTraceRecord? trace,
        bool imagePending)
    {
        var source = TraceSourceFor(stationId);
        var traceRejected = false;
        if (!IsTraceScopeMatch(trace, source, jobId, expectedJobVersion))
        {
            traceRejected = trace is not null;
            trace = null;
        }

        var runId = latestResult?.RunId ?? trace?.RunId;
        if (string.IsNullOrWhiteSpace(runId)) return null;
        if (trace is not null && !string.Equals(trace.RunId, runId, StringComparison.Ordinal))
        {
            traceRejected = true;
            trace = null;
        }

        if (latestResult is not null && trace is not null)
        {
            // 结果与追溯的 Job/Version 必须完全一致；任何不一致都按"图片尚未就绪"处理，不能显示旧图。
            if (!string.Equals(latestResult.JobId, trace.JobId, StringComparison.OrdinalIgnoreCase)
                || latestResult.JobVersion != trace.JobVersion)
            {
                traceRejected = true;
                trace = null;
            }
        }

        var cycleId = latestResult?.CycleId is { Length: > 0 } fromResult
            ? fromResult
            : $"{stationId}:{runId}";
        var captureId = latestResult?.CaptureId is { Length: > 0 } fromCapture
            ? fromCapture
            : $"{cycleId}:capture";
        var productSn = latestResult?.ProductSn ?? ExtractProductSn(trace);
        var disposition = latestResult?.Disposition ?? trace?.Disposition ?? "PENDING";
        var executionStatus = trace?.ExecutionStatus ?? (imagePending ? "Running" : "Unknown");
        var timestamp = trace?.StartedAt ?? latestResult?.CompletedAt ?? DateTimeOffset.UtcNow;
        var imageReady = trace?.HasPreview == true && !imagePending;
        var imageReference = imageReady ? $"/api/traces/{runId}/preview" : null;
        var measurementCount = trace?.NodeReports.Count(report => MeasurementResultContract.IsMeasurementNode(report.NodeType)) ?? 0;
        var defectTypes = trace is null
            ? Array.Empty<string>()
            : trace.NodeReports
                .Select(ProductionResultFacts.DefectTypeOf)
                .Where(type => !string.IsNullOrWhiteSpace(type))
                .Select(type => type!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(type => type, StringComparer.OrdinalIgnoreCase)
                .ToArray();

        return new ProductionCycleSnapshot(
            runId,
            cycleId,
            productSn,
            stationId,
            trace?.JobId ?? latestResult?.JobId ?? jobId,
            trace?.JobVersion ?? latestResult?.JobVersion ?? expectedJobVersion,
            captureId,
            disposition,
            executionStatus,
            imageReference,
            imageReady,
            ImagePending: (imagePending || traceRejected) && trace?.HasPreview != true,
            Timestamp: timestamp,
            measurementCount,
            defectTypes,
            latestResult?.SessionId,
            latestResult?.TraceLink);
    }

    private static string? ExtractProductSn(RunTraceRecord? trace)
    {
        if (trace is null) return null;
        foreach (var report in trace.NodeReports)
        {
            if (report.Summary is null) continue;
            foreach (var key in new[] { "productSn", "productSN", "sn", "serialNumber", "barcodeText", "barcode" })
            {
                if (!report.Summary.TryGetValue(key, out var raw) || raw is null) continue;
                var text = raw switch
                {
                    string value => value.Trim(),
                    System.Text.Json.JsonElement element => element.ValueKind == System.Text.Json.JsonValueKind.String
                        ? element.GetString()?.Trim()
                        : element.ToString().Trim(),
                    _ => Convert.ToString(raw, System.Globalization.CultureInfo.InvariantCulture)?.Trim()
                };
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
        }
        return null;
    }
}
