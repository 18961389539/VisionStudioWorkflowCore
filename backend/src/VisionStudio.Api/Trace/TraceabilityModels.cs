using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using VisionStudio.Engine;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

public sealed record RunTraceContext(
    string Source,
    string? JobId = null,
    int? JobVersion = null,
    string? WorkflowHash = null,
    string? DebugMode = null,
    string? DependencyManifestHash = null,
    string? Note = null,
    string? StationId = null,
    string? ProductCode = null);

public sealed record TraceReviewEntry(
    string PreviousDisposition,
    string NextDisposition,
    DateTimeOffset ReviewedAt,
    string? ReviewedBy,
    string? Note);

public sealed record RunTraceRecord(
    string RunId,
    DateTimeOffset StartedAt,
    string Source,
    string? JobId,
    int? JobVersion,
    string WorkflowId,
    string WorkflowName,
    string? WorkflowHash,
    string? DependencyManifestHash,
    string ExecutionStatus,
    string Disposition,
    double TotalDurationMs,
    int NodeCount,
    int OverlayCount,
    bool HasPreview,
    bool HasReplayInput,
    string? ReplaySourceNodeId,
    string? Error,
    string? Note,
    IReadOnlyList<NodeRunReport> NodeReports,
    string? ErrorCode = null,
    string? InitialDisposition = null,
    string? ReviewedDisposition = null,
    DateTimeOffset? ReviewedAt = null,
    string? ReviewedBy = null,
    string? ReviewNote = null,
    IReadOnlyList<TraceReviewEntry>? ReviewHistory = null,
    bool HasReplayFrameSet = false,
    string? ReplayFrameSetSourceNodeId = null,
    string? StationId = null,
    string? ProductCode = null,
    string StorageTier = "Hot",
    DateTimeOffset? ArchivedAt = null,
    string? ArchiveLocation = null,
    string? PreviewSha256 = null,
    string? ReplaySha256 = null,
    string? ReplayFrameSetManifestSha256 = null,
    string? RecordSha256 = null);

public sealed record UpdateDispositionRequest(string Disposition, string? Note = null);

public sealed record TraceStats(
    int Total,
    int Ok,
    int Ng,
    int Review,
    int Errors,
    double AverageDurationMs,
    int Unknown = 0,
    int Skipped = 0,
    int Cancelled = 0,
    int InitialOk = 0,
    int InitialNg = 0,
    int InitialReview = 0,
    int ManualReviewTotal = 0,
    int ManualReviewPassed = 0,
    VisionStudio.Abstractions.QualityMetricsSummary? QualityMetrics = null);

public sealed record TracePage(
    int Offset,
    int Limit,
    int Total,
    IReadOnlyList<RunTraceRecord> Items);

/// <summary>
/// 追溯查询过滤条件：分页与统计共用同一组谓词，保证“命中 N 条”与统计口径一致。
/// 时间一律 UTC（started_at 以 UTC ISO "O" 格式落库，字符串比较即时间比较）；
/// RunIdPrefix 供“输入运行 ID 直接查找”——前端在直查模式下不附加时间窗。
/// </summary>
public sealed record TraceQuery(
    int Offset = 0,
    int Limit = 100,
    string? JobId = null,
    int? JobVersion = null,
    string? Disposition = null,
    string? ExecutionStatus = null,
    string? Source = null,
    string? RunIdPrefix = null,
    string? WorkflowKeyword = null,
    string? ErrorCode = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    /// <summary>
    /// 是否在列表里带上逐节点报告（2026-10-26 性能）。默认 true 保持既有契约；
    /// 追溯面板按页展示时传 false——50 条记录各带几十份报告，实际只用得到选中那一条。
    /// </summary>
    bool IncludeReports = true,
    string? WorkflowHash = null,
    string? StationId = null,
    string? ProductCode = null,
    string? StorageTier = null);

public sealed class RetentionPolicyRule
{
    public int? MetadataRetentionDays { get; set; }
    public int? OkArtifactRetentionDays { get; set; }
    public int? NgArtifactRetentionDays { get; set; }
    public int? ErrorArtifactRetentionDays { get; set; }
    public int? ReviewArtifactRetentionDays { get; set; }
    public int? RawArtifactRetentionDays { get; set; }
    public int? OkPreviewSampleEvery { get; set; }
    public int? OkReplaySampleEvery { get; set; }
}

public sealed record EffectiveRetentionPolicy(
    int MetadataRetentionDays,
    int OkArtifactRetentionDays,
    int NgArtifactRetentionDays,
    int ErrorArtifactRetentionDays,
    int ReviewArtifactRetentionDays,
    int RawArtifactRetentionDays,
    int OkPreviewSampleEvery,
    int OkReplaySampleEvery,
    string MatchedScope);

