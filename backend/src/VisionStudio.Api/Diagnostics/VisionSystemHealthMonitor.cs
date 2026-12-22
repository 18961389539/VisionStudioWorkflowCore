using System.Globalization;

namespace VisionStudio.Api.Diagnostics;

public enum VisionHealthStatus
{
    Healthy,
    Attention,
    Abnormal
}

public sealed record VisionHealthSample(
    DateTimeOffset Timestamp,
    double? MeanBrightness = null,
    double? Sharpness = null,
    double? FrameLossRate = null,
    double? NoiseLevel = null,
    double? PartOffset = null,
    double? CalibrationFeatureDeviation = null,
    double? TemplateMatchScore = null,
    double? CaliperEdgeStrength = null,
    double? MeasurementDrift = null,
    double? ModelConfidenceMean = null,
    double? MemoryMb = null,
    double? FreeStorageRatio = null);

public sealed record VisionHealthBaseline(
    DateTimeOffset EstablishedAt,
    double MeanBrightness = 120.0,
    double Sharpness = 80.0,
    double FrameLossRate = 0.0,
    double NoiseLevel = 2.0,
    double PartOffset = 0.2,
    double CalibrationFeatureDeviation = 0.15,
    double TemplateMatchScore = 0.92,
    double CaliperEdgeStrength = 50.0,
    double MeasurementDrift = 0.01,
    double ModelConfidenceMean = 0.92,
    double MemoryGrowthRateMbPerHour = 0.0,
    double FreeStorageRatio = 0.50);

public sealed record VisionHealthIndicatorReading(
    string IndicatorId,
    string TargetObject,
    string MetricName,
    string PotentialIssue,
    double? CurrentValue,
    double BaselineValue,
    double? DriftPercent,
    double Score,
    VisionHealthStatus Status,
    string CalculationBasis);

public sealed record VisionModuleHealth(
    string ModuleId,
    string ModuleName,
    double Score,
    VisionHealthStatus Status,
    string Rationale,
    IReadOnlyList<VisionHealthIndicatorReading> Indicators);

public sealed record VisionSystemHealthDashboard(
    DateTimeOffset CapturedAt,
    double OverallScore,
    VisionHealthStatus OverallStatus,
    VisionHealthBaseline Baseline,
    int SampleCount,
    IReadOnlyList<VisionModuleHealth> Modules,
    IReadOnlyList<VisionHealthIndicatorReading> Indicators);

public sealed record VisionHealthEvaluationRequest(
    VisionHealthBaseline? Baseline = null,
    IReadOnlyList<VisionHealthSample>? Samples = null);

