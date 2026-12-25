using System.Diagnostics;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Optical;
using VisionStudio.Engine.Device;
using VisionStudio.Engine.Optical;

namespace VisionStudio.Api.AI;

public sealed record OpticalAiRecommendRequest(
    string SceneDescription,
    string? Material = null,
    string? ReflectionCharacteristic = null,
    double? MaxCycleTimeMs = null,
    int LightChannelCount = 2,
    bool HasMotorizedFocus = false,
    bool HasMotorizedPolarizer = false,
    bool UseAiNarrative = true);

public sealed record OpticalAiCaseReference(
    string CaseId,
    string Title,
    double SimilarityScore,
    string ResolutionSummary,
    IReadOnlyList<string> MatchedReasons);

public sealed record OpticalAiRecommendResponse(
    OpticalCandidateConfig RecommendedConfig,
    OpticalAutoTuneRequest AutoTuneRequest,
    IReadOnlyList<OpticalAiCaseReference> MatchedCases,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

public sealed record OpticalAiBottleneck(
    string Category,
    string Severity,
    string Title,
    string Detail);

public sealed record OpticalAiSessionMetricsSummary(
    int TrialIndex,
    string Stage,
    double MeanGray,
    double EffectiveGrayRange,
    double SaturationRatio,
    double GlareRatio,
    double Sharpness,
    double EdgeSnr,
    double DefectContrast,
    double CycleTimeMs,
    double CompositeScore,
    bool PassesConstraints);

public sealed record OpticalAiDiagnoseResponse(
    string SessionId,
    string SessionStatus,
    int TotalTrials,
    IReadOnlyList<OpticalAiBottleneck> Bottlenecks,
    OpticalAiSessionMetricsSummary? LatestMetrics,
    OpticalAiSessionMetricsSummary? BestMetrics,
    IReadOnlyList<string> RecommendedNextSteps,
    OpticalAutoTuneRequest? SuggestedAutoTuneRequest,
    bool HardwareCommandIssued,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 光学调优 AI 顾问服务（只读建议与诊断）：
/// - 基于场景/材质/反光/节拍与历史案例库计算初始光学参数与自动调优搜索边界；
/// - 基于 OpticalDebugSessionService 的只读试跑历史与指标诊断调优停滞与光学瓶颈；
/// - 绝不直接下发硬件参数或触发采图/运动，远端 LLM 离线时自动回退至本地规则解释；
/// - 所有调用记录脱敏结构化摘要至 AiInvocationAuditStore。
/// </summary>
public sealed class OpticalAiAdvisorService(
    OpticalDebugSessionService sessions,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore,
    AiCaseMemoryStore? caseMemory = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string RecommendSystemPrompt =
        "你是工业机器视觉光学调优顾问。请仅根据提供的结构化场景特征、节拍约束、规则参数与历史案例，"
        + "用简体中文给出简明工程解释与调试注意事项，禁止编造未观测的图像数值，禁止声称已操作硬件。";

    private const string DiagnoseSystemPrompt =
        "你是工业机器视觉光学调试诊断顾问。请仅根据提供的结构化试跑指标（亮度/对比度/饱和/高光/清晰度/节拍）与瓶颈列表，"
        + "用简体中文解释当前调优停滞或成像缺陷原因并给出人工或自动调优建议，禁止编造数值或直接下发硬件指令。";

    public async Task<OpticalAiRecommendResponse> RecommendAsync(
        OpticalAiRecommendRequest request,
        string? actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SceneDescription))
            throw new ApiValidationException("场景描述 SceneDescription 不能为空。");

        var now = DateTimeOffset.UtcNow;
        var traceId = $"ai-opt-rec-{Guid.NewGuid():N}"[..24];
        var toolCalls = new List<AiToolCallRecord>();

        var maxCycleMs = Math.Clamp(request.MaxCycleTimeMs ?? 500.0, 20.0, 10000.0);
        var channelCount = Math.Clamp(request.LightChannelCount, 1, 8);
        var profile = ClassifyOpticalProfile(request.SceneDescription, request.Material, request.ReflectionCharacteristic);

        // 1. 检索历史案例库（仅传文本特征，无图像）
        var matchedReferences = new List<OpticalAiCaseReference>();
        if (caseMemory is not null)
        {
            var sw = Stopwatch.StartNew();
            var queryText = string.Join(' ', new[]
            {
                request.SceneDescription.Trim(),
                request.Material?.Trim(),
                request.ReflectionCharacteristic?.Trim()
            }.Where(s => !string.IsNullOrWhiteSpace(s)));

            var matches = await caseMemory.SearchAsync(
                queryText,
                nodeTypes: ["optical.tuning", "image.acquire"],
                take: 3,
                ct).ConfigureAwait(false);
            sw.Stop();

            toolCalls.Add(new AiToolCallRecord(
                "AiCaseMemoryStore.SearchAsync",
                $"profile={profile.Kind}, maxCycleMs={maxCycleMs:0}",
                "Success",
                sw.ElapsedMilliseconds,
                $"matches={matches.Count}"));

            foreach (var m in matches)
            {
                matchedReferences.Add(new OpticalAiCaseReference(
                    CaseId: m.Case.CaseId,
                    Title: m.Case.Title,
                    SimilarityScore: m.SimilarityScore,
                    ResolutionSummary: m.Case.ResolutionSummary,
                    MatchedReasons: m.MatchedReasons));
            }
        }

        // 2. 基于规则计算初始光学配置与搜索边界
        var (recommendedConfig, autoTuneRequest) = BuildRecommendation(
            profile,
            maxCycleMs,
            channelCount,
            request.HasMotorizedFocus,
            request.HasMotorizedPolarizer);

        toolCalls.Add(new AiToolCallRecord(
            "OpticalRuleEngine.Recommend",
            $"profile={profile.Kind}, channels={channelCount}, maxCycleMs={maxCycleMs:0}",
            "Success",
            0,
            $"exp={recommendedConfig.ExposureUs:0}us, gain={recommendedConfig.GainDb:0.0}dB, range=[{autoTuneRequest.MinExposureUs:0},{autoTuneRequest.MaxExposureUs:0}]us"));

        var localSummary = $"已基于光学特征（{profile.DisplayName}）与节拍上限 {maxCycleMs:0}ms 生成初始参数与自动调优边界（匹配 {matchedReferences.Count} 条历史案例）。";
        var localNarrative = BuildLocalRecommendNarrative(request, profile, recommendedConfig, autoTuneRequest, matchedReferences);

        // 3. 可选调用 NarrativeClient 生成中文工程解释（仅传结构化数值与脱敏描述）
        var structuredPayload = JsonSerializer.Serialize(new
        {
            profile = profile.Kind,
            maxCycleTimeMs = maxCycleMs,
            recommendedExposureUs = recommendedConfig.ExposureUs,
            recommendedGainDb = recommendedConfig.GainDb,
            lightChannels = recommendedConfig.LightChannels.Select(c => new { c.Channel, c.Enabled, c.Intensity }),
            polarizerMode = recommendedConfig.PolarizerMode?.ToString(),
            polarizerAngleDeg = recommendedConfig.PolarizerAngleDeg,
            searchBounds = new
            {
                autoTuneRequest.MinExposureUs,
                autoTuneRequest.MaxExposureUs,
                autoTuneRequest.MinGainDb,
                autoTuneRequest.MaxGainDb,
                autoTuneRequest.OptimizeLightCombination,
                autoTuneRequest.OptimizePolarization,
                autoTuneRequest.OptimizeMultiExposure
            },
            matchedCaseCount = matchedReferences.Count,
            matchedCaseTitles = matchedReferences.Select(c => new { c.CaseId, c.Title, c.SimilarityScore })
        }, JsonOptions);

        var (providerId, modelVersion, aiUsed, finalNarrative) = await TryGenerateNarrativeAsync(
            request.UseAiNarrative,
            "optical-ai-recommend",
            RecommendSystemPrompt,
            $"请用简体中文解释以下光学参数推荐方案与搜索边界：\n{structuredPayload}",
            localNarrative,
            toolCalls,
            ct).ConfigureAwait(false);

        // 4. 写入审计存证（脱敏、无图像、仅结构化摘要）
        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "optical-ai-recommend",
            PlanId: null,
            SuggestionId: null,
            Actor: actor,
            Role: null,
            SystemPrompt: RecommendSystemPrompt,
            UserPrompt: structuredPayload,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: localSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new OpticalAiRecommendResponse(
            RecommendedConfig: recommendedConfig,
            AutoTuneRequest: autoTuneRequest,
            MatchedCases: matchedReferences,
            Summary: localSummary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    public async Task<OpticalAiDiagnoseResponse> DiagnoseSessionAsync(
        string sessionId,
        string? actor,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ApiValidationException("sessionId 不能为空。");

        var normalizedSessionId = sessionId.Trim();
        var now = DateTimeOffset.UtcNow;
        var traceId = $"ai-opt-diag-{Guid.NewGuid():N}"[..25];
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var session = sessions.GetSession(normalizedSessionId);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "OpticalDebugSessionService.GetSession",
            $"sessionId={normalizedSessionId}",
            "Success",
            sw.ElapsedMilliseconds,
            $"status={session.Status}, trials={session.History.Count}"));

        var bottlenecks = new List<OpticalAiBottleneck>();
        var nextSteps = new List<string>();

        if (!string.IsNullOrWhiteSpace(session.LastError))
        {
            bottlenecks.Add(new OpticalAiBottleneck(
                "SessionError",
                "Critical",
                "调试会话存在最近错误",
                session.LastError));
            nextSteps.Add("先排查设备连接或最近一次评估报错后再继续调优。");
        }

        if (session.Status == "AwaitingManualConfirmation" || !string.IsNullOrWhiteSpace(session.PendingManualPrompt))
        {
            bottlenecks.Add(new OpticalAiBottleneck(
                "ManualStepPending",
                "Info",
                "等待人工确认手动光学动作",
                session.PendingManualPrompt ?? "当前处于等待人工调节对焦/偏振确认状态。"));
            nextSteps.Add("请按提示完成手动光学调节并调用人工确认接口，再继续后续评估。");
        }

        OpticalAiSessionMetricsSummary? latestMetrics = null;
        OpticalAiSessionMetricsSummary? bestMetrics = session.BestTrial is null
            ? null
            : ToMetricsSummary(session.BestTrial);

        var optimizeExposure = true;
        var optimizeGain = true;
        var optimizeLightIntensity = true;
        var optimizeLightCombination = session.Current.LightChannels.Count >= 2;
        var optimizeFocus = session.FocusMotorized;
        var optimizePolarization = session.PolarizerMotorized;
        var optimizeMultiExposure = false;
        double minExp = 500;
        double maxExp = 30000;

        if (session.History.Count == 0)
        {
            bottlenecks.Add(new OpticalAiBottleneck(
                "NoTrials",
                "Info",
                "尚无试跑评估记录",
                "当前光学调试会话尚未执行任何基线或候选参数评估。"));
            nextSteps.Add("建议先执行一次基线评估（Baseline）或启动分阶段自动调优。");
        }
        else
        {
            var latest = session.History[^1];
            latestMetrics = ToMetricsSummary(latest);
            var m = latest.Evaluation.Metrics;

            // 1. 过曝 / 饱和检测
            if (m.MeanGray > 195.0 || m.SaturationRatio > 0.03 || m.P98Gray >= 252.0)
            {
                var severity = m.SaturationRatio > 0.08 || m.MeanGray > 225.0 ? "Critical" : "Warning";
                bottlenecks.Add(new OpticalAiBottleneck(
                    "Overexposure",
                    severity,
                    "图像存在过曝或像素饱和",
                    $"平均灰度={m.MeanGray:0.0}，P98={m.P98Gray:0.0}，饱和比例={m.SaturationRatio:P2}（上限 3.0%）。"));
                nextSteps.Add($"建议下调曝光时间（当前 {latest.Config.ExposureUs:0}us → 尝试 {Math.Max(100, latest.Config.ExposureUs * 0.55):0}us）或降低光源通道亮度。");
                maxExp = Math.Max(500, latest.Config.ExposureUs * 0.9);
            }

            // 2. 欠曝检测
            if (m.MeanGray < 60.0 || m.P98Gray < 80.0)
            {
                var severity = m.MeanGray < 30.0 ? "Critical" : "Warning";
                bottlenecks.Add(new OpticalAiBottleneck(
                    "Underexposure",
                    severity,
                    "图像整体欠曝或有效动态范围不足",
                    $"平均灰度={m.MeanGray:0.0}，P98={m.P98Gray:0.0}，有效灰度范围={m.EffectiveGrayRange:0.0}。"));
                nextSteps.Add($"建议提高曝光时间（当前 {latest.Config.ExposureUs:0}us）或增强光源亮度；若受节拍限制可适度提升增益或启用多曝光 HDR。");
                minExp = Math.Min(15000, Math.Max(500, latest.Config.ExposureUs * 1.1));
                optimizeMultiExposure = m.CycleTimeMs < 150.0;
            }

            // 3. 镜面反光 / 高光检测
            if (m.GlareRatio > 0.05 || (m.GlareRatio > 0.02 && m.DefectContrast < 15.0))
            {
                var severity = m.GlareRatio > 0.12 ? "Critical" : "Warning";
                bottlenecks.Add(new OpticalAiBottleneck(
                    "SpecularGlare",
                    severity,
                    "存在高光反光干扰",
                    $"高光比例={m.GlareRatio:P2}，缺陷对比度={m.DefectContrast:0.0}。"));
                nextSteps.Add(session.Current.LightChannels.Count >= 2
                    ? "建议启用多通道非对称照明（隔离直射高光通道，保留低角度通道）并调整偏振角至 90° 交叉偏振。"
                    : "建议降低正对照明强度并调节偏振片角度以抑制镜面高光。");
                optimizeLightCombination = session.Current.LightChannels.Count >= 2;
                optimizePolarization = true;
            }

            // 4. 对比度不足
            if (m.DefectContrast < 12.0 || m.EffectiveGrayRange < 40.0)
            {
                bottlenecks.Add(new OpticalAiBottleneck(
                    "LowContrast",
                    "Warning",
                    "目标与背景对比度偏低",
                    $"缺陷对比度={m.DefectContrast:0.0}，有效灰度范围={m.EffectiveGrayRange:0.0}。"));
                nextSteps.Add("建议调整多通道光源比例或优化曝光区间，以拉大缺陷与背景灰度差。");
            }

            // 5. 清晰度 / 边缘信噪比不足
            if (m.Sharpness < 50.0 || m.EdgeSnr < 4.0)
            {
                bottlenecks.Add(new OpticalAiBottleneck(
                    "LowSharpness",
                    "Warning",
                    "图像清晰度或边缘信噪比偏低",
                    $"清晰度={m.Sharpness:0.0}，边缘信噪比={m.EdgeSnr:0.00}，噪声标准差={m.NoiseSigma:0.00}。"));
                nextSteps.Add(session.FocusMotorized
                    ? "建议执行电动对焦阶段（Focus）精细扫描，并控制增益不超过 12dB。"
                    : "建议人工微调镜头焦距并确认增益未引入过多噪声。");
                optimizeFocus = true;
            }

            // 6. 节拍超限
            if (m.CycleTimeMs > 500.0)
            {
                bottlenecks.Add(new OpticalAiBottleneck(
                    "CycleTimeExceeded",
                    "Warning",
                    "单帧节拍超出默认上限",
                    $"当前节拍={m.CycleTimeMs:0.0}ms（默认约束 500.0ms）。"));
                nextSteps.Add("建议收紧最大曝光时间上限并关闭多曝光 HDR，优先通过提高光源亮度满足亮度需求。");
                optimizeMultiExposure = false;
                maxExp = Math.Min(maxExp, 12000);
            }

            // 7. 调优停滞分析
            if (session.BestTrial is null)
            {
                bottlenecks.Add(new OpticalAiBottleneck(
                    "TuningStagnation",
                    "Warning",
                    "调优停滞：暂无满足约束的候选方案",
                    $"已执行 {session.History.Count} 次试跑，但所有候选均未同时满足灰度、饱和度与节拍约束。"));
                nextSteps.Add("建议调整照明角度/偏振方案或放宽曝光搜索边界后重新启动自动调优。");
            }
            else if (session.History.Count >= 3)
            {
                var recentThree = session.History.Skip(session.History.Count - 3).ToArray();
                var recentImproved = recentThree.Any(t => t.IsBest);
                var scoreSpread = recentThree.Max(t => t.Evaluation.CompositeScore) - recentThree.Min(t => t.Evaluation.CompositeScore);
                if (!recentImproved && scoreSpread < 0.02)
                {
                    bottlenecks.Add(new OpticalAiBottleneck(
                        "TuningStagnation",
                        "Info",
                        "调优趋于停滞：近期试跑未刷新最优解",
                        $"最近 3 次试跑综合评分波动仅 {scoreSpread:0.000}，未超越第 {session.BestTrial.TrialIndex} 次最优结果（{session.BestTrial.Evaluation.CompositeScore:0.000}）。"));
                    nextSteps.Add("建议以当前最优参数为中心收窄搜索范围，或切换至光源组合/偏振/对焦阶段突破局部瓶颈。");
                }
            }
        }

        if (nextSteps.Count == 0)
            nextSteps.Add("当前光学成像指标与约束表现正常，可保持当前最佳参数并在验证样本上复核。");

        var suggestedAutoTune = new OpticalAutoTuneRequest(
            OptimizeExposure: optimizeExposure,
            OptimizeGain: optimizeGain,
            OptimizeLightIntensity: optimizeLightIntensity,
            OptimizeLightCombination: optimizeLightCombination,
            OptimizeFocus: optimizeFocus,
            OptimizeMultiExposure: optimizeMultiExposure,
            OptimizePolarization: optimizePolarization,
            MinExposureUs: Math.Round(minExp, 1),
            MaxExposureUs: Math.Round(Math.Max(minExp + 500, maxExp), 1));

        var localSummary = $"已完成会话 {normalizedSessionId} 诊断（共 {session.History.Count} 次试跑，识别 {bottlenecks.Count} 项瓶颈，未下发任何硬件指令）。";
        var localNarrative = BuildLocalDiagnoseNarrative(session, bottlenecks, latestMetrics, bestMetrics, nextSteps);

        var structuredPayload = JsonSerializer.Serialize(new
        {
            sessionId = normalizedSessionId,
            status = session.Status,
            totalTrials = session.History.Count,
            latestMetrics,
            bestMetrics,
            bottlenecks = bottlenecks.Select(b => new { b.Category, b.Severity, b.Title, b.Detail }),
            recommendedNextSteps = nextSteps
        }, JsonOptions);

        var (providerId, modelVersion, aiUsed, finalNarrative) = await TryGenerateNarrativeAsync(
            useAiNarrative: true,
            "optical-ai-diagnose",
            DiagnoseSystemPrompt,
            $"请用简体中文对以下光学调试会话指标与瓶颈给出工程诊断总结：\n{structuredPayload}",
            localNarrative,
            toolCalls,
            ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "optical-ai-diagnose",
            PlanId: null,
            SuggestionId: null,
            Actor: actor,
            Role: null,
            SystemPrompt: DiagnoseSystemPrompt,
            UserPrompt: structuredPayload,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: localSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new OpticalAiDiagnoseResponse(
            SessionId: normalizedSessionId,
            SessionStatus: session.Status,
            TotalTrials: session.History.Count,
            Bottlenecks: bottlenecks,
            LatestMetrics: latestMetrics,
            BestMetrics: bestMetrics,
            RecommendedNextSteps: nextSteps,
            SuggestedAutoTuneRequest: suggestedAutoTune,
            HardwareCommandIssued: false,
            Summary: localSummary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private async Task<(string ProviderId, string ModelVersion, bool AiUsed, string Narrative)> TryGenerateNarrativeAsync(
        bool useAiNarrative,
        string purpose,
        string systemPrompt,
        string userPrompt,
        string fallbackNarrative,
        List<AiToolCallRecord> toolCalls,
        CancellationToken ct)
    {
        var client = useAiNarrative ? providers.NarrativeClient : null;
        if (client is null)
            return ("local-rules", "optical-advisor-v1", false, fallbackNarrative);

        var sw = Stopwatch.StartNew();
        try
        {
            using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
            var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
            if (!health.Online)
            {
                sw.Stop();
                toolCalls.Add(new AiToolCallRecord("AiNarrativeClient.CheckHealthAsync", client.Descriptor.Id, "Offline", sw.ElapsedMilliseconds, health.Detail));
                return ("local-rules", "optical-advisor-v1", false, fallbackNarrative);
            }

            var completion = await client.CompleteAsync(new AiCompletionRequest(
                Purpose: purpose,
                SystemPrompt: systemPrompt,
                UserPrompt: userPrompt,
                ContainsCustomerImage: false,
                MaxOutputChars: 2500), ct).ConfigureAwait(false);
            sw.Stop();

            toolCalls.Add(new AiToolCallRecord(
                "AiNarrativeClient.CompleteAsync",
                client.Descriptor.Id,
                completion.Success ? "Success" : "Fallback",
                sw.ElapsedMilliseconds,
                completion.Error));

            if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                return (client.Descriptor.Id, client.Descriptor.Model, true, completion.Text.Trim());

            return ("local-rules", "optical-advisor-v1", false, fallbackNarrative);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord("AiNarrativeClient.CompleteAsync", client.Descriptor.Id, "Fallback", sw.ElapsedMilliseconds, ex.Message));
            return ("local-rules", "optical-advisor-v1", false, fallbackNarrative);
        }
    }

    private sealed record OpticalSceneProfile(string Kind, string DisplayName);

    private static OpticalSceneProfile ClassifyOpticalProfile(
        string sceneDescription,
        string? material,
        string? reflectionCharacteristic)
    {
        var combined = $"{sceneDescription} {material} {reflectionCharacteristic}".ToLowerInvariant();

        if (ContainsAny(combined, "镜面", "强反光", "高光", "金属", "不锈钢", "铝", "镀层", "specular", "mirror", "metal", "glare", "glossy"))
            return new OpticalSceneProfile("SpecularMetal", "高反光/金属表面");

        if (ContainsAny(combined, "透明", "玻璃", "薄膜", "亚克力", "透光", "glass", "transparent", "film", "acrylic"))
            return new OpticalSceneProfile("Transparent", "透明/半透明介质");

        if (ContainsAny(combined, "深色", "黑色", "吸光", "暗色", "橡胶", "碳纤维", "matte", "dark", "black", "rubber", "absorptive"))
            return new OpticalSceneProfile("DarkAbsorptive", "深色/吸光材质");

        return new OpticalSceneProfile("StandardDiffuse", "常规漫反射表面");
    }

    private static (OpticalCandidateConfig Config, OpticalAutoTuneRequest AutoTune) BuildRecommendation(
        OpticalSceneProfile profile,
        double maxCycleMs,
        int channelCount,
        bool hasMotorizedFocus,
        bool hasMotorizedPolarizer)
    {
        var cycleExposureCapUs = Math.Clamp(maxCycleMs * 1000.0 * 0.6, 1500.0, 30000.0);
        var tightCycle = maxCycleMs <= 80.0;

        double initExp;
        double initGain;
        double minExp;
        double maxExp;
        double minGain = 0;
        double maxGain;
        bool asymmetricLights;
        int primaryIntensity;
        int secondaryIntensity;
        bool optPolarization;
        PolarizerMode? initPolMode;
        double? initPolAngle;
        bool optMultiExp;

        switch (profile.Kind)
        {
            case "SpecularMetal":
                initExp = Math.Min(2500.0, cycleExposureCapUs);
                initGain = 0.0;
                minExp = 200.0;
                maxExp = Math.Min(15000.0, cycleExposureCapUs);
                maxGain = 12.0;
                asymmetricLights = true;
                primaryIntensity = 110;
                secondaryIntensity = 48;
                optPolarization = true;
                initPolMode = PolarizerMode.Crossed;
                initPolAngle = 90.0;
                optMultiExp = !tightCycle && maxCycleMs >= 150.0;
                break;

            case "Transparent":
                initExp = Math.Min(4500.0, cycleExposureCapUs);
                initGain = 1.0;
                minExp = 300.0;
                maxExp = Math.Min(18000.0, cycleExposureCapUs);
                maxGain = 12.0;
                asymmetricLights = true;
                primaryIntensity = 120;
                secondaryIntensity = 64;
                optPolarization = true;
                initPolMode = PolarizerMode.LinearAngle;
                initPolAngle = 45.0;
                optMultiExp = false;
                break;

            case "DarkAbsorptive":
                initExp = Math.Min(12000.0, cycleExposureCapUs);
                initGain = 4.0;
                minExp = 1000.0;
                maxExp = Math.Min(30000.0, cycleExposureCapUs);
                maxGain = 18.0;
                asymmetricLights = false;
                primaryIntensity = 210;
                secondaryIntensity = 200;
                optPolarization = hasMotorizedPolarizer;
                initPolMode = hasMotorizedPolarizer ? PolarizerMode.Bypass : null;
                initPolAngle = hasMotorizedPolarizer ? 0.0 : null;
                optMultiExp = !tightCycle && maxCycleMs >= 180.0;
                break;

            default:
                initExp = Math.Min(6000.0, cycleExposureCapUs);
                initGain = 1.5;
                minExp = 500.0;
                maxExp = Math.Min(25000.0, cycleExposureCapUs);
                maxGain = 15.0;
                asymmetricLights = false;
                primaryIntensity = 144;
                secondaryIntensity = 144;
                optPolarization = hasMotorizedPolarizer;
                initPolMode = hasMotorizedPolarizer ? PolarizerMode.Bypass : null;
                initPolAngle = hasMotorizedPolarizer ? 0.0 : null;
                optMultiExp = false;
                break;
        }

        if (maxExp <= minExp)
            maxExp = minExp + 500.0;

        var channels = new List<LightChannelState>(channelCount);
        for (var i = 0; i < channelCount; i++)
        {
            var isPrimary = i == 0 || !asymmetricLights;
            channels.Add(new LightChannelState(
                Channel: i + 1,
                Enabled: isPrimary || secondaryIntensity > 0,
                Intensity: isPrimary ? primaryIntensity : secondaryIntensity,
                StrobeDurationUs: (int)Math.Clamp(initExp * 0.8, 50, 5000),
                TriggerSource: "Software"));
        }

        var config = new OpticalCandidateConfig(
            ExposureUs: Math.Round(initExp, 1),
            GainDb: Math.Round(initGain, 2),
            LightChannels: channels,
            FocusPositionMm: null,
            PolarizerMode: initPolMode,
            PolarizerAngleDeg: initPolAngle,
            ExposureMultipliers: [1.0]);

        var autoTune = new OpticalAutoTuneRequest(
            OptimizeExposure: true,
            OptimizeGain: true,
            OptimizeLightIntensity: true,
            OptimizeLightCombination: channelCount >= 2,
            OptimizeFocus: hasMotorizedFocus,
            OptimizeMultiExposure: optMultiExp,
            OptimizePolarization: optPolarization,
            MinExposureUs: Math.Round(minExp, 1),
            MaxExposureUs: Math.Round(maxExp, 1),
            MinGainDb: minGain,
            MaxGainDb: maxGain,
            FocusSteps: tightCycle ? 3 : 5,
            Weights: new OpticalObjectiveWeights(MaxCycleTimeMs: maxCycleMs));

        return (config, autoTune);
    }

    private static OpticalAiSessionMetricsSummary ToMetricsSummary(OpticalTrialRecord trial)
    {
        var m = trial.Evaluation.Metrics;
        return new OpticalAiSessionMetricsSummary(
            TrialIndex: trial.TrialIndex,
            Stage: trial.Stage,
            MeanGray: Math.Round(m.MeanGray, 2),
            EffectiveGrayRange: Math.Round(m.EffectiveGrayRange, 2),
            SaturationRatio: Math.Round(m.SaturationRatio, 4),
            GlareRatio: Math.Round(m.GlareRatio, 4),
            Sharpness: Math.Round(m.Sharpness, 2),
            EdgeSnr: Math.Round(m.EdgeSnr, 2),
            DefectContrast: Math.Round(m.DefectContrast, 2),
            CycleTimeMs: Math.Round(m.CycleTimeMs, 2),
            CompositeScore: Math.Round(trial.Evaluation.CompositeScore, 4),
            PassesConstraints: trial.Evaluation.PassesConstraints);
    }

    private static string BuildLocalRecommendNarrative(
        OpticalAiRecommendRequest request,
        OpticalSceneProfile profile,
        OpticalCandidateConfig config,
        OpticalAutoTuneRequest autoTune,
        IReadOnlyList<OpticalAiCaseReference> cases)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## 光学调优初始参数建议（{profile.DisplayName}）");
        sb.AppendLine($"- **目标场景**：{request.SceneDescription.Trim()}");
        if (!string.IsNullOrWhiteSpace(request.Material))
            sb.AppendLine($"- **材质特征**：{request.Material.Trim()}");
        if (!string.IsNullOrWhiteSpace(request.ReflectionCharacteristic))
            sb.AppendLine($"- **反光特征**：{request.ReflectionCharacteristic.Trim()}");
        sb.AppendLine($"- **初始曝光 / 增益**：`{config.ExposureUs:0} us` / `{config.GainDb:0.0} dB`");
        sb.AppendLine($"- **光源组合**：{string.Join("，", config.LightChannels.Select(c => $"CH{c.Channel}={(c.Enabled ? c.Intensity.ToString() : "关闭")}"))}");
        if (config.PolarizerMode.HasValue)
            sb.AppendLine($"- **偏振建议**：{config.PolarizerMode}（{config.PolarizerAngleDeg:0}°）");
        sb.AppendLine($"- **自动调优搜索边界**：曝光 `[{autoTune.MinExposureUs:0}, {autoTune.MaxExposureUs:0}] us`，增益 `[{autoTune.MinGainDb:0}, {autoTune.MaxGainDb:0}] dB`，多通道组合={(autoTune.OptimizeLightCombination ? "开启" : "关闭")}，多曝光HDR={(autoTune.OptimizeMultiExposure ? "开启" : "关闭")}。");
        if (cases.Count > 0)
        {
            sb.AppendLine("### 参考历史案例");
            foreach (var c in cases)
                sb.AppendLine($"- `[{c.CaseId}]` {c.Title}（匹配度 {c.SimilarityScore:P0}）：{c.ResolutionSummary}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string BuildLocalDiagnoseNarrative(
        OpticalDebugSessionInfo session,
        IReadOnlyList<OpticalAiBottleneck> bottlenecks,
        OpticalAiSessionMetricsSummary? latest,
        OpticalAiSessionMetricsSummary? best,
        IReadOnlyList<string> nextSteps)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## 光学调试会话诊断：{session.SessionId}");
        sb.AppendLine($"- **会话状态**：{session.Status}（历史试跑 {session.History.Count} 次，未下发硬件指令）");
        if (latest is not null)
            sb.AppendLine($"- **最新试跑指标**（#{latest.TrialIndex} {latest.Stage}）：平均灰度={latest.MeanGray:0.0}，有效动态范围={latest.EffectiveGrayRange:0.0}，饱和={latest.SaturationRatio:P2}，高光={latest.GlareRatio:P2}，清晰度={latest.Sharpness:0.0}，对比度={latest.DefectContrast:0.0}，节拍={latest.CycleTimeMs:0.0}ms，综合分={latest.CompositeScore:0.000}（约束={(latest.PassesConstraints ? "通过" : "未通过")}）。");
        if (best is not null)
            sb.AppendLine($"- **当前最优试跑**：#{best.TrialIndex} {best.Stage}，综合分={best.CompositeScore:0.000}。");
        if (bottlenecks.Count > 0)
        {
            sb.AppendLine("### 识别到的瓶颈");
            foreach (var b in bottlenecks)
                sb.AppendLine($"- **[{b.Severity}] {b.Title}**：{b.Detail}");
        }
        sb.AppendLine("### 下一步建议");
        foreach (var step in nextSteps)
            sb.AppendLine($"- {step}");
        return sb.ToString().TrimEnd();
    }

    private static bool ContainsAny(string text, params string[] keywords)
    {
        foreach (var kw in keywords)
        {
            if (text.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
