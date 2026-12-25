using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;

namespace VisionStudio.Api.AI;

public sealed record HandoffSummaryRequest(
    string? StationId = null,
    string? Shift = null,
    int LookbackHours = 12,
    bool UseAiNarrative = false);

public sealed record HandoffTopAlarmItem(
    string Code,
    AlarmSeverity Severity,
    string Source,
    int AlarmCount,
    int OccurrenceCount,
    bool Active,
    string LatestMessage,
    DateTimeOffset LastRaisedAt);

public sealed record HandoffSummaryResponse(
    string SummaryId,
    string StationId,
    string? Shift,
    int TotalRuns,
    int FailCount,
    double YieldPercent,
    IReadOnlyList<HandoffTopAlarmItem> TopAlarms,
    int RecentNoteCount,
    string DraftHandoffNote,
    IReadOnlyList<string> Highlights,
    string Narrative,
    string AuditTraceId,
    string ProviderId = "local-rules",
    string ModelVersion = "operations-handoff-v1",
    bool AiUsed = false,
    DateTimeOffset CreatedAt = default);

public sealed record AlarmCorrelateRequest(
    int MaxAlarms = 200,
    int WindowMinutes = 15,
    bool ActiveOnly = false,
    bool UseAiNarrative = false);

public sealed record AlarmCorrelationGroup(
    string GroupId,
    string GroupKey,
    string ClusterReason,
    string PrimaryCode,
    string NormalizedSource,
    AlarmSeverity MaxSeverity,
    int RawAlarmCount,
    int TotalOccurrences,
    int ActiveCount,
    int UnacknowledgedCount,
    DateTimeOffset FirstRaisedAt,
    DateTimeOffset LastRaisedAt,
    string SampleMessage,
    string RootCauseSuggestion,
    IReadOnlyList<string> AlarmIds,
    IReadOnlyList<string> Codes,
    IReadOnlyList<string> Sources);

public sealed record AlarmCorrelateResponse(
    string CorrelationId,
    int RawAlarmCount,
    int GroupCount,
    double CompressionRatio,
    string CompressionSummary,
    IReadOnlyList<AlarmCorrelationGroup> Groups,
    string Narrative,
    string AuditTraceId,
    string ProviderId = "local-rules",
    string ModelVersion = "operations-alarm-correlate-v1",
    bool AiUsed = false,
    DateTimeOffset CreatedAt = default);

