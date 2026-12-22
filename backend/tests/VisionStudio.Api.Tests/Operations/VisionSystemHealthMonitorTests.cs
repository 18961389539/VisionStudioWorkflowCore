using VisionStudio.Api.Diagnostics;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 视觉系统健康度监控 P1（2026-12-22）：
/// - 覆盖 12 项长期运行劣化指标（光源/镜头/相机/图像噪声/治具/标定/模板/卡尺/测量漂移/推理模型/内存/存储）；
/// - 基于历史基线计算 0..100 分健康度与 Normal/Attention/Abnormal 状态；
/// - 每项指标与模块均输出明确的计算依据。
/// </summary>
public sealed class VisionSystemHealthMonitorTests
{
    [Fact]
    public void Evaluate_HealthyBaseline_ReportsAll12IndicatorsAndHealthyModules()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var baseline = new VisionHealthBaseline(t0);
        var monitor = new VisionSystemHealthMonitor();
        monitor.SetBaseline(baseline);

        for (var i = 0; i < 5; i++)
        {
            monitor.RecordSample(new VisionHealthSample(
                t0.AddMinutes(i * 10),
                MeanBrightness: 120.0,
                Sharpness: 80.0,
                FrameLossRate: 0.0,
                NoiseLevel: 2.0,
                PartOffset: 0.2,
                CalibrationFeatureDeviation: 0.15,
                TemplateMatchScore: 0.92,
                CaliperEdgeStrength: 50.0,
                MeasurementDrift: 0.01,
                ModelConfidenceMean: 0.92,
                MemoryMb: 512.0,
                FreeStorageRatio: 0.50));
        }

        var dashboard = monitor.Evaluate();
        Assert.Equal(12, dashboard.Indicators.Count);
        Assert.Equal(8, dashboard.Modules.Count);
        Assert.Equal(VisionHealthStatus.Healthy, dashboard.OverallStatus);
        Assert.True(dashboard.OverallScore >= 95);
        Assert.All(dashboard.Indicators, ind => Assert.False(string.IsNullOrWhiteSpace(ind.CalculationBasis)));
        Assert.All(dashboard.Modules, mod =>
        {
            Assert.Equal(VisionHealthStatus.Healthy, mod.Status);
            Assert.False(string.IsNullOrWhiteSpace(mod.Rationale));
        });
    }

    [Fact]
    public void Evaluate_DegradedSignals_ClassifiesAttentionAndAbnormalWithExplicitRationale()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var baseline = new VisionHealthBaseline(t0);
        var monitor = new VisionSystemHealthMonitor();

        var samples = new[]
        {
            new VisionHealthSample(
                t0,
                MeanBrightness: 98.4,              // -18% -> 光照衰减 (Attention)
                Sharpness: 75.0,                   // -6.25% -> 镜头清晰度 ~90.6 (Healthy)
                FrameLossRate: 0.0005,             // 0.05% -> 相机采集 99 (Healthy)
                NoiseLevel: 2.0,
                PartOffset: 0.45,                  // +125% -> 治具定位松动 (Abnormal)
                CalibrationFeatureDeviation: 0.16, // 标定稳定 (Healthy)
                TemplateMatchScore: 0.88,
                CaliperEdgeStrength: 42.0,         // -16%
                MeasurementDrift: 0.015,           // +50% -> 85 (Healthy/Attention)
                ModelConfidenceMean: 0.90,
                MemoryMb: 500.0,
                FreeStorageRatio: 0.04),           // 4% 磁盘剩余 -> Abnormal
            new VisionHealthSample(
                t0.AddHours(1),
                MeanBrightness: 98.4,
                Sharpness: 75.0,
                FrameLossRate: 0.0005,
                NoiseLevel: 2.0,
                PartOffset: 0.45,
                CalibrationFeatureDeviation: 0.16,
                TemplateMatchScore: 0.88,
                CaliperEdgeStrength: 42.0,
                MeasurementDrift: 0.015,
                ModelConfidenceMean: 0.90,
                MemoryMb: 620.0,                   // +120 MB/h 内存增长 -> Abnormal
                FreeStorageRatio: 0.04)
        };

        var dashboard = monitor.Evaluate(new VisionHealthEvaluationRequest(baseline, samples));
        var lighting = dashboard.Modules.Single(m => m.ModuleId == "lighting-system");
        var camera = dashboard.Modules.Single(m => m.ModuleId == "camera-acquisition");
        var positioning = dashboard.Modules.Single(m => m.ModuleId == "part-positioning");
        var host = dashboard.Modules.Single(m => m.ModuleId == "host-resources");

        Assert.Equal(VisionHealthStatus.Healthy, camera.Status);
        Assert.Equal(VisionHealthStatus.Attention, lighting.Status);
        Assert.Equal(VisionHealthStatus.Abnormal, positioning.Status);
        Assert.Equal(VisionHealthStatus.Abnormal, host.Status);
        Assert.Contains("下降", lighting.Rationale);
        Assert.Contains("120", host.Rationale);
    }
}
