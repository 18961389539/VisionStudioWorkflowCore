namespace VisionStudio.AI.RootCause;

/// <summary>
/// 相关性分析与四级证据排序器：
/// - L1: 已检测到变化
/// - L2: 与异常存在统计相关
/// - L3: 通过历史图像回放验证
/// - L4: 通过受控复验或工程师确认（仅 L4 才可判定为 ConfirmedCause）
/// 所有嫌疑均输出可追溯的证据评分（0-100）及分项依据，不再使用黑盒固定置信度。
/// </summary>
public static class CorrelationAnalyzer
{
    public static IReadOnlyList<RootCauseSuspect> RankSuspects(
        ImageQualityTrendSummary trends,
        RecipeAndCalibrationAnalysis changes,
        IReadOnlyList<RootCauseEvidenceItem> allEvidence,
        ChangePointResult? changePoint = null,
        IReadOnlyList<ReplayVerificationResult>? replayVerifications = null,
        IReadOnlyList<RootCauseConfirmation>? confirmations = null)
    {
        var suspects = new List<RootCauseSuspect>();

        // 1. 配方版本变更（仅异常发生前窗口）
        if (changes.RecipeChanges.Count > 0)
        {
            var ev = allEvidence.Where(e => e.Category == "Recipe").ToArray();
            suspects.Add(BuildSuspect(
                suspectId: "recipe-change",
                title: "配方版本变更",
                baseExplanation: "在 NG 率升高前检测到配方版本切换，属于异常前系统变更事件（需结合统计相关性与回放/复验确认因果）。",
                supportingEvidence: ev,
                recommendedActions:
                [
                    "使用旧配方重新回放同一批异常图像，验证 NG 率是否改善（L3 验证）。",
                    "对比新旧配方版本的节点参数差异，必要时回滚至上一稳定版本。"
                ],
                l1Points: 20,
                l1Basis: $"异常前检测到 {changes.RecipeChanges.Count} 条配方变更记录",
                corroborationPoints: trends.DefectRateChanges.Count > 0 ? 5 : 0,
                corroborationBasis: trends.DefectRateChanges.Count > 0 ? "伴随特定缺陷检出比例变化" : null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 2. 标定文件变更（仅异常发生前窗口）
        if (changes.CalibrationChanges.Count > 0)
        {
            var ev = allEvidence.Where(e => e.Category == "Calibration").ToArray();
            suspects.Add(BuildSuspect(
                suspectId: "calibration-change",
                title: "标定文件或标定参数变更",
                baseExplanation: "在异常开始前检测到标定版本/标定文件变更，属于异常前系统变更事件。",
                supportingEvidence: ev,
                recommendedActions:
                [
                    "使用原标定文件回放异常图像，验证定位与检出是否恢复（L3 验证）。",
                    "核查标定重投影误差，并验证当前工位与标定资产是否匹配。"
                ],
                l1Points: 20,
                l1Basis: $"异常前检测到 {changes.CalibrationChanges.Count} 条标定变更记录",
                corroborationPoints: trends.PartOffsetMagnitude is { ChangedSignificantly: true } ? 5 : 0,
                corroborationBasis: trends.PartOffsetMagnitude is { ChangedSignificantly: true } ? "伴随工件定位偏移量显著变化" : null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 3. 相机曝光参数变更
        if (changes.ExposureChanges.Count > 0 || trends.Exposure is { ChangedSignificantly: true })
        {
            var ev = allEvidence.Where(e => e.Category == "Exposure").ToArray();
            var hasBrightnessCorroboration = trends.MeanBrightness is { ChangedSignificantly: true };
            suspects.Add(BuildSuspect(
                suspectId: "exposure-change",
                title: "相机曝光参数变化",
                baseExplanation: "检测到相机曝光时间参数发生显著变化，可能直接影响成像亮度与边缘对比度。",
                supportingEvidence: ev,
                recommendedActions:
                [
                    "检查相机配置文件与配方中的曝光参数，确认是否被调整。",
                    "使用基线曝光参数回放异常图像或在受控条件下复验。"
                ],
                l1Points: changes.ExposureChanges.Count > 0 ? 20 : 16,
                l1Basis: changes.ExposureChanges.Count > 0 ? "异常前存在曝光参数变更事件" : $"曝光均值变化 {trends.Exposure?.RelativeDeltaPercent:+0.#;-0.#;0}%",
                corroborationPoints: hasBrightnessCorroboration ? 5 : 0,
                corroborationBasis: hasBrightnessCorroboration ? "图像平均亮度同步显著变化" : null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 4. 相机增益参数变更
        if (changes.GainChanges.Count > 0 || trends.Gain is { ChangedSignificantly: true })
        {
            var ev = allEvidence.Where(e => e.Category == "Gain").ToArray();
            var hasBrightnessCorroboration = trends.MeanBrightness is { ChangedSignificantly: true };
            suspects.Add(BuildSuspect(
                suspectId: "gain-change",
                title: "相机增益参数变化",
                baseExplanation: "检测到相机增益参数发生显著变化，可能改变图像信噪比与灰度分布。",
                supportingEvidence: ev,
                recommendedActions:
                [
                    "核查相机增益配置与配方参数，确认是否存在误调或自动增益波动。",
                    "对比基线增益下的图像噪声与检出结果。"
                ],
                l1Points: changes.GainChanges.Count > 0 ? 20 : 16,
                l1Basis: changes.GainChanges.Count > 0 ? "异常前存在增益变更事件" : $"增益均值变化 {trends.Gain?.RelativeDeltaPercent:+0.#;-0.#;0}%",
                corroborationPoints: hasBrightnessCorroboration ? 5 : 0,
                corroborationBasis: hasBrightnessCorroboration ? "图像平均亮度同步显著变化" : null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 5. 相机丢帧
        if (trends.AnomalyDroppedFrames > trends.BaselineDroppedFrames && trends.AnomalyDroppedFrames > 0)
        {
            var ev = allEvidence.Where(e => e.Category == "FrameLoss").ToArray();
            suspects.Add(BuildSuspect(
                suspectId: "camera-frame-loss",
                title: "相机出现丢帧",
                baseExplanation: $"异常阶段累计丢帧 {trends.AnomalyDroppedFrames} 帧（基线 {trends.BaselineDroppedFrames} 帧）。",
                supportingEvidence: ev,
                recommendedActions: ["检查网口带宽/网卡缓冲区、PTP 同步与触发线缆稳定性。"],
                l1Points: 18,
                l1Basis: $"异常阶段丢帧数由 {trends.BaselineDroppedFrames} 升至 {trends.AnomalyDroppedFrames}",
                corroborationPoints: trends.PlcCycleTimeMs is { ChangedSignificantly: true } ? 4 : 0,
                corroborationBasis: trends.PlcCycleTimeMs is { ChangedSignificantly: true } ? "伴随周期节拍波动" : null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 6. 光照条件变化（光源亮度衰减）
        if (trends.MeanBrightness is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 })
        {
            var ev = allEvidence.Where(e => e.Category is "Brightness" or "EdgeStrength" or "CircleInliers").ToArray();
            var corrPts = 0;
            var corrReasons = new List<string>();
            if (trends.EdgeStrength is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 })
            {
                corrPts += 4;
                corrReasons.Add("边缘强度同步下降");
            }
            if (trends.CircleInliers is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 })
            {
                corrPts += 4;
                corrReasons.Add("圆拟合有效点同步减少");
            }
            if (trends.Exposure is { ChangedSignificantly: false } && trends.Gain is not { ChangedSignificantly: true })
            {
                corrPts += 2;
                corrReasons.Add("曝光与增益未变");
            }

            suspects.Add(BuildSuspect(
                suspectId: "lighting-degradation",
                title: "光照条件变化",
                baseExplanation: "图像平均亮度与边缘/拟合特征同步显著下降，高度疑似外部照明衰减或光路遮挡污染（相关性推断，需现场确认）。",
                supportingEvidence: ev,
                recommendedActions: ["建议优先检查光源控制器电流/亮度衰减、光源位置及镜头污染情况。"],
                l1Points: 16,
                l1Basis: $"图像平均亮度变化 {trends.MeanBrightness.RelativeDeltaPercent:+0.#;-0.#;0}%",
                corroborationPoints: Math.Min(10, corrPts),
                corroborationBasis: corrReasons.Count > 0 ? string.Join("、", corrReasons) : null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 7. 图像清晰度/对焦退化
        if (trends.Sharpness is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 })
        {
            var ev = allEvidence.Where(e => e.Category is "Sharpness" or "EdgeStrength").ToArray();
            suspects.Add(BuildSuspect(
                suspectId: "focus-or-lens-degradation",
                title: "图像清晰度下降（失焦或镜头污染）",
                baseExplanation: "图像清晰度指标显著下降，可能导致边缘定位或缺陷检出不稳定（相关性推断）。",
                supportingEvidence: ev,
                recommendedActions: ["检查镜头焦距锁紧环、工作距离及镜头表面油污/灰尘。"],
                l1Points: 16,
                l1Basis: $"图像清晰度变化 {trends.Sharpness.RelativeDeltaPercent:+0.#;-0.#;0}%",
                corroborationPoints: trends.EdgeStrength is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 } ? 5 : 0,
                corroborationBasis: trends.EdgeStrength is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 } ? "边缘强度同步下降" : null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 8. 模板匹配分数降低 / 工件位置偏移
        if (trends.TemplateMatchScore is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 }
            || trends.PartOffsetMagnitude is { ChangedSignificantly: true, RelativeDeltaPercent: > 0 })
        {
            var ev = allEvidence.Where(e => e.Category is "TemplateMatch" or "PartOffset").ToArray();
            var bothChanged = trends.TemplateMatchScore is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 }
                              && trends.PartOffsetMagnitude is { ChangedSignificantly: true, RelativeDeltaPercent: > 0 };
            suspects.Add(BuildSuspect(
                suspectId: "part-shift-or-template-mismatch",
                title: "工件位置偏移或外观/模板匹配度下降",
                baseExplanation: "模板匹配分数下降或工件定位偏移量增大，可能由夹具松动或来料偏差引起（相关性推断）。",
                supportingEvidence: ev,
                recommendedActions: ["检查工装夹具定位销与来料治具稳定性，核查模板匹配 ROI 范围。"],
                l1Points: 16,
                l1Basis: "模板匹配度或工件定位偏移量发生显著变化",
                corroborationPoints: bothChanged ? 6 : 0,
                corroborationBasis: bothChanged ? "模板匹配分数下降与工件偏移增大同时出现" : null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 9. 特定缺陷类型突增
        if (trends.DefectRateChanges.Count > 0)
        {
            var ev = allEvidence.Where(e => e.Category == "DefectSurge").ToArray();
            var topDefect = trends.DefectRateChanges.OrderByDescending(x => x.Value.AnomalyRate - x.Value.BaselineRate).First();
            suspects.Add(BuildSuspect(
                suspectId: "defect-type-surge",
                title: $"特定缺陷（{topDefect.Key}）集中增加",
                baseExplanation: $"缺陷 '{topDefect.Key}' 检出比例由 {topDefect.Value.BaselineRate:P1} 升至 {topDefect.Value.AnomalyRate:P1}，可能源于来料批次或上游工艺波动。",
                supportingEvidence: ev,
                recommendedActions: [$"抽检当前批次实物确认 '{topDefect.Key}' 缺陷，排查上游加工/清洗工序。"],
                l1Points: 15,
                l1Basis: $"缺陷 '{topDefect.Key}' 检出率上升 {(topDefect.Value.AnomalyRate - topDefect.Value.BaselineRate):P1}",
                corroborationPoints: 0,
                corroborationBasis: null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        // 10. PLC 节拍异常
        if (trends.PlcCycleTimeMs is { ChangedSignificantly: true })
        {
            var ev = allEvidence.Where(e => e.Category == "PlcCycleTime").ToArray();
            suspects.Add(BuildSuspect(
                suspectId: "plc-cycle-anomaly",
                title: "PLC/周期节拍异常波动",
                baseExplanation: "周期节拍发生显著变化，可能伴随触发抖动或运动未到位即拍照。",
                supportingEvidence: ev,
                recommendedActions: ["检查 PLC 触发延时、机械手到位信号稳定性及工位通信负载。"],
                l1Points: 15,
                l1Basis: $"PLC/周期节拍变化 {trends.PlcCycleTimeMs.RelativeDeltaPercent:+0.#;-0.#;0}%",
                corroborationPoints: 0,
                corroborationBasis: null,
                changePoint: changePoint,
                allEvidence: allEvidence,
                replayVerifications: replayVerifications,
                confirmations: confirmations));
        }

        return suspects
            .OrderByDescending(s => s.EvidenceLevel)
            .ThenByDescending(s => s.EvidenceScore)
            .ThenBy(s => s.ConclusionKind == RootCauseConclusionKind.ConfirmedCause ? 0 : 1)
            .ToArray();
    }

    private static RootCauseSuspect BuildSuspect(
        string suspectId,
        string title,
        string baseExplanation,
        IReadOnlyList<RootCauseEvidenceItem> supportingEvidence,
        IReadOnlyList<string> recommendedActions,
        int l1Points,
        string l1Basis,
        int corroborationPoints,
        string? corroborationBasis,
        ChangePointResult? changePoint,
        IReadOnlyList<RootCauseEvidenceItem> allEvidence,
        IReadOnlyList<ReplayVerificationResult>? replayVerifications,
        IReadOnlyList<RootCauseConfirmation>? confirmations)
    {
        var breakdown = new List<EvidenceScoreFactor>
        {
            new("L1 变化检测与时序先验", Math.Clamp(l1Points, 0, 20), 20, l1Basis)
        };

        // L2 统计相关性（最高 30 分）
        var l2BasePts = 0;
        string l2Basis;
        if (changePoint is { Detected: true } cp && cp.NgRateDelta >= 0.03)
        {
            l2BasePts = cp.NgRateDelta switch
            {
                >= 0.15 => 20,
                >= 0.08 => 17,
                >= 0.05 => 14,
                _ => 11
            };
            var corr = Math.Clamp(corroborationPoints, 0, 10);
            var totalL2 = Math.Min(30, l2BasePts + corr);
            l2Basis = $"NG 率由 {cp.BaselineNgRate:P1} 升至 {cp.AnomalyNgRate:P1}（+{cp.NgRateDelta:P1}）"
                      + (string.IsNullOrWhiteSpace(corroborationBasis) ? "" : $"；{corroborationBasis}");
            l2BasePts = totalL2;
        }
        else
        {
            l2Basis = "未检测到显著 NG 率统计变点（仅记录变化，暂不构成统计相关）";
        }
        breakdown.Add(new EvidenceScoreFactor("L2 统计相关性", l2BasePts, 30, l2Basis));

        // L3 历史图像回放验证（最高 25 分）
        var replay = replayVerifications?.LastOrDefault(r => string.Equals(r.SuspectId, suspectId, StringComparison.OrdinalIgnoreCase));
        var l3Pts = 0;
        string l3Basis;
        var replayVerified = false;
        if (replay is not null)
        {
            if (replay.Improved)
            {
                l3Pts = 25;
                replayVerified = true;
                l3Basis = $"回放 {replay.ReplayedSampleCount} 帧异常图像后 NG 率由 {replay.OriginalNgRate:P1} 降至 {replay.ReplayedNgRate:P1}";
            }
            else
            {
                l3Pts = 0;
                l3Basis = $"已回放 {replay.ReplayedSampleCount} 帧异常图像但 NG 率未明显改善（{replay.OriginalNgRate:P1} → {replay.ReplayedNgRate:P1}）";
            }
        }
        else
        {
            l3Basis = "尚未执行历史图像回放验证";
        }
        breakdown.Add(new EvidenceScoreFactor("L3 历史图像回放验证", l3Pts, 25, l3Basis));

        // L4 受控复验或工程师确认（最高 25 分）
        var confirmation = confirmations?.LastOrDefault(c => string.Equals(c.SuspectId, suspectId, StringComparison.OrdinalIgnoreCase));
        var l4Pts = 0;
        string l4Basis;
        if (confirmation is not null)
        {
            l4Pts = 25;
            var methodText = confirmation.Method == RootCauseConfirmationMethod.ControlledReVerification ? "受控复验" : "工程师确认";
            var by = string.IsNullOrWhiteSpace(confirmation.ConfirmedBy) ? "" : $"（{confirmation.ConfirmedBy}）";
            l4Basis = $"已通过{methodText}{by}";
        }
        else
        {
            l4Basis = "尚未通过受控复验或工程师确认";
        }
        breakdown.Add(new EvidenceScoreFactor("L4 受控复验/工程师确认", l4Pts, 25, l4Basis));

        // 确定四级证据等级与结论类型（严格门禁：仅 L4 才为 ConfirmedCause）
        EvidenceLevel level;
        RootCauseConclusionKind conclusionKind;
        if (confirmation is not null)
        {
            level = EvidenceLevel.L4_Confirmed;
            conclusionKind = RootCauseConclusionKind.ConfirmedCause;
        }
        else if (replayVerified)
        {
            level = EvidenceLevel.L3_ReplayVerified;
            conclusionKind = RootCauseConclusionKind.CorrelatedSuspect;
        }
        else if (l2BasePts > 0)
        {
            level = EvidenceLevel.L2_StatisticallyCorrelated;
            conclusionKind = RootCauseConclusionKind.CorrelatedSuspect;
        }
        else
        {
            level = EvidenceLevel.L1_ChangeDetected;
            conclusionKind = RootCauseConclusionKind.ObservedChange;
        }

        var extraEvidence = allEvidence
            .Where(e => e.Category == $"Replay:{suspectId}" || e.Category == $"Confirmation:{suspectId}")
            .ToArray();
        var mergedEvidence = extraEvidence.Length == 0
            ? supportingEvidence
            : supportingEvidence.Concat(extraEvidence).ToArray();

        var totalScore = Math.Clamp(breakdown.Sum(f => f.Points), 0, 100);
        var scoreSummary = string.Join(" + ", breakdown.Where(f => f.Points > 0).Select(f => $"{f.Name}:{f.Points}/{f.MaxPoints}"));

        return new RootCauseSuspect(
            SuspectId: suspectId,
            Title: title,
            ConclusionKind: conclusionKind,
            EvidenceLevel: level,
            EvidenceScore: totalScore,
            ScoreBreakdown: breakdown,
            ScoreSummary: scoreSummary,
            Explanation: baseExplanation,
            SupportingEvidence: mergedEvidence,
            RecommendedActions: recommendedActions);
    }
}
