using VisionStudio.AI.RootCause;

namespace VisionStudio.AI.Tests;

/// <summary>
/// AI 生产异常根因分析 P1（2026-12-22）：
/// - NG 率突变变点检测；
/// - 光照变化/曝光/清晰度/模板匹配/标定/配方/工件偏移/缺陷突增/PLC节拍/丢帧多维度分析；
/// - 区分“相关性嫌疑”与“已确认原因”；
/// - 每一条结论附带可点击证据链接。
/// </summary>
public sealed class RootCauseAnalysisTests
{
    [Fact]
    public void Analyze_LightingDegradationScenario_IdentifiesCorrelatedSuspectWithClickableEvidence()
    {
        var baseTime = new DateTimeOffset(2026, 12, 22, 14, 0, 0, TimeSpan.FromHours(8));
        var samples = new List<RootCauseObservationSample>();

        // 14:00 ~ 14:23：基线期（125 次，1 次 NG -> 0.8%）
        for (var i = 0; i < 125; i++)
        {
            samples.Add(new RootCauseObservationSample(
                RunId: $"run-base-{i:D3}",
                Timestamp: baseTime.AddSeconds(i * 11),
                Disposition: i == 50 ? "NG" : "OK",
                CameraExposureUs: 5000,
                MeanBrightness: 120,
                Sharpness: 80,
                EdgeStrength: 50,
                CircleInliers: 100,
                TemplateMatchScore: 0.94,
                JobId: "job-1",
                JobVersion: 1,
                CalibrationVersion: "cal-v1"));
        }

        // 14:23:16 之后：异常期（亮度 -18%，边缘强度 -26%，圆拟合有效点 -31%，NG 率 ~12.6%）
        var anomalyStart = new DateTimeOffset(2026, 12, 22, 14, 23, 16, TimeSpan.FromHours(8));
        for (var i = 0; i < 127; i++)
        {
            var isNg = i % 8 == 0; // 16 / 127 ≈ 12.6%
            samples.Add(new RootCauseObservationSample(
                RunId: $"run-anom-{i:D3}",
                Timestamp: anomalyStart.AddSeconds(i * 10),
                Disposition: isNg ? "NG" : "OK",
                CameraExposureUs: 5000,
                MeanBrightness: 98.4,
                Sharpness: 76,
                EdgeStrength: 37,
                CircleInliers: 69,
                TemplateMatchScore: 0.91,
                JobId: "job-1",
                JobVersion: 1,
                CalibrationVersion: "cal-v1"));
        }

        var service = new RootCauseAnalysisService();
        var report = service.Analyze(new RootCauseAnalysisRequest(
            "为什么今天下午两点之后NG率突然升高？",
            Samples: samples));

        Assert.Equal(anomalyStart, report.AnomalyStartedAt);
        Assert.True(report.BaselineNgRate < 0.02);
        Assert.True(report.AnomalyNgRate > 0.10);
        Assert.NotNull(report.PrimarySuspect);
        Assert.Equal("光照条件变化", report.PrimarySuspect!.Title);
        Assert.Equal(RootCauseConclusionKind.CorrelatedSuspect, report.PrimarySuspect.ConclusionKind);
        Assert.Equal(EvidenceLevel.L2_StatisticallyCorrelated, report.PrimarySuspect.EvidenceLevel);
        Assert.InRange(report.PrimarySuspect.EvidenceScore, 1, 50);
        Assert.NotEmpty(report.PrimarySuspect.ScoreBreakdown);
        Assert.NotEmpty(report.PrimarySuspect.SupportingEvidence);
        Assert.All(report.PrimarySuspect.SupportingEvidence, ev => Assert.StartsWith("/api/traces/", ev.LinkUrl));
        Assert.Contains("相机曝光参数未变化", report.UnchangedControls);
        Assert.Contains("配方版本未变化", report.UnchangedControls);
        Assert.Contains("光照条件变化", report.Summary);
        Assert.Contains("14:23:16", report.Summary);
    }

