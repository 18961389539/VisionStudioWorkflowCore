using VisionStudio.Api;
using VisionStudio.Engine;

namespace VisionStudio.Api.Tests;

/// <summary>
/// 生产控制台数据一致性 P0（2026-12-22）：
/// 连续计数器独立于 50 条追溯窗口、统一周期身份关联（10 万次运行 0 错配）、
/// 换型版本/重复启动/多工站隔离口径。
/// </summary>
public sealed class ProductionConsoleConsistencyTests
{
    [Fact]
    public void StreakTracker_CountsThousandConsecutiveNg_WithoutTraceWindowLimit()
    {
        var tracker = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(
            ConsecutiveNgWarningThreshold: 100,
            ConsecutiveNgStopThreshold: 0,
            ConsecutiveErrorWarningThreshold: 2);
        var baseTime = new DateTimeOffset(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);
        ProductionStreakUpdate? last = null;

        for (var i = 0; i < 1000; i++)
            last = tracker.OnSuccess("NG", $"run-{i}", baseTime.AddSeconds(i), ["scratch"], config);

        var snapshot = tracker.Snapshot();
        Assert.Equal(1000, snapshot.ConsecutiveNg);
        Assert.Equal(1000, snapshot.MaxConsecutiveNg);
        Assert.Equal(1000, Assert.Single(snapshot.ConsecutiveDefects).Count);
        Assert.Equal("scratch", snapshot.ConsecutiveDefects[0].DefectType);
        Assert.True(snapshot.ConsecutiveNgWarning);
        Assert.True(last!.NgWarningRaised is false); // 预警只在跨阈值那一次触发
        Assert.Null(snapshot.LastOkAt);
        Assert.Equal(baseTime.AddSeconds(999), snapshot.LastNgAt);
        Assert.Null(snapshot.LastNgRecovery);

        var recovered = tracker.OnSuccess("OK", "run-ok", baseTime.AddSeconds(1000), null, config);
        var afterOk = tracker.Snapshot();
        Assert.True(recovered.NgRecovered);
        Assert.True(recovered.NgWarningCleared);
        Assert.Equal(0, afterOk.ConsecutiveNg);
        Assert.Equal(1000, afterOk.MaxConsecutiveNg);
        Assert.Empty(afterOk.ConsecutiveDefects);
        Assert.Equal(baseTime.AddSeconds(1000), afterOk.LastOkAt);
        Assert.NotNull(afterOk.LastNgRecovery);
        Assert.Equal(1000, afterOk.LastNgRecovery!.PreviousConsecutiveNg);
        Assert.Equal("run-999", afterOk.LastNgRecovery.LastNgRunId);
        Assert.Equal("run-ok", afterOk.LastNgRecovery.RecoveredByRunId);
    }

    [Fact]
    public void StreakTracker_RaisesNgWarningOnce_AndStopRequestOnceAtConfiguredThreshold()
    {
        var tracker = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(
            ConsecutiveNgWarningThreshold: 2,
            ConsecutiveNgStopThreshold: 3,
            ConsecutiveErrorWarningThreshold: 0);
        var at = DateTimeOffset.UtcNow;

        var first = tracker.OnSuccess("NG", "r1", at, null, config);
        var second = tracker.OnSuccess("NG", "r2", at, null, config);
        var third = tracker.OnSuccess("NG", "r3", at, null, config);
        var fourth = tracker.OnSuccess("NG", "r4", at, null, config);

        Assert.False(first.NgWarningRaised);
        Assert.True(second.NgWarningRaised);
        Assert.False(second.NgStopRequested);
        Assert.True(third.NgStopRequested);
        Assert.False(fourth.NgStopRequested); // 已请求后不重复触发
        Assert.False(fourth.NgWarningRaised); // 预警不重复触发
        var snapshot = tracker.Snapshot();
        Assert.True(snapshot.ConsecutiveNgStopRequested);
        Assert.Contains("threshold 3", snapshot.ConsecutiveNgStopReason!, StringComparison.Ordinal);
        Assert.Equal(4, snapshot.ConsecutiveNg);
        Assert.Equal(4, snapshot.MaxConsecutiveNg);
    }

