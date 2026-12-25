using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Metrology;

namespace VisionStudio.Api.AI;

public sealed record MetrologyAiExplainRequest(
    string? Audience = null,
    bool UseAiNarrative = true);

public sealed record MetrologyAiIssue(
    string Code,
    string Category,
    string Severity,
    string Title,
    string Detail,
    string? MetricName = null,
    double? ActualValue = null,
    string? Threshold = null,
    IReadOnlyList<string>? RecommendedActions = null);

public sealed record MetrologyAiExplainResponse(
    string ExplanationId,
    string StudyId,
    string StudyName,
    MetrologyStudyType StudyType,
    MetrologyStudyStatus StudyStatus,
    string QualityGrade,
    string Verdict,
    string GrrVerdict,
    string NdcVerdict,
    string DominantVariationSource,
    double? PercentGrr,
    double? PercentEv,
    double? PercentAv,
    double? DistinctCategories,
    double? Bias,
    double? Slope,
    double? RSquared,
    double? Cpk,
    string ExecutiveSummary,
    string RuleSummary,
    IReadOnlyList<MetrologyAiIssue> Issues,
    IReadOnlyList<string> RecommendedActions,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset GeneratedAt);

/// <summary>
/// 计量与 MSA / GR&amp;R 只读 AI 结论服务：
/// - 读取指定 MetrologyStudy，评估 %GRR、ndc、重复性(EV) vs 再现性(AV) 主导项、偏倚/线性度与 Cpk 能力；
/// - 生成面向客户与工程验收的结论摘要、超差定位与改善建议；
/// - 支持在线 NarrativeClient 润色与离线规则回退，并将只读分析过程写入 AiInvocationAuditStore。
/// </summary>
public sealed class MetrologyAiService(
    MetrologyStudyService studyService,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt =
        "你是工业机器视觉计量与 MSA/GR&R 验收分析助手。你只能基于提供的计量研究统计结果与规则诊断证据，"
        + "用客观、严谨的简体中文输出面向客户与工程验收的结论摘要与改善建议，严禁编造未观测的样本数值或篡改验收结论。";

    public async Task<MetrologyAiExplainResponse> ExplainStudyAsync(
        string studyId,
        MetrologyAiExplainRequest? request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(studyId))
            throw new ApiNotFoundException("计量试验 ID 不能为空。");

        var normalizedStudyId = studyId.Trim();
        var useAiNarrative = request?.UseAiNarrative ?? true;
        var audience = string.IsNullOrWhiteSpace(request?.Audience)
            ? "CustomerAndEngineering"
            : request.Audience.Trim();

        var explanationId = $"met-ai-{Guid.NewGuid():N}"[..20];
        var traceId = $"met-trace-{Guid.NewGuid():N}"[..22];
        var now = DateTimeOffset.UtcNow;
        var toolCalls = new List<AiToolCallRecord>();

        var sw = Stopwatch.StartNew();
        var study = await studyService.GetAsync(normalizedStudyId, ct).ConfigureAwait(false);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "MetrologyStudyService.GetAsync",
            $"studyId={normalizedStudyId}",
            study is null ? "NotFound" : "Success",
            sw.ElapsedMilliseconds,
            study is null
                ? "study not found"
                : $"type={study.StudyType}, status={study.Status}, grade={study.QualityGrade}, samples={study.SampleCount}"));

        if (study is null)
            throw new ApiNotFoundException($"未找到计量试验 '{normalizedStudyId}'。");

        sw.Restart();
        var diagnosis = EvaluateDiagnosis(study);
        var ruleSummary = BuildRuleSummary(study, diagnosis, audience);
        sw.Stop();
        toolCalls.Add(new AiToolCallRecord(
            "MetrologyAiDiagnostics.Evaluate",
            $"studyType={study.StudyType}, audience={audience}",
            "Success",
            sw.ElapsedMilliseconds,
            $"verdict={diagnosis.Verdict}, grr={diagnosis.GrrVerdict}, ndc={diagnosis.NdcVerdict}, dominant={diagnosis.DominantVariationSource}, issues={diagnosis.Issues.Count}"));

        var providerId = "local-rules";
        var modelVersion = "metrology-ai-rules-v1";
        var aiUsed = false;
        var executiveSummary = ruleSummary;

        var client = useAiNarrative ? providers.NarrativeClient : null;
        if (client is not null)
        {
            try
            {
                using var healthTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                healthTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                var health = await client.CheckHealthAsync(healthTimeout.Token).ConfigureAwait(false);
                if (health.Online)
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        studyId = study.Id,
                        studyName = study.Name,
                        studyType = study.StudyType.ToString(),
                        acquisitionMode = study.AcquisitionMode.ToString(),
                        studyStatus = study.Status.ToString(),
                        qualityGrade = study.QualityGrade,
                        audience,
                        verdict = diagnosis.Verdict,
                        grrVerdict = diagnosis.GrrVerdict,
                        ndcVerdict = diagnosis.NdcVerdict,
                        dominantVariationSource = diagnosis.DominantVariationSource,
                        percentGrr = study.Statistics.PercentGrr,
                        percentEv = study.Statistics.PercentEv,
                        percentAv = study.Statistics.PercentAv,
                        distinctCategories = study.Statistics.DistinctCategories,
                        bias = study.Statistics.Bias,
                        slope = study.Statistics.Slope,
                        rSquared = study.Statistics.RSquared,
                        cpk = study.Statistics.Cpk,
                        issues = diagnosis.Issues.Select(i => new
                        {
                            i.Code,
                            i.Category,
                            i.Severity,
                            i.Title,
                            i.Detail,
                            i.MetricName,
                            i.ActualValue,
                            i.Threshold
                        }),
                        recommendedActions = diagnosis.RecommendedActions
                    }, JsonOptions);

                    var completion = await client.CompleteAsync(new AiCompletionRequest(
                        Purpose: "metrology-msa-explain",
                        SystemPrompt: SystemPrompt,
                        UserPrompt: $"请基于以下计量研究数据与规则诊断结果，生成面向 {audience} 的简洁专业验收结论摘要（禁止编造未提供的数值）：\n{payload}",
                        ContainsCustomerImage: false,
                        MaxOutputChars: 2000), ct).ConfigureAwait(false);

                    providerId = client.Descriptor.Id;
                    modelVersion = client.Descriptor.Model;
                    if (completion.Success && !string.IsNullOrWhiteSpace(completion.Text))
                    {
                        executiveSummary = completion.Text.Trim();
                        aiUsed = true;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // 叙述模型离线或超时时回退到规则结论摘要
            }
        }

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "metrology-msa-explain",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: null,
            SystemPrompt: SystemPrompt,
            UserPrompt: $"studyId={study.Id}; studyType={study.StudyType}; audience={audience}; useAiNarrative={useAiNarrative}",
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: executiveSummary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new MetrologyAiExplainResponse(
            ExplanationId: explanationId,
            StudyId: study.Id,
            StudyName: study.Name,
            StudyType: study.StudyType,
            StudyStatus: study.Status,
            QualityGrade: study.QualityGrade,
            Verdict: diagnosis.Verdict,
            GrrVerdict: diagnosis.GrrVerdict,
            NdcVerdict: diagnosis.NdcVerdict,
            DominantVariationSource: diagnosis.DominantVariationSource,
            PercentGrr: NullIfNonFinite(study.Statistics.PercentGrr),
            PercentEv: NullIfNonFinite(study.Statistics.PercentEv),
            PercentAv: NullIfNonFinite(study.Statistics.PercentAv),
            DistinctCategories: NullIfNonFinite(study.Statistics.DistinctCategories),
            Bias: NullIfNonFinite(study.Statistics.Bias),
            Slope: NullIfNonFinite(study.Statistics.Slope),
            RSquared: NullIfNonFinite(study.Statistics.RSquared),
            Cpk: NullIfNonFinite(study.Statistics.Cpk),
            ExecutiveSummary: executiveSummary,
            RuleSummary: ruleSummary,
            Issues: diagnosis.Issues,
            RecommendedActions: diagnosis.RecommendedActions,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            GeneratedAt: now);
    }

    private sealed record MetrologyDiagnosis(
        string Verdict,
        string GrrVerdict,
        string NdcVerdict,
        string DominantVariationSource,
        IReadOnlyList<MetrologyAiIssue> Issues,
        IReadOnlyList<string> RecommendedActions);

    private static MetrologyDiagnosis EvaluateDiagnosis(MetrologyStudy study)
    {
        var stats = study.Statistics;
        var issues = new List<MetrologyAiIssue>();

        // 1. 试验有效性与采集证据检查
        if (study.Status == MetrologyStudyStatus.Invalid)
        {
            issues.Add(new MetrologyAiIssue(
                Code: "STUDY_INVALID",
                Category: "DataIntegrity",
                Severity: "High",
                Title: "计量试验未通过基础有效性校验",
                Detail: $"试验状态为 Invalid（原因码：{study.ReasonCode}；采集证据：{study.Evidence.Message}）。",
                RecommendedActions:
                [
                    "按 LiveReacquire 模式重新采集并确保每个样本携带唯一 captureId 与图像哈希。",
                    "核对试验类型所需的样本分组、参考值或公差上下限配置后重新发起试验。"
                ]));
        }
        else if (study.AcquisitionMode == MetrologyAcquisitionMode.FixedImageRepeat || !study.Evidence.ReacquisitionProven)
        {
            issues.Add(new MetrologyAiIssue(
                Code: "FIXED_IMAGE_ONLY",
                Category: "AcquisitionEvidence",
                Severity: "Medium",
                Title: "仅固定图像重复计算，未涵盖真实重采变差",
                Detail: $"当前采集证据状态为 {study.Evidence.Status}（{study.Evidence.Message}），只能反映算法重复性，不可作为整机/测量系统验收依据。",
                RecommendedActions:
                [
                    "使用 LiveReacquire 模式对标准件执行真实重新采集（含取放/装夹与触发）。"
                ]));
        }

        // 2. %GRR 与 EV vs AV 主导项评估
        var percentGrr = NullIfNonFinite(stats.PercentGrr);
        var percentEv = NullIfNonFinite(stats.PercentEv);
        var percentAv = NullIfNonFinite(stats.PercentAv);
        var grrVerdict = "NotApplicable";
        var dominantSource = ResolveDominantVariation(percentEv, percentAv, stats);

        if (percentGrr is { } grrValue)
        {
            if (grrValue < 10.0)
            {
                grrVerdict = "Pass";
            }
            else if (grrValue <= 30.0)
            {
                grrVerdict = "Conditional";
                issues.Add(BuildGrrIssue(
                    code: "GRR_CONDITIONAL",
                    severity: "Medium",
                    title: $"%GRR 处于条件接受区间（{grrValue:0.##}%）",
                    percentGrr: grrValue,
                    threshold: "< 10% 合格，10%~30% 条件接受",
                    dominantSource: dominantSource,
                    percentEv: percentEv,
                    percentAv: percentAv));
            }
            else
            {
                grrVerdict = "Fail";
                issues.Add(BuildGrrIssue(
                    code: "GRR_EXCEEDED",
                    severity: "High",
                    title: $"%GRR 超标不合格（{grrValue:0.##}%）",
                    percentGrr: grrValue,
                    threshold: "<= 30%（建议 < 10%）",
                    dominantSource: dominantSource,
                    percentEv: percentEv,
                    percentAv: percentAv));
            }
        }

        // 3. ndc 分辨类别数评估（>= 5 合格）
        var ndc = NullIfNonFinite(stats.DistinctCategories);
        var ndcVerdict = "NotApplicable";
        if (ndc is { } ndcValue)
        {
            if (ndcValue >= 5.0)
            {
                ndcVerdict = "Pass";
            }
            else
            {
                ndcVerdict = "Fail";
                issues.Add(new MetrologyAiIssue(
                    Code: "NDC_INSUFFICIENT",
                    Category: "Resolution",
                    Severity: "High",
                    Title: $"分辨类别数 ndc 不足（{ndcValue:0.##} < 5）",
                    Detail: $"当前 ndc={ndcValue:0.##}，低于 AIAG MSA 要求的 >= 5，说明量测系统相对工件变差的分辨能力不足。",
                    MetricName: "DistinctCategories",
                    ActualValue: Math.Round(ndcValue, 4),
                    Threshold: ">= 5",
                    RecommendedActions:
                    [
                        "降低测量重复性/再现性噪声或提升成像空间分辨率（像素当量/亚像素精度）。",
                        "确认 GR&R 抽样工件是否覆盖了真实产线过程变差范围。"
                    ]));
            }
        }

        if (stats.ResolutionAdequate == false)
        {
            issues.Add(new MetrologyAiIssue(
                Code: "RESOLUTION_COARSE",
                Category: "Resolution",
                Severity: "Medium",
                Title: "量测最小步进/分辨率不满足 10% 法则",
                Detail: $"当前分辨率判定为 {stats.ResolutionVerdict ?? "insufficient"}，可能引起离散化阶梯误差与 ndc 偏低。",
                MetricName: "MeasurementResolution",
                ActualValue: NullIfNonFinite(stats.MeasurementResolution),
                Threshold: "<= 10% of tolerance/variation",
                RecommendedActions:
                [
                    "提高相机像素分辨率或采用亚像素边缘/拟合算法，避免输出数值过度量化。"
                ]));
        }

        // 4. 偏倚 (Bias) 评估
        var bias = NullIfNonFinite(stats.Bias);
        var effectiveTolerance = study.Tolerance is > 0
            ? study.Tolerance
            : (study.UpperLimit is { } usl && study.LowerLimit is { } lsl && usl > lsl ? usl - lsl : null);
        var biasPercent = NullIfNonFinite(stats.BiasPercent)
            ?? (bias is { } b && effectiveTolerance is > 0 ? Math.Abs(b) / effectiveTolerance.Value * 100.0 : null);
        var totalError = NullIfNonFinite(stats.TotalError);
        if (bias is { } biasVal)
        {
            var accuracyExceeded = study.AccuracyRequirement is { } accReq && accReq > 0
                && (totalError is { } te ? te > accReq : Math.Abs(biasVal) > accReq);

            if (biasPercent is > 10.0 || accuracyExceeded)
            {
                issues.Add(new MetrologyAiIssue(
                    Code: "BIAS_OUT_OF_TOLERANCE",
                    Category: "Bias",
                    Severity: "High",
                    Title: "系统偏倚或总误差超出允许范围",
                    Detail: biasPercent is { } bp
                        ? $"实测偏倚={Fmt(biasVal)}（占公差/允许值 {bp:0.##}%），超出 10% 经验阈值或客户精度要求。"
                        : $"实测偏倚={Fmt(biasVal)}，总误差超出客户精度要求（{Fmt(study.AccuracyRequirement!.Value)}）。",
                    MetricName: "Bias",
                    ActualValue: Math.Round(biasVal, 6),
                    Threshold: biasPercent is not null ? "|BiasPercent| <= 10%" : $"TotalError <= {study.AccuracyRequirement}",
                    RecommendedActions:
                    [
                        "核对标准件标称参考值与测量基准，重新执行像素当量/相机标定。",
                        "检查边缘阈值极性（内径/外径补偿）、光学畸变与机械零点偏移。"
                    ]));
            }
            else if (biasPercent is > 5.0)
            {
                issues.Add(new MetrologyAiIssue(
                    Code: "BIAS_WARNING",
                    Category: "Bias",
                    Severity: "Medium",
                    Title: $"系统偏倚偏高（占允许值 {biasPercent.Value:0.##}%）",
                    Detail: $"实测偏倚={Fmt(biasVal)}，虽未严重超差但已超过 5% 预警线，建议结合标定周期复核。",
                    MetricName: "BiasPercent",
                    ActualValue: Math.Round(biasPercent.Value, 4),
                    Threshold: "<= 5% 优良，<= 10% 可接受",
                    RecommendedActions:
                    [
                        "复核最近一次标定版本与标准件测量补偿系数。"
                    ]));
            }
        }

        // 5. 线性度 (Linearity) 评估
        var slope = NullIfNonFinite(stats.Slope);
        var rSquared = NullIfNonFinite(stats.RSquared);
        if (study.StudyType == MetrologyStudyType.Linearity || slope is not null || rSquared is not null)
        {
            var r2Bad = rSquared is < 0.98;
            var slopeBad = slope is < 0.95 or > 1.05;
            if (r2Bad || slopeBad)
            {
                issues.Add(new MetrologyAiIssue(
                    Code: "LINEARITY_OUT_OF_SPEC",
                    Category: "Linearity",
                    Severity: "High",
                    Title: "量程线性度或回归拟合度异常",
                    Detail: $"回归斜率={(slope is { } s ? Fmt(s) : "N/A")}，R²={(rSquared is { } r2 ? Fmt(r2) : "N/A")}，未达到线性度验收要求（斜率接近 1.0 且 R² >= 0.98）。",
                    MetricName: slopeBad ? "Slope" : "RSquared",
                    ActualValue: slopeBad ? slope : rSquared,
                    Threshold: "Slope ∈ [0.95, 1.05] 且 R² >= 0.98",
                    RecommendedActions:
                    [
                        "在全量程多档位执行多点标定与镜头径向/切向畸变校正。",
                        "检查远心镜头景深/工作距一致性及不同尺寸标准件的反光率差异。"
                    ]));
            }
        }

        // 6. Cpk / Cgk 过程与量具能力评估
        var cpk = NullIfNonFinite(stats.Cpk);
        if (cpk is { } cpkVal && cpkVal < 1.33)
        {
            var isCritical = cpkVal < 1.0;
            var cpu = NullIfNonFinite(stats.Cpu);
            var cpl = NullIfNonFinite(stats.Cpl);
            var centeredHint = cpu is { } u && cpl is { } l && Math.Abs(u - l) > 0.25
                ? $"（Cpu={u:0.##}, Cpl={l:0.##}，存在明显均值偏移）"
                : string.Empty;
            issues.Add(new MetrologyAiIssue(
                Code: isCritical ? "CPK_CRITICAL" : "CPK_BELOW_TARGET",
                Category: "ProcessCapability",
                Severity: isCritical ? "High" : "Medium",
                Title: $"过程能力 Cpk 不足（{cpkVal:0.##}）",
                Detail: $"Cpk={cpkVal:0.##}{centeredHint}，低于常规工程验收目标 1.33（{(isCritical ? "已低于 1.0 存在超规风险" : "处于 1.0~1.33 临界区间")}）。",
                MetricName: "Cpk",
                ActualValue: Math.Round(cpkVal, 4),
                Threshold: ">= 1.33",
                RecommendedActions:
                [
                    "若 Cpu 与 Cpl 差异明显，优先调整工艺/定位中心使均值回归公差中心。",
                    "若 Cp 同步偏低，需降低过程波动并结合 GR&R 结果消除量测系统引入的附加方差。"
                ]));
        }

        var cgk = NullIfNonFinite(stats.Cgk);
        if (cgk is { } cgkVal && cgkVal < 1.33)
        {
            issues.Add(new MetrologyAiIssue(
                Code: "CGK_BELOW_TARGET",
                Category: "GaugeCapability",
                Severity: "High",
                Title: $"Type 1 量具能力 Cgk 不足（{cgkVal:0.##}）",
                Detail: $"Cgk={cgkVal:0.##} < 1.33，说明量具的偏倚与重复性综合能力尚不满足量具能力验收基准。",
                MetricName: "Cgk",
                ActualValue: Math.Round(cgkVal, 4),
                Threshold: ">= 1.33",
                RecommendedActions:
                [
                    "先校准系统偏倚并复核 25~50 次重复采集的标准差是否满足公差占比要求。"
                ]));
        }

        // 7. 稳定性越限子组
        if (stats.OutOfControlSubgroups is > 0)
        {
            issues.Add(new MetrologyAiIssue(
                Code: "STABILITY_OUT_OF_CONTROL",
                Category: "Stability",
                Severity: "High",
                Title: $"稳定性控制图出现 {stats.OutOfControlSubgroups.Value} 个越限子组",
                Detail: $"长周期稳定性分析检测到 {stats.OutOfControlSubgroups.Value} 个子组超出 ±3σ 控制带，存在温漂、光源衰减或机械松动风险。",
                MetricName: "OutOfControlSubgroups",
                ActualValue: stats.OutOfControlSubgroups.Value,
                Threshold: "0",
                RecommendedActions:
                [
                    "排查设备预热温漂、光源亮度衰减与工装夹具紧固状态，必要时增加定期校准点检。"
                ]));
        }

        var verdict = ResolveOverallVerdict(study, grrVerdict, ndcVerdict, issues);
        var actions = issues
            .SelectMany(i => i.RecommendedActions ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (actions.Length == 0)
        {
            actions =
            [
                "保持当前相机/镜头/光源与标定配方不变，按计划周期执行稳定性点检与复核。"
            ];
        }

        return new MetrologyDiagnosis(
            Verdict: verdict,
            GrrVerdict: grrVerdict,
            NdcVerdict: ndcVerdict,
            DominantVariationSource: dominantSource,
            Issues: issues,
            RecommendedActions: actions);
    }

    private static string ResolveDominantVariation(double? percentEv, double? percentAv, MetrologyStatistics stats)
    {
        if (percentEv is { } ev && percentAv is { } av)
        {
            if (ev <= 0 && av <= 0) return "Balanced";
            if (Math.Abs(ev - av) < 1e-6) return "Balanced";
            return av > ev ? "AV" : "EV";
        }

        if (stats.RepeatabilityStdDev is { } evStd && stats.ReproducibilityStdDev is { } avStd)
        {
            if (Math.Abs(evStd - avStd) < 1e-6) return "Balanced";
            return avStd > evStd ? "AV" : "EV";
        }

        return "NotApplicable";
    }

    private static MetrologyAiIssue BuildGrrIssue(
        string code,
        string severity,
        string title,
        double percentGrr,
        string threshold,
        string dominantSource,
        double? percentEv,
        double? percentAv)
    {
        var evText = percentEv is { } ev ? $"{ev:0.##}%" : "N/A";
        var avText = percentAv is { } av ? $"{av:0.##}%" : "N/A";

        var dominantDetail = dominantSource switch
        {
            "EV" => $"重复性（EV={evText}）高于再现性（AV={avText}），误差主要由设备/光学/算法重复性主导。",
            "AV" => $"再现性（AV={avText}）高于重复性（EV={evText}），误差主要由人员操作、装夹一致性或工装/评价人差异主导。",
            _ => $"EV={evText}，AV={avText}。"
        };

        IReadOnlyList<string> actions = dominantSource switch
        {
            "EV" =>
            [
                "优先排查重复性(EV)主因：检查光源频闪/亮度稳定性、相机对焦与触发抖动、工装微振。",
                "复核边缘提取/圆拟合/ROI 阈值等算法参数对噪声的敏感度。"
            ],
            "AV" =>
            [
                "优先排查再现性(AV)主因：统一不同评价人的标准件放件/装夹手法与定位基准。",
                "检查夹具重复定位精度及不同操作流程/触发时机引入的组间偏移。"
            ],
            _ =>
            [
                "分别排查设备重复性(EV)与人员/装夹再现性(AV)变差来源。"
            ]
        };

        return new MetrologyAiIssue(
            Code: code,
            Category: "GageRR",
            Severity: severity,
            Title: title,
            Detail: $"%GRR={percentGrr:0.##}%（{dominantDetail}）。",
            MetricName: "PercentGrr",
            ActualValue: Math.Round(percentGrr, 4),
            Threshold: threshold,
            RecommendedActions: actions);
    }

    private static string ResolveOverallVerdict(
        MetrologyStudy study,
        string grrVerdict,
        string ndcVerdict,
        IReadOnlyList<MetrologyAiIssue> issues)
    {
        if (study.Status == MetrologyStudyStatus.Invalid)
            return "Invalid";

        if (grrVerdict == "Fail" || ndcVerdict == "Fail" || issues.Any(i => i.Severity == "High"))
            return "Fail";

        if (grrVerdict == "Conditional"
            || string.Equals(study.QualityGrade, "Uncertain", StringComparison.OrdinalIgnoreCase)
            || issues.Any(i => i.Severity == "Medium"))
            return "Conditional";

        return string.Equals(study.QualityGrade, "Fail", StringComparison.OrdinalIgnoreCase)
            ? "Fail"
            : "Pass";
    }

    private static string BuildRuleSummary(MetrologyStudy study, MetrologyDiagnosis diagnosis, string audience)
    {
        var sb = new StringBuilder();
        var verdictLabel = diagnosis.Verdict switch
        {
            "Pass" => "合格（Pass）",
            "Conditional" => "条件接受（Conditional）",
            "Fail" => "不合格（Fail）",
            "Invalid" => "试验无效（Invalid）",
            _ => diagnosis.Verdict
        };

        sb.Append(CultureInfo.InvariantCulture,
            $"【计量与 MSA 验收结论：{verdictLabel}】试验“{study.Name}”（{study.StudyType}，{study.SampleCount} 样本，评级 {study.QualityGrade}）。");

        if (study.Statistics.PercentGrr is { } grr && double.IsFinite(grr))
        {
            var grrText = diagnosis.GrrVerdict switch
            {
                "Pass" => "合格(<10%)",
                "Conditional" => "条件接受(10%~30%)",
                "Fail" => "不合格(>30%)",
                _ => diagnosis.GrrVerdict
            };
            sb.Append(CultureInfo.InvariantCulture, $" %GRR={grr:0.##}%（{grrText}）");
            if (study.Statistics.PercentEv is { } ev && study.Statistics.PercentAv is { } av)
            {
                var domText = diagnosis.DominantVariationSource == "AV"
                    ? "再现性(AV)主导"
                    : diagnosis.DominantVariationSource == "EV"
                        ? "重复性(EV)主导"
                        : "EV/AV 均衡";
                sb.Append(CultureInfo.InvariantCulture, $"，%EV={ev:0.##}%、%AV={av:0.##}%（{domText}）");
            }

            if (study.Statistics.DistinctCategories is { } ndc && double.IsFinite(ndc))
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"，ndc={ndc:0.##}（{(diagnosis.NdcVerdict == "Pass" ? "合格 >=5" : "不足 <5")}）");
            }

            sb.Append('。');
        }

        if (study.Statistics.Bias is { } bias && double.IsFinite(bias))
            sb.Append(CultureInfo.InvariantCulture, $" 偏倚={Fmt(bias)}。");
        if (study.Statistics.Cpk is { } cpk && double.IsFinite(cpk))
            sb.Append(CultureInfo.InvariantCulture, $" Cpk={cpk:0.##}。");

        if (diagnosis.Issues.Count == 0)
        {
            sb.Append(" 各项统计与采集证据均满足验收要求，可用于客户与工程验收交付。");
        }
        else
        {
            sb.Append(CultureInfo.InvariantCulture,
                $" 发现 {diagnosis.Issues.Count} 项关注/超差项（受众：{audience}）：");
            sb.Append(string.Join("；", diagnosis.Issues.Select(i => i.Title)));
            sb.Append('。');
        }

        return sb.ToString();
    }

    private static double? NullIfNonFinite(double? value)
        => value is { } v && double.IsFinite(v) ? v : null;

    private static string Fmt(double value)
        => value.ToString("0.######", CultureInfo.InvariantCulture);
}
