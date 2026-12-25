using System.Diagnostics;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Algorithms;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Engine.Nodes;

namespace VisionStudio.Api.AI;

public sealed record CalibrationAiDiagnoseRequest(
    string SessionId,
    string Kind,
    bool UseAiNarrative = true);

public sealed record CalibrationAiFinding(
    string Severity,
    string Category,
    string Title,
    string Detail);

public sealed record CalibrationAiDiagnoseResponse(
    string SessionId,
    string Kind,
    int SampleCount,
    int EnabledSampleCount,
    IReadOnlyList<CalibrationAiFinding> Findings,
    IReadOnlyList<string> CaptureGuidance,
    string Summary,
    string Narrative,
    string ProviderId,
    string ModelVersion,
    bool AiUsed,
    string AuditTraceId,
    DateTimeOffset CreatedAt);

/// <summary>
/// 标定向导 AI 误差诊断与补采引导服务（严格只读）：
/// - 支持相机内参（Intrinsics）、平面手眼（HandEye）与 3D 手眼（HandEye3D）三类向导会话；
/// - 分析样本数量、重投影误差 / RMS / 平移旋转覆盖范围 / 畸变或手眼残差 / 旋转轴多样性；
/// - 输出结构化诊断发现、下一步补采姿态引导与中文总结（在线可经 NarrativeClient 润色，离线规则回退）；
/// - 绝不自动触发采图、运动或覆盖标定资产，完整记录脱敏审计轨迹至 AiInvocationAuditStore。
/// </summary>
internal sealed class CalibrationAiAdvisorService(
    WizardSessionStore<HandEyeWizardSessionDocument> handEyeSessions,
    WizardSessionStore<HandEye3DWizardSessionDocument> handEye3DSessions,
    IntrinsicsWizardSessionRepository intrinsicsSessions,
    AiProviderRegistry providers,
    AiInvocationAuditStore auditStore)
{
    [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
    public CalibrationAiAdvisorService(
        CalibrationWizardService wizardService,
        AiProviderRegistry providers,
        AiInvocationAuditStore auditStore)
        : this(
            wizardService.HandEyeSessions,
            wizardService.HandEye3DSessions,
            wizardService.IntrinsicsSessions,
            providers,
            auditStore)
    {
    }
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private const string SystemPrompt =
        "你是工业机器视觉标定工程诊断顾问。请仅根据提供的结构化标定会话统计、误差指标与规则诊断发现，"
        + "用简体中文给出简明、可执行的误差归因与补采姿态建议。禁止编造未观测的标定数值，禁止声称已执行自动采集或修改标定资产。";

    public async Task<CalibrationAiDiagnoseResponse> DiagnoseAsync(
        CalibrationAiDiagnoseRequest request,
        ClaimsPrincipal? user,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SessionId))
            throw new ApiValidationException("SessionId 不能为空。");
        if (string.IsNullOrWhiteSpace(request.Kind))
            throw new ApiValidationException("Kind 不能为空，必须为 Intrinsics、HandEye 或 HandEye3D。");

        var sessionId = request.SessionId.Trim();
        var normalizedKind = NormalizeKind(request.Kind);
        var now = DateTimeOffset.UtcNow;
        var traceId = $"ai-cal-diag-{Guid.NewGuid():N}"[..24];
        var toolCalls = new List<AiToolCallRecord>();

        DiagnosisResult diagnosis;
        var sw = Stopwatch.StartNew();
        switch (normalizedKind)
        {
            case "Intrinsics":
            {
                CalibrationIntrinsicsWizard.Session session;
                try
                {
                    session = intrinsicsSessions.Resolve(sessionId);
                }
                catch (KeyNotFoundException ex)
                {
                    throw new ApiNotFoundException($"未找到内参标定向导会话 '{sessionId}'。", ex);
                }

                var snapshot = session.Snapshot();
                sw.Stop();
                toolCalls.Add(new AiToolCallRecord(
                    "IntrinsicsWizardSessionRepository.Resolve",
                    $"sessionId={sessionId}",
                    "Success",
                    sw.ElapsedMilliseconds,
                    $"views={snapshot.Views.Count}, enabled={snapshot.EnabledCount}"));

                diagnosis = AnalyzeIntrinsics(snapshot);
                break;
            }
            case "HandEye":
            {
                HandEyeWizardSessionDocument document;
                try
                {
                    document = handEyeSessions.Get(sessionId);
                }
                catch (KeyNotFoundException ex)
                {
                    throw new ApiNotFoundException($"未找到平面手眼标定向导会话 '{sessionId}'。", ex);
                }

                sw.Stop();
                toolCalls.Add(new AiToolCallRecord(
                    "WizardSessionStore<HandEye>.Get",
                    $"sessionId={sessionId}",
                    "Success",
                    sw.ElapsedMilliseconds,
                    $"mode={document.Mode}"));

                diagnosis = AnalyzeHandEye2D(document);
                break;
            }
            case "HandEye3D":
            {
                HandEye3DWizardSessionDocument document;
                try
                {
                    document = handEye3DSessions.Get(sessionId);
                }
                catch (KeyNotFoundException ex)
                {
                    throw new ApiNotFoundException($"未找到 3D 手眼标定向导会话 '{sessionId}'。", ex);
                }

                sw.Stop();
                toolCalls.Add(new AiToolCallRecord(
                    "WizardSessionStore<HandEye3D>.Get",
                    $"sessionId={sessionId}",
                    "Success",
                    sw.ElapsedMilliseconds,
                    $"mode={document.Mode}, method={document.Method}"));

                diagnosis = AnalyzeHandEye3D(document);
                break;
            }
            default:
                throw new ApiValidationException($"不支持的标定类型 '{request.Kind}'，仅支持 Intrinsics、HandEye 或 HandEye3D。");
        }

        toolCalls.Add(new AiToolCallRecord(
            $"CalibrationRuleAnalyzer.{normalizedKind}",
            $"samples={diagnosis.SampleCount}, enabled={diagnosis.EnabledSampleCount}",
            "Success",
            0,
            $"findings={diagnosis.Findings.Count}, guidance={diagnosis.CaptureGuidance.Count}"));

        var structuredPayload = JsonSerializer.Serialize(new
        {
            sessionId,
            kind = normalizedKind,
            sampleCount = diagnosis.SampleCount,
            enabledSampleCount = diagnosis.EnabledSampleCount,
            metrics = diagnosis.Metrics,
            findings = diagnosis.Findings,
            captureGuidance = diagnosis.CaptureGuidance
        }, JsonOptions);

        var (providerId, modelVersion, aiUsed, finalNarrative) = await TryGenerateNarrativeAsync(
            request.UseAiNarrative,
            "calibration-ai-diagnose",
            $"请用简体中文对以下标定向导诊断结果进行工程总结并说明补采要点：\n{structuredPayload}",
            diagnosis.LocalNarrative,
            toolCalls,
            ct).ConfigureAwait(false);

        await auditStore.RecordAsync(new AiInvocationTrace(
            TraceId: traceId,
            Purpose: "calibration-ai-diagnose",
            PlanId: null,
            SuggestionId: null,
            Actor: user?.Identity?.Name,
            Role: user?.FindFirstValue(ClaimTypes.Role),
            SystemPrompt: SystemPrompt,
            UserPrompt: structuredPayload,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            IsLocalProvider: !aiUsed || providers.NarrativeClient?.Descriptor.IsLocal == true,
            ToolCalls: toolCalls,
            FinalStatus: "Completed",
            FinalResultSummary: diagnosis.Summary,
            ApprovalId: null,
            PreExecutionVersionId: null,
            RegressionStatus: null,
            CreatedAt: now,
            CompletedAt: DateTimeOffset.UtcNow), ct).ConfigureAwait(false);

        return new CalibrationAiDiagnoseResponse(
            SessionId: sessionId,
            Kind: normalizedKind,
            SampleCount: diagnosis.SampleCount,
            EnabledSampleCount: diagnosis.EnabledSampleCount,
            Findings: diagnosis.Findings,
            CaptureGuidance: diagnosis.CaptureGuidance,
            Summary: diagnosis.Summary,
            Narrative: finalNarrative,
            ProviderId: providerId,
            ModelVersion: modelVersion,
            AiUsed: aiUsed,
            AuditTraceId: traceId,
            CreatedAt: now);
    }

    private static string NormalizeKind(string kind)
    {
        var trimmed = kind.Trim();
        if (trimmed.Equals("Intrinsics", StringComparison.OrdinalIgnoreCase)) return "Intrinsics";
        if (trimmed.Equals("HandEye", StringComparison.OrdinalIgnoreCase)) return "HandEye";
        if (trimmed.Equals("HandEye3D", StringComparison.OrdinalIgnoreCase)) return "HandEye3D";
        throw new ApiValidationException($"不支持的标定类型 '{kind}'，仅支持 Intrinsics、HandEye 或 HandEye3D。");
    }

    private sealed record DiagnosisResult(
        int SampleCount,
        int EnabledSampleCount,
        IReadOnlyList<CalibrationAiFinding> Findings,
        IReadOnlyList<string> CaptureGuidance,
        string Summary,
        string LocalNarrative,
        Dictionary<string, object?> Metrics);

    private static DiagnosisResult AnalyzeIntrinsics(CalibrationIntrinsicsWizard.SessionState state)
    {
        var findings = new List<CalibrationAiFinding>();
        var guidance = new List<string>();
        var metrics = new Dictionary<string, object?>();

        var totalViews = state.Views.Count;
        var enabledViews = state.Views.Where(v => v.Enabled).ToList();
        var enabledCount = enabledViews.Count;
        metrics["cameraModel"] = state.CameraModel;
        metrics["imageWidth"] = state.ImageWidth;
        metrics["imageHeight"] = state.ImageHeight;

        // 1. 样本数量检查
        if (enabledCount == 0)
        {
            findings.Add(new CalibrationAiFinding(
                "Critical",
                "InsufficientSamples",
                "尚无可用标定视图",
                $"当前会话共 {totalViews} 组视图，但启用视图为 0，无法求解相机内参。"));
        }
        else if (enabledCount < 5)
        {
            findings.Add(new CalibrationAiFinding(
                "Critical",
                "InsufficientSamples",
                "有效标定视图过少",
                $"当前仅启用 {enabledCount} 组视图，低于稳定求解所需的最低建议量（8~20 组），焦距与主点容易过拟合。"));
        }
        else if (enabledCount < 8)
        {
            findings.Add(new CalibrationAiFinding(
                "Warning",
                "InsufficientSamples",
                "有效标定视图偏少",
                $"当前启用 {enabledCount} 组视图，建议补充至 8~20 组以提升畸变系数与主点估计稳定性。"));
        }

        // 2. 视场分布与倾斜角分析
        var occupiedCells = 0;
        var missingRegions = new List<string>();
        double meanSkew = 0;
        double maxSkew = 0;
        double meanCoverage = 0;

        if (enabledCount > 0 && state.ImageWidth is int width && state.ImageHeight is int height && width >= 16 && height >= 16)
        {
            var occupied = new bool[3, 3];
            var skews = new List<double>(enabledCount);
            var coverages = new List<double>(enabledCount);

            foreach (var entry in enabledViews)
            {
                var pts = entry.View.ImagePoints;
                if (pts is null || pts.Count == 0) continue;

                var cx = pts.Average(p => p[0]) / Math.Max(1, width - 1);
                var cy = pts.Average(p => p[1]) / Math.Max(1, height - 1);
                var gx = Math.Clamp((int)(cx * 3), 0, 2);
                var gy = Math.Clamp((int)(cy * 3), 0, 2);
                occupied[gy, gx] = true;

                skews.Add(CalibrationPoseHints.PerspectiveSkew(pts));
                coverages.Add(Math.Min(entry.Quality.CoverageX, entry.Quality.CoverageY));
            }

            string[] cellLabels =
            [
                "左上角", "上边缘", "右上角",
                "左边缘", "中心区域", "右边缘",
                "左下角", "下边缘", "右下角"
            ];
            for (var gy = 0; gy < 3; gy++)
            {
                for (var gx = 0; gx < 3; gx++)
                {
                    if (occupied[gy, gx]) occupiedCells++;
                    else missingRegions.Add(cellLabels[gy * 3 + gx]);
                }
            }

            meanSkew = skews.Count > 0 ? skews.Average() : 0;
            maxSkew = skews.Count > 0 ? skews.Max() : 0;
            meanCoverage = coverages.Count > 0 ? coverages.Average() : 0;

            metrics["occupiedGridCells"] = occupiedCells;
            metrics["meanPerspectiveSkew"] = Math.Round(meanSkew, 4);
            metrics["maxPerspectiveSkew"] = Math.Round(maxSkew, 4);
            metrics["meanBoardCoverage"] = Math.Round(meanCoverage, 4);

            if (occupiedCells <= 3 || (enabledCount >= 5 && occupiedCells < 5))
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "ConcentratedDistribution",
                    "标定板视图分布过于集中",
                    $"3×3 视场网格仅覆盖 {occupiedCells}/9 个区域，缺少 {string.Join("、", missingRegions.Take(4))} 等边缘位置，边缘畸变约束不足。"));
            }

            if (meanCoverage > 0 && meanCoverage < 0.22)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "LowBoardCoverage",
                    "标定板在画面中占比偏小",
                    $"启用视图的最小轴向覆盖率均值为 {meanCoverage:P1}（建议 ≥ 25%），建议将标定板适当靠近相机或更换更大标定板。"));
            }

            if (maxSkew < 0.12 || meanSkew < 0.08)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "MissingHighTilt",
                    "缺少大倾斜角度视图",
                    $"当前视图透视倾斜度偏低（均值 {meanSkew:0.000}，最大 {maxSkew:0.000}），接近正对拍摄会导致焦距 fx/fy 与外参耦合，难以准确解耦。"));
            }
        }
        else if (enabledCount > 0)
        {
            var skews = enabledViews
                .Where(v => v.View.ImagePoints is { Count: >= 4 })
                .Select(v => CalibrationPoseHints.PerspectiveSkew(v.View.ImagePoints))
                .ToList();
            if (skews.Count > 0)
            {
                meanSkew = skews.Average();
                maxSkew = skews.Max();
                metrics["meanPerspectiveSkew"] = Math.Round(meanSkew, 4);
                metrics["maxPerspectiveSkew"] = Math.Round(maxSkew, 4);
                if (maxSkew < 0.12 || meanSkew < 0.08)
                {
                    findings.Add(new CalibrationAiFinding(
                        "Warning",
                        "MissingHighTilt",
                        "缺少大倾斜角度视图",
                        $"当前视图透视倾斜度偏低（均值 {meanSkew:0.000}，最大 {maxSkew:0.000}），建议增加 25°~45° 倾斜姿态。"));
                }
            }
        }

        // 3. 清晰度与弱视图检查
        var blurryCount = enabledViews.Count(v =>
            v.Quality.Verdict == CalibrationViewQuality.Verdict.Fail
            || (state.Board.MinBlurVariance > 0 && v.Quality.BlurVariance < state.Board.MinBlurVariance)
            || v.Quality.BlurVariance is > 0 and < 50);
        if (blurryCount > 0)
        {
            metrics["blurryEnabledViews"] = blurryCount;
            findings.Add(new CalibrationAiFinding(
                "Warning",
                "BlurryViews",
                "存在清晰度偏低或未通过质检的启用视图",
                $"共有 {blurryCount} 组已启用视图存在模糊或质检告警，可能拉高角点亚像素定位噪声。"));
        }

        // 4. 重投影误差 / RMS 与畸变残差检查
        if (state.Model is { } model)
        {
            metrics["rmsPx"] = Math.Round(model.Rms, 4);
            if (model.Rms > 1.0)
            {
                findings.Add(new CalibrationAiFinding(
                    "Critical",
                    "HighReprojectionError",
                    "重投影 RMS 误差超标",
                    $"当前重投影 RMS = {model.Rms:0.000} px（超过 1.0 px 警戒阈值），建议剔除高残差离群视图并重新检查标定板平面度与对焦。"));
            }
            else if (model.Rms > 0.5)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "HighReprojectionError",
                    "重投影 RMS 误差偏高",
                    $"当前重投影 RMS = {model.Rms:0.000} px（建议控制在 0.5 px 以内），建议检查是否存在运动模糊或边缘离群视图。"));
            }

            if (model.DistCoeffs is { Length: > 0 })
            {
                var maxAbsDist = model.DistCoeffs.Max(Math.Abs);
                metrics["maxAbsDistCoeff"] = Math.Round(maxAbsDist, 4);
                var k1 = Math.Abs(model.DistCoeffs[0]);
                var k2 = model.DistCoeffs.Length > 1 ? Math.Abs(model.DistCoeffs[1]) : 0;
                if (k1 > 0.8 || k2 > 1.5)
                {
                    findings.Add(new CalibrationAiFinding(
                        "Warning",
                        "DistortionResidual",
                        "径向畸变系数幅值较大",
                        $"检测到较大径向畸变参数（|k1|={k1:0.000}, |k2|={k2:0.000}），若非广角/鱼眼镜头，通常提示边缘视场采样不足或高阶畸变过拟合。"));
                }
            }
        }
        else if (enabledCount >= 3)
        {
            findings.Add(new CalibrationAiFinding(
                "Info",
                "NotSolvedYet",
                "尚未执行内参求解",
                "当前已有足够视图但尚未运行内参求解，建议补全视场边缘与倾斜视图后执行求解以验证 RMS。"));
        }

        if (TryParseSummaryObject(state.LastSolveSummary, out var summaryRoot))
        {
            var worstViewRms = TryGetDouble(summaryRoot, "worstViewRms");
            var worstViewIndex = TryGetInt(summaryRoot, "worstViewIndex");
            var outlierViewIndex = TryGetInt(summaryRoot, "outlierViewIndex");
            var heldOutEdgeRms = TryGetDouble(summaryRoot, "heldOutEdgeRms");

            if (worstViewRms is double wRms) metrics["worstViewRmsPx"] = Math.Round(wRms, 4);
            if (heldOutEdgeRms is double edgeRms) metrics["heldOutEdgeRmsPx"] = Math.Round(edgeRms, 4);

            if (worstViewRms is double worst && state.Model is not null && (worst > 1.5 || worst > state.Model.Rms * 2.5))
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "OutlierViewDetected",
                    "存在高残差离群视图",
                    $"单视图最大重投影误差为 {worst:0.000} px（视图索引 #{worstViewIndex?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
                    + (outlierViewIndex is int oi ? $"，建议关注离群视图 #{oi}" : string.Empty)
                    + "），建议禁用该离群视图后重新求解。"));
                guidance.Add($"先禁用或重采高残差离群视图（#{worstViewIndex ?? outlierViewIndex ?? 0}），再复核整体 RMS。");
            }

            if (heldOutEdgeRms is double eRms && eRms > 1.0)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "DistortionResidual",
                    "留一验证边缘区域重投影残差偏大",
                    $"边缘留一验证 RMS = {eRms:0.000} px（超过 1.0 px），说明视场边缘畸变外推误差较大。"));
            }
        }

        // 5. 生成补采引导
        if (enabledCount == 0)
        {
            guidance.Add("第 1 步：将标定板置于视场中心且基本正对相机（占画面 35%~50%），采集首张基准视图。");
            guidance.Add("第 2 步：依次移动标定板至左上、右上、左下、右下四个角落并保持完整角点可见，各采 1~2 张。");
            guidance.Add("第 3 步：在中心与边缘位置分别绕 X/Y 轴倾斜 25°~45° 补采 4~6 张，使总有效视图达到 8~16 组。");
        }
        else
        {
            if (missingRegions.Count > 0)
            {
                var targets = string.Join("、", missingRegions.Take(4));
                guidance.Add($"将标定板移动至当前未覆盖的视场区域（优先：{targets}），确保全部角点落在画面内并补采。");
            }
            if (maxSkew < 0.12 || meanSkew < 0.08)
            {
                guidance.Add("增加大倾斜姿态：分别绕水平轴与垂直轴倾斜 25°~45° 补采 3~4 组透视变化明显的视图。");
            }
            if (enabledCount < 8)
            {
                guidance.Add($"当前有效视图 {enabledCount} 组，建议再补采 {8 - enabledCount}~{12 - enabledCount} 组不同位置与倾角的清晰视图。");
            }
            if (blurryCount > 0)
            {
                guidance.Add("对清晰度偏低的视图建议固定相机支架或缩短曝光时间后重新采集，避免运动模糊。");
            }
        }

        if (findings.Count == 0)
        {
            findings.Add(new CalibrationAiFinding(
                "Info",
                "Healthy",
                "内参标定样本与误差表现良好",
                $"当前 {enabledCount} 组视图覆盖 {occupiedCells}/9 视场网格，未检测到明显异常。"));
            guidance.Add("当前标定质量良好；如需进一步降低边缘畸变残差，可在四角补充 1~2 组大倾角视图。");
        }

        var summary = BuildSummary("相机内参", enabledCount, totalViews, findings);
        var narrative = BuildLocalNarrative("相机内参标定", state.SessionId, totalViews, enabledCount, findings, guidance);
        return new DiagnosisResult(totalViews, enabledCount, findings, guidance, summary, narrative, metrics);
    }

    private static DiagnosisResult AnalyzeHandEye2D(HandEyeWizardSessionDocument document)
    {
        var findings = new List<CalibrationAiFinding>();
        var guidance = new List<string>();
        var metrics = new Dictionary<string, object?> { ["mode"] = document.Mode };

        HandEyeRequest? parsed = null;
        try
        {
            parsed = JsonSerializer.Deserialize<HandEyeRequest>(document.SamplesJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            findings.Add(new CalibrationAiFinding(
                "Critical",
                "InvalidSamples",
                "手眼标定样本 JSON 解析失败",
                $"无法解析会话中的样本数据：{ex.Message}"));
        }

        var samples = parsed?.Samples?.Where(s => s is not null).ToList() ?? [];
        var count = samples.Count;

        if (count < 4)
        {
            findings.Add(new CalibrationAiFinding(
                "Critical",
                "InsufficientSamples",
                "平面手眼标定样本数不足",
                $"当前仅 {count} 组位姿对，平面手眼求解至少需要 4 组（工程建议 9~16 组）。"));
        }
        else if (count < 9)
        {
            findings.Add(new CalibrationAiFinding(
                "Warning",
                "InsufficientSamples",
                "平面手眼样本数偏少",
                $"当前共 {count} 组位姿对，建议补充至 9~16 组以抑制机器人定位与视觉提取随机噪声。"));
        }

        if (count >= 2)
        {
            var minX = samples.Min(s => s.Robot.X);
            var maxX = samples.Max(s => s.Robot.X);
            var minY = samples.Min(s => s.Robot.Y);
            var maxY = samples.Max(s => s.Robot.Y);
            var spanX = maxX - minX;
            var spanY = maxY - minY;
            var spanDiag = Math.Sqrt(spanX * spanX + spanY * spanY);

            var angles = samples.Select(s => NormalizeAngleDeg(s.Robot.ThetaDeg)).OrderBy(a => a).ToList();
            var maxAngleGap = 0.0;
            for (var i = 1; i < angles.Count; i++)
                maxAngleGap = Math.Max(maxAngleGap, angles[i] - angles[i - 1]);
            maxAngleGap = Math.Max(maxAngleGap, 360.0 - (angles[^1] - angles[0]));
            var angleCoverageDeg = 360.0 - maxAngleGap;

            metrics["robotSpanX"] = Math.Round(spanX, 3);
            metrics["robotSpanY"] = Math.Round(spanY, 3);
            metrics["robotSpanDiag"] = Math.Round(spanDiag, 3);
            metrics["robotAngleSpanDeg"] = Math.Round(angleCoverageDeg, 2);

            if (spanDiag < 20.0 || spanX < 10.0 || spanY < 10.0)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "ConcentratedDistribution",
                    "机器人平面平移覆盖范围过小",
                    $"当前 X 跨度={spanX:0.0}，Y 跨度={spanY:0.0}（对角线 {spanDiag:0.0}），采样点过于集中，易放大平移外参误差。"));
                guidance.Add("在工作视野内拉开机器人 X/Y 平移行程（建议覆盖有效视场的 60% 以上，形成网格状分布）。");
            }

            if (angleCoverageDeg < 20.0)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "InsufficientRotationAxis",
                    "平面旋转角度变化不足",
                    $"当前机器人端旋转角度覆盖仅约 {angleCoverageDeg:0.0}°，旋转激励不足会导致旋转中心与相机偏移难以解耦。"));
                guidance.Add("在多个位置分别增加 ±25°~±60° 的末端旋转姿态，避免仅做纯平移运动。");
            }

            var nearCoincident = 0;
            for (var i = 0; i < count; i++)
            {
                for (var j = i + 1; j < count; j++)
                {
                    var dx = samples[i].Robot.X - samples[j].Robot.X;
                    var dy = samples[i].Robot.Y - samples[j].Robot.Y;
                    var dTheta = Math.Abs(ShortestAngleDiffDeg(samples[i].Robot.ThetaDeg, samples[j].Robot.ThetaDeg));
                    if (Math.Sqrt(dx * dx + dy * dy) < 2.0 && dTheta < 2.0)
                        nearCoincident++;
                }
            }

            if (nearCoincident > 0)
            {
                metrics["nearCoincidentPairs"] = nearCoincident;
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "CoincidentPoses",
                    "存在近似重合的采样姿态",
                    $"检测到 {nearCoincident} 对位姿差异过小的样本（位移 < 2 且转角 < 2°），冗余重合姿态无助于提升条件数。"));
                guidance.Add("剔除或替换间距过近的重复姿态，改为在未覆盖象限补采。");
            }
        }

        if (TryParseSummaryString(document.LastSolveSummaryJson, out var summaryRoot))
        {
            var transRms = TryGetDouble(summaryRoot, "translationRms");
            var angleRms = TryGetDouble(summaryRoot, "angleRmsDeg");
            var maxTrans = TryGetDouble(summaryRoot, "maxTranslationError");
            var maxAngle = TryGetDouble(summaryRoot, "maxAngleErrorDeg");
            var worstIdx = TryGetInt(summaryRoot, "worstSampleIndex");
            var converged = TryGetBool(summaryRoot, "converged");

            if (transRms is double tr) metrics["translationRms"] = Math.Round(tr, 4);
            if (angleRms is double ar) metrics["angleRmsDeg"] = Math.Round(ar, 4);

            if (converged == false)
            {
                findings.Add(new CalibrationAiFinding(
                    "Critical",
                    "SolveNotConverged",
                    "手眼标定求解未收敛",
                    "最近一次求解未能收敛，请检查机器人坐标系与视觉坐标系单位/旋转方向定义是否一致。"));
            }

            if ((transRms is double t && t > 1.0) || (maxTrans is double mt && mt > 2.0))
            {
                var severity = (transRms ?? 0) > 2.0 || (maxTrans ?? 0) > 5.0 ? "Critical" : "Warning";
                findings.Add(new CalibrationAiFinding(
                    severity,
                    "HighHandEyeResidual",
                    "手眼平移残差超标",
                    $"平移 RMS={transRms?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}，最大平移误差={maxTrans?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}（最差样本 #{worstIdx?.ToString(CultureInfo.InvariantCulture) ?? "?"}）。"));
                guidance.Add($"核对最差样本 #{worstIdx ?? 0} 的机器人读数与视觉靶标坐标，或启用 Huber/Tukey 鲁棒核剔除异常点。");
            }

            if ((angleRms is double a && a > 0.5) || (maxAngle is double ma && ma > 1.0))
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "HighHandEyeResidual",
                    "手眼角度残差偏高",
                    $"角度 RMS={angleRms?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}°，最大角度误差={maxAngle?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}°。"));
            }
        }
        else if (count >= 4)
        {
            findings.Add(new CalibrationAiFinding(
                "Info",
                "NotSolvedYet",
                "尚未保存平面手眼求解结果",
                "当前会话包含样本但暂无求解摘要，建议运行一次求解以获取样本级残差与条件数。"));
        }

        if (count < 9)
        {
            guidance.Add($"建议在视野四角与中心位置补充姿态（当前 {count} 组，目标 9~16 组），并确保每组之间兼具平移与 ≥15° 的转角变化。");
        }

        if (findings.Count == 0)
        {
            findings.Add(new CalibrationAiFinding(
                "Info",
                "Healthy",
                "平面手眼标定样本与残差表现良好",
                $"当前 {count} 组样本在平移与旋转维度均有较好覆盖，未见明显残差异常。"));
            guidance.Add("当前采样分布与残差良好，可直接保存为标定资产或执行留一复核。");
        }

        var summary = BuildSummary("平面手眼", count, count, findings);
        var narrative = BuildLocalNarrative("平面手眼标定", document.SessionId, count, count, findings, guidance);
        return new DiagnosisResult(count, count, findings, guidance, summary, narrative, metrics);
    }

    private static DiagnosisResult AnalyzeHandEye3D(HandEye3DWizardSessionDocument document)
    {
        var findings = new List<CalibrationAiFinding>();
        var guidance = new List<string>();
        var metrics = new Dictionary<string, object?>
        {
            ["mode"] = document.Mode,
            ["method"] = document.Method
        };

        HandEye3DRequest? parsed = null;
        try
        {
            parsed = JsonSerializer.Deserialize<HandEye3DRequest>(document.SamplesJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            findings.Add(new CalibrationAiFinding(
                "Critical",
                "InvalidSamples",
                "3D 手眼标定样本 JSON 解析失败",
                $"无法解析会话中的 3D 样本数据：{ex.Message}"));
        }

        var samples = parsed?.Samples?
            .Where(s => s is not null && s.RobotToBase is { Length: 16 } && s.TargetToCamera is { Length: 16 })
            .ToList() ?? [];
        var count = samples.Count;

        if (count < 5)
        {
            findings.Add(new CalibrationAiFinding(
                "Critical",
                "InsufficientSamples",
                "3D 手眼标定样本过少",
                $"当前仅 {count} 组有效 4×4 齐次变换样本，3D 手眼求解至少需要 5 组（工程建议 12~20 组）。"));
        }
        else if (count < 12)
        {
            findings.Add(new CalibrationAiFinding(
                "Warning",
                "InsufficientSamples",
                "3D 手眼样本偏少",
                $"当前共 {count} 组样本，建议补充至 12~20 组以提升旋转与平移分量抗噪能力。"));
        }

        if (count >= 2)
        {
            var indices = Enumerable.Range(0, count).ToArray();
            var coverage = HandEye3DInsights.AnalyzeCoverage(samples, indices);
            metrics["rotationAxisCount"] = coverage.AxisCount;
            metrics["rotationMotionCount"] = coverage.MotionCount;
            metrics["maxAxisSeparationDeg"] = Math.Round(coverage.MaxSeparationDeg, 2);
            metrics["singleAxisDegenerate"] = coverage.SingleAxis;

            if (coverage.SingleAxis || !coverage.Valid)
            {
                var severity = count >= 3 && (coverage.SingleAxis || coverage.AxisCount <= 1) ? "Critical" : "Warning";
                findings.Add(new CalibrationAiFinding(
                    severity,
                    "InsufficientRotationAxis",
                    "3D 旋转轴变化不足（存在退化风险）",
                    $"有效旋转运动 {coverage.MotionCount} 次，聚类出 {coverage.AxisCount} 个独立旋转轴（最大轴间夹角 {coverage.MaxSeparationDeg:0.0}°）。AX=XB 方程要求至少 2 个不平行旋转轴才能唯一求解。"));
                guidance.Add("绕至少 2~3 个相互正交（夹角 ≥ 30°）的轴进行倾斜旋转：例如在保持靶标入镜的前提下，分别执行俯仰（Pitch）、横滚（Roll）与偏航（Yaw）组合姿态。");
            }
            else if (coverage.MaxSeparationDeg < 25.0)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "InsufficientRotationAxis",
                    "多旋转轴间夹角偏小",
                    $"虽然检测到 {coverage.AxisCount} 个旋转轴，但最大轴间夹角仅 {coverage.MaxSeparationDeg:0.0}°，方程条件数较差。"));
                guidance.Add("增加与当前主旋转轴夹角 ≥ 35° 的大角度侧倾姿态，提升旋转求解稳定性。");
            }

            var maxRotAngle = coverage.Axes.Count > 0 ? coverage.Axes.Max(a => a.MaxAngleDeg) : 0;
            metrics["maxRotationAngleDeg"] = Math.Round(maxRotAngle, 2);
            if (maxRotAngle > 0 && maxRotAngle < 15.0)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "MissingHighTilt",
                    "单次姿态旋转幅值偏小",
                    $"样本最大相对转角仅 {maxRotAngle:0.0}°，小角度旋转会显著放大平移外参误差，建议单轴倾斜 20°~45°。"));
                guidance.Add("将每组姿态的倾斜角度增大至 20°~45°，避免仅做微小角度微调。");
            }

            // 空间平移覆盖检查
            var xs = samples.Select(s => s.RobotToBase[3]).ToArray();
            var ys = samples.Select(s => s.RobotToBase[7]).ToArray();
            var zs = samples.Select(s => s.RobotToBase[11]).ToArray();
            var dx = xs.Max() - xs.Min();
            var dy = ys.Max() - ys.Min();
            var dz = zs.Max() - zs.Min();
            var spanDiag = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            metrics["translationSpanX"] = Math.Round(dx, 2);
            metrics["translationSpanY"] = Math.Round(dy, 2);
            metrics["translationSpanZ"] = Math.Round(dz, 2);
            metrics["translationSpanDiag"] = Math.Round(spanDiag, 2);

            if (spanDiag < 50.0)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "ConcentratedDistribution",
                    "机器人 3D 平移空间跨度偏小",
                    $"空间平移包络对角线仅 {spanDiag:0.0} {document.Unit}（ΔX={dx:0.0}, ΔY={dy:0.0}, ΔZ={dz:0.0}），建议在 X/Y/Z 三个方向扩大运动范围。"));
                guidance.Add("在工作空间内同时改变 X、Y 与 Z 高度（例如拉远/拉近工作距 15%~30%），避免所有采样处于同一平面。");
            }
            else if (Math.Min(dx, Math.Min(dy, dz)) < 5.0)
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "ConcentratedDistribution",
                    "采样位置近似共面（单轴高度变化不足）",
                    $"机器人位置在某个坐标轴变化极小（ΔX={dx:0.0}, ΔY={dy:0.0}, ΔZ={dz:0.0}），建议补充不同高度层的拍摄姿态。"));
                guidance.Add("补充 2~3 个不同 Z 高度层的采图姿态，消除共面分布约束退化。");
            }
        }

        if (TryParseSummaryString(document.LastSolveSummaryJson, out var summaryRoot))
        {
            var transRms = TryGetDouble(summaryRoot, "translationRms");
            var rotRms = TryGetDouble(summaryRoot, "rotationRmsDeg");
            var maxTrans = TryGetDouble(summaryRoot, "maxTranslationError");
            var maxRot = TryGetDouble(summaryRoot, "maxRotationErrorDeg");
            var crossTrans = TryGetDouble(summaryRoot, "crossCheckTranslationDelta");
            var crossRot = TryGetDouble(summaryRoot, "crossCheckAngleDeltaDeg");

            if (transRms is double tr) metrics["translationRms"] = Math.Round(tr, 4);
            if (rotRms is double rr) metrics["rotationRmsDeg"] = Math.Round(rr, 4);

            if ((transRms is double t && t > 2.0) || (maxTrans is double mt && mt > 4.0))
            {
                findings.Add(new CalibrationAiFinding(
                    (transRms ?? 0) > 5.0 ? "Critical" : "Warning",
                    "HighHandEyeResidual",
                    "3D 手眼平移残差超标",
                    $"平移 RMS={transRms?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"} {document.Unit}，最大平移误差={maxTrans?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}。"));
                guidance.Add("建议开启离群点剔除（OutlierRejection）并复核高误差样本的靶标外参提取精度。");
            }

            if ((rotRms is double r && r > 1.0) || (maxRot is double mr && mr > 2.0))
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "HighHandEyeResidual",
                    "3D 手眼旋转残差偏高",
                    $"旋转 RMS={rotRms?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}°，最大旋转误差={maxRot?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}°。"));
            }

            if ((crossTrans is double ctDelta && ctDelta > 2.0) || (crossRot is double crDelta && crDelta > 1.0))
            {
                findings.Add(new CalibrationAiFinding(
                    "Warning",
                    "CrossCheckDivergence",
                    "不同手眼算法交叉校验差异较大",
                    $"主算法与交叉校验算法结果偏差 ΔT={crossTrans?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}，ΔR={crossRot?.ToString("0.000", CultureInfo.InvariantCulture) ?? "-"}°，通常说明样本激励不足或存在噪声离群点。"));
            }
        }
        else if (count >= 5)
        {
            findings.Add(new CalibrationAiFinding(
                "Info",
                "NotSolvedYet",
                "尚未保存 3D 手眼求解结果",
                "当前会话尚未执行或保存求解摘要，建议运行一次求解以获取留一闭环校验与交叉校验结果。"));
        }

        if (count < 12)
        {
            guidance.Add($"当前有效样本 {count} 组，建议补采至 12~20 组多轴多高度组合姿态后再固化资产。");
        }

        if (findings.Count == 0)
        {
            findings.Add(new CalibrationAiFinding(
                "Info",
                "Healthy",
                "3D 手眼标定样本与残差表现良好",
                $"当前 {count} 组 3D 样本覆盖多旋转轴与三维平移空间，未检测到明显退化或超标残差。"));
            guidance.Add("当前 3D 手眼标定质量良好，可直接执行留一闭环验证并保存标定资产。");
        }

        var summary = BuildSummary("3D 手眼", count, count, findings);
        var narrative = BuildLocalNarrative("3D 手眼标定", document.SessionId, count, count, findings, guidance);
        return new DiagnosisResult(count, count, findings, guidance, summary, narrative, metrics);
    }

    private static string BuildSummary(
        string kindLabel,
        int enabledCount,
        int totalCount,
        IReadOnlyList<CalibrationAiFinding> findings)
    {
        var criticalCount = findings.Count(f => f.Severity == "Critical");
        var warningCount = findings.Count(f => f.Severity == "Warning");
        return $"{kindLabel}向导诊断完成（样本 {enabledCount}/{totalCount}）：发现 {criticalCount} 项严重问题、{warningCount} 项告警。";
    }

    private static string BuildLocalNarrative(
        string kindLabel,
        string sessionId,
        int sampleCount,
        int enabledCount,
        IReadOnlyList<CalibrationAiFinding> findings,
        IReadOnlyList<string> guidance)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"【{kindLabel}诊断报告（会话 {sessionId}）】");
        sb.AppendLine($"样本统计：共 {sampleCount} 组（启用 {enabledCount} 组）。");
        sb.AppendLine("主要诊断发现：");
        foreach (var f in findings)
            sb.AppendLine($"- [{f.Severity}] {f.Title}：{f.Detail}");
        if (guidance.Count > 0)
        {
            sb.AppendLine("下一步补采建议：");
            for (var i = 0; i < guidance.Count; i++)
                sb.AppendLine($"{i + 1}. {guidance[i]}");
        }
        return sb.ToString().TrimEnd();
    }

    private async Task<(string ProviderId, string ModelVersion, bool AiUsed, string Narrative)> TryGenerateNarrativeAsync(
        bool useAiNarrative,
        string purpose,
        string userPrompt,
        string fallbackNarrative,
        List<AiToolCallRecord> toolCalls,
        CancellationToken ct)
    {
        var client = useAiNarrative ? providers.NarrativeClient : null;
        if (client is null)
            return ("local-rules", "calibration-advisor-v1", false, fallbackNarrative);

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
                return ("local-rules", "calibration-advisor-v1", false, fallbackNarrative);
            }

            var completion = await client.CompleteAsync(new AiCompletionRequest(
                Purpose: purpose,
                SystemPrompt: SystemPrompt,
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

            return ("local-rules", "calibration-advisor-v1", false, fallbackNarrative);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            toolCalls.Add(new AiToolCallRecord("AiNarrativeClient.CompleteAsync", client.Descriptor.Id, "Fallback", sw.ElapsedMilliseconds, ex.Message));
            return ("local-rules", "calibration-advisor-v1", false, fallbackNarrative);
        }
    }

    private static bool TryParseSummaryObject(object? summary, out JsonElement root)
    {
        root = default;
        if (summary is null) return false;
        try
        {
            var json = summary as string ?? JsonSerializer.Serialize(summary, JsonOptions);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryParseSummaryString(string? summaryJson, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrWhiteSpace(summaryJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(summaryJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static double? TryGetDouble(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var v)
            ? v
            : null;

    private static int? TryGetInt(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v)
            ? v
            : null;

    private static bool? TryGetBool(JsonElement root, string name)
        => root.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : null;

    private static double NormalizeAngleDeg(double deg)
    {
        var mod = deg % 360.0;
        return mod < 0 ? mod + 360.0 : mod;
    }

    private static double ShortestAngleDiffDeg(double a, double b)
    {
        var diff = NormalizeAngleDeg(a - b);
        return diff > 180.0 ? diff - 360.0 : diff;
    }
}