    [Fact]
    public void Analyze_RecipeAndFrameLossWithoutConfirmation_NotClassifiedAsConfirmedCause()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var samples = new List<RootCauseObservationSample>();
        for (var i = 0; i < 20; i++)
        {
            samples.Add(new RootCauseObservationSample(
                $"r-b-{i}", t0.AddSeconds(i * 5), "OK",
                CameraExposureUs: 4000, JobId: "job-rc", JobVersion: 1, CalibrationVersion: "cal-1",
                PartOffsetX: 0.1, PlcCycleTimeMs: 50, DroppedFrames: 0));
        }
        for (var i = 0; i < 20; i++)
        {
            samples.Add(new RootCauseObservationSample(
                $"r-a-{i}", t0.AddSeconds(100 + i * 5), i % 3 == 0 ? "NG" : "OK",
                CameraExposureUs: 4000, JobId: "job-rc", JobVersion: 2, CalibrationVersion: "cal-1",
                PartOffsetX: 1.5, PlcCycleTimeMs: 90, DroppedFrames: i == 0 ? 3 : 0,
                DefectTypes: i % 3 == 0 ? ["crack"] : null));
        }

        var service = new RootCauseAnalysisService();
        var report = service.Analyze(new RootCauseAnalysisRequest("NG率升高原因", Samples: samples));