    [Fact]
    public void StreakTracker_ErrorWarning_AndResetOnSuccess()
    {
        var tracker = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(
            ConsecutiveNgWarningThreshold: 0,
            ConsecutiveNgStopThreshold: 0,
            ConsecutiveErrorWarningThreshold: 2);
        var at = DateTimeOffset.UtcNow;

        var first = tracker.OnError(at, config);
        var second = tracker.OnError(at, config);
        var third = tracker.OnError(at, config);
        Assert.False(first.ErrorWarningRaised);
        Assert.True(second.ErrorWarningRaised);
        Assert.False(third.ErrorWarningRaised);
        Assert.Equal(3, tracker.ConsecutiveErrorCount);

        // 成功周期中断连续异常并恢复预警。
        var recovered = tracker.OnSuccess("OK", "ok-1", at, null, config);
        Assert.True(recovered.ErrorWarningCleared);
        Assert.Equal(0, tracker.ConsecutiveErrorCount);
        Assert.Equal(at, tracker.LastOkAt);
    }

    [Fact]
    public void StreakTracker_CountsConsecutiveSameTypeDefects_AndClearsOnNonNg()
    {
        var tracker = new ProductionStreakTracker();
        var config = new ProductionRuntimeConfig(ConsecutiveNgWarningThreshold: 0, ConsecutiveNgStopThreshold: 0);
        var at = DateTimeOffset.UtcNow;

        tracker.OnSuccess("NG", "r1", at, ["scratch", "pit"], config);
        tracker.OnSuccess("NG", "r2", at, ["scratch"], config);
        tracker.OnSuccess("NG", "r3", at, ["scratch", "stain"], config);
        var snapshot = tracker.Snapshot();

        Assert.Equal(3, snapshot.ConsecutiveDefects.Count);
        Assert.Equal(new ProductionConsecutiveDefect("scratch", 3), snapshot.ConsecutiveDefects[0]);
        Assert.Equal(new ProductionConsecutiveDefect("pit", 1), snapshot.ConsecutiveDefects[1]);
        Assert.Equal(new ProductionConsecutiveDefect("stain", 1), snapshot.ConsecutiveDefects[2]);

        tracker.OnSuccess("REVIEW", "r4", at, null, config);
        Assert.Empty(tracker.Snapshot().ConsecutiveDefects);
        Assert.Equal(0, tracker.ConsecutiveNg);
    }

