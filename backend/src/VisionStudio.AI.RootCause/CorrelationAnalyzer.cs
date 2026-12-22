namespace VisionStudio.AI.RootCause;

/// <summary>
/// 相关性分析与嫌疑排序器：
/// 明确区分“已确认原因”（如配方变更、标定变更、曝光参数变更、连续丢帧等可观测硬事件）
/// 与“相关性嫌疑”（如光照条件变化、镜头模糊、来料定位偏移、特定缺陷激增等）。
/// </summary>
public static class CorrelationAnalyzer
{
    public static IReadOnlyList<RootCauseSuspect> RankSuspects(
        ImageQualityTrendSummary trends,
        RecipeAndCalibrationAnalysis changes,
        IReadOnlyList<RootCauseEvidenceItem> allEvidence)
    {
        var suspects = new List<RootCauseSuspect>();

        // 1. 已确认原因：配方变更
        if (changes.RecipeChanges.Count > 0)
        {
            var ev = allEvidence.Where(e => e.Category == "Recipe").ToArray();
            suspects.Add(new RootCauseSuspect(
                "recipe-change",
                "配方版本变更",
                RootCauseConclusionKind.ConfirmedCause,
                0.95,
                "在 NG 率升高前检测到配方版本切换，属于已确认的系统变更事件。",
                ev,
                ["对比新旧配方版本的节点参数差异，必要时回滚至上一稳定版本。"]));
        }

        // 2. 已确认原因：标定文件变更
        if (changes.CalibrationChanges.Count > 0)
        {
            var ev = allEvidence.Where(e => e.Category == "Calibration").ToArray();
            suspects.Add(new RootCauseSuspect(
                "calibration-change",
                "标定文件或标定参数变更",
                RootCauseConclusionKind.ConfirmedCause,
                0.93,
                "在异常开始前检测到标定版本/标定文件变更，属于已确认的系统变更事件。",
                ev,
                ["核查标定重投影误差，并验证当前工位与标定资产是否匹配。"]));
        }

        // 3. 已确认原因：相机曝光参数变更
        if (changes.ExposureChanges.Count > 0 || trends.Exposure is { ChangedSignificantly: true })
        {
            var ev = allEvidence.Where(e => e.Category == "Exposure").ToArray();
            suspects.Add(new RootCauseSuspect(
                "exposure-change",
                "相机曝光参数变化",
                RootCauseConclusionKind.ConfirmedCause,
                0.92,
                "检测到相机曝光时间参数发生显著变化，直接影响成像亮度与边缘对比度。",
                ev,
                ["检查相机配置文件与配方中的曝光参数，恢复标准曝光时间。"]));
        }

        // 4. 已确认原因：相机丢帧
        if (trends.AnomalyDroppedFrames > trends.BaselineDroppedFrames && trends.AnomalyDroppedFrames > 0)
        {
            var ev = allEvidence.Where(e => e.Category == "FrameLoss").ToArray();
            suspects.Add(new RootCauseSuspect(
                "camera-frame-loss",
                "相机出现丢帧",
                RootCauseConclusionKind.ConfirmedCause,
                0.90,
                $"异常阶段累计丢帧 {trends.AnomalyDroppedFrames} 帧（基线 {trends.BaselineDroppedFrames} 帧）。",
                ev,
                ["检查网口带宽/网卡缓冲区、PTP 同步与触发线缆稳定性。"]));
        }

        // 5. 相关性嫌疑：光照条件变化（亮度下降 + 边缘强度/圆拟合有效点下降，且曝光未变）
        if (trends.MeanBrightness is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 })
        {
            var ev = allEvidence.Where(e => e.Category is "Brightness" or "EdgeStrength" or "CircleInliers").ToArray();
            var confidence = 0.72;
            if (trends.EdgeStrength is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 }) confidence += 0.10;
            if (trends.CircleInliers is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 }) confidence += 0.08;
            suspects.Add(new RootCauseSuspect(
                "lighting-degradation",
                "光照条件变化",
                RootCauseConclusionKind.CorrelatedSuspect,
                Math.Min(0.92, confidence),
                "图像平均亮度与边缘/拟合特征同步显著下降，但相机曝光参数未变化，高度疑似外部照明或光路问题（相关性推断，需现场确认）。",
                ev,
                ["建议优先检查光源控制器、光源位置及镜头污染情况。"]));
        }

        // 6. 相关性嫌疑：图像清晰度/对焦退化
        if (trends.Sharpness is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 })
        {
            var ev = allEvidence.Where(e => e.Category is "Sharpness" or "EdgeStrength").ToArray();
            suspects.Add(new RootCauseSuspect(
                "focus-or-lens-degradation",
                "图像清晰度下降（失焦或镜头污染）",
                RootCauseConclusionKind.CorrelatedSuspect,
                0.80,
                "图像清晰度指标显著下降，可能导致边缘定位或缺陷检出不稳定（相关性推断）。",
                ev,
                ["检查镜头焦距锁紧环、工作距离及镜头表面油污/灰尘。"]));
        }

        // 7. 相关性嫌疑：模板匹配分数降低 / 工件位置偏移
        if (trends.TemplateMatchScore is { ChangedSignificantly: true, RelativeDeltaPercent: < 0 }
            || trends.PartOffsetMagnitude is { ChangedSignificantly: true, RelativeDeltaPercent: > 0 })
        {
            var ev = allEvidence.Where(e => e.Category is "TemplateMatch" or "PartOffset").ToArray();
            suspects.Add(new RootCauseSuspect(
                "part-shift-or-template-mismatch",
                "工件位置偏移或外观/模板匹配度下降",
                RootCauseConclusionKind.CorrelatedSuspect,
                0.78,
                "模板匹配分数下降或工件定位偏移量增大，可能由夹具松动或来料偏差引起（相关性推断）。",
                ev,
                ["检查工装夹具定位销与来料治具稳定性，核查模板匹配 ROI 范围。"]));
        }

        // 8. 相关性嫌疑：特定缺陷类型突增
        if (trends.DefectRateChanges.Count > 0)
        {
            var ev = allEvidence.Where(e => e.Category == "DefectSurge").ToArray();
            var topDefect = trends.DefectRateChanges.OrderByDescending(x => x.Value.AnomalyRate - x.Value.BaselineRate).First();
            suspects.Add(new RootCauseSuspect(
                "defect-type-surge",
                $"特定缺陷（{topDefect.Key}）集中增加",
                RootCauseConclusionKind.CorrelatedSuspect,
                0.75,
                $"缺陷 '{topDefect.Key}' 检出比例由 {topDefect.Value.BaselineRate:P1} 升至 {topDefect.Value.AnomalyRate:P1}，可能源于来料批次或上游工艺波动。",
                ev,
                [$"抽检当前批次实物确认 '{topDefect.Key}' 缺陷，排查上游加工/清洗工序。"]));
        }

        // 9. 相关性嫌疑：PLC 节拍异常
        if (trends.PlcCycleTimeMs is { ChangedSignificantly: true })
        {
            var ev = allEvidence.Where(e => e.Category == "PlcCycleTime").ToArray();
            suspects.Add(new RootCauseSuspect(
                "plc-cycle-anomaly",
                "PLC/周期节拍异常波动",
                RootCauseConclusionKind.CorrelatedSuspect,
                0.70,
                "周期节拍发生显著变化，可能伴随触发抖动或运动未到位即拍照。",
                ev,
                ["检查 PLC 触发延时、机械手到位信号稳定性及工位通信负载。"]));
        }

        return suspects
            .OrderByDescending(s => s.Confidence)
            .ThenBy(s => s.ConclusionKind == RootCauseConclusionKind.ConfirmedCause ? 0 : 1)
            .ToArray();
    }
}