/// <summary>
/// 视觉系统健康度监控器：
/// 基于历史基线对 12 项核心劣化指标（光源/镜头/相机/图像噪声/治具/标定/模板/卡尺/测量漂移/模型/内存/存储）
/// 进行可解释的 0..100 评分，生成分模块健康度看板，提前发现设备长期运行中的隐性退化。
/// </summary>
public sealed class VisionSystemHealthMonitor(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _sync = new();
    private readonly List<VisionHealthSample> _samples = [];
    private VisionHealthBaseline _baseline = new(DateTimeOffset.UtcNow);
    private const int MaxRetainedSamples = 2000;

    public void SetBaseline(VisionHealthBaseline baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        lock (_sync) _baseline = baseline;
    }

    public void RecordSample(VisionHealthSample sample)
    {
        ArgumentNullException.ThrowIfNull(sample);
        lock (_sync)
        {
            _samples.Add(sample);
            if (_samples.Count > MaxRetainedSamples)
                _samples.RemoveRange(0, _samples.Count - MaxRetainedSamples);
        }
    }

    public VisionSystemHealthDashboard Evaluate(VisionHealthEvaluationRequest? request = null)
    {
        VisionHealthBaseline baseline;
        IReadOnlyList<VisionHealthSample> samples;
        lock (_sync)
        {
            baseline = request?.Baseline ?? _baseline;
            samples = request?.Samples is { Count: > 0 }
                ? request.Samples.OrderBy(s => s.Timestamp).ToArray()
                : _samples.OrderBy(s => s.Timestamp).ToArray();
        }

        var indicators = new List<VisionHealthIndicatorReading>(12)
        {
            ScoreDrop("lighting-brightness", "光源", "图片亮度趋势", "光源衰减",
                Mean(samples, s => s.MeanBrightness), baseline.MeanBrightness, penaltyPerPercentDrop: 1.5),
            ScoreDrop("lens-sharpness", "镜头", "清晰度趋势", "污染、失焦",
                Mean(samples, s => s.Sharpness), baseline.Sharpness, penaltyPerPercentDrop: 1.5),
            ScoreRate("camera-frame-loss", "相机", "丢帧率", "网络异常",
                Mean(samples, s => s.FrameLossRate), baseline.FrameLossRate, penaltyPerOnePercent: 20.0),
            ScoreRise("image-noise", "图像", "噪声水平", "增益异常",
                Mean(samples, s => s.NoiseLevel), baseline.NoiseLevel, penaltyPerPercentRise: 0.8),
            ScoreRise("fixture-offset", "治具", "工件位置偏移", "定位松动",
                Mean(samples, s => s.PartOffset), baseline.PartOffset, penaltyPerPercentRise: 0.35),
            ScoreRise("calibration-deviation", "标定", "特征点偏差", "相机移动",
                Mean(samples, s => s.CalibrationFeatureDeviation), baseline.CalibrationFeatureDeviation, penaltyPerPercentRise: 0.4),
            ScoreDrop("template-score", "模板", "匹配分数趋势", "产品变化",
                Mean(samples, s => s.TemplateMatchScore), baseline.TemplateMatchScore, penaltyPerPercentDrop: 2.0),
            ScoreDrop("caliper-edge", "卡尺", "边缘强度趋势", "光照变化",
                Mean(samples, s => s.CaliperEdgeStrength), baseline.CaliperEdgeStrength, penaltyPerPercentDrop: 1.4),
            ScoreRise("measurement-drift", "测量", "长期漂移", "温度、结构变化",
                Mean(samples, s => s.MeasurementDrift), baseline.MeasurementDrift, penaltyPerPercentRise: 0.3),
            ScoreDrop("model-confidence", "推理模型", "置信度分布", "产品分布变化",
                Mean(samples, s => s.ModelConfidenceMean), baseline.ModelConfidenceMean, penaltyPerPercentDrop: 2.0),
            ScoreMemoryGrowth(samples, baseline),
            ScoreStorage(samples, baseline)
        };

        var byId = indicators.ToDictionary(i => i.IndicatorId, StringComparer.Ordinal);
        var modules = new List<VisionModuleHealth>
        {
            BuildModule("camera-acquisition", "相机采集", [byId["camera-frame-loss"], byId["image-noise"]]),
            BuildModule("lighting-system", "光照系统", [byId["lighting-brightness"], byId["caliper-edge"]]),
            BuildModule("lens-clarity", "镜头清晰度", [byId["lens-sharpness"]]),
            BuildModule("calibration-stability", "标定稳定性", [byId["calibration-deviation"]]),
            BuildModule("measurement-drift", "测量稳定性", [byId["measurement-drift"]]),
            BuildModule("part-positioning", "工件定位", [byId["fixture-offset"], byId["template-score"]]),
            BuildModule("inference-model", "推理模型", [byId["model-confidence"]]),
            BuildModule("host-resources", "主机与存储", [byId["host-memory-growth"], byId["storage-free-space"]])
        };

        var overallScore = Math.Round(modules.Average(m => m.Score), 1);
        return new VisionSystemHealthDashboard(
            CapturedAt: _clock.GetUtcNow(),
            OverallScore: overallScore,
            OverallStatus: ClassifyStatus(overallScore),
            Baseline: baseline,
            SampleCount: samples.Count,
            Modules: modules,
            Indicators: indicators);
    }

    private static VisionModuleHealth BuildModule(
        string id, string name, IReadOnlyList<VisionHealthIndicatorReading> indicators)
    {
        var score = Math.Round(indicators.Min(i => i.Score) * 0.6 + indicators.Average(i => i.Score) * 0.4, 1);
        var status = ClassifyStatus(score);
        var rationale = string.Join("；", indicators.Select(i => $"{i.MetricName}={i.Score:0.#}分({i.CalculationBasis})"));
        return new VisionModuleHealth(id, name, score, status, rationale, indicators);
    }

    public static VisionHealthStatus ClassifyStatus(double score) => score switch
    {
        >= 85.0 => VisionHealthStatus.Healthy,
        >= 70.0 => VisionHealthStatus.Attention,
        _ => VisionHealthStatus.Abnormal
    };

    private static VisionHealthIndicatorReading ScoreDrop(
        string id, string target, string metric, string issue,
        double? current, double baseline, double penaltyPerPercentDrop)
    {
        if (current is not { } val)
            return NoData(id, target, metric, issue, baseline);
        var dropPct = baseline > 1e-9 ? Math.Max(0, (baseline - val) / baseline * 100.0) : 0;
        var score = Math.Clamp(100.0 - dropPct * penaltyPerPercentDrop, 0, 100);
        var basis = $"当前 {val.ToString("0.###", CultureInfo.InvariantCulture)} vs 基线 {baseline.ToString("0.###", CultureInfo.InvariantCulture)}（下降 {dropPct:0.#}%）";
        return new VisionHealthIndicatorReading(id, target, metric, issue, val, baseline, -dropPct, Math.Round(score, 1), ClassifyStatus(score), basis);
    }

    private static VisionHealthIndicatorReading ScoreRise(
        string id, string target, string metric, string issue,
        double? current, double baseline, double penaltyPerPercentRise)
    {
        if (current is not { } val)
            return NoData(id, target, metric, issue, baseline);
        var denom = Math.Max(Math.Abs(baseline), 1e-6);
        var risePct = Math.Max(0, (val - baseline) / denom * 100.0);
        var score = Math.Clamp(100.0 - risePct * penaltyPerPercentRise, 0, 100);
        var basis = $"当前 {val.ToString("0.###", CultureInfo.InvariantCulture)} vs 基线 {baseline.ToString("0.###", CultureInfo.InvariantCulture)}（上升 {risePct:0.#}%）";
        return new VisionHealthIndicatorReading(id, target, metric, issue, val, baseline, risePct, Math.Round(score, 1), ClassifyStatus(score), basis);
    }

    private static VisionHealthIndicatorReading ScoreRate(
        string id, string target, string metric, string issue,
        double? current, double baseline, double penaltyPerOnePercent)
    {
        if (current is not { } val)
            return NoData(id, target, metric, issue, baseline);
        var excessRatePct = Math.Max(0, (val - baseline) * 100.0);
        var score = Math.Clamp(100.0 - excessRatePct * penaltyPerOnePercent, 0, 100);
        var basis = $"当前 {val:P2} vs 基线 {baseline:P2}";
        return new VisionHealthIndicatorReading(id, target, metric, issue, val, baseline, excessRatePct, Math.Round(score, 1), ClassifyStatus(score), basis);
    }

    private static VisionHealthIndicatorReading ScoreMemoryGrowth(
        IReadOnlyList<VisionHealthSample> samples, VisionHealthBaseline baseline)
    {
        var mem = samples.Where(s => s.MemoryMb.HasValue && double.IsFinite(s.MemoryMb.Value)).ToArray();
        if (mem.Length < 2)
            return NoData("host-memory-growth", "计算机", "内存增长率", "资源泄漏", baseline.MemoryGrowthRateMbPerHour);
        var hours = Math.Max(1.0 / 60.0, (mem[^1].Timestamp - mem[0].Timestamp).TotalHours);
        var growthRate = Math.Max(0, (mem[^1].MemoryMb!.Value - mem[0].MemoryMb!.Value) / hours);
        var excess = Math.Max(0, growthRate - baseline.MemoryGrowthRateMbPerHour);
        var score = Math.Clamp(100.0 - excess * 0.5, 0, 100);
        var basis = $"内存增长 {growthRate:0.#} MB/h（基线 {baseline.MemoryGrowthRateMbPerHour:0.#} MB/h）";
        return new VisionHealthIndicatorReading("host-memory-growth", "计算机", "内存增长率", "资源泄漏", growthRate, baseline.MemoryGrowthRateMbPerHour, null, Math.Round(score, 1), ClassifyStatus(score), basis);
    }

    private static VisionHealthIndicatorReading ScoreStorage(
        IReadOnlyList<VisionHealthSample> samples, VisionHealthBaseline baseline)
    {
        var lastFree = samples.LastOrDefault(s => s.FreeStorageRatio.HasValue)?.FreeStorageRatio;
        if (lastFree is not { } val)
            return NoData("storage-free-space", "存储", "剩余空间趋势", "磁盘耗尽", baseline.FreeStorageRatio);
        var score = val switch
        {
            >= 0.25 => 100.0,
            >= 0.15 => 80.0 + (val - 0.15) * 200.0,
            >= 0.05 => 40.0 + (val - 0.05) * 400.0,
            _ => Math.Max(0, val * 800.0)
        };
        var basis = $"当前剩余空间 {val:P1}（基线 {baseline.FreeStorageRatio:P1}）";
        return new VisionHealthIndicatorReading("storage-free-space", "存储", "剩余空间趋势", "磁盘耗尽", val, baseline.FreeStorageRatio, null, Math.Round(score, 1), ClassifyStatus(score), basis);
    }

    private static VisionHealthIndicatorReading NoData(
        string id, string target, string metric, string issue, double baseline)
        => new(id, target, metric, issue, null, baseline, null, 100.0, VisionHealthStatus.Healthy, "尚无采样数据，按基线正常计分");

    private static double? Mean(IReadOnlyList<VisionHealthSample> samples, Func<VisionHealthSample, double?> selector)
    {
        var vals = samples.Select(selector).Where(v => v.HasValue && double.IsFinite(v.Value)).Select(v => v!.Value).ToArray();
        return vals.Length == 0 ? null : vals.Average();
    }
}