/// <summary>
/// 运维只读 AI 助手服务：
/// - 智能交接班摘要：汇总工位追溯良率、高频告警与最近交接备注，生成可直接填入备注框的草稿（不自动写入 OperatorHandoffNoteStore）；
/// - 告警降噪聚合：按时间窗口 + 关联 Source 或高频相同 Code 聚类降噪，输出根因排查建议与压缩率；
/// - 全程离线规则可用，可选接入 NarrativeClient 润色自然语言报告，所有调用完整写入 AiInvocationAuditStore。
/// </summary>
public sealed class OperationsAiService(
    AlarmStore alarmStore,
    OperatorHandoffNoteStore handoffNoteStore,
    TraceabilityStore traceabilityStore,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string HandoffSystemPrompt =
        "你是工业机器视觉产线智能交接班助手。请基于提供的工位良率统计、高频告警和交接备注，"
        + "用简体中文生成清晰、客观的接班重点摘要，禁止编造未提供的运行或告警数据。";

    private const string CorrelateSystemPrompt =
        "你是工业机器视觉产线告警降噪分析助手。请基于提供的告警聚合组、根因排查建议与压缩率，"
        + "用简体中文总结当前主要告警根因与处理优先级，禁止编造未提供的告警记录。";

    public async Task<HandoffSummaryResponse> GenerateHandoffSummaryAsync(
        HandoffSummaryRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var summaryId = $"ops-hnd-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-ops-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var lookbackHours = Math.Clamp(request.LookbackHours, 1, 168);
        var cutoff = now.AddHours(-lookbackHours);

        var stationId = NormalizeStation(request.StationId);
        var stationFilter = string.IsNullOrWhiteSpace(request.StationId) ? null : stationId;
        var shift = string.IsNullOrWhiteSpace(request.Shift) ? null : request.Shift.Trim();
        if (shift is { Length: > OperatorHandoffNoteStore.MaxShiftLength })
            shift = shift[..OperatorHandoffNoteStore.MaxShiftLength];

        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var stats = await traceabilityStore.StatsAsync(
            new TraceQuery(From: cutoff, To: now, StationId: stationFilter),
            ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "TraceabilityStore.StatsAsync",
            $"station={stationFilter ?? "*"}, lookbackHours={lookbackHours}",
            "Success",
            sw.ElapsedMilliseconds,
            $"total={stats.Total}, ok={stats.Ok}, ng={stats.Ng}, errors={stats.Errors}"));

        sw.Restart();
        var alarmPage = await alarmStore.ListAsync(
            activeOnly: false,
            skip: 0,
            take: 500,
            ct: ct).ConfigureAwait(false);
        sw.Stop();

        var recentAlarms = alarmPage.Items
            .Where(a => (a.LastRaisedAt ?? a.RaisedAt) >= cutoff)
            .Where(a => stationFilter is null
                || string.Equals(stationFilter, "default", StringComparison.OrdinalIgnoreCase)
                || MatchesStation(a.Source, stationFilter))
            .ToList();

        toolCalls.Add(new AiToolCallRecord(
            "AlarmStore.ListAsync",
            $"station={stationFilter ?? "*"}, lookbackHours={lookbackHours}",
            "Success",
            sw.ElapsedMilliseconds,
            $"matchedAlarms={recentAlarms.Count}, totalScanned={alarmPage.Items.Count}"));

        sw.Restart();
        var recentNotes = await handoffNoteStore.ListAsync(stationId, take: 10, ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "OperatorHandoffNoteStore.ListAsync",
            $"station={stationId}, take=10",
            "Success",
            sw.ElapsedMilliseconds,
            $"noteCount={recentNotes.Count}"));

        var totalRuns = stats.Total;
        var failCount = stats.Ng + stats.Errors;
        var yieldPercent = totalRuns > 0 ? Math.Round(stats.Ok * 100.0 / totalRuns, 2) : 0.0;

        var topAlarms = recentAlarms
            .GroupBy(a => new { Code = a.Code.Trim(), Source = a.Source.Trim() })
            .Select(g =>
            {
                var latest = g.OrderByDescending(x => x.LastRaisedAt ?? x.RaisedAt).First();
                return new HandoffTopAlarmItem(
                    Code: g.Key.Code,
                    Severity: g.Max(x => x.Severity),
                    Source: g.Key.Source,
                    AlarmCount: g.Count(),
                    OccurrenceCount: g.Sum(x => Math.Max(1, x.OccurrenceCount)),
                    Active: g.Any(x => x.Active),
                    LatestMessage: latest.Message,
                    LastRaisedAt: latest.LastRaisedAt ?? latest.RaisedAt);
            })
            .OrderByDescending(x => x.Active)
            .ThenByDescending(x => x.OccurrenceCount)
            .ThenByDescending(x => x.MaxSeverityRank())
            .ThenByDescending(x => x.LastRaisedAt)
            .Take(5)
            .ToArray();

        var highlights = BuildHandoffHighlights(stationId, shift, lookbackHours, stats, failCount, yieldPercent, topAlarms, recentNotes);
        var draftNote = BuildDraftHandoffNote(stationId, shift, lookbackHours, totalRuns, failCount, yieldPercent, topAlarms, recentNotes);
        var localNarrative = BuildHandoffNarrative(stationId, shift, lookbackHours, stats, failCount, yieldPercent, topAlarms, recentNotes, highlights);

        var providerId = "local-rules";
        var modelVersion = "operations-handoff-v1";
        var aiUsed = false;
        var finalNarrative = localNarrative;

        var client = request.UseAiNarrative ? providers.NarrativeClient : null;
        if (client is not null)
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (health.Online)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    stationId,
                    shift,
                    lookbackHours,
                    totalRuns,
                    okCount = stats.Ok,
                    failCount,
                    yieldPercent,
                    topAlarms,
                    recentNoteCount = recentNotes.Count,
                    recentNotes = recentNotes.Take(3).Select(n => new { n.Shift, n.CreatedBy, n.Note, n.CreatedAt }),
                    highlights
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "handoff-summary",
                    SystemPrompt: HandoffSystemPrompt,
                    UserPrompt: $"请根据以下工位运行统计、高频告警与交接备注生成简明交接班摘要：\n{payload}",
                    ContainsCustomerImage: false,
                    MaxOutputChars: 2500), ct).ConfigureAwait(false);

                providerId = client.Descriptor.Id;
                modelVersion = client.Descriptor.Model;
                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                {
                    finalNarrative = completion.Text.Trim();
                    aiUsed = true;
                }
            }
        }

        var userPromptSummary = $"station={stationId}, shift={shift ?? "*"}, lookbackHours={lookbackHours}";
        var resultSummary = $"已生成工位 {stationId} 近 {lookbackHours}h 交接摘要：运行 {totalRuns} 次，良率 {yieldPercent:0.##}%，高频告警 {topAlarms.Length} 项，参考备注 {recentNotes.Count} 条。";

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "handoff-summary",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: HandoffSystemPrompt,
            UserPrompt: userPromptSummary,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: resultSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new HandoffSummaryResponse(
            SummaryId: summaryId,
            StationId: stationId,
            Shift: shift,
            TotalRuns: totalRuns,
            FailCount: failCount,
            YieldPercent: yieldPercent,
            TopAlarms: topAlarms,
            RecentNoteCount: recentNotes.Count,
            DraftHandoffNote: draftNote,
            Highlights: highlights,
            Narrative: finalNarrative,
            AuditTraceId: traceId,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            CreatedAt: now);
    }

    public async Task<AlarmCorrelateResponse> CorrelateAlarmsAsync(
        AlarmCorrelateRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var correlationId = $"ops-alm-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-ops-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var maxAlarms = Math.Clamp(request.MaxAlarms, 1, AlarmStore.MaxPageSize);
        var windowMinutes = Math.Clamp(request.WindowMinutes, 1, 1440);
        var window = TimeSpan.FromMinutes(windowMinutes);
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var alarmPage = await alarmStore.ListAsync(
            activeOnly: request.ActiveOnly,
            skip: 0,
            take: maxAlarms,
            ct: ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "AlarmStore.ListAsync",
            $"activeOnly={request.ActiveOnly}, maxAlarms={maxAlarms}, windowMinutes={windowMinutes}",
            "Success",
            sw.ElapsedMilliseconds,
            $"fetched={alarmPage.Items.Count}, total={alarmPage.Total}"));

        var rawAlarms = alarmPage.Items;
        var groups = ClusterAlarms(rawAlarms, window);
        var rawCount = rawAlarms.Count;
        var groupCount = groups.Count;
        var compressionRatio = rawCount > 0
            ? Math.Round(Math.Clamp(1.0 - (double)groupCount / rawCount, 0.0, 1.0), 4)
            : 0.0;
        var totalOccurrences = rawAlarms.Sum(a => Math.Max(1, a.OccurrenceCount));
        var compressionSummary = rawCount == 0
            ? "当前无满足条件的告警记录。"
            : $"已将 {rawCount} 条原始告警（累计触发 {totalOccurrences} 次）聚合成 {groupCount} 组，降噪压缩率 {compressionRatio:P1}。";

        var localNarrative = BuildAlarmCorrelationNarrative(rawCount, groupCount, windowMinutes, compressionSummary, groups);

        var providerId = "local-rules";
        var modelVersion = "operations-alarm-correlate-v1";
        var aiUsed = false;
        var finalNarrative = localNarrative;

        var client = request.UseAiNarrative ? providers.NarrativeClient : null;
        if (client is not null)
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (health.Online)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    rawCount,
                    groupCount,
                    windowMinutes,
                    compressionRatio,
                    compressionSummary,
                    groups = groups.Take(10)
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "alarm-correlate",
                    SystemPrompt: CorrelateSystemPrompt,
                    UserPrompt: $"请根据以下告警聚类结果与根因建议输出降噪排查摘要：\n{payload}",
                    ContainsCustomerImage: false,
                    MaxOutputChars: 2500), ct).ConfigureAwait(false);

                providerId = client.Descriptor.Id;
                modelVersion = client.Descriptor.Model;
                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                {
                    finalNarrative = completion.Text.Trim();
                    aiUsed = true;
                }
            }
        }

        var userPromptSummary = $"activeOnly={request.ActiveOnly}, maxAlarms={maxAlarms}, windowMinutes={windowMinutes}";
        var resultSummary = compressionSummary;

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "alarm-correlate",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: CorrelateSystemPrompt,
            UserPrompt: userPromptSummary,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: resultSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new AlarmCorrelateResponse(
            CorrelationId: correlationId,
            RawAlarmCount: rawCount,
            GroupCount: groupCount,
            CompressionRatio: compressionRatio,
            CompressionSummary: compressionSummary,
            Groups: groups,
            Narrative: finalNarrative,
            AuditTraceId: traceId,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            CreatedAt: now);
    }

    private static IReadOnlyList<AlarmCorrelationGroup> ClusterAlarms(
        IReadOnlyList<AlarmRecord> alarms,
        TimeSpan window)
    {
        if (alarms.Count == 0) return [];

        var ordered = alarms
            .OrderBy(a => a.LastRaisedAt ?? a.RaisedAt)
            .ThenBy(a => a.Id, StringComparer.Ordinal)
            .ToList();

        var buckets = new List<MutableAlarmCluster>();
        foreach (var alarm in ordered)
        {
            var alarmTime = alarm.LastRaisedAt ?? alarm.RaisedAt;
            var sourceRoot = NormalizeSourceRoot(alarm.Source);
            var isGenericSource = IsGenericSource(sourceRoot);

            MutableAlarmCluster? target = null;
            var matchReason = string.Empty;

            for (var i = buckets.Count - 1; i >= 0; i--)
            {
                var candidate = buckets[i];
                if (alarmTime - candidate.LastRaisedAt > window)
                    continue;

                if (candidate.Codes.Contains(alarm.Code, StringComparer.OrdinalIgnoreCase))
                {
                    target = candidate;
                    matchReason = candidate.Alarms.Any(x => string.Equals(x.Source, alarm.Source, StringComparison.OrdinalIgnoreCase))
                        ? "时间窗内同源同码高频告警聚类"
                        : "时间窗内跨源同告警码风暴聚类";
                    break;
                }

                if (!isGenericSource && string.Equals(candidate.SourceRoot, sourceRoot, StringComparison.OrdinalIgnoreCase))
                {
                    target = candidate;
                    matchReason = "时间窗内同工位/同设备触发链关联聚类";
                    break;
                }
            }

            if (target is null)
            {
                target = new MutableAlarmCluster(sourceRoot, alarm);
                buckets.Add(target);
            }
            else
            {
                target.Add(alarm, matchReason);
            }
        }

        return buckets
            .Select((b, idx) => b.ToGroup(idx + 1))
            .OrderByDescending(g => g.ActiveCount > 0)
            .ThenByDescending(g => g.MaxSeverity)
            .ThenByDescending(g => g.TotalOccurrences)
            .ThenByDescending(g => g.LastRaisedAt)
            .ToArray();
    }

    private static string NormalizeStation(string? stationId)
    {
        var value = string.IsNullOrWhiteSpace(stationId) ? "default" : stationId.Trim();
        return value.Length > 64 ? value[..64] : value;
    }

    private static bool MatchesStation(string source, string station)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        var trimmed = source.Trim();
        return string.Equals(trimmed, station, StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith($"{station}/", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith($"{station}:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith($"{station}.", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains(station, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSourceRoot(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "global";
        var trimmed = source.Trim();
        var sepIdx = trimmed.IndexOfAny(['/', ':', '|', '.']);
        return sepIdx > 0 ? trimmed[..sepIdx].Trim() : trimmed;
    }

    private static bool IsGenericSource(string sourceRoot) =>
        string.IsNullOrWhiteSpace(sourceRoot)
        || string.Equals(sourceRoot, "global", StringComparison.OrdinalIgnoreCase)
        || string.Equals(sourceRoot, "system", StringComparison.OrdinalIgnoreCase)
        || string.Equals(sourceRoot, "runtime", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> BuildHandoffHighlights(
        string stationId,
        string? shift,
        int lookbackHours,
        TraceStats stats,
        int failCount,
        double yieldPercent,
        IReadOnlyList<HandoffTopAlarmItem> topAlarms,
        IReadOnlyList<OperatorHandoffNoteRecord> recentNotes)
    {
        var list = new List<string>();
        var shiftLabel = shift is null ? string.Empty : $"（{shift}）";
        if (stats.Total > 0)
        {
            list.Add($"工位 {stationId}{shiftLabel} 近 {lookbackHours} 小时运行 {stats.Total} 次：OK {stats.Ok} 次、NG/异常 {failCount} 次、良率 {yieldPercent:0.##}%（平均耗时 {stats.AverageDurationMs:0.0} ms）。");
        }
        else
        {
            list.Add($"工位 {stationId}{shiftLabel} 近 {lookbackHours} 小时暂无运行追溯记录。");
        }

        if (topAlarms.Count > 0)
        {
            var topSummary = string.Join("；", topAlarms.Take(3).Select(a =>
                $"{a.Code}[{a.Severity}]×{a.OccurrenceCount}" + (a.Active ? "(活动中)" : string.Empty)));
            list.Add($"高频告警 Top {Math.Min(3, topAlarms.Count)}：{topSummary}。");
        }
        else
        {
            list.Add("近时段未检测到告警记录。");
        }

        if (recentNotes.Count > 0)
        {
            var latest = recentNotes[0];
            var preview = latest.Note.Length > 60 ? latest.Note[..60] + "..." : latest.Note;
            list.Add($"最近交接备注共 {recentNotes.Count} 条，最新一条由 {latest.CreatedBy} 记录：{preview}");
        }
        else
        {
            list.Add("该工位暂无历史交接备注。");
        }

        return list;
    }

    private static string BuildDraftHandoffNote(
        string stationId,
        string? shift,
        int lookbackHours,
        int totalRuns,
        int failCount,
        double yieldPercent,
        IReadOnlyList<HandoffTopAlarmItem> topAlarms,
        IReadOnlyList<OperatorHandoffNoteRecord> recentNotes)
    {
        var sb = new StringBuilder();
        sb.Append($"[智能交接摘要] 工位 {stationId}");
        if (shift is not null) sb.Append($" / 班次 {shift}");
        sb.Append($"（近{lookbackHours}h）：");

        if (totalRuns > 0)
            sb.Append($"运行{totalRuns}次，NG/异常{failCount}次，良率{yieldPercent:0.##}%。");
        else
            sb.Append("暂无运行记录。");

        if (topAlarms.Count > 0)
        {
            var alarmsText = string.Join("、", topAlarms.Take(3).Select(a =>
                $"{a.Code}({a.OccurrenceCount}次{(a.Active ? ",未恢复" : string.Empty)})"));
            sb.Append($" 重点告警：{alarmsText}。");
        }
        else
        {
            sb.Append(" 无异常告警。");
        }

        if (recentNotes.Count > 0)
        {
            var latest = recentNotes[0].Note.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (latest.Length > 120) latest = latest[..120] + "...";
            sb.Append($" 上任关注：{latest}");
        }

        var draft = sb.ToString().Trim();
        return draft.Length <= OperatorHandoffNoteStore.MaxNoteLength
            ? draft
            : draft[..(OperatorHandoffNoteStore.MaxNoteLength - 3)] + "...";
    }

    private static string BuildHandoffNarrative(
        string stationId,
        string? shift,
        int lookbackHours,
        TraceStats stats,
        int failCount,
        double yieldPercent,
        IReadOnlyList<HandoffTopAlarmItem> topAlarms,
        IReadOnlyList<OperatorHandoffNoteRecord> recentNotes,
        IReadOnlyList<string> highlights)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## 工位 `{stationId}` 智能交接班摘要");
        if (shift is not null)
            sb.AppendLine($"- 班次：`{shift}` | 回溯窗口：近 {lookbackHours} 小时");
        else
            sb.AppendLine($"- 回溯窗口：近 {lookbackHours} 小时");

        sb.AppendLine();
        sb.AppendLine("### 运行与良率概览");
        if (stats.Total > 0)
            sb.AppendLine($"- 总运行 `{stats.Total}` 次，OK `{stats.Ok}` 次，NG/异常 `{failCount}` 次，良率 `{yieldPercent:0.##}%`。");
        else
            sb.AppendLine("- 近时段无运行追溯数据。");

        sb.AppendLine();
        sb.AppendLine("### 交接重点");
        foreach (var h in highlights)
            sb.AppendLine($"- {h}");

        if (topAlarms.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### 高频告警明细");
            foreach (var a in topAlarms)
            {
                sb.AppendLine($"- `{a.Code}` [{a.Severity}] 来源 `{a.Source}`：累计 {a.OccurrenceCount} 次（状态：{(a.Active ? "活动中" : "已恢复")}）— {a.LatestMessage}");
            }
        }

        if (recentNotes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### 最近交接备注参考");
            foreach (var n in recentNotes.Take(3))
            {
                sb.AppendLine($"- [{n.CreatedAt:MM-dd HH:mm}] {n.CreatedBy}（{n.Shift ?? "未标注班次"}）：{n.Note}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildAlarmCorrelationNarrative(
        int rawCount,
        int groupCount,
        int windowMinutes,
        string compressionSummary,
        IReadOnlyList<AlarmCorrelationGroup> groups)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 告警降噪聚合分析");
        sb.AppendLine();
        sb.AppendLine($"- 聚类窗口：`{windowMinutes}` 分钟 | {compressionSummary}");

        if (groups.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### 聚合组与根因排查建议（Top 5）");
            foreach (var g in groups.Take(5))
            {
                sb.AppendLine($"- **{g.PrimaryCode}**（来源 `{g.NormalizedSource}`，级别 `{g.MaxSeverity}`）：合并 {g.RawAlarmCount} 条/累计 {g.TotalOccurrences} 次，原因：{g.ClusterReason}。建议：{g.RootCauseSuggestion}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildRootCauseSuggestion(
        IReadOnlyList<string> codes,
        string normalizedSource,
        AlarmSeverity maxSeverity,
        int rawCount,
        int totalOccurrences)
    {
        var joined = string.Join(' ', codes).ToUpperInvariant();
        if (joined.Contains("CAM") || joined.Contains("FRAME") || joined.Contains("EXPOSURE") || joined.Contains("TRIGGER"))
            return $"优先排查 `{normalizedSource}` 相机链路、触发信号同步与曝光超时设置（聚合 {rawCount} 条 / 触发 {totalOccurrences} 次）。";
        if (joined.Contains("PLC") || joined.Contains("MODBUS") || joined.Contains("COMM") || joined.Contains("DISCONNECT") || joined.Contains("HEARTBEAT"))
            return $"建议检查 `{normalizedSource}` 与 PLC/外部设备的网络连通性、心跳超时与端口占用情况。";
        if (joined.Contains("DISK") || joined.Contains("STORAGE") || joined.Contains("SPACE") || joined.Contains("DB"))
            return $"建议检查 `{normalizedSource}` 本地磁盘余量、归档保留策略及 SQLite 写入负载。";
        if (joined.Contains("MODEL") || joined.Contains("ONNX") || joined.Contains("INFER") || joined.Contains("SCRIPT"))
            return $"建议核查 `{normalizedSource}` 模型加载状态、推理超时阈值及脚本节点异常堆栈。";

        return maxSeverity >= AlarmSeverity.Error
            ? $"建议优先排查 `{normalizedSource}` 上游触发源与最近一次参数/配方变更，确认是否存在级联故障。"
            : $"建议结合 `{normalizedSource}` 同时间窗上下文观察是否持续复发，必要时调整防抖阈值。";
    }

    private sealed class MutableAlarmCluster
    {
        public string SourceRoot { get; }
        public List<AlarmRecord> Alarms { get; } = [];
        public HashSet<string> Codes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset FirstRaisedAt { get; private set; }
        public DateTimeOffset LastRaisedAt { get; private set; }
        public string ClusterReason { get; private set; } = "独立告警事件";

        public MutableAlarmCluster(string sourceRoot, AlarmRecord initial)
        {
            SourceRoot = sourceRoot;
            FirstRaisedAt = initial.RaisedAt;
            LastRaisedAt = initial.LastRaisedAt ?? initial.RaisedAt;
            Alarms.Add(initial);
            Codes.Add(initial.Code);
            Sources.Add(initial.Source);
        }

        public void Add(AlarmRecord alarm, string reason)
        {
            Alarms.Add(alarm);
            Codes.Add(alarm.Code);
            Sources.Add(alarm.Source);
            if (alarm.RaisedAt < FirstRaisedAt) FirstRaisedAt = alarm.RaisedAt;
            var last = alarm.LastRaisedAt ?? alarm.RaisedAt;
            if (last > LastRaisedAt) LastRaisedAt = last;
            if (!string.IsNullOrWhiteSpace(reason)) ClusterReason = reason;
        }

        public AlarmCorrelationGroup ToGroup(int index)
        {
            var orderedCodes = Alarms
                .GroupBy(a => a.Code, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Sum(x => Math.Max(1, x.OccurrenceCount)))
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.Key)
                .ToArray();

            var primaryCode = orderedCodes[0];
            var maxSeverity = Alarms.Max(a => a.Severity);
            var rawCount = Alarms.Count;
            var totalOccurrences = Alarms.Sum(a => Math.Max(1, a.OccurrenceCount));
            var activeCount = Alarms.Count(a => a.Active);
            var unackCount = Alarms.Count(a => a.Active && !a.Acknowledged);
            var latest = Alarms.OrderByDescending(a => a.LastRaisedAt ?? a.RaisedAt).First();
            var orderedSources = Sources.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray();
            var groupKey = $"{SourceRoot}:{primaryCode}";

            return new AlarmCorrelationGroup(
                GroupId: $"grp-{index:D3}",
                GroupKey: groupKey,
                ClusterReason: rawCount == 1 ? "独立告警事件" : ClusterReason,
                PrimaryCode: primaryCode,
                NormalizedSource: SourceRoot,
                MaxSeverity: maxSeverity,
                RawAlarmCount: rawCount,
                TotalOccurrences: totalOccurrences,
                ActiveCount: activeCount,
                UnacknowledgedCount: unackCount,
                FirstRaisedAt: FirstRaisedAt,
                LastRaisedAt: LastRaisedAt,
                SampleMessage: latest.Message,
                RootCauseSuggestion: BuildRootCauseSuggestion(orderedCodes, SourceRoot, maxSeverity, rawCount, totalOccurrences),
                AlarmIds: Alarms.Select(a => a.Id).ToArray(),
                Codes: orderedCodes,
                Sources: orderedSources);
        }
    }
}

internal static class OperationsAiAlarmExtensions
{
    public static int MaxSeverityRank(this HandoffTopAlarmItem item) => (int)item.Severity;
}
