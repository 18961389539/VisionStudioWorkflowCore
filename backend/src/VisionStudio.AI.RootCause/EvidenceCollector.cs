namespace VisionStudio.AI.RootCause;

/// <summary>收集并关联所有可点击跳转的结构化证据（RunId / RecipeVersion / Calibration / Alarm）。</summary>
public static class EvidenceCollector
{
    public static IReadOnlyList<RootCauseEvidenceItem> Collect(
        IReadOnlyList<RootCauseObservationSample> anomaly,
        ImageQualityTrendSummary trends,
        RecipeAndCalibrationAnalysis changes,
        IReadOnlyList<ReplayVerificationResult>? replayVerifications = null,
        IReadOnlyList<RootCauseConfirmation>? confirmations = null)
    {
        var items = new List<RootCauseEvidenceItem>();
        var representativeRun = anomaly.FirstOrDefault(s => s.IsNg) ?? anomaly.FirstOrDefault();
        var traceLink = representativeRun is null ? null : $"/api/traces/{representativeRun.RunId}";

        foreach (var e in changes.RecipeChanges)
            items.Add(new RootCauseEvidenceItem(e.EventId, "Recipe", e.Summary, e.TargetType ?? "JobVersion", e.TargetId, e.LinkUrl ?? traceLink, e.Timestamp));

        foreach (var e in changes.CalibrationChanges)
            items.Add(new RootCauseEvidenceItem(e.EventId, "Calibration", e.Summary, e.TargetType ?? "Calibration", e.TargetId, e.LinkUrl ?? traceLink, e.Timestamp));

        foreach (var e in changes.ExposureChanges)
            items.Add(new RootCauseEvidenceItem(e.EventId, "Exposure", e.Summary, e.TargetType ?? "Camera", e.TargetId, e.LinkUrl ?? traceLink, e.Timestamp));

        foreach (var e in changes.GainChanges)
            items.Add(new RootCauseEvidenceItem(e.EventId, "Gain", e.Summary, e.TargetType ?? "Camera", e.TargetId, e.LinkUrl ?? traceLink, e.Timestamp));

        if (trends.Exposure is { ChangedSignificantly: true } exp)
        {
            items.Add(new RootCauseEvidenceItem(
                "ev-exposure-trend", "Exposure",
                $"相机曝光均值变化 {exp.RelativeDeltaPercent:+0.#;-0.#;0}%（{exp.BaselineMean:0.#} → {exp.AnomalyMean:0.#} us）",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                exp.RelativeDeltaPercent, exp.MetricName, exp.BaselineMean, exp.AnomalyMean));
        }

        if (trends.Gain is { ChangedSignificantly: true } gain)
        {
            items.Add(new RootCauseEvidenceItem(
                "ev-gain-trend", "Gain",
                $"相机增益均值变化 {gain.RelativeDeltaPercent:+0.#;-0.#;0}%（{gain.BaselineMean:0.##} → {gain.AnomalyMean:0.##}）",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                gain.RelativeDeltaPercent, gain.MetricName, gain.BaselineMean, gain.AnomalyMean));
        }

        if (trends.MeanBrightness is { ChangedSignificantly: true } bright)
        {
            var dir = bright.RelativeDeltaPercent < 0 ? "下降" : "上升";
            items.Add(new RootCauseEvidenceItem(
                "ev-brightness", "Brightness",
                $"图像平均亮度{dir}{Math.Abs(bright.RelativeDeltaPercent):0.#}%",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                bright.RelativeDeltaPercent, bright.MetricName, bright.BaselineMean, bright.AnomalyMean));
        }

        if (trends.Sharpness is { ChangedSignificantly: true } sharp)
        {
            var dir = sharp.RelativeDeltaPercent < 0 ? "下降" : "上升";
            items.Add(new RootCauseEvidenceItem(
                "ev-sharpness", "Sharpness",
                $"图像清晰度{dir}{Math.Abs(sharp.RelativeDeltaPercent):0.#}%",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                sharp.RelativeDeltaPercent, sharp.MetricName, sharp.BaselineMean, sharp.AnomalyMean));
        }

        if (trends.EdgeStrength is { ChangedSignificantly: true } edge)
        {
            var dir = edge.RelativeDeltaPercent < 0 ? "下降" : "上升";
            items.Add(new RootCauseEvidenceItem(
                "ev-edge-strength", "EdgeStrength",
                $"边缘强度{dir}{Math.Abs(edge.RelativeDeltaPercent):0.#}%",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                edge.RelativeDeltaPercent, edge.MetricName, edge.BaselineMean, edge.AnomalyMean));
        }

        if (trends.CircleInliers is { ChangedSignificantly: true } inliers)
        {
            var dir = inliers.RelativeDeltaPercent < 0 ? "减少" : "增加";
            items.Add(new RootCauseEvidenceItem(
                "ev-circle-inliers", "CircleInliers",
                $"圆拟合有效点{dir}{Math.Abs(inliers.RelativeDeltaPercent):0.#}%",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                inliers.RelativeDeltaPercent, inliers.MetricName, inliers.BaselineMean, inliers.AnomalyMean));
        }

        if (trends.TemplateMatchScore is { ChangedSignificantly: true } tpl)
        {
            var dir = tpl.RelativeDeltaPercent < 0 ? "下降" : "上升";
            items.Add(new RootCauseEvidenceItem(
                "ev-template-match", "TemplateMatch",
                $"模板匹配分数{dir}{Math.Abs(tpl.RelativeDeltaPercent):0.#}%",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                tpl.RelativeDeltaPercent, tpl.MetricName, tpl.BaselineMean, tpl.AnomalyMean));
        }

        if (trends.PartOffsetMagnitude is { ChangedSignificantly: true } offset)
        {
            items.Add(new RootCauseEvidenceItem(
                "ev-part-offset", "PartOffset",
                $"工件定位偏移量变化 {offset.RelativeDeltaPercent:+0.#;-0.#;0}%（{offset.BaselineMean:0.##} → {offset.AnomalyMean:0.##}）",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                offset.RelativeDeltaPercent, offset.MetricName, offset.BaselineMean, offset.AnomalyMean));
        }

        if (trends.PlcCycleTimeMs is { ChangedSignificantly: true } plc)
        {
            items.Add(new RootCauseEvidenceItem(
                "ev-plc-cycle", "PlcCycleTime",
                $"PLC/周期节拍变化 {plc.RelativeDeltaPercent:+0.#;-0.#;0}%（{plc.BaselineMean:0.#}ms → {plc.AnomalyMean:0.#}ms）",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp,
                plc.RelativeDeltaPercent, plc.MetricName, plc.BaselineMean, plc.AnomalyMean));
        }

        if (trends.AnomalyDroppedFrames > trends.BaselineDroppedFrames && trends.AnomalyDroppedFrames > 0)
        {
            items.Add(new RootCauseEvidenceItem(
                "ev-frame-loss", "FrameLoss",
                $"相机丢帧数由 {trends.BaselineDroppedFrames} 升至 {trends.AnomalyDroppedFrames}",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp));
        }

        foreach (var pair in trends.DefectRateChanges)
        {
            items.Add(new RootCauseEvidenceItem(
                $"ev-defect-{pair.Key}", "DefectSurge",
                $"缺陷 '{pair.Key}' 比例由 {pair.Value.BaselineRate:P1} 升至 {pair.Value.AnomalyRate:P1}",
                "RunTrace", representativeRun?.RunId, traceLink, representativeRun?.Timestamp));
        }

        if (replayVerifications is not null)
        {
            foreach (var rv in replayVerifications)
            {
                var summary = string.IsNullOrWhiteSpace(rv.Summary)
                    ? $"使用 {rv.TargetBaselineVersion ?? "基线参数"} 回放 {rv.ReplayedSampleCount} 帧异常图像：NG 率 {rv.OriginalNgRate:P1} → {rv.ReplayedNgRate:P1}（{(rv.Improved ? "结果明显改善" : "未见明显改善")}）"
                    : rv.Summary!;
                items.Add(new RootCauseEvidenceItem(
                    $"ev-replay-{rv.SuspectId}",
                    $"Replay:{rv.SuspectId}",
                    summary,
                    "ReplayVerification",
                    rv.SuspectId,
                    traceLink,
                    rv.VerifiedAt));
            }
        }

        if (confirmations is not null)
        {
            foreach (var c in confirmations)
            {
                var methodText = c.Method == RootCauseConfirmationMethod.ControlledReVerification ? "受控复验" : "工程师确认";
                var who = string.IsNullOrWhiteSpace(c.ConfirmedBy) ? "" : $"（确认人：{c.ConfirmedBy}）";
                var notes = string.IsNullOrWhiteSpace(c.Notes) ? "" : $"：{c.Notes}";
                items.Add(new RootCauseEvidenceItem(
                    $"ev-confirm-{c.SuspectId}",
                    $"Confirmation:{c.SuspectId}",
                    $"已通过{methodText}{who}{notes}",
                    "Confirmation",
                    c.SuspectId,
                    null,
                    c.ConfirmedAt));
            }
        }

        return items;
    }
}
