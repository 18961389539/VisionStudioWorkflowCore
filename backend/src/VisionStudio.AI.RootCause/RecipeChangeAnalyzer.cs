namespace VisionStudio.AI.RootCause;

public sealed record RecipeAndCalibrationAnalysis(
    IReadOnlyList<RootCauseTimelineEvent> RecipeChanges,
    IReadOnlyList<RootCauseTimelineEvent> CalibrationChanges,
    IReadOnlyList<RootCauseTimelineEvent> ExposureChanges,
    IReadOnlyList<RootCauseTimelineEvent> GainChanges,
    IReadOnlyList<string> UnchangedControls,
    IReadOnlyList<RootCauseTimelineEvent> PostAnomalyChanges);

/// <summary>分析异常变点前配方版本、标定文件与相机曝光/增益参数是否发生变更；异常开始后的变更归入排查期变更，避免误判为原始根因。</summary>
public static class RecipeChangeAnalyzer
{
    public static RecipeAndCalibrationAnalysis Analyze(
        IReadOnlyList<RootCauseObservationSample> baseline,
        IReadOnlyList<RootCauseObservationSample> anomaly,
        IReadOnlyList<RootCauseTimelineEvent> events,
        ImageQualityTrendSummary trends,
        DateTimeOffset? anomalyStartedAt)
    {
        var windowStart = anomalyStartedAt?.AddMinutes(-30);
        var windowEnd = anomalyStartedAt;

        bool InPreAnomalyWindow(DateTimeOffset ts)
            => (!windowStart.HasValue || ts >= windowStart.Value) && (!windowEnd.HasValue || ts <= windowEnd.Value);

        bool IsPostAnomalyEvent(DateTimeOffset ts)
            => anomalyStartedAt.HasValue && ts > anomalyStartedAt.Value;

        static bool IsRelevantChangeEvent(RootCauseTimelineEvent e)
            => e.EventType.Contains("Recipe", StringComparison.OrdinalIgnoreCase)
               || e.EventType.Contains("Calib", StringComparison.OrdinalIgnoreCase)
               || e.EventType.Contains("Exposure", StringComparison.OrdinalIgnoreCase)
               || e.EventType.Contains("Gain", StringComparison.OrdinalIgnoreCase);

        var recipeEvents = events
            .Where(e => e.EventType.Contains("Recipe", StringComparison.OrdinalIgnoreCase) && InPreAnomalyWindow(e.Timestamp))
            .ToList();
        var calibEvents = events
            .Where(e => e.EventType.Contains("Calib", StringComparison.OrdinalIgnoreCase) && InPreAnomalyWindow(e.Timestamp))
            .ToList();
        var exposureEvents = events
            .Where(e => e.EventType.Contains("Exposure", StringComparison.OrdinalIgnoreCase) && InPreAnomalyWindow(e.Timestamp))
            .ToList();
        var gainEvents = events
            .Where(e => e.EventType.Contains("Gain", StringComparison.OrdinalIgnoreCase) && InPreAnomalyWindow(e.Timestamp))
            .ToList();

        var postAnomalyChanges = events
            .Where(e => IsRelevantChangeEvent(e) && IsPostAnomalyEvent(e.Timestamp))
            .ToList();

        // 从样本本身检测配方版本跳变：仅异常起点即发生跳变才归入异常前变更，异常中后期跳变归入排查期变更
        var baseRecipe = baseline.Select(s => s.JobVersion).LastOrDefault(v => v.HasValue);
        var anomFirstRecipe = anomaly.Select(s => s.JobVersion).FirstOrDefault(v => v.HasValue);
        if (baseRecipe.HasValue && anomFirstRecipe.HasValue && baseRecipe != anomFirstRecipe && recipeEvents.Count == 0)
        {
            var sample = anomaly.First(s => s.JobVersion == anomFirstRecipe);
            recipeEvents.Add(new RootCauseTimelineEvent(
                $"recipe-change-{anomFirstRecipe}",
                sample.Timestamp,
                "RecipeChanged",
                $"异常开始前配方版本从 v{baseRecipe} 变更为 v{anomFirstRecipe}",
                "JobVersion",
                $"{sample.JobId}:v{anomFirstRecipe}",
                sample.JobId is not null ? $"/api/jobs/{sample.JobId}/versions/{anomFirstRecipe}" : $"/api/traces/{sample.RunId}",
                $"v{baseRecipe}",
                $"v{anomFirstRecipe}"));
        }
        else if (baseRecipe.HasValue)
        {
            var laterRecipeSample = anomaly.FirstOrDefault(s => s.JobVersion.HasValue && s.JobVersion != baseRecipe);
            if (laterRecipeSample is not null && !postAnomalyChanges.Any(e => e.EventType.Contains("Recipe", StringComparison.OrdinalIgnoreCase)))
            {
                postAnomalyChanges.Add(new RootCauseTimelineEvent(
                    $"post-recipe-change-{laterRecipeSample.JobVersion}",
                    laterRecipeSample.Timestamp,
                    "RecipeChanged",
                    $"异常发生后排查期间配方版本从 v{baseRecipe} 变更为 v{laterRecipeSample.JobVersion}（不作为原始根因）",
                    "JobVersion",
                    $"{laterRecipeSample.JobId}:v{laterRecipeSample.JobVersion}",
                    laterRecipeSample.JobId is not null ? $"/api/jobs/{laterRecipeSample.JobId}/versions/{laterRecipeSample.JobVersion}" : $"/api/traces/{laterRecipeSample.RunId}",
                    $"v{baseRecipe}",
                    $"v{laterRecipeSample.JobVersion}"));
            }
        }

        var baseCalib = baseline.Select(s => s.CalibrationVersion).LastOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var anomFirstCalib = anomaly.Select(s => s.CalibrationVersion).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (!string.IsNullOrWhiteSpace(baseCalib) && !string.IsNullOrWhiteSpace(anomFirstCalib)
            && !string.Equals(baseCalib, anomFirstCalib, StringComparison.OrdinalIgnoreCase) && calibEvents.Count == 0)
        {
            var sample = anomaly.First(s => string.Equals(s.CalibrationVersion, anomFirstCalib, StringComparison.OrdinalIgnoreCase));
            calibEvents.Add(new RootCauseTimelineEvent(
                $"calib-change-{anomFirstCalib}",
                sample.Timestamp,
                "CalibrationChanged",
                $"异常开始前标定版本从 {baseCalib} 变更为 {anomFirstCalib}",
                "Calibration",
                anomFirstCalib,
                $"/api/calibration/assets/{anomFirstCalib}",
                baseCalib,
                anomFirstCalib));
        }
        else if (!string.IsNullOrWhiteSpace(baseCalib))
        {
            var laterCalibSample = anomaly.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.CalibrationVersion)
                && !string.Equals(s.CalibrationVersion, baseCalib, StringComparison.OrdinalIgnoreCase));
            if (laterCalibSample is not null && !postAnomalyChanges.Any(e => e.EventType.Contains("Calib", StringComparison.OrdinalIgnoreCase)))
            {
                postAnomalyChanges.Add(new RootCauseTimelineEvent(
                    $"post-calib-change-{laterCalibSample.CalibrationVersion}",
                    laterCalibSample.Timestamp,
                    "CalibrationChanged",
                    $"异常发生后排查期间标定版本从 {baseCalib} 变更为 {laterCalibSample.CalibrationVersion}（不作为原始根因）",
                    "Calibration",
                    laterCalibSample.CalibrationVersion,
                    $"/api/calibration/assets/{laterCalibSample.CalibrationVersion}",
                    baseCalib,
                    laterCalibSample.CalibrationVersion));
            }
        }

        var unchanged = new List<string>();
        if (exposureEvents.Count == 0 && trends.Exposure is { ChangedSignificantly: false })
            unchanged.Add("相机曝光参数未变化");
        if (gainEvents.Count == 0 && trends.Gain is { ChangedSignificantly: false })
            unchanged.Add("相机增益参数未变化");
        if (recipeEvents.Count == 0)
            unchanged.Add("配方版本未变化");
        if (calibEvents.Count == 0)
            unchanged.Add("标定文件未变化");

        return new RecipeAndCalibrationAnalysis(recipeEvents, calibEvents, exposureEvents, gainEvents, unchanged, postAnomalyChanges);
    }
}
