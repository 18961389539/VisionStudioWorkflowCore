using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;

namespace VisionStudio.Api.AI;

public sealed record NotificationSummarizeRequest(
    int WindowMinutes = 30,
    int MaxAlarms = 200,
    bool ActiveOnly = true,
    string? ChannelKind = null,
    bool UseAiNarrative = false);

public sealed record NotificationSummarizeResponse(
    string SummaryId,
    int RawAlarmCount,
    int UniqueCodeCount,
    AlarmSeverity HighestSeverity,
    string Title,
    string MarkdownMessage,
    string PlainTextMessage,
    IReadOnlyList<string> KeyActions,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 告警通知聚合摘要只读 AI 服务：
/// - 读取最近时间窗内的报警记录，按告警码与来源工位去重聚合，避免报警风暴刷屏；
/// - 生成适配钉钉 / 企业微信 / Webhook / 邮件的精简推送草稿（严格只读，不自动外发 HTTP 请求）；
/// - 离线规则恒定可用，可选接入 NarrativeClient 润色文本，并将全链调用写入 AiInvocationAuditStore。
/// </summary>
public sealed class NotificationAiService(
    AlarmStore alarmStore,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private const int WeComTextLimitBytes = 2048;
    private const int MaxListedGroups = 5;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉产线告警通知聚合助手。请基于提供的去重告警统计、来源工位与最高严重等级，"
        + "用简体中文生成精简、客观、可直接用于钉钉/企业微信/Webhook/邮件的通知摘要草稿，禁止编造未提供的告警数据。";

    public async Task<NotificationSummarizeResponse> SummarizeAsync(
        NotificationSummarizeRequest request,
        ClaimsPrincipal? user = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var summaryId = $"ntf-sum-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-ntf-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var windowMinutes = Math.Clamp(request.WindowMinutes, 1, 1440);
        var maxAlarms = Math.Clamp(request.MaxAlarms, 1, AlarmStore.MaxPageSize);
        var cutoff = now.AddMinutes(-windowMinutes);
        var channel = NormalizeChannelKind(request.ChannelKind);

        var toolCalls = new List<AiToolCallRecord>();
        var sw = Stopwatch.StartNew();
        var alarmPage = await alarmStore.ListAsync(
            activeOnly: request.ActiveOnly,
            skip: 0,
            take: maxAlarms,
            ct: ct).ConfigureAwait(false);
        sw.Stop();

        var windowAlarms = alarmPage.Items
            .Where(a => (a.LastRaisedAt ?? a.RaisedAt) >= cutoff)
            .ToList();

        toolCalls.Add(new AiToolCallRecord(
            "AlarmStore.ListAsync",
            $"activeOnly={request.ActiveOnly}, maxAlarms={maxAlarms}, windowMinutes={windowMinutes}, channel={channel}",
            "Success",
            sw.ElapsedMilliseconds,
            $"windowMatched={windowAlarms.Count}, fetched={alarmPage.Items.Count}, total={alarmPage.Total}"));

        var rawCount = windowAlarms.Count;
        var totalOccurrences = windowAlarms.Sum(a => Math.Max(1, a.OccurrenceCount));
        var highestSeverity = rawCount == 0
            ? AlarmSeverity.Info
            : windowAlarms.Max(a => a.Severity);

        var aggregatedCodes = windowAlarms
            .GroupBy(a => string.IsNullOrWhiteSpace(a.Code) ? "UNKNOWN" : a.Code.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var latest = g
                    .OrderByDescending(x => x.LastRaisedAt ?? x.RaisedAt)
                    .ThenByDescending(x => x.Severity)
                    .First();
                var sources = g
                    .Select(x => NormalizeSource(x.Source))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(5)
                    .ToArray();

                return new AggregatedAlarmCode(
                    Code: g.Key,
                    MaxSeverity: g.Max(x => x.Severity),
                    AlarmCount: g.Count(),
                    TotalOccurrences: g.Sum(x => Math.Max(1, x.OccurrenceCount)),
                    ActiveCount: g.Count(x => x.Active),
                    UnacknowledgedCount: g.Count(x => !x.Acknowledged),
                    Sources: sources,
                    LatestMessage: string.IsNullOrWhiteSpace(latest.Message) ? "无详细信息" : latest.Message.Trim(),
                    LastRaisedAt: latest.LastRaisedAt ?? latest.RaisedAt);
            })
            .OrderByDescending(g => g.MaxSeverity)
            .ThenByDescending(g => g.ActiveCount > 0)
            .ThenByDescending(g => g.TotalOccurrences)
            .ThenByDescending(g => g.LastRaisedAt)
            .ToArray();

        var uniqueCodeCount = aggregatedCodes.Length;
        var topStations = windowAlarms
            .GroupBy(a => NormalizeStation(a.Source), StringComparer.OrdinalIgnoreCase)
            .Select(g => new StationSummary(
                Station: g.Key,
                AlarmCount: g.Count(),
                TotalOccurrences: g.Sum(x => Math.Max(1, x.OccurrenceCount)),
                MaxSeverity: g.Max(x => x.Severity)))
            .OrderByDescending(s => s.MaxSeverity)
            .ThenByDescending(s => s.TotalOccurrences)
            .Take(5)
            .ToArray();

        var keyActions = BuildKeyActions(rawCount, highestSeverity, aggregatedCodes, topStations);
        var title = BuildTitle(windowMinutes, request.ActiveOnly, rawCount, uniqueCodeCount, totalOccurrences, highestSeverity, channel);
        var markdownMessage = BuildMarkdownMessage(title, windowMinutes, request.ActiveOnly, rawCount, uniqueCodeCount, totalOccurrences, highestSeverity, channel, aggregatedCodes, topStations, keyActions);
        var plainTextMessage = BuildPlainTextMessage(title, windowMinutes, request.ActiveOnly, rawCount, uniqueCodeCount, totalOccurrences, highestSeverity, channel, aggregatedCodes, topStations, keyActions);

        var providerId = "local-rules";
        var modelVersion = "notification-summary-v1";
        var aiUsed = false;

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
                    channel,
                    windowMinutes,
                    activeOnly = request.ActiveOnly,
                    rawAlarmCount = rawCount,
                    uniqueCodeCount,
                    totalOccurrences,
                    highestSeverity = highestSeverity.ToString(),
                    topStations,
                    aggregatedCodes = aggregatedCodes.Take(MaxListedGroups),
                    keyActions
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "notification-alarm-summary",
                    SystemPrompt: SystemPrompt,
                    UserPrompt: $"请将以下聚合告警统计润色为精简的 {ChannelDisplayName(channel)} 通知摘要（保留关键告警码、工位与处置建议）：\n{payload}",
                    ContainsCustomerImage: false,
                    MaxOutputChars: 1200), ct).ConfigureAwait(false);

                providerId = client.Descriptor.Id;
                modelVersion = client.Descriptor.Model;
                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                {
                    var aiText = completion.Text.Trim();
                    plainTextMessage = channel == "wecom"
                        ? TruncateUtf8(aiText, WeComTextLimitBytes)
                        : aiText;
                    markdownMessage = $"### {title}\n\n{aiText}";
                    aiUsed = true;
                }
            }
        }

        var userPromptSummary = $"windowMinutes={windowMinutes}, maxAlarms={maxAlarms}, activeOnly={request.ActiveOnly}, channelKind={channel}";
        var resultSummary = rawCount == 0
            ? $"近 {windowMinutes} 分钟无{(request.ActiveOnly ? "活动" : "")}告警，已生成防刷屏静默摘要草稿。"
            : $"近 {windowMinutes} 分钟 {rawCount} 条告警（累计 {totalOccurrences} 次）去重聚合为 {uniqueCodeCount} 类告警码，最高等级 {highestSeverity}，已生成 {ChannelDisplayName(channel)} 推送草稿。";

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "notification-alarm-summary",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: SystemPrompt,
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

        return new NotificationSummarizeResponse(
            SummaryId: summaryId,
            RawAlarmCount: rawCount,
            UniqueCodeCount: uniqueCodeCount,
            HighestSeverity: highestSeverity,
            Title: title,
            MarkdownMessage: markdownMessage,
            PlainTextMessage: plainTextMessage,
            KeyActions: keyActions,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private static string NormalizeChannelKind(string? channelKind)
    {
        if (string.IsNullOrWhiteSpace(channelKind)) return "generic";
        return channelKind.Trim().ToLowerInvariant() switch
        {
            "dingtalk" or "ding" or "钉钉" => "dingtalk",
            "wecom" or "wechat" or "wxwork" or "企微" or "企业微信" => "wecom",
            "email" or "smtp" or "mail" or "邮件" => "email",
            "webhook" => "webhook",
            var other => other
        };
    }

    private static string ChannelDisplayName(string channel) => channel switch
    {
        "dingtalk" => "钉钉",
        "wecom" => "企业微信",
        "email" => "邮件",
        "webhook" => "Webhook",
        _ => "通用通知"
    };

    private static string SeverityLabel(AlarmSeverity severity) => severity switch
    {
        AlarmSeverity.Critical => "严重(Critical)",
        AlarmSeverity.Error => "错误(Error)",
        AlarmSeverity.Warning => "警告(Warning)",
        _ => "提示(Info)"
    };

    private static string NormalizeSource(string? source)
        => string.IsNullOrWhiteSpace(source) ? "global" : source.Trim();

    private static string NormalizeStation(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return "global";
        var trimmed = source.Trim();
        var sepIdx = trimmed.IndexOfAny(['/', ':', '|', '.']);
        return sepIdx > 0 ? trimmed[..sepIdx].Trim() : trimmed;
    }

    private static IReadOnlyList<string> BuildKeyActions(
        int rawCount,
        AlarmSeverity highestSeverity,
        IReadOnlyList<AggregatedAlarmCode> codes,
        IReadOnlyList<StationSummary> stations)
    {
        if (rawCount == 0)
        {
            return ["当前时间窗内无新增告警，保持例行巡检即可（无需重复外发通知）。"];
        }

        var actions = new List<string>();
        var topCode = codes[0];
        if (highestSeverity >= AlarmSeverity.Error)
        {
            actions.Add($"优先排查最高等级告警 [{topCode.Code}]（{SeverityLabel(topCode.MaxSeverity)}，累计 {topCode.TotalOccurrences} 次，来源：{string.Join("、", topCode.Sources)}）。");
        }
        else
        {
            actions.Add($"关注高频告警 [{topCode.Code}]（累计 {topCode.TotalOccurrences} 次，来源：{string.Join("、", topCode.Sources)}）。");
        }

        if (stations.Count > 0)
        {
            var topStation = stations[0];
            actions.Add($"重点检查工位/来源 [{topStation.Station}]（聚合 {topStation.AlarmCount} 条、累计触发 {topStation.TotalOccurrences} 次）。");
        }

        var unackCount = codes.Sum(c => c.UnacknowledgedCount);
        if (unackCount > 0)
        {
            actions.Add($"当前仍有 {unackCount} 条未确认告警，现场处置后请在告警面板执行确认。");
        }

        return actions;
    }

    private static string BuildTitle(
        int windowMinutes,
        bool activeOnly,
        int rawCount,
        int uniqueCodeCount,
        int totalOccurrences,
        AlarmSeverity highestSeverity,
        string channel)
    {
        var scope = activeOnly ? "活动" : "全部";
        if (rawCount == 0)
        {
            return $"[VisionStudio] 近 {windowMinutes} 分钟无{scope}告警";
        }

        var channelTag = channel == "email" ? "告警汇总" : "告警聚合摘要";
        return $"[VisionStudio {channelTag}] {SeverityLabel(highestSeverity)} | 近 {windowMinutes} 分钟 {rawCount} 条聚合为 {uniqueCodeCount} 类（{totalOccurrences} 次）";
    }

    private static string BuildMarkdownMessage(
        string title,
        int windowMinutes,
        bool activeOnly,
        int rawCount,
        int uniqueCodeCount,
        int totalOccurrences,
        AlarmSeverity highestSeverity,
        string channel,
        IReadOnlyList<AggregatedAlarmCode> codes,
        IReadOnlyList<StationSummary> stations,
        IReadOnlyList<string> keyActions)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### {title}");
        sb.AppendLine();

        if (rawCount == 0)
        {
            sb.AppendLine($"- **时间窗**：最近 {windowMinutes} 分钟（{(activeOnly ? "仅活动告警" : "含已恢复告警")}）");
            sb.AppendLine($"- **通道草稿**：{ChannelDisplayName(channel)}（只读草稿，未自动外发）");
            sb.AppendLine("- **状态**：产线当前无异常告警，已跳过重复推送。");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine($"- **时间窗**：最近 {windowMinutes} 分钟（{(activeOnly ? "仅活动告警" : "含已恢复告警")}）");
        sb.AppendLine($"- **聚合概览**：原始 {rawCount} 条 / 累计触发 {totalOccurrences} 次 -> 去重 {uniqueCodeCount} 类告警码");
        sb.AppendLine($"- **最高等级**：{SeverityLabel(highestSeverity)}");
        if (stations.Count > 0)
        {
            sb.AppendLine($"- **主要来源工位**：{string.Join("、", stations.Select(s => $"{s.Station}({s.TotalOccurrences}次)"))}");
        }

        sb.AppendLine();
        sb.AppendLine("#### 高频告警明细（Top 5）");
        foreach (var item in codes.Take(MaxListedGroups))
        {
            sb.AppendLine($"- **{item.Code}** [{item.MaxSeverity}]：{item.TotalOccurrences} 次（{item.AlarmCount} 条），来源 `{string.Join(", ", item.Sources)}` — {item.LatestMessage}");
        }

        if (codes.Count > MaxListedGroups)
        {
            sb.AppendLine($"- *其余 {codes.Count - MaxListedGroups} 类低频告警已折叠防刷屏*");
        }

        sb.AppendLine();
        sb.AppendLine("#### 建议处置动作");
        foreach (var action in keyActions)
        {
            sb.AppendLine($"- {action}");
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildPlainTextMessage(
        string title,
        int windowMinutes,
        bool activeOnly,
        int rawCount,
        int uniqueCodeCount,
        int totalOccurrences,
        AlarmSeverity highestSeverity,
        string channel,
        IReadOnlyList<AggregatedAlarmCode> codes,
        IReadOnlyList<StationSummary> stations,
        IReadOnlyList<string> keyActions)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title);

        if (rawCount == 0)
        {
            sb.AppendLine($"时间窗：近 {windowMinutes} 分钟（{(activeOnly ? "仅活动" : "全部")}）");
            sb.AppendLine("状态：无新增告警，无需重复推送。");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine($"时间窗：近 {windowMinutes} 分钟 | 聚合：{rawCount} 条({totalOccurrences} 次) -> {uniqueCodeCount} 类 | 最高等级：{SeverityLabel(highestSeverity)}");
        if (stations.Count > 0)
        {
            sb.AppendLine($"来源工位：{string.Join("、", stations.Select(s => $"{s.Station}({s.TotalOccurrences}次)"))}");
        }

        sb.AppendLine("高频告警：");
        var index = 1;
        foreach (var item in codes.Take(MaxListedGroups))
        {
            sb.AppendLine($"{index++}. [{item.MaxSeverity}] {item.Code} x{item.TotalOccurrences} ({string.Join(",", item.Sources)}) - {item.LatestMessage}");
        }

        if (codes.Count > MaxListedGroups)
        {
            sb.AppendLine($"...其余 {codes.Count - MaxListedGroups} 类已折叠防刷屏");
        }

        sb.AppendLine("处置建议：");
        foreach (var action in keyActions)
        {
            sb.AppendLine($"- {action}");
        }

        var text = sb.ToString().TrimEnd();
        return channel == "wecom" ? TruncateUtf8(text, WeComTextLimitBytes) : text;
    }

    private static string TruncateUtf8(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        const string suffix = "\n...(内容过长已截断)";
        var budget = Math.Max(64, maxBytes - Encoding.UTF8.GetByteCount(suffix));
        var sb = new StringBuilder();
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (used + runeBytes > budget) break;
            sb.Append(rune.ToString());
            used += runeBytes;
        }
        sb.Append(suffix);
        return sb.ToString();
    }

    private sealed record AggregatedAlarmCode(
        string Code,
        AlarmSeverity MaxSeverity,
        int AlarmCount,
        int TotalOccurrences,
        int ActiveCount,
        int UnacknowledgedCount,
        IReadOnlyList<string> Sources,
        string LatestMessage,
        DateTimeOffset LastRaisedAt);

    private sealed record StationSummary(
        string Station,
        int AlarmCount,
        int TotalOccurrences,
        AlarmSeverity MaxSeverity);
}
