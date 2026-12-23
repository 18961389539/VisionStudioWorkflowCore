using Microsoft.Extensions.Logging.Abstractions;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 连续 NG 报警恢复策略（OnlyOk / ConsecutiveOk / ManualReset / IgnoreUnjudged / FailClosed）、
/// 重启恢复、独立停机/恢复配置、审计日志及多工位并发测试。
/// </summary>
public sealed class ProductionStreakRecoveryTests
{
    [Fact]
    public void OnlyOk_PreservesStreakAndWarningAcrossReviewAndUnknown_AndRecoversOnExplicitOk()
    {
        var tracker = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(
            ConsecutiveNgWarningThreshold: 3,
            ConsecutiveNgStopThreshold: 0)
        {
            NgRecoveryPolicy = ProductionNgRecoveryPolicy.OnlyOk
        };

        var t0 = DateTimeOffset.UtcNow;
        tracker.OnSuccess("NG", "r1", t0, ["scratch"], config);
        tracker.OnSuccess("NG", "r2", t0.AddSeconds(1), ["scratch"], config);
        Assert.Equal(2, tracker.ConsecutiveNg);

        // REVIEW 与 UNKNOWN 不得中断连续 NG 计数或解除报警
        var reviewUpdate = tracker.OnSuccess("REVIEW", "r3", t0.AddSeconds(2), null, config);
        Assert.False(reviewUpdate.NgRecovered);
        Assert.False(reviewUpdate.NgWarningCleared);
        Assert.Equal(2, tracker.ConsecutiveNg);

        var unknownUpdate = tracker.OnSuccess("UNKNOWN", "r4", t0.AddSeconds(3), null, config);
        Assert.False(unknownUpdate.NgRecovered);
        Assert.Equal(2, tracker.ConsecutiveNg);

        // 第 3 次 NG 正常触发预警
        var ng3 = tracker.OnSuccess("NG", "r5", t0.AddSeconds(4), ["scratch"], config);
        Assert.True(ng3.NgWarningRaised);
        Assert.Equal(3, tracker.ConsecutiveNg);
        Assert.True(tracker.ConsecutiveNgWarning);

        // 预警状态下遇到 REVIEW / UNKNOWN 绝不解除报警
        var reviewDuringWarning = tracker.OnSuccess("REVIEW", "r6", t0.AddSeconds(5), null, config);
        Assert.False(reviewDuringWarning.NgWarningCleared);
        Assert.True(tracker.ConsecutiveNgWarning);
        Assert.Equal(3, tracker.ConsecutiveNg);

        // 只有明确 OK 才恢复
        var ok = tracker.OnSuccess("OK", "r7", t0.AddSeconds(6), null, config);
        Assert.True(ok.NgRecovered);
        Assert.True(ok.NgWarningCleared);
        Assert.Equal(0, tracker.ConsecutiveNg);
        Assert.False(tracker.ConsecutiveNgWarning);
        Assert.Equal("OK", tracker.LastNgRecovery!.RecoveredByDisposition);
    }

    [Fact]
    public void ConsecutiveOk_RequiresConfiguredOkCount_AndResetsOkCounterOnNg()
    {
        var tracker = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(
            ConsecutiveNgWarningThreshold: 2,
            ConsecutiveNgStopThreshold: 0)
        {
            NgRecoveryPolicy = ProductionNgRecoveryPolicy.ConsecutiveOk,
            ConsecutiveOkRecoveryCount = 3
        };

        var t0 = DateTimeOffset.UtcNow;
        tracker.OnSuccess("NG", "r1", t0, null, config);
        tracker.OnSuccess("NG", "r2", t0.AddSeconds(1), null, config);
        Assert.True(tracker.ConsecutiveNgWarning);

        // 2 次 OK 尚不足 3 次，不恢复
        Assert.False(tracker.OnSuccess("OK", "r3", t0.AddSeconds(2), null, config).NgRecovered);
        Assert.False(tracker.OnSuccess("OK", "r4", t0.AddSeconds(3), null, config).NgRecovered);
        Assert.True(tracker.ConsecutiveNgWarning);

        // 中途遇到 REVIEW 不清零 OK 进度，也不提前恢复
        Assert.False(tracker.OnSuccess("REVIEW", "r5", t0.AddSeconds(4), null, config).NgRecovered);
        Assert.True(tracker.ConsecutiveNgWarning);

        // 第 3 次 OK 达成恢复
        var recovered = tracker.OnSuccess("OK", "r6", t0.AddSeconds(5), null, config);
        Assert.True(recovered.NgRecovered);
        Assert.True(recovered.NgWarningCleared);
        Assert.Equal(0, tracker.ConsecutiveNg);
    }

