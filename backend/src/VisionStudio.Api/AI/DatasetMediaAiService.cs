using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Media;

namespace VisionStudio.Api.AI;

public sealed record DatasetHealthCheckRequest(
    string? Collection = null,
    int MaxItems = 1000,
    bool UseAiNarrative = true);

public sealed record DatasetHealthFinding(
    string Severity,
    string Category,
    string Title,
    string Detail,
    string RecommendedAction);

public sealed record DatasetHealthCheckResponse(
    string CheckId,
    string? Collection,
    string OverallHealth,
    int HealthScore,
    int TotalItems,
    int SampledItems,
    IReadOnlyDictionary<string, int> LabelDistribution,
    int MissingOrCorruptCount,
    int DuplicateCount,
    double DuplicateRate,
    int AbnormalResolutionCount,
    double AbnormalResolutionRate,
    IReadOnlyList<DatasetHealthFinding> Findings,
    IReadOnlyList<string> Recommendations,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 媒体库与数据集质量体检只读 AI 服务：
/// - 只读查询 MediaLibraryService 样本列表与完整性审计结果；
/// - 分析样本总数、标签分布均衡度（如 OK/NG 失衡、Unlabeled 占比过高）、缺失/损坏路径、SHA256 重复率与异常分辨率占比；
/// - 输出 0~100 健康评分、结构化发现列表与补采/清洗建议，并将调用轨迹写入 AiInvocationAuditStore。
/// </summary>
public sealed class DatasetMediaAiService(
    MediaLibraryService mediaLibrary,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉数据集与媒体库质量体检只读顾问。请仅根据提供的样本分布、完整性检查、"
        + "SHA256 重复率、异常分辨率占比与健康评分，用简体中文给出清晰的数据清洗与补采建议。"
        + "禁止编造未观测到的样本或路径，禁止声称已删除或修改任何媒体文件。";

    public async Task<DatasetHealthCheckResponse> CheckHealthAsync(
        DatasetHealthCheckRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        var req = request ?? new DatasetHealthCheckRequest();
        var collection = string.IsNullOrWhiteSpace(req.Collection) ? null : req.Collection.Trim();
        var maxItems = Math.Clamp(req.MaxItems, 1, 1000);

        var checkId = $"dataset-health-{Guid.NewGuid():N}"[..24];
        var traceId = $"ai-dataset-{Guid.NewGuid():N}"[..24];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var page = mediaLibrary.ListItems(collection, label: null, skip: 0, take: maxItems);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "MediaLibraryService.ListItems",
            $"collection={collection ?? "*"}, maxItems={maxItems}",
            "Success",
            sw.ElapsedMilliseconds,
            $"total={page.Total}, sampled={page.Items.Count}"));

        sw.Restart();
        var integrity = await mediaLibrary.AuditIntegrityAsync(ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "MediaLibraryService.AuditIntegrityAsync",
            $"collection={collection ?? "*"}",
            "Success",
            sw.ElapsedMilliseconds,
            $"files={integrity.FileCount}, duplicateGroups={integrity.DuplicateGroups}, issues={integrity.Issues.Count}"));

        var sampledItems = page.Items;
        var totalItems = page.Total;

        var labelDistribution = sampledItems
            .GroupBy(x => string.IsNullOrWhiteSpace(x.Label) ? "Unlabeled" : x.Label, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var scopedIssues = collection is null
            ? integrity.Issues
            : integrity.Issues
                .Where(i => i.Path.StartsWith($"{collection}/", StringComparison.OrdinalIgnoreCase))
                .ToArray();

        var missingOrCorruptIssues = scopedIssues
            .Where(i => i.Kind is "missing-file" or "undecodable" or "content-changed")
            .ToArray();
        var missingOrCorruptCount = missingOrCorruptIssues.Length;

        var integrityDuplicates = scopedIssues.Count(i => i.Kind == "duplicate-content");
        var sampledHashDuplicates = sampledItems
            .Where(i => !string.IsNullOrWhiteSpace(i.Sha256))
            .GroupBy(i => i.Sha256!, StringComparer.OrdinalIgnoreCase)
            .Sum(g => Math.Max(0, g.Count() - 1));
        var duplicateCount = Math.Max(integrityDuplicates, sampledHashDuplicates);
        var denominator = Math.Max(1, sampledItems.Count > 0 ? sampledItems.Count : integrity.FileCount);
        var duplicateRate = sampledItems.Count == 0 && integrity.FileCount == 0
            ? 0.0
            : Math.Clamp((double)duplicateCount / denominator, 0.0, 1.0);

        var resolvedDimensions = new List<(int Width, int Height)>(sampledItems.Count);
        foreach (var item in sampledItems)
        {
            if (item.Width is > 0 && item.Height is > 0)
            {
                resolvedDimensions.Add((item.Width.Value, item.Height.Value));
                continue;
            }

            try
            {
                var physical = mediaLibrary.ResolveItemPath(item.RelativePath);
                using var img = Cv2.ImRead(physical, ImreadModes.Unchanged);
                if (!img.Empty() && img.Width > 0 && img.Height > 0)
                    resolvedDimensions.Add((img.Width, img.Height));
            }
            catch
            {
                // 无法解码或缺失的文件已在完整性检查中计入 MissingOrCorruptCount
            }
        }

        var abnormalResolutionCount = 0;
        string? dominantResolutionLabel = null;

        if (resolvedDimensions.Count > 0)
        {
            var dominantGroup = resolvedDimensions
                .GroupBy(d => d)
                .OrderByDescending(g => g.Count())
                .First();
            dominantResolutionLabel = $"{dominantGroup.Key.Width}x{dominantGroup.Key.Height}";
            abnormalResolutionCount = resolvedDimensions.Count(d =>
                d.Width != dominantGroup.Key.Width || d.Height != dominantGroup.Key.Height);
        }

        var abnormalResolutionRate = sampledItems.Count == 0
            ? 0.0
            : Math.Clamp((double)abnormalResolutionCount / sampledItems.Count, 0.0, 1.0);

        var findings = new List<DatasetHealthFinding>();
        var scorePenalty = 0.0;

        if (totalItems == 0)
        {
            scorePenalty += 50;
            findings.Add(new DatasetHealthFinding(
                Severity: "Critical",
                Category: "SampleVolume",
                Title: collection is null ? "媒体库尚无可用样本" : $"数据集 '{collection}' 尚无可用样本",
                Detail: "当前查询到的样本总数为 0，无法支撑模型训练或回归验证。",
                RecommendedAction: "请先通过产线采图或媒体库上传接口导入标注样本（建议至少包含 OK 与 NG 样本）。"));
        }
        else
        {
            // 1. 缺失或损坏路径检查
            if (missingOrCorruptCount > 0)
            {
                var corruptRate = (double)missingOrCorruptCount / Math.Max(1, totalItems);
                scorePenalty += Math.Min(40, 15 + corruptRate * 60);
                var samplePaths = string.Join("、", missingOrCorruptIssues.Take(3).Select(i => $"{i.Path}({i.Kind})"));
                findings.Add(new DatasetHealthFinding(
                    Severity: "Critical",
                    Category: "Integrity",
                    Title: $"检测到 {missingOrCorruptCount} 个缺失或损坏样本",
                    Detail: $"完整性扫描发现缺失/无法解码/校验变化样本 {missingOrCorruptCount} 个（示例：{samplePaths}）。",
                    RecommendedAction: "对损坏或缺失路径执行样本清洗，剔除无效索引记录并从原始归档重新补采或导入。"));
            }

            // 2. SHA256 重复率检查
            if (duplicateCount > 0)
            {
                var severity = duplicateRate > 0.15 ? "Critical" : "Warning";
                scorePenalty += Math.Min(25, 5 + duplicateRate * 40);
                findings.Add(new DatasetHealthFinding(
                    Severity: severity,
                    Category: "Duplication",
                    Title: $"样本 SHA256 重复率偏高（{duplicateRate:P1}）",
                    Detail: $"共发现 {duplicateCount} 个重复内容样本（占样本基数 {denominator} 的 {duplicateRate:P1}），过高重复率会导致验证集虚高或过拟合。",
                    RecommendedAction: "按 SHA256 指纹对重复样本进行去重清洗，仅保留唯一代表样本并重新划分训练/验证集。"));
            }

            // 3. 异常分辨率占比检查
            if (abnormalResolutionCount > 0)
            {
                var severity = abnormalResolutionRate > 0.10 ? "Critical" : "Warning";
                scorePenalty += Math.Min(20, 5 + abnormalResolutionRate * 40);
                var baselineText = dominantResolutionLabel is null
                    ? "无有效主分辨率基线"
                    : $"主流分辨率为 {dominantResolutionLabel}";
                findings.Add(new DatasetHealthFinding(
                    Severity: severity,
                    Category: "Resolution",
                    Title: $"存在 {abnormalResolutionCount} 个异常分辨率样本（{abnormalResolutionRate:P1}）",
                    Detail: $"{baselineText}，共有 {abnormalResolutionCount}/{sampledItems.Count} 个样本分辨率不一致或元数据缺失。",
                    RecommendedAction: "核查相机 ROI/Binning 配置是否曾被修改，对异常分辨率图片执行统一裁剪/缩放或移出当前数据集。"));
            }

            // 4. 标签分布均衡度检查（Unlabeled 与 OK/NG 比例）
            var okCount = labelDistribution.GetValueOrDefault("OK", 0);
            var ngCount = labelDistribution.GetValueOrDefault("NG", 0);
            var unlabeledCount = labelDistribution.GetValueOrDefault("Unlabeled", 0);

            if (sampledItems.Count > 0 && unlabeledCount / (double)sampledItems.Count > 0.20)
            {
                var unlabeledRate = unlabeledCount / (double)sampledItems.Count;
                scorePenalty += Math.Min(15, unlabeledRate * 25);
                findings.Add(new DatasetHealthFinding(
                    Severity: "Warning",
                    Category: "Labeling",
                    Title: $"未标注样本（Unlabeled）占比较高（{unlabeledRate:P1}）",
                    Detail: $"采样 {sampledItems.Count} 条样本中有 {unlabeledCount} 条未标注，无法直接用于监督评估。",
                    RecommendedAction: "优先组织人工复核将 Unlabeled 样本归类为 OK/NG/Review，再纳入回归验证集。"));
            }

            if (okCount + ngCount >= 4)
            {
                if (okCount == 0 || ngCount == 0)
                {
                    scorePenalty += 20;
                    var missingLabel = okCount == 0 ? "OK" : "NG";
                    findings.Add(new DatasetHealthFinding(
                        Severity: "Critical",
                        Category: "LabelBalance",
                        Title: $"OK/NG 标签严重失衡：缺少 {missingLabel} 样本",
                        Detail: $"当前采样中 OK={okCount}，NG={ngCount}，完全缺少 {missingLabel} 类别样本。",
                        RecommendedAction: $"按产线历史留存或缺陷库补充 {missingLabel} 样本，确保误报率与漏报率均可被有效评估。"));
                }
                else
                {
                    var ratio = Math.Max(okCount, ngCount) / (double)Math.Min(okCount, ngCount);
                    if (ratio >= 5.0)
                    {
                        scorePenalty += Math.Min(18, 6 + Math.Log2(ratio) * 3);
                        var minority = okCount < ngCount ? "OK" : "NG";
                        findings.Add(new DatasetHealthFinding(
                            Severity: "Warning",
                            Category: "LabelBalance",
                            Title: $"OK/NG 样本分布失衡（比例 {ratio:F1}:1）",
                            Detail: $"当前采样中 OK={okCount}，NG={ngCount}，少数类（{minority}）占比过低，容易导致模型阈值偏移。",
                            RecommendedAction: $"针对少数类（{minority}）补充真实产线样本或从历史 Trace 中筛选典型样本入库。"));
                    }
                }
            }
        }

        var healthScore = (int)Math.Clamp(Math.Round(100.0 - scorePenalty, MidpointRounding.AwayFromZero), 0, 100);
        var orderedFindings = findings
            .OrderBy(f => SeverityRank(f.Severity))
            .ToArray();

        var overallHealth = orderedFindings.Any(f => f.Severity == "Critical") || healthScore < 60
            ? "Critical"
            : orderedFindings.Any(f => f.Severity == "Warning") || healthScore < 85
                ? "Warning"
                : "Healthy";

        var recommendations = orderedFindings
            .Select(f => f.RecommendedAction)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var summary = BuildSummary(
            collection,
            healthScore,
            overallHealth,
            totalItems,
            missingOrCorruptCount,
            duplicateRate,
            abnormalResolutionRate,
            orderedFindings.Length);

        var finalNarrative = BuildLocalNarrative(
            collection,
            healthScore,
            overallHealth,
            totalItems,
            sampledItems.Count,
            labelDistribution,
            missingOrCorruptCount,
            duplicateCount,
            duplicateRate,
            abnormalResolutionCount,
            abnormalResolutionRate,
            orderedFindings);

        var providerId = "local-rules";
        var modelVersion = "deterministic-v1";
        var aiUsed = false;

        if (req.UseAiNarrative)
        {
            try
            {
                var client = providers.NarrativeClient;
                if (client is not null)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        collection,
                        healthScore,
                        overallHealth,
                        totalItems,
                        sampledItems = sampledItems.Count,
                        labelDistribution,
                        missingOrCorruptCount,
                        duplicateCount,
                        duplicateRate,
                        abnormalResolutionCount,
                        abnormalResolutionRate,
                        findings = orderedFindings
                    }, JsonOptions);

                    var completion = await client.CompleteAsync(new AiCompletionRequest(
                        Purpose: "dataset-media-health-check",
                        SystemPrompt: SystemPrompt,
                        UserPrompt: $"请根据以下媒体库与数据集质量体检结果生成简洁补采/清洗建议：\n{payload}",
                        ContainsCustomerImage: false,
                        MaxOutputChars: 2000), ct).ConfigureAwait(false);

                    providerId = client.Descriptor.Id;
                    modelVersion = client.Descriptor.Model;
                    if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                    {
                        finalNarrative = completion.Text.Trim();
                        aiUsed = true;
                    }
                }
            }
            catch
            {
                // 在线模型不可用时静默回退至本地规则总结
            }
        }

        var userPromptSummary = $"collection={collection ?? "*"}, total={totalItems}, score={healthScore}, missingOrCorrupt={missingOrCorruptCount}, dupRate={duplicateRate:P1}, abnResRate={abnormalResolutionRate:P1}";
        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "dataset-media-health-check",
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
            FinalResultSummary: summary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new DatasetHealthCheckResponse(
            CheckId: checkId,
            Collection: collection,
            OverallHealth: overallHealth,
            HealthScore: healthScore,
            TotalItems: totalItems,
            SampledItems: sampledItems.Count,
            LabelDistribution: labelDistribution,
            MissingOrCorruptCount: missingOrCorruptCount,
            DuplicateCount: duplicateCount,
            DuplicateRate: Math.Round(duplicateRate, 4),
            AbnormalResolutionCount: abnormalResolutionCount,
            AbnormalResolutionRate: Math.Round(abnormalResolutionRate, 4),
            Findings: orderedFindings,
            Recommendations: recommendations,
            Summary: summary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private static int SeverityRank(string severity) => severity switch
    {
        "Critical" => 0,
        "Warning" => 1,
        _ => 2
    };

    private static string BuildSummary(
        string? collection,
        int healthScore,
        string overallHealth,
        int totalItems,
        int missingOrCorruptCount,
        double duplicateRate,
        double abnormalResolutionRate,
        int findingCount)
    {
        var scope = collection is null ? "全局媒体库" : $"数据集 '{collection}'";
        return $"{scope}健康评分={healthScore}/100（{overallHealth}），样本总数={totalItems}，"
            + $"缺失/损坏={missingOrCorruptCount}，重复率={duplicateRate:P1}，异常分辨率占比={abnormalResolutionRate:P1}，共识别 {findingCount} 项问题。";
    }

    private static string BuildLocalNarrative(
        string? collection,
        int healthScore,
        string overallHealth,
        int totalItems,
        int sampledItems,
        IReadOnlyDictionary<string, int> labelDistribution,
        int missingOrCorruptCount,
        int duplicateCount,
        double duplicateRate,
        int abnormalResolutionCount,
        double abnormalResolutionRate,
        IReadOnlyList<DatasetHealthFinding> findings)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[媒体库与数据集质量体检] 目标={(collection ?? "全局媒体库")}，健康评分={healthScore}/100（{overallHealth}）");
        var distText = labelDistribution.Count == 0
            ? "无"
            : string.Join(", ", labelDistribution.Select(kv => $"{kv.Key}={kv.Value}"));
        sb.AppendLine($"样本概览：总数 {totalItems}，本次分析 {sampledItems}，标签分布：[{distText}]。");
        sb.AppendLine($"质量指标：缺失/损坏={missingOrCorruptCount}，SHA256 重复={duplicateCount}（{duplicateRate:P1}），异常分辨率={abnormalResolutionCount}（{abnormalResolutionRate:P1}）。");

        if (findings.Count == 0)
        {
            sb.AppendLine("数据集完整性、标签分布、唯一性与分辨率一致性均表现良好。");
        }
        else
        {
            sb.AppendLine("发现问题与清洗/补采建议：");
            foreach (var finding in findings)
            {
                sb.AppendLine($"- [{finding.Severity}] {finding.Title}：{finding.Detail}");
                sb.AppendLine($"  建议：{finding.RecommendedAction}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