        Assert.NotNull(report.PrimarySuspect);
        Assert.Equal("配方版本变更", report.PrimarySuspect!.Title);
        Assert.Equal(RootCauseConclusionKind.CorrelatedSuspect, report.PrimarySuspect.ConclusionKind);
        Assert.Equal(EvidenceLevel.L2_StatisticallyCorrelated, report.PrimarySuspect.EvidenceLevel);
        Assert.DoesNotContain(report.Suspects, s => s.ConclusionKind == RootCauseConclusionKind.ConfirmedCause);
        Assert.Contains(report.PrimarySuspect.SupportingEvidence, ev => ev.LinkUrl == "/api/jobs/job-rc/versions/2");
        Assert.Contains(report.Suspects, s => s.SuspectId == "camera-frame-loss" && s.EvidenceLevel == EvidenceLevel.L2_StatisticallyCorrelated);
        Assert.Contains(report.Suspects, s => s.SuspectId == "defect-type-surge" && s.ConclusionKind == RootCauseConclusionKind.CorrelatedSuspect);
        Assert.Contains(report.Suspects, s => s.SuspectId == "plc-cycle-anomaly" && s.ConclusionKind == RootCauseConclusionKind.CorrelatedSuspect);
    }

    [Fact]
    public void Analyze_PostAnomalyTroubleshootingChange_NotMisclassifiedAsRootCause()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var samples = new List<RootCauseObservationSample>();
        for (var i = 0; i < 20; i++)
        {
            samples.Add(new RootCauseObservationSample(
                $"b-{i}", t0.AddSeconds(i * 10), "OK",
                CameraExposureUs: 4000, MeanBrightness: 120, JobId: "job-1", JobVersion: 1));
        }
        var anomalyStart = t0.AddSeconds(200);
        for (var i = 0; i < 20; i++)
        {
            samples.Add(new RootCauseObservationSample(
                $"a-{i}", anomalyStart.AddSeconds(i * 10), i % 2 == 0 ? "NG" : "OK",
                CameraExposureUs: 4000, MeanBrightness: 90, JobId: "job-1", JobVersion: 1));
        }

        // 异常开始后 2 分钟，工程师排查时修改了配方
        var events = new[]
        {
            new RootCauseTimelineEvent(
                "ev-post-recipe",
                anomalyStart.AddMinutes(2),
                "RecipeChanged",
                "排查期间调整配方参数 v1 -> v2",
                "JobVersion",
                "job-1:v2")
        };

        var service = new RootCauseAnalysisService();
        var report = service.Analyze(new RootCauseAnalysisRequest("NG率升高", Samples: samples, Events: events));

        Assert.DoesNotContain(report.Suspects, s => s.SuspectId == "recipe-change");
        Assert.NotNull(report.PostAnomalyChanges);
        Assert.Single(report.PostAnomalyChanges!);
        Assert.Equal("ev-post-recipe", report.PostAnomalyChanges![0].EventId);
    }

    [Fact]
    public void Analyze_CameraGainChange_DetectedWithRubricScore()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 11, 0, 0, TimeSpan.Zero);
        var samples = new List<RootCauseObservationSample>();
        for (var i = 0; i < 15; i++)
        {
            samples.Add(new RootCauseObservationSample(
                $"gb-{i}", t0.AddSeconds(i * 5), "OK",
                CameraExposureUs: 5000, CameraGain: 1.0, MeanBrightness: 110));
        }
        for (var i = 0; i < 15; i++)
        {
            samples.Add(new RootCauseObservationSample(
                $"ga-{i}", t0.AddSeconds(75 + i * 5), i % 3 == 0 ? "NG" : "OK",
                CameraExposureUs: 5000, CameraGain: 2.5, MeanBrightness: 145));
        }

        var service = new RootCauseAnalysisService();
        var report = service.Analyze(new RootCauseAnalysisRequest("增益变化测试", Samples: samples));

        var gainSuspect = Assert.Single(report.Suspects, s => s.SuspectId == "gain-change");
        Assert.Equal(EvidenceLevel.L2_StatisticallyCorrelated, gainSuspect.EvidenceLevel);
        Assert.Equal(RootCauseConclusionKind.CorrelatedSuspect, gainSuspect.ConclusionKind);
        Assert.True(gainSuspect.EvidenceScore > 0);
        Assert.Contains(gainSuspect.ScoreBreakdown, f => f.Name == "L1 变化检测与时序先验" && f.Points > 0);
    }

    [Fact]
    public void ApplyReplayVerificationAndConfirm_UpgradesL3ThenL4ConfirmedCause()
    {
        var t0 = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var samples = new List<RootCauseObservationSample>();
        for (var i = 0; i < 20; i++)
        {
            samples.Add(new RootCauseObservationSample(
                $"rb-{i}", t0.AddSeconds(i * 5), "OK",
                JobId: "job-9", JobVersion: 1));
        }
        for (var i = 0; i < 20; i++)
        {
            samples.Add(new RootCauseObservationSample(
                $"ra-{i}", t0.AddSeconds(100 + i * 5), i % 4 == 0 ? "NG" : "OK",
                JobId: "job-9", JobVersion: 2));
        }

        var service = new RootCauseAnalysisService();
        var initial = service.Analyze(new RootCauseAnalysisRequest("配方变更验证", Samples: samples));
        var l2Score = initial.PrimarySuspect!.EvidenceScore;
        Assert.Equal(EvidenceLevel.L2_StatisticallyCorrelated, initial.PrimarySuspect.EvidenceLevel);
        Assert.Equal(RootCauseConclusionKind.CorrelatedSuspect, initial.PrimarySuspect.ConclusionKind);

        // L3: 使用旧配方 v1 回放异常图像，NG 率从 25% 降至 0%
        var afterReplay = service.ApplyReplayVerification(initial.ReportId, new ReplayVerificationResult(
            SuspectId: "recipe-change",
            TargetBaselineVersion: "v1",
            ReplayedSampleCount: 20,
            OriginalNgRate: 0.25,
            ReplayedNgRate: 0.0,
            Improved: true));

        Assert.NotNull(afterReplay);
        Assert.Equal(EvidenceLevel.L3_ReplayVerified, afterReplay!.PrimarySuspect!.EvidenceLevel);
        Assert.Equal(RootCauseConclusionKind.CorrelatedSuspect, afterReplay.PrimarySuspect.ConclusionKind);
        Assert.Equal(l2Score + 25, afterReplay.PrimarySuspect.EvidenceScore);

        // L4: 工程师确认后才升级为 ConfirmedCause
        var afterConfirm = service.ConfirmSuspect(initial.ReportId, new RootCauseConfirmation(
            SuspectId: "recipe-change",
            Method: RootCauseConfirmationMethod.EngineerConfirmed,
            ConfirmedBy: "eng-alice",
            Notes: "已回滚至 v1 并复测 50 件全部 OK"));

        Assert.NotNull(afterConfirm);
        Assert.Equal(EvidenceLevel.L4_Confirmed, afterConfirm!.PrimarySuspect!.EvidenceLevel);
        Assert.Equal(RootCauseConclusionKind.ConfirmedCause, afterConfirm.PrimarySuspect.ConclusionKind);
        Assert.Equal(l2Score + 50, afterConfirm.PrimarySuspect.EvidenceScore);
    }
}