    [Fact]
    public void ResultFacts_ExtractsDefectTypesAndProductSnFromNodeSummaries()
    {
        var result = new WorkflowRunResult("run-1", true, 1, false, 0, 0,
        [
            new NodeRunReport("d1", "defect.scratch", true, 1, new Dictionary<string, object?> { ["defectType"] = "scratch" }),
            new NodeRunReport("d2", "defect.classify", true, 1, new Dictionary<string, object?> { ["className"] = "pit" }),
            new NodeRunReport("b1", "recognition.barcode", true, 1, new Dictionary<string, object?> { ["productSn"] = "SN-0001" }),
            new NodeRunReport("m1", "measure.caliperWidth", true, 1, new Dictionary<string, object?> { ["value"] = 10.0 })
        ], [], null, QualityDisposition: "NG");

        Assert.Equal(["pit", "scratch"], ProductionResultFacts.DefectTypes(result).OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal("SN-0001", ProductionResultFacts.ProductSn(result));
    }

    [Fact]
    public void LatestResultScope_RejectsOldVersionOldSessionAndOtherStation()
    {
        var now = DateTimeOffset.UtcNow;
        var result = new ProductionStationResultSnapshot(
            "station-a", "run-1", "job-a", 2, true, "NG", 10, now,
            SessionId: "session-2", CycleId: "station-a:session-2:5", CaptureId: "cap-5");

        Assert.True(ProductionCycleCorrelator.IsLatestResultInScope(result, "station-a", "job-a", 2, "session-2", now.AddMinutes(-1)));
        Assert.False(ProductionCycleCorrelator.IsLatestResultInScope(result with { JobVersion = 1 }, "station-a", "job-a", 2, "session-2", now.AddMinutes(-1)));
        Assert.False(ProductionCycleCorrelator.IsLatestResultInScope(result with { SessionId = "session-1" }, "station-a", "job-a", 2, "session-2", now.AddMinutes(-1)));
        Assert.False(ProductionCycleCorrelator.IsLatestResultInScope(result, "station-a", "job-a", 2, "session-2", now.AddMinutes(1)));
        Assert.False(ProductionCycleCorrelator.IsLatestResultInScope(result, "station-b", "job-a", 2, "session-2", now.AddMinutes(-1)));
        Assert.False(ProductionCycleCorrelator.IsLatestResultInScope(result with { JobId = "job-b" }, "station-a", "job-a", 2, "session-2", now.AddMinutes(-1)));
    }

    [Fact]
    public void TraceScope_IsStrictPerStationJobAndVersion()
    {
        var trace = Trace("station-a", "run-1", "job-a", 2, "NG");
        Assert.True(ProductionCycleCorrelator.IsTraceScopeMatch(trace, "ProductionRuntime:station-a", "job-a", 2));
        Assert.False(ProductionCycleCorrelator.IsTraceScopeMatch(trace, "ProductionRuntime:station-b", "job-a", 2));
        Assert.False(ProductionCycleCorrelator.IsTraceScopeMatch(trace with { JobVersion = 1 }, "ProductionRuntime:station-a", "job-a", 2));
        Assert.False(ProductionCycleCorrelator.IsTraceScopeMatch(trace with { JobId = "job-b" }, "ProductionRuntime:station-a", "job-a", 2));
        Assert.False(ProductionCycleCorrelator.IsTraceScopeMatch(null, "ProductionRuntime:station-a", "job-a", 2));
    }

    [Fact]
    public void Correlator_MarksNewCycleImagePending_WhenTraceIsNotReadyOrMismatched()
    {
        var now = DateTimeOffset.UtcNow;
        var result = new ProductionStationResultSnapshot(
            "station-a", "run-new", "job-a", 2, true, "NG", 10, now,
            SessionId: "s1", CycleId: "station-a:s1:9", CaptureId: "station-a:s1:9:cap", ProductSn: "SN-9");

        var pending = ProductionCycleCorrelator.CreateCycle("station-a", "job-a", 2, result, null, imagePending: true);
        Assert.NotNull(pending);
        Assert.Equal("run-new", pending!.RunId);
        Assert.Equal("station-a:s1:9", pending.CycleId);
        Assert.Equal("SN-9", pending.ProductSn);
        Assert.True(pending.ImagePending);
        Assert.False(pending.ImageReady);
        Assert.Null(pending.ImageReference);

        // 把上一件工件的 trace（不同 RunId/版本）传进来，必须被丢弃并保持 pending，绝不借用旧图。
        var staleTrace = Trace("station-a", "run-old", "job-a", 1, "OK", hasPreview: true);
        var guarded = ProductionCycleCorrelator.CreateCycle("station-a", "job-a", 2, result, staleTrace, imagePending: false);
        Assert.NotNull(guarded);
        Assert.True(guarded!.ImagePending);
        Assert.False(guarded.ImageReady);
        Assert.Null(guarded.ImageReference);

        var freshTrace = Trace("station-a", "run-new", "job-a", 2, "NG", hasPreview: true);
        var ready = ProductionCycleCorrelator.CreateCycle("station-a", "job-a", 2, result, freshTrace, imagePending: false);
        Assert.NotNull(ready);
        Assert.False(ready!.ImagePending);
        Assert.True(ready.ImageReady);
        Assert.Equal($"/api/traces/run-new/preview", ready.ImageReference);
        Assert.True(ProductionCycleCorrelator.IsCycleBound(ready, freshTrace, "ProductionRuntime:station-a"));
        Assert.False(ProductionCycleCorrelator.IsCycleBound(ready, freshTrace with { RunId = "other" }, "ProductionRuntime:station-a"));
    }

    [Fact]
    public void Correlator_HundredThousandRuns_HaveZeroAssociationErrors()
    {
        var stations = new[] { "default", "station-a", "station-b", "station-c" };
        var start = new DateTimeOffset(2026, 12, 22, 0, 0, 0, TimeSpan.Zero);
        var errors = 0;
        var seen = new Dictionary<string, (string Station, int Version)>(StringComparer.Ordinal);

        for (var i = 0; i < 100_000; i++)
        {
            var station = stations[i % stations.Length];
            var version = (i % 3) + 1;
            var runId = $"run-{i:D6}";
            var cycleId = $"{station}:session-{version}:{i}";
            var disposition = i % 7 == 0 ? "NG" : "OK";
            var completedAt = start.AddMilliseconds(i);

            var result = new ProductionStationResultSnapshot(
                station, runId, "job-a", version, true, disposition, 1.5, completedAt,
                SessionId: $"session-{version}", CycleId: cycleId, CaptureId: $"{cycleId}:cap",
                ProductSn: $"SN-{i:D6}");
            var trace = Trace(station, runId, "job-a", version, disposition, hasPreview: true, startedAt: completedAt);

            var cycle = ProductionCycleCorrelator.CreateCycle(station, "job-a", version, result, trace, imagePending: false);
            if (cycle is null
                || cycle.RunId != runId
                || cycle.CycleId != cycleId
                || cycle.JobVersion != version
                || cycle.StationId != station
                || cycle.ProductSn != $"SN-{i:D6}"
                || !cycle.ImageReady
                || !ProductionCycleCorrelator.IsCycleBound(cycle, trace, ProductionCycleCorrelator.TraceSourceFor(station))
                || !seen.TryAdd(runId, (station, version)))
            {
                errors++;
            }

            // 周期性注入跨工位/跨版本错配，确认关联器全部拒绝（不能被混入计数为正确）。
            if (i % 1000 == 0)
            {
                var otherStationTrace = trace with { Source = ProductionCycleCorrelator.TraceSourceFor(stations[(i + 1) % stations.Length]) };
                var wrongVersionTrace = trace with { JobVersion = version == 1 ? 2 : 1 };
                if (ProductionCycleCorrelator.IsCycleBound(cycle, otherStationTrace, ProductionCycleCorrelator.TraceSourceFor(station))
                    || ProductionCycleCorrelator.IsCycleBound(cycle, wrongVersionTrace, ProductionCycleCorrelator.TraceSourceFor(station)))
                    errors++;
            }
        }

        Assert.Equal(0, errors);
        Assert.Equal(100_000, seen.Count);
        Assert.Equal(stations.Length * 3, seen.Values.Distinct().Count()); // 4 工站 × 3 版本全部参与且互不混淆
    }

    private static RunTraceRecord Trace(
        string stationId, string runId, string? jobId, int? jobVersion, string disposition,
        bool hasPreview = false, DateTimeOffset? startedAt = null)
        => new(
            runId,
            startedAt ?? DateTimeOffset.UtcNow,
            ProductionCycleCorrelator.TraceSourceFor(stationId),
            jobId,
            jobVersion,
            "workflow-1",
            "Workflow",
            "hash",
            "manifest-hash",
            "Complete",
            disposition,
            1.5,
            0,
            0,
            hasPreview,
            false,
            null,
            null,
            null,
            []);
}