public sealed class TraceRetentionOptions
{
    public int MetadataRetentionDays { get; set; } = 3650;
    public int OkArtifactRetentionDays { get; set; } = 7;
    public int NgArtifactRetentionDays { get; set; } = 90;
    public int ErrorArtifactRetentionDays { get; set; } = 90;
    public int ReviewArtifactRetentionDays { get; set; } = 30;
    public int RawArtifactRetentionDays { get; set; } = 7;
    public int OkPreviewSampleEvery { get; set; } = 20;
    public int OkReplaySampleEvery { get; set; } = 20;
    public int CleanupIntervalMinutes { get; set; } = 60;
    public Dictionary<string, RetentionPolicyRule> JobRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RetentionPolicyRule> StationRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, RetentionPolicyRule> ProductRules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves effective retention policy with precedence: Product > Station > Job > Global.
    /// </summary>
    public EffectiveRetentionPolicy Resolve(string? jobId, string? stationId, string? productCode)
    {
        var metadata = MetadataRetentionDays;
        var ok = OkArtifactRetentionDays;
        var ng = NgArtifactRetentionDays;
        var err = ErrorArtifactRetentionDays;
        var review = ReviewArtifactRetentionDays;
        var raw = RawArtifactRetentionDays;
        var previewSample = OkPreviewSampleEvery;
        var replaySample = OkReplaySampleEvery;
        var scope = "Global";

        void Apply(RetentionPolicyRule rule, string label)
        {
            if (rule.MetadataRetentionDays is { } m) metadata = m;
            if (rule.OkArtifactRetentionDays is { } o) ok = o;
            if (rule.NgArtifactRetentionDays is { } n) ng = n;
            if (rule.ErrorArtifactRetentionDays is { } e) err = e;
            if (rule.ReviewArtifactRetentionDays is { } r) review = r;
            if (rule.RawArtifactRetentionDays is { } rw) raw = rw;
            if (rule.OkPreviewSampleEvery is { } ps) previewSample = ps;
            if (rule.OkReplaySampleEvery is { } rs) replaySample = rs;
            scope = label;
        }

        if (!string.IsNullOrWhiteSpace(jobId) && JobRules is not null && JobRules.TryGetValue(jobId.Trim(), out var jobRule))
            Apply(jobRule, $"Job:{jobId.Trim()}");
        if (!string.IsNullOrWhiteSpace(stationId) && StationRules is not null && StationRules.TryGetValue(stationId.Trim(), out var stationRule))
            Apply(stationRule, $"Station:{stationId.Trim()}");
        if (!string.IsNullOrWhiteSpace(productCode) && ProductRules is not null && ProductRules.TryGetValue(productCode.Trim(), out var productRule))
            Apply(productRule, $"Product:{productCode.Trim()}");

        return new EffectiveRetentionPolicy(metadata, ok, ng, err, review, raw, previewSample, replaySample, scope);
    }
}

public sealed record StorageTierBreakdown(
    int HotCount,
    long HotBytes,
    int WarmCount,
    long WarmBytes,
    int ColdCount,
    long ColdBytes,
    int DeletedCount,
    long DeletedArtifactBytesFreed);

public sealed record TraceDeletionAuditRecord(
    string Id,
    string RunId,
    DateTimeOffset StartedAt,
    string Disposition,
    string PreviousTier,
    DateTimeOffset DeletedAt,
    string Reason,
    string? DeletedBy,
    string? RecordSha256,
    long ArtifactBytesFreed);

/// <summary>
/// 存储状态（/api/storage/status）。F05：SnapshotSkippedPreviews/Replays 暴露在线备份冻结窗口
/// 期间跳过的附件落盘次数——"跳过是明确的行为变化，其数量必须可见并由现场验收确认"。
/// </summary>
public sealed record TraceStorageStatus(
    string DatabaseFile,
    long DatabaseBytes,
    int TraceCount,
    int PreviewCount,
    int ReplayInputCount,
    long ArtifactBytes,
    TraceRetentionOptions Retention,
    StorageCapacityStatus? Capacity = null,
    SchemaMigrationStatus? Schema = null,
    long SnapshotSkippedPreviews = 0,
    long SnapshotSkippedReplays = 0,
    int ReplayFrameSetCount = 0,
    StorageTierBreakdown? TierBreakdown = null);

/// <summary>
/// SQLite-backed trace index and structured run payload store.
/// Node reports, exact workflow snapshots and overlays live in SQLite JSON columns;
/// binary preview and replay-input artifacts live on disk. No recursive directory scan is used for list/stats/get.
/// </summary>