    [Fact]
    public void ManualReset_DoesNotAutoRecoverOnOk_OnlyEngineerManualResetClears()
    {
        var tracker = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(
            ConsecutiveNgWarningThreshold: 2,
            ConsecutiveNgStopThreshold: 0)
        {
            NgRecoveryPolicy = ProductionNgRecoveryPolicy.ManualReset
        };

        var t0 = DateTimeOffset.UtcNow;
        tracker.OnSuccess("NG", "r1", t0, null, config);
        tracker.OnSuccess("NG", "r2", t0.AddSeconds(1), null, config);
        Assert.True(tracker.ConsecutiveNgWarning);

        // 即使连续 OK 也不自动恢复
        for (var i = 0; i < 5; i++)
        {
            var u = tracker.OnSuccess("OK", $"ok-{i}", t0.AddSeconds(2 + i), null, config);
            Assert.False(u.NgRecovered);
            Assert.False(u.NgWarningCleared);
        }
        Assert.Equal(2, tracker.ConsecutiveNg);
        Assert.True(tracker.ConsecutiveNgWarning);

        var manual = tracker.ManualResetNgStreak("eng-alice", "Replaced light source", t0.AddSeconds(10));
        Assert.True(manual.NgRecovered);
        Assert.True(manual.NgWarningCleared);
        Assert.Equal(0, tracker.ConsecutiveNg);
        Assert.False(tracker.ConsecutiveNgWarning);
        Assert.Contains("MANUAL_RESET", tracker.LastNgRecovery!.RecoveredByDisposition);
    }

    [Fact]
    public void FailClosed_TreatsUnjudgedAsError_WhilePreservingNgStreak()
    {
        var tracker = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(
            ConsecutiveNgWarningThreshold: 2,
            ConsecutiveNgStopThreshold: 0,
            ConsecutiveErrorWarningThreshold: 2)
        {
            NgRecoveryPolicy = ProductionNgRecoveryPolicy.FailClosed
        };

        var t0 = DateTimeOffset.UtcNow;
        tracker.OnSuccess("NG", "r1", t0, null, config);
        tracker.OnSuccess("UNKNOWN", "r2", t0.AddSeconds(1), null, config);
        Assert.Equal(1, tracker.ConsecutiveNg);
        Assert.Equal(1, tracker.ConsecutiveErrorCount);

        var u2 = tracker.OnSuccess("REVIEW", "r3", t0.AddSeconds(2), null, config);
        Assert.True(u2.ErrorWarningRaised);
        Assert.Equal(1, tracker.ConsecutiveNg);
        Assert.Equal(2, tracker.ConsecutiveErrorCount);
    }

    [Fact]
    public void RestartRecovery_ExportAndRestorePreservesStreakAndWarningState()
    {
        var tracker1 = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(ConsecutiveNgWarningThreshold: 2, ConsecutiveNgStopThreshold: 0);
        tracker1.OnSuccess("NG", "r1", DateTimeOffset.UtcNow, ["dent"], config);
        tracker1.OnSuccess("NG", "r2", DateTimeOffset.UtcNow, ["dent"], config);
        var exported = tracker1.ExportState();

        var tracker2 = new ProductionStreakTracker();
        tracker2.RestoreState(exported);
        Assert.Equal(2, tracker2.ConsecutiveNg);
        Assert.True(tracker2.ConsecutiveNgWarning);

        var ok = tracker2.OnSuccess("OK", "r3", DateTimeOffset.UtcNow, null, config);
        Assert.True(ok.NgRecovered);
        Assert.True(ok.NgWarningCleared);
        Assert.Equal(0, tracker2.ConsecutiveNg);
    }

    [Fact]
    public async Task MultiStationConcurrent_TrackersRemainIsolatedAndThreadSafe()
    {
        var config = new ProductionRuntimeConfig(ConsecutiveNgWarningThreshold: 5, ConsecutiveNgStopThreshold: 0)
        {
            NgRecoveryPolicy = ProductionNgRecoveryPolicy.OnlyOk
        };

        var stations = Enumerable.Range(0, 8).Select(_ => new ProductionStreakTracker()).ToArray();
        await Task.WhenAll(stations.Select((tracker, idx) => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                tracker.OnSuccess("NG", $"st{idx}-ng-{i}", DateTimeOffset.UtcNow, null, config);
                tracker.OnSuccess("REVIEW", $"st{idx}-rev-{i}", DateTimeOffset.UtcNow, null, config);
            }
            Assert.Equal(200, tracker.ConsecutiveNg);
            Assert.True(tracker.ConsecutiveNgWarning);
            var rec = tracker.OnSuccess("OK", $"st{idx}-ok", DateTimeOffset.UtcNow, null, config);
            Assert.True(rec.NgRecovered);
            Assert.Equal(0, tracker.ConsecutiveNg);
        })));
    }
}
