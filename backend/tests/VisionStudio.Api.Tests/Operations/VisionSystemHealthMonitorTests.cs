using VisionStudio.Api.Diagnostics;
using VisionStudio.Api.Security;
using VisionStudio.Api.Storage.EfCore;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 视觉系统健康度监控测试：
/// - 覆盖 12 项长期运行劣化指标（光源/镜头/相机/图像噪声/治具/标定/模板/卡尺/测量漂移/推理模型/内存/存储）；
/// - 无样本返回 Unknown（非 Healthy），样本不足返回 Initializing，基线未建立时 ProductionReady=false；
/// - 采样过期进入 Stale 与 Degraded，设备离线与算法异常分开显示，状态切换产生审计事件。
/// </summary>
public sealed class VisionSystemHealthMonitorTests
{
    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    private static VisionHealthSample HealthySample(DateTimeOffset timestamp) => new(
        timestamp,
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
        FreeStorageRatio: 0.50);

    [Fact]
    public void Evaluate_NoSamples_ReturnsUnknownAndNeverHealthy()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero));
        var monitor = new VisionSystemHealthMonitor(clock);

        var dashboard = monitor.Evaluate();

        Assert.Equal(VisionHealthStatus.Unknown, dashboard.OverallStatus);
        Assert.Equal(VisionHealthStatus.Unknown, dashboard.AlgorithmStatus);
        Assert.Equal(VisionHealthStatus.Unknown, dashboard.DeviceStatus);
        Assert.NotEqual(VisionHealthStatus.Healthy, dashboard.OverallStatus);
        Assert.Null(dashboard.OverallScore);
        Assert.False(dashboard.ProductionReady);
        Assert.Equal(0, dashboard.SampleCount);
        Assert.Equal(3, dashboard.MinimumSampleCount);
        Assert.False(dashboard.BaselineEstablished);
        Assert.Null(dashboard.LastSampleAt);
        Assert.Equal(VisionHealthDataFreshness.None, dashboard.DataFreshness);
        Assert.Equal(0.0, dashboard.Confidence);
        Assert.False(string.IsNullOrWhiteSpace(dashboard.UnknownReason));
        Assert.All(dashboard.Indicators, ind =>
        {
            Assert.Null(ind.Score);
            Assert.Equal(VisionHealthStatus.Unknown, ind.Status);
        });
    }

    [Fact]
    public void Evaluate_InsufficientSamples_ReturnsInitializingAndNotProductionReady()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(t0.AddMinutes(2));
        var monitor = new VisionSystemHealthMonitor(clock);
        monitor.SetBaseline(new VisionHealthBaseline(t0));
        monitor.RecordSample(HealthySample(t0));
        monitor.RecordSample(HealthySample(t0.AddMinutes(1)));

        var dashboard = monitor.Evaluate();

        Assert.Equal(VisionHealthStatus.Initializing, dashboard.OverallStatus);
        Assert.False(dashboard.ProductionReady);
        Assert.Equal(2, dashboard.SampleCount);
        Assert.Equal(3, dashboard.MinimumSampleCount);
        Assert.True(dashboard.BaselineEstablished);
        Assert.Equal(t0.AddMinutes(1), dashboard.LastSampleAt);
        Assert.Equal(VisionHealthDataFreshness.Fresh, dashboard.DataFreshness);
        Assert.Contains("样本数不足", dashboard.UnknownReason);
    }

    [Fact]
    public void Evaluate_BaselineNotEstablished_CannotBeProductionReady()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(t0.AddMinutes(5));
        var monitor = new VisionSystemHealthMonitor(clock);

        for (var i = 0; i < 4; i++)
            monitor.RecordSample(HealthySample(t0.AddMinutes(i)));

        var dashboard = monitor.Evaluate();

        Assert.False(dashboard.BaselineEstablished);
        Assert.False(dashboard.ProductionReady);
        Assert.Equal(VisionHealthStatus.Unknown, dashboard.OverallStatus);
        Assert.Contains("基线尚未建立", dashboard.UnknownReason);
    }

    [Fact]
    public void Evaluate_ExpiredSamples_EntersStaleAndDegraded()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(t0.AddMinutes(10));
        var monitor = new VisionSystemHealthMonitor(
            clock,
            options: new VisionSystemHealthOptions(MinimumSampleCount: 3, SampleValidityPeriod: TimeSpan.FromMinutes(15)));
        monitor.SetBaseline(new VisionHealthBaseline(t0));

        for (var i = 0; i < 3; i++)
            monitor.RecordSample(HealthySample(t0.AddMinutes(i * 2)));

        var freshDashboard = monitor.Evaluate();
        Assert.Equal(VisionHealthStatus.Healthy, freshDashboard.OverallStatus);
        Assert.Equal(VisionHealthDataFreshness.Fresh, freshDashboard.DataFreshness);
        Assert.True(freshDashboard.ProductionReady);

        // 超过 15 分钟有效期后进入 Stale
        clock.Advance(TimeSpan.FromMinutes(20));
        var staleDashboard = monitor.Evaluate();

        Assert.Equal(VisionHealthDataFreshness.Stale, staleDashboard.DataFreshness);
        Assert.Equal(VisionHealthStatus.Degraded, staleDashboard.OverallStatus);
        Assert.False(staleDashboard.ProductionReady);
        Assert.True(staleDashboard.Confidence < freshDashboard.Confidence);
        Assert.Contains("Stale", staleDashboard.UnknownReason);
    }

    [Fact]
    public void Evaluate_DeviceOffline_SeparatesOfflineFromAlgorithmStatus()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(t0.AddMinutes(5));
        var monitor = new VisionSystemHealthMonitor(clock);
        monitor.SetBaseline(new VisionHealthBaseline(t0));

        for (var i = 0; i < 3; i++)
            monitor.RecordSample(HealthySample(t0.AddMinutes(i)));

        monitor.SetDeviceOnline(false, "相机网口断开");
        var dashboard = monitor.Evaluate();

        Assert.Equal(VisionHealthStatus.Offline, dashboard.OverallStatus);
        Assert.Equal(VisionHealthStatus.Offline, dashboard.DeviceStatus);
        Assert.Equal(VisionHealthStatus.Healthy, dashboard.AlgorithmStatus);
        Assert.False(dashboard.ProductionReady);
        Assert.Contains("相机网口断开", dashboard.UnknownReason);
    }

    [Fact]
    public async Task Evaluate_StatusTransitions_EmitAuditEvents()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        await using var auditStore = new AuditEventStore(db);

        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(t0.AddMinutes(5));
        var monitor = new VisionSystemHealthMonitor(clock, auditStore);
        var transitions = new List<VisionHealthStatusChangedEvent>();
        monitor.StatusChanged += transitions.Add;

        // Unknown -> Initializing
        monitor.SetBaseline(new VisionHealthBaseline(t0));
        monitor.RecordSample(HealthySample(t0));
        Assert.Equal(VisionHealthStatus.Initializing, monitor.Evaluate().OverallStatus);

        // Initializing -> Healthy
        monitor.RecordSample(HealthySample(t0.AddMinutes(1)));
        monitor.RecordSample(HealthySample(t0.AddMinutes(2)));
        Assert.Equal(VisionHealthStatus.Healthy, monitor.Evaluate().OverallStatus);

        // Healthy -> Offline
        monitor.SetDeviceOnline(false, "设备断电");
        Assert.Equal(VisionHealthStatus.Offline, monitor.Evaluate().OverallStatus);

        Assert.Equal(3, transitions.Count);
        Assert.Equal((VisionHealthStatus.Unknown, VisionHealthStatus.Initializing), (transitions[0].PreviousStatus, transitions[0].CurrentStatus));
        Assert.Equal((VisionHealthStatus.Initializing, VisionHealthStatus.Healthy), (transitions[1].PreviousStatus, transitions[1].CurrentStatus));
        Assert.Equal((VisionHealthStatus.Healthy, VisionHealthStatus.Offline), (transitions[2].PreviousStatus, transitions[2].CurrentStatus));

        // 停止后台写入队列以确保全部审计事件已落盘，再查询验证
        await auditStore.StopAsync(CancellationToken.None);
        var healthAudits = await auditStore.ListAsync(0, 20, null, "vision_health.status_changed");
        Assert.Equal(3, healthAudits.Count);
    }

    [Fact]
    public void Evaluate_HealthyBaseline_ReportsAll12IndicatorsAndHealthyModules()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(t0.AddMinutes(45));
        var baseline = new VisionHealthBaseline(t0);
        var monitor = new VisionSystemHealthMonitor(clock);
        monitor.SetBaseline(baseline);

        for (var i = 0; i < 5; i++)
        {
            monitor.RecordSample(HealthySample(t0.AddMinutes(i * 10)));
        }

        var dashboard = monitor.Evaluate();
        Assert.Equal(12, dashboard.Indicators.Count);
        Assert.Equal(8, dashboard.Modules.Count);
        Assert.Equal(VisionHealthStatus.Healthy, dashboard.OverallStatus);
        Assert.True(dashboard.ProductionReady);
        Assert.True(dashboard.OverallScore >= 95);
        Assert.Equal(1.0, dashboard.Confidence);
        Assert.All(dashboard.Indicators, ind => Assert.False(string.IsNullOrWhiteSpace(ind.CalculationBasis)));
        Assert.All(dashboard.Modules, mod =>
        {
            Assert.Equal(VisionHealthStatus.Healthy, mod.Status);
            Assert.False(string.IsNullOrWhiteSpace(mod.Rationale));
        });
    }

    [Fact]
    public void Evaluate_DegradedSignals_ClassifiesWarningAndCriticalWithExplicitRationale()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(t0.AddHours(1).AddMinutes(5));
        var baseline = new VisionHealthBaseline(t0);
        var monitor = new VisionSystemHealthMonitor(clock);

        var samples = new[]
        {
            new VisionHealthSample(
                t0,
                MeanBrightness: 98.4,              // -18% -> 光照衰减 (Warning)
                Sharpness: 75.0,                   // -6.25% -> 镜头清晰度 ~90.6 (Healthy)
                FrameLossRate: 0.0005,             // 0.05% -> 相机采集 99 (Healthy)
                NoiseLevel: 2.0,
                PartOffset: 0.45,                  // +125% -> 治具定位松动 (Critical)
                CalibrationFeatureDeviation: 0.16, // 标定稳定 (Healthy)
                TemplateMatchScore: 0.88,
                CaliperEdgeStrength: 42.0,         // -16%
                MeasurementDrift: 0.015,           // +50% -> 85 (Healthy)
                ModelConfidenceMean: 0.90,
                MemoryMb: 500.0,
                FreeStorageRatio: 0.04),           // 4% 磁盘剩余 -> Critical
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
                MemoryMb: 620.0,                   // +120 MB/h 内存增长 -> Critical
                FreeStorageRatio: 0.04)
        };

        var dashboard = monitor.Evaluate(new VisionHealthEvaluationRequest(
            Baseline: baseline,
            Samples: samples,
            MinimumSampleCount: 2));
        var lighting = dashboard.Modules.Single(m => m.ModuleId == "lighting-system");
        var camera = dashboard.Modules.Single(m => m.ModuleId == "camera-acquisition");
        var positioning = dashboard.Modules.Single(m => m.ModuleId == "part-positioning");
        var host = dashboard.Modules.Single(m => m.ModuleId == "host-resources");

        Assert.Equal(VisionHealthStatus.Healthy, camera.Status);
        Assert.Equal(VisionHealthStatus.Warning, lighting.Status);
        Assert.Equal(VisionHealthStatus.Critical, positioning.Status);
        Assert.Equal(VisionHealthStatus.Critical, host.Status);
        Assert.False(dashboard.ProductionReady);
        Assert.Contains("下降", lighting.Rationale);
        Assert.Contains("120", host.Rationale);
    }
}
