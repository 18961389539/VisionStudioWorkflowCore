using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Storage.EfCore;
using VisionStudio.Api.Storage.EfCore.Entities;

namespace VisionStudio.Api.AI;

public sealed record DefectReviewPrioritizeRequest(
    string? DatasetName = null,
    int Limit = 50,
    bool UseAiNarrative = false);

public sealed record DefectReviewPriorityItem(
    string ReviewId,
    string SampleRef,
    string? ImagePath,
    string? DatasetName,
    double Confidence,
    string PredictedLabel,
    double PriorityScore,
    string PriorityReason,
    DateTimeOffset CreatedAt);

public sealed record DefectReviewClusterSummary(
    string DatasetName,
    string PredictedLabel,
    int PendingCount,
    int BorderlineCount,
    double AverageConfidence,
    double MaxPriorityScore);

public sealed record DefectReviewPrioritizeResponse(
    string EvaluationId,
    int TotalPendingCount,
    IReadOnlyList<DefectReviewPriorityItem> Items,
    IReadOnlyList<DefectReviewClusterSummary> Clusters,
    string ClusterSummary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

public sealed record ModelShadowEvaluateRequest(
    string PrimaryModelId,
    string ShadowModelId,
    int MaxSamples = 500,
    bool UseAiNarrative = false);

public sealed record ModelShadowEvaluateResponse(
    string EvaluationId,
    string PrimaryModelId,
    string ShadowModelId,
    string? PrimaryModelName,
    string? PrimaryModelVersion,
    string? ShadowModelName,
    string? ShadowModelVersion,
    bool ShadowIsTampered,
    int SampleCount,
    int AgreedCount,
    int DisagreedCount,
    double AgreementRate,
    double MeanConfidenceDelta,
    double MeanAbsoluteConfidenceDelta,
    double PrimaryMeanLatencyMs,
    double ShadowMeanLatencyMs,
    double MeanLatencyDeltaMs,
    double PrimaryP95LatencyMs,
    double ShadowP95LatencyMs,
    double P95LatencyDeltaMs,
    string RiskLevel,
    string RecommendedAction,
    IReadOnlyList<string> RiskReasons,
    string Report,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

public sealed record ModelGroundTruthSample(
    string SampleId,
    string GroundTruthLabel,
    string BaselinePrediction,
    string CandidatePrediction,
    double? BaselineLatencyMs = null,
    double? CandidateLatencyMs = null);

public sealed record ModelEvaluationMetrics(
    int SampleCount,
    int TruePositives,
    int TrueNegatives,
    int FalsePositives,
    int FalseNegatives,
    double Accuracy,
    double Precision,
    double Recall,
    double F1Score,
    double FalseNegativeRate,
    double FalsePositiveRate,
    double MeanLatencyMs);

public sealed record ModelGroundTruthEvaluateRequest(
    string BaselineModelId,
    string CandidateModelId,
    IReadOnlyList<ModelGroundTruthSample> Samples);

public sealed record ModelGroundTruthEvaluateResponse(
    string EvaluationId,
    string BaselineModelId,
    string CandidateModelId,
    ModelEvaluationMetrics BaselineMetrics,
    ModelEvaluationMetrics CandidateMetrics,
    double AccuracyDelta,
    double F1Delta,
    double FalseNegativeRateDelta,
    double FalsePositiveRateDelta,
    bool RecommendPromote,
    string DecisionReason,
    IReadOnlyList<string> NewFalseNegativeSampleIds,
    IReadOnlyList<string> ResolvedFalseNegativeSampleIds,
    DateTimeOffset CreatedAt);

/// <summary>
/// 缺陷与模型治理只读 AI 评估服务：
/// - 缺陷复核优先级排序（边界不确定性 + 类别不平衡 + 同数据集高频疑似误判聚类）；
/// - ONNX 影子模型上线风险评估（只读统计，绝不自动激活模型）；
/// - 全程离线规则可用，可选接入 NarrativeClient 润色自然语言报告，所有调用完整写入 AiInvocationAuditStore。
/// </summary>
public sealed class GovernanceAiService(
    IVisionStudioDbFactory dbFactory,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string DefectSystemPrompt =
        "你是工业机器视觉缺陷治理只读分析助手。请基于提供的待复核样本优先级统计与聚类摘要，"
        + "用简体中文总结复核重点与疑似误判分布，禁止编造未提供的样本数据。";

    private const string ShadowSystemPrompt =
        "你是工业机器视觉模型治理只读评估助手。请基于主/影子模型对比统计与风险等级，"
        + "用简体中文给出上线风险评估结论，严禁绕过人工审批自动激活模型。";

    public async Task<DefectReviewPrioritizeResponse> PrioritizeDefectReviewsAsync(
        DefectReviewPrioritizeRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var evaluationId = $"gov-def-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-gov-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var limit = Math.Clamp(request.Limit, 1, 500);
        var datasetFilter = string.IsNullOrWhiteSpace(request.DatasetName) ? null : request.DatasetName.Trim();
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var query = db.DefectReviewItems.AsNoTracking()
            .Where(x => x.ReviewStatus == "Pending");
        if (datasetFilter is not null)
            query = query.Where(x => x.DatasetName == datasetFilter);

        var pendingItems = await query.ToListAsync(ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "DefectReviewItems.QueryPending",
            $"dataset={datasetFilter ?? "*"}, limit={limit}",
            "Success",
            sw.ElapsedMilliseconds,
            $"pendingCount={pendingItems.Count}"));

        var totalPending = pendingItems.Count;
        var labelCounts = pendingItems
            .GroupBy(x => NormalizeLabel(x.PredictedLabel), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var distinctLabels = labelCounts.Count;

        var clusterGroups = pendingItems
            .GroupBy(x => (Dataset: NormalizeDataset(x.DatasetName), Label: NormalizeLabel(x.PredictedLabel)))
            .Select(g => new
            {
                g.Key.Dataset,
                g.Key.Label,
                Items = g.ToList(),
                Count = g.Count(),
                BorderlineCount = g.Count(i => IsBorderline(i.Confidence))
            })
            .ToList();

        var maxClusterSuspected = clusterGroups.Count > 0
            ? clusterGroups.Max(c => c.BorderlineCount > 0 ? c.BorderlineCount : (c.Count > 1 ? c.Count : 0))
            : 0;
        var clusterLookup = clusterGroups.ToDictionary(c => (c.Dataset, c.Label));

        var scoredItems = new List<DefectReviewPriorityItem>(pendingItems.Count);
        foreach (var item in pendingItems)
        {
            var datasetKey = NormalizeDataset(item.DatasetName);
            var labelKey = NormalizeLabel(item.PredictedLabel);
            var conf = Math.Clamp(item.Confidence, 0.0, 1.0);
            var distFromHalf = Math.Abs(conf - 0.5);

            // 1. 置信度边界不确定性（0.35~0.65 区间最高，最高 50 分）
            double boundaryScore;
            if (IsBorderline(conf))
            {
                boundaryScore = 50.0 * (1.0 - (distFromHalf / 0.15) * 0.4);
            }
            else
            {
                boundaryScore = Math.Max(0.0, 30.0 * (1.0 - (distFromHalf - 0.15) / 0.35));
            }

            // 2. 预测类别不平衡（少数类更高，最高 25 分）
            double imbalanceScore = 0.0;
            var labelCount = labelCounts.GetValueOrDefault(labelKey, totalPending);
            var labelRatio = totalPending > 0 ? (double)labelCount / totalPending : 1.0;
            if (distinctLabels > 1 && totalPending > 0)
                imbalanceScore = 25.0 * (1.0 - labelRatio);

            // 3. 同数据集高频疑似误判聚类（最高 25 分）
            double clusterScore = 0.0;
            var cluster = clusterLookup[(datasetKey, labelKey)];
            var clusterSuspected = cluster.BorderlineCount > 0
                ? cluster.BorderlineCount
                : (cluster.Count > 1 ? cluster.Count : 0);
            if (maxClusterSuspected > 0 && clusterSuspected > 0 && cluster.Count >= 2)
                clusterScore = 25.0 * ((double)clusterSuspected / maxClusterSuspected);

            var totalScore = Math.Round(Math.Clamp(boundaryScore + imbalanceScore + clusterScore, 0.0, 100.0), 2);
            var reasons = new List<string>(3);
            if (IsBorderline(conf))
                reasons.Add($"置信度处于不确定边界({conf:0.00})");
            else
                reasons.Add($"置信度({conf:0.00})");

            if (distinctLabels > 1 && labelRatio <= 0.35)
                reasons.Add($"稀有预测类别({labelKey}, 占比{labelRatio:P0})");

            if (cluster.Count >= 2 && clusterScore > 0)
                reasons.Add($"同数据集高频聚类({datasetKey}/{labelKey}, 待复核{cluster.Count}条)");

            scoredItems.Add(new DefectReviewPriorityItem(
                ReviewId: item.Id,
                SampleRef: item.SampleRef,
                ImagePath: item.ImagePath,
                DatasetName: item.DatasetName,
                Confidence: item.Confidence,
                PredictedLabel: labelKey,
                PriorityScore: totalScore,
                PriorityReason: string.Join("；", reasons),
                CreatedAt: item.CreatedAt));
        }

        var orderedItems = scoredItems
            .OrderByDescending(x => x.PriorityScore)
            .ThenBy(x => Math.Abs(Math.Clamp(x.Confidence, 0.0, 1.0) - 0.5))
            .ThenByDescending(x => x.CreatedAt)
            .Take(limit)
            .ToArray();

        var clusters = scoredItems
            .GroupBy(x => (Dataset: NormalizeDataset(x.DatasetName), Label: x.PredictedLabel))
            .Select(g => new DefectReviewClusterSummary(
                DatasetName: g.Key.Dataset,
                PredictedLabel: g.Key.Label,
                PendingCount: g.Count(),
                BorderlineCount: g.Count(i => IsBorderline(i.Confidence)),
                AverageConfidence: Math.Round(g.Average(i => i.Confidence), 4),
                MaxPriorityScore: g.Max(i => i.PriorityScore)))
            .OrderByDescending(c => c.PendingCount)
            .ThenByDescending(c => c.MaxPriorityScore)
            .ToArray();

        var clusterSummary = BuildClusterSummary(totalPending, clusters);
        var localNarrative = BuildDefectNarrative(totalPending, orderedItems, clusters, clusterSummary);

        var providerId = "local-rules";
        var modelVersion = "governance-defect-v1";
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
                    totalPending,
                    clusterSummary,
                    topItems = orderedItems.Take(10),
                    clusters = clusters.Take(10)
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "defect-review-prioritize",
                    SystemPrompt: DefectSystemPrompt,
                    UserPrompt: $"请根据以下待复核缺陷样本优先级与聚类统计生成简洁复核建议：\n{payload}",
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

        var userPromptSummary = $"dataset={datasetFilter ?? "*"}, limit={limit}, pending={totalPending}";
        var resultSummary = $"已对 {totalPending} 条待复核样本完成优先级排序，输出前 {orderedItems.Length} 条与 {clusters.Length} 个聚类。";

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "defect-review-prioritize",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: DefectSystemPrompt,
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

        return new DefectReviewPrioritizeResponse(
            EvaluationId: evaluationId,
            TotalPendingCount: totalPending,
            Items: orderedItems,
            Clusters: clusters,
            ClusterSummary: clusterSummary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    public async Task<ModelShadowEvaluateResponse> EvaluateModelShadowAsync(
        ModelShadowEvaluateRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.PrimaryModelId))
            throw new ApiValidationException("primaryModelId is required.");
        if (string.IsNullOrWhiteSpace(request.ShadowModelId))
            throw new ApiValidationException("shadowModelId is required.");

        var primaryId = request.PrimaryModelId.Trim();
        var shadowId = request.ShadowModelId.Trim();
        var maxSamples = Math.Clamp(request.MaxSamples, 1, 5000);
        var evaluationId = $"gov-mdl-{Guid.NewGuid():N}"[..20];
        var traceId = $"ai-gov-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        var primaryModel = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == primaryId || x.PackageId == primaryId, ct)
            .ConfigureAwait(false);
        var shadowModel = await db.OnnxModelVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == shadowId || x.PackageId == shadowId, ct)
            .ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "OnnxModelVersions.LookupPair",
            $"primary={primaryId}, shadow={shadowId}",
            "Success",
            sw.ElapsedMilliseconds,
            $"primaryFound={primaryModel is not null}, shadowFound={shadowModel is not null}, shadowTampered={shadowModel?.IsTampered == true}"));

        sw.Restart();
        var comparisons = await db.OnnxShadowComparisons.AsNoTracking()
            .Where(x => x.PrimaryModelId == primaryId && x.ShadowModelId == shadowId)
            .OrderByDescending(x => x.CreatedAt)
            .Take(maxSamples)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "OnnxShadowComparisons.Query",
            $"primary={primaryId}, shadow={shadowId}, maxSamples={maxSamples}",
            "Success",
            sw.ElapsedMilliseconds,
            $"samples={comparisons.Count}"));

        var sampleCount = comparisons.Count;
        var agreedCount = comparisons.Count(x => x.Agreed);
        var disagreedCount = sampleCount - agreedCount;
        var agreementRate = sampleCount > 0 ? Math.Round((double)agreedCount / sampleCount, 4) : 0.0;
        var meanConfDelta = sampleCount > 0 ? Math.Round(comparisons.Average(x => x.ShadowConfidence - x.PrimaryConfidence), 4) : 0.0;
        var meanAbsConfDelta = sampleCount > 0 ? Math.Round(comparisons.Average(x => Math.Abs(x.ShadowConfidence - x.PrimaryConfidence)), 4) : 0.0;

        var primaryMeanLat = sampleCount > 0 ? Math.Round(comparisons.Average(x => x.PrimaryLatencyMs), 2) : 0.0;
        var shadowMeanLat = sampleCount > 0 ? Math.Round(comparisons.Average(x => x.ShadowLatencyMs), 2) : 0.0;
        var meanLatDelta = Math.Round(shadowMeanLat - primaryMeanLat, 2);

        var primaryP95Lat = Math.Round(ComputeP95(comparisons.Select(x => x.PrimaryLatencyMs)), 2);
        var shadowP95Lat = Math.Round(ComputeP95(comparisons.Select(x => x.ShadowLatencyMs)), 2);
        var p95LatDelta = Math.Round(shadowP95Lat - primaryP95Lat, 2);

        var shadowIsTampered = shadowModel?.IsTampered == true;
        var riskReasons = new List<string>();
        string riskLevel;
        string recommendedAction;

        if (shadowIsTampered)
        {
            riskReasons.Add("影子模型 SHA256 完整性校验失败（已标记为篡改），禁止上线。");
        }
        if (sampleCount == 0)
        {
            riskReasons.Add("尚无主/影子模型对比样本，无法验证线上一致性。");
        }
        else
        {
            if (agreementRate < 0.85)
                riskReasons.Add($"预测一致率过低（{agreementRate:P1} < 85.0%）。");
            else if (agreementRate < 0.95)
                riskReasons.Add($"预测一致率未达到灰度放量标准（{agreementRate:P1} < 95.0%）。");

            if (p95LatDelta > 30.0)
                riskReasons.Add($"P95 延迟恶化显著（+{p95LatDelta:0.0}ms > 30.0ms）。");
            else if (p95LatDelta > 10.0)
                riskReasons.Add($"P95 延迟有所上升（+{p95LatDelta:0.0}ms > 10.0ms）。");

            if (meanAbsConfDelta > 0.25)
                riskReasons.Add($"平均绝对置信度偏移过大（{meanAbsConfDelta:0.000} > 0.250）。");
            else if (meanAbsConfDelta > 0.10)
                riskReasons.Add($"存在中等置信度偏移（{meanAbsConfDelta:0.000} > 0.100）。");

            if (sampleCount < 20)
                riskReasons.Add($"影子对比样本量不足（{sampleCount} < 20），建议继续采集样本。");
        }

        if (shadowIsTampered || (sampleCount > 0 && (agreementRate < 0.85 || p95LatDelta > 30.0 || meanAbsConfDelta > 0.25)))
        {
            riskLevel = "High";
            recommendedAction = "Reject";
        }
        else if (sampleCount < 20 || agreementRate < 0.95 || p95LatDelta > 10.0 || meanAbsConfDelta > 0.10)
        {
            riskLevel = "Medium";
            recommendedAction = "HoldAndCollectSamples";
        }
        else
        {
            riskLevel = "Low";
            recommendedAction = "PromoteCanary";
            riskReasons.Add($"一致率 {agreementRate:P1}、P95 延迟变化 {p95LatDelta:+0.0;-0.0;0.0}ms、置信度偏移 {meanAbsConfDelta:0.000} 均满足灰度发布条件。");
        }

        var localReport = BuildShadowReport(
            primaryId, shadowId, primaryModel, shadowModel,
            sampleCount, agreedCount, disagreedCount, agreementRate,
            meanConfDelta, meanAbsConfDelta,
            primaryMeanLat, shadowMeanLat, meanLatDelta,
            primaryP95Lat, shadowP95Lat, p95LatDelta,
            riskLevel, recommendedAction, riskReasons);

        var providerId = "local-rules";
        var modelVersion = "governance-shadow-v1";
        var aiUsed = false;
        var finalReport = localReport;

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
                    primaryId,
                    shadowId,
                    shadowIsTampered,
                    sampleCount,
                    agreementRate,
                    meanConfDelta,
                    meanAbsConfDelta,
                    meanLatDelta,
                    p95LatDelta,
                    riskLevel,
                    recommendedAction,
                    riskReasons
                }, JsonOptions);

                var completion = await client.CompleteAsync(new AiCompletionRequest(
                    Purpose: "model-shadow-evaluate",
                    SystemPrompt: ShadowSystemPrompt,
                    UserPrompt: $"请根据以下影子模型对比统计生成上线风险评估报告（只读建议，不得自动激活模型）：\n{payload}",
                    ContainsCustomerImage: false,
                    MaxOutputChars: 2500), ct).ConfigureAwait(false);

                providerId = client.Descriptor.Id;
                modelVersion = client.Descriptor.Model;
                if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                {
                    finalReport = completion.Text.Trim();
                    aiUsed = true;
                }
            }
        }

        var userPromptSummary = $"primary={primaryId}, shadow={shadowId}, maxSamples={maxSamples}";
        var resultSummary = $"影子评估完成：样本 {sampleCount} 条，一致率 {agreementRate:P1}，风险等级 {riskLevel}，建议动作 {recommendedAction}（只读未激活）。";

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "model-shadow-evaluate",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: ShadowSystemPrompt,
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

        return new ModelShadowEvaluateResponse(
            EvaluationId: evaluationId,
            PrimaryModelId: primaryId,
            ShadowModelId: shadowId,
            PrimaryModelName: primaryModel?.ModelName,
            PrimaryModelVersion: primaryModel?.Version,
            ShadowModelName: shadowModel?.ModelName,
            ShadowModelVersion: shadowModel?.Version,
            ShadowIsTampered: shadowIsTampered,
            SampleCount: sampleCount,
            AgreedCount: agreedCount,
            DisagreedCount: disagreedCount,
            AgreementRate: agreementRate,
            MeanConfidenceDelta: meanConfDelta,
            MeanAbsoluteConfidenceDelta: meanAbsConfDelta,
            PrimaryMeanLatencyMs: primaryMeanLat,
            ShadowMeanLatencyMs: shadowMeanLat,
            MeanLatencyDeltaMs: meanLatDelta,
            PrimaryP95LatencyMs: primaryP95Lat,
            ShadowP95LatencyMs: shadowP95Lat,
            P95LatencyDeltaMs: p95LatDelta,
            RiskLevel: riskLevel,
            RecommendedAction: recommendedAction,
            RiskReasons: riskReasons,
            Report: finalReport,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    public async Task<ModelGroundTruthEvaluateResponse> EvaluateModelsAgainstGroundTruthAsync(
        ModelGroundTruthEvaluateRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.BaselineModelId) || string.IsNullOrWhiteSpace(request.CandidateModelId))
            throw new ApiValidationException("BaselineModelId 与 CandidateModelId 不能为空。");
        if (request.Samples is not { Count: > 0 })
            throw new ApiValidationException("请至少提供一条带实际缺陷真值的样本记录。");

        static bool IsDefect(string? label)
        {
            var normalized = (label ?? string.Empty).Trim().ToUpperInvariant();
            return normalized is not ("OK" or "PASS" or "GOOD" or "NORMAL" or "NONE");
        }

        static ModelEvaluationMetrics ComputeMetrics(IReadOnlyList<ModelGroundTruthSample> samples, bool useCandidate)
        {
            int tp = 0, tn = 0, fp = 0, fn = 0;
            var latencies = new List<double>();
            foreach (var s in samples)
            {
                var truthNg = IsDefect(s.GroundTruthLabel);
                var predNg = IsDefect(useCandidate ? s.CandidatePrediction : s.BaselinePrediction);
                if (truthNg && predNg) tp++;
                else if (!truthNg && !predNg) tn++;
                else if (!truthNg && predNg) fp++;
                else fn++;

                var lat = useCandidate ? s.CandidateLatencyMs : s.BaselineLatencyMs;
                if (lat is { } v && double.IsFinite(v)) latencies.Add(v);
            }
            var total = samples.Count;
            var acc = total > 0 ? Math.Round((double)(tp + tn) / total, 4) : 0;
            var prec = tp + fp > 0 ? Math.Round((double)tp / (tp + fp), 4) : 1.0;
            var rec = tp + fn > 0 ? Math.Round((double)tp / (tp + fn), 4) : 1.0;
            var f1 = prec + rec > 0 ? Math.Round(2 * prec * rec / (prec + rec), 4) : 0;
            var fnr = tp + fn > 0 ? Math.Round((double)fn / (tp + fn), 4) : 0;
            var fpr = tn + fp > 0 ? Math.Round((double)fp / (tn + fp), 4) : 0;
            var meanLat = latencies.Count > 0 ? Math.Round(latencies.Average(), 2) : 0;
            return new ModelEvaluationMetrics(total, tp, tn, fp, fn, acc, prec, rec, f1, fnr, fpr, meanLat);
        }

        var baseline = ComputeMetrics(request.Samples, useCandidate: false);
        var candidate = ComputeMetrics(request.Samples, useCandidate: true);

        var newFns = new List<string>();
        var resolvedFns = new List<string>();
        foreach (var s in request.Samples)
        {
            if (!IsDefect(s.GroundTruthLabel)) continue;
            var baseOk = !IsDefect(s.BaselinePrediction);
            var candOk = !IsDefect(s.CandidatePrediction);
            if (!baseOk && candOk) newFns.Add(s.SampleId);
            else if (baseOk && !candOk) resolvedFns.Add(s.SampleId);
        }

        var accDelta = Math.Round(candidate.Accuracy - baseline.Accuracy, 4);
        var f1Delta = Math.Round(candidate.F1Score - baseline.F1Score, 4);
        var fnrDelta = Math.Round(candidate.FalseNegativeRate - baseline.FalseNegativeRate, 4);
        var fprDelta = Math.Round(candidate.FalsePositiveRate - baseline.FalsePositiveRate, 4);

        var recommendPromote = newFns.Count == 0
            && candidate.FalseNegativeRate <= baseline.FalseNegativeRate + 1e-9
            && (candidate.F1Score > baseline.F1Score || (Math.Abs(f1Delta) < 1e-9 && candidate.Accuracy >= baseline.Accuracy));
        var decisionReason = newFns.Count > 0
            ? $"新模型在缺陷样本 [{string.Join(", ", newFns)}] 上引入了新增漏检，建议拒绝晋升。"
            : recommendPromote
                ? $"新模型零新增漏检，F1 变化 {f1Delta:+0.000;-0.000;0.000}、准确率变化 {accDelta:+0.0%;-0.0%;0.0%}，建议进入人工审批晋升。"
                : $"新模型未超越旧模型（F1 变化 {f1Delta:+0.000;-0.000;0.000}，漏检率变化 {fnrDelta:+0.0%;-0.0%;0.0%}），建议继续优化或保留旧模型。";

        var evalId = $"gov-gt-{Guid.NewGuid():N}"[..20];
        var now = DateTimeOffset.UtcNow;
        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: $"ai-gov-{Guid.NewGuid():N}"[..22],
            Purpose: "model-ground-truth-evaluate",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: ShadowSystemPrompt,
            UserPrompt: $"baseline={request.BaselineModelId}, candidate={request.CandidateModelId}, samples={request.Samples.Count}",
            ProviderId: "local-rules",
            ModelVersion: "deterministic-rules-v1",
            IsLocalProvider: true,
            ToolCalls: [new AiToolCallRecord("GroundTruthModelEvaluator", $"samples={request.Samples.Count}", "Success", 0, decisionReason)],
            FinalStatus: "Completed",
            FinalResultSummary: decisionReason,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new ModelGroundTruthEvaluateResponse(
            EvaluationId: evalId,
            BaselineModelId: request.BaselineModelId.Trim(),
            CandidateModelId: request.CandidateModelId.Trim(),
            BaselineMetrics: baseline,
            CandidateMetrics: candidate,
            AccuracyDelta: accDelta,
            F1Delta: f1Delta,
            FalseNegativeRateDelta: fnrDelta,
            FalsePositiveRateDelta: fprDelta,
            RecommendPromote: recommendPromote,
            DecisionReason: decisionReason,
            NewFalseNegativeSampleIds: newFns,
            ResolvedFalseNegativeSampleIds: resolvedFns,
            CreatedAt: now);
    }

    private static bool IsBorderline(double confidence) => confidence is >= 0.35 and <= 0.65;

    private static string NormalizeDataset(string? datasetName) =>
        string.IsNullOrWhiteSpace(datasetName) ? "(未指定数据集)" : datasetName.Trim();

    private static string NormalizeLabel(string? label) =>
        string.IsNullOrWhiteSpace(label) ? "Unknown" : label.Trim();

    private static double ComputeP95(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        if (sorted.Length == 0) return 0.0;
        var index = Math.Clamp((int)Math.Ceiling(0.95 * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }

    private static string BuildClusterSummary(int totalPending, IReadOnlyList<DefectReviewClusterSummary> clusters)
    {
        if (totalPending == 0)
            return "当前无待复核（Pending）缺陷样本。";

        var top = clusters.Take(3)
            .Select(c => $"{c.DatasetName}/{c.PredictedLabel}: {c.PendingCount}条（边界样本{c.BorderlineCount}条，最高分{c.MaxPriorityScore:0.0}）");
        return $"共 {totalPending} 条待复核样本，分布于 {clusters.Count} 个数据集-类别聚类；高频聚类：{string.Join("；", top)}。";
    }

    private static string BuildDefectNarrative(
        int totalPending,
        IReadOnlyList<DefectReviewPriorityItem> items,
        IReadOnlyList<DefectReviewClusterSummary> clusters,
        string clusterSummary)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## 缺陷复核优先级评估");
        sb.AppendLine();
        sb.AppendLine(clusterSummary);
        if (items.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### 优先复核样本（Top 5）");
            foreach (var item in items.Take(5))
            {
                sb.AppendLine($"- **{item.SampleRef}** [{item.PredictedLabel}] 优先分 `{item.PriorityScore:0.0}` — {item.PriorityReason}");
            }
        }
        if (clusters.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### 聚类摘要");
            foreach (var c in clusters.Take(5))
            {
                sb.AppendLine($"- `{c.DatasetName}` / `{c.PredictedLabel}`：待复核 {c.PendingCount} 条，边界不确定 {c.BorderlineCount} 条，平均置信度 {c.AverageConfidence:0.00}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildShadowReport(
        string primaryId,
        string shadowId,
        OnnxModelVersionEntity? primaryModel,
        OnnxModelVersionEntity? shadowModel,
        int sampleCount,
        int agreedCount,
        int disagreedCount,
        double agreementRate,
        double meanConfDelta,
        double meanAbsConfDelta,
        double primaryMeanLat,
        double shadowMeanLat,
        double meanLatDelta,
        double primaryP95Lat,
        double shadowP95Lat,
        double p95LatDelta,
        string riskLevel,
        string recommendedAction,
        IReadOnlyList<string> riskReasons)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## ONNX 影子模型上线风险评估（只读）");
        sb.AppendLine();
        sb.AppendLine($"- **主模型**：`{primaryId}` ({primaryModel?.ModelName ?? "未登记"} {primaryModel?.Version ?? "-"})");
        sb.AppendLine($"- **影子模型**：`{shadowId}` ({shadowModel?.ModelName ?? "未登记"} {shadowModel?.Version ?? "-"})");
        sb.AppendLine($"- **风险等级**：`{riskLevel}` ｜ **建议动作**：`{recommendedAction}`（系统未自动激活任何模型）");
        sb.AppendLine();
        sb.AppendLine("### 对比指标统计");
        sb.AppendLine($"- 样本总数：{sampleCount}（一致 {agreedCount}，不一致 {disagreedCount}，一致率 {agreementRate:P1}）");
        sb.AppendLine($"- 置信度平均偏移（Shadow - Primary）：{meanConfDelta:+0.000;-0.000;0.000}（平均绝对偏移 {meanAbsConfDelta:0.000}）");
        sb.AppendLine($"- 平均延迟：{primaryMeanLat:0.0}ms → {shadowMeanLat:0.0}ms（变化 {meanLatDelta:+0.0;-0.0;0.0}ms）");
        sb.AppendLine($"- P95 延迟：{primaryP95Lat:0.0}ms → {shadowP95Lat:0.0}ms（变化 {p95LatDelta:+0.0;-0.0;0.0}ms）");
        sb.AppendLine();
        sb.AppendLine("### 风险判定依据");
        foreach (var reason in riskReasons)
            sb.AppendLine($"- {reason}");
        return sb.ToString().TrimEnd();
    }
}
