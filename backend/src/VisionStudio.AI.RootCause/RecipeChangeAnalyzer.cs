namespace VisionStudio.AI.RootCause;

public sealed record RecipeAndCalibrationAnalysis(
    IReadOnlyList<RootCauseTimelineEvent> RecipeChanges,
    IReadOnlyList<RootCauseTimelineEvent> CalibrationChanges,
    IReadOnlyList<RootCauseTimelineEvent> ExposureChanges,
    IReadOnlyList<string> UnchangedControls);

/// <summary>分析异常变点前后配方版本、标定文件与相机曝光参数是否发生变更。</summary>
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
        var windowEnd = anomalyStartedAt?.AddMinutes(5);

        bool InWindow(DateTimeOffset ts)
            => (!windowStart.HasValue || ts >= windowStart.Value) && (!windowEnd.HasValue || ts <= windowEnd.Value);

        var recipeEvents = events
            .Where(e => e.EventType.Contains("Recipe", StringComparison.OrdinalIgnoreCase) && InWindow(e.Timestamp))
            .ToList();
        var calibEvents = events
            .Where(e => e.EventType.Contains("Calib", StringComparison.OrdinalIgnoreCase) && InWindow(e.Timestamp))
            .ToList();
        var exposureEvents = events
            .Where(e => e.EventType.Contains("Exposure", StringComparison.OrdinalIgnoreCase) && InWindow(e.Timestamp))
            .ToList();

        // 从样本本身也检测配方版本 / 标定版本跳变
        var baseRecipe = baseline.Select(s => s.JobVersion).LastOrDefault(v => v.HasValue);
        var anomRecipe = anomaly.Select(s => s.JobVersion).FirstOrDefault(v => v.HasValue);
        if (baseRecipe.HasValue && anomRecipe.HasValue && baseRecipe != anomRecipe && recipeEvents.Count == 0)
        {
            var sample = anomaly.First(s => s.JobVersion == anomRecipe);
            recipeEvents.Add(new RootCauseTimelineEvent(
                $"recipe-change-{anomRecipe}",
                sample.Timestamp,
                "RecipeChanged",
                $"配方版本从 v{baseRecipe} 变更为 v{anomRecipe}",
                "JobVersion",
                $"{sample.JobId}:v{anomRecipe}",
                sample.JobId is not null ? $"/api/jobs/{sample.JobId}/versions/{anomRecipe}" : $"/api/traces/{sample.RunId}",
                $"v{baseRecipe}",
                $"v{anomRecipe}"));
        }

        var baseCalib = baseline.Select(s => s.CalibrationVersion).LastOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var anomCalib = anomaly.Select(s => s.CalibrationVersion).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        if (!string.IsNullOrWhiteSpace(baseCalib) && !string.IsNullOrWhiteSpace(anomCalib)
            && !string.Equals(baseCalib, anomCalib, StringComparison.OrdinalIgnoreCase) && calibEvents.Count == 0)
        {
            var sample = anomaly.First(s => string.Equals(s.CalibrationVersion, anomCalib, StringComparison.OrdinalIgnoreCase));
            calibEvents.Add(new RootCauseTimelineEvent(
                $"calib-change-{anomCalib}",
                sample.Timestamp,
                "CalibrationChanged",
                $"标定版本从 {baseCalib} 变更为 {anomCalib}",
                "Calibration",
                anomCalib,
                $"/api/calibration/assets/{anomCalib}",
                baseCalib,
                anomCalib));
        }

        var unchanged = new List<string>();
        if (exposureEvents.Count == 0 && trends.Exposure is { ChangedSignificantly: false })
            unchanged.Add("相机曝光参数未变化");
        if (recipeEvents.Count == 0)
            unchanged.Add("配方版本未变化");
        if (calibEvents.Count == 0)
            unchanged.Add("标定文件未变化");

        return new RecipeAndCalibrationAnalysis(recipeEvents, calibEvents, exposureEvents, unchanged);
    }
}
