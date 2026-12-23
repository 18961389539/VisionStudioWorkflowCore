using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Api.Shadow;
using VisionStudio.Engine;

namespace VisionStudio.Api.Tests;

/// <summary>
/// Shadow Mode 影子运行模式 P1（2026-12-22）：
/// - 使用同一帧图像运行新旧配方；
/// - 候选配方禁止外部设备动作；
/// - 候选配方异常不阻塞正式生产；
/// - 资源不足时优先暂停影子运行；
/// - 自动记录判定差异、一键创建复核数据集并支持导出报告。
/// </summary>
public sealed class ShadowModeTests
{
    [Fact]
    public void StartShadow_RejectsCandidateWorkflowWithDeviceOrRobotSideEffects()
    {
        var service = new ShadowRunService(
            new FakeShadowExecutor((_, _) => Task.FromResult(OkResult(5.0))),
            new ShadowDisagreementStore());

        var unsafeWorkflow = new WorkflowDefinition("wf-unsafe", "Unsafe Shadow", [
            new NodeDefinition("n1", "image.acquire", "Acquire", null, new()),
            new NodeDefinition("w1", "device.writeTag", "PLC Write", null, new())
        ], []);

        var ex = Assert.Throws<ApiConflictException>(() => service.StartShadow(
            new StartShadowRunRequest("st-1", "job-1", 10, "job-1", 11, unsafeWorkflow)));
        Assert.Contains("device.writeTag", ex.Message);
    }

    [Fact]
    public async Task ShadowRun_SameFrameComparison_IsolatesExceptions_CreatesReviewDataset_AndExportsReport()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var traces = new TraceabilityStore(db, env, new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions { OkReplaySampleEvery = 1 }));
        var datasets = new DatasetValidationStore(db, traces, null!);
        var disagreements = new ShadowDisagreementStore();

        var seenFrameIds = new List<string?>();
        var executor = new FakeShadowExecutor((wf, frame) =>
        {
            seenFrameIds.Add(frame.FrameReference);
            if (frame.CycleId == "cyc-err")
                throw new InvalidOperationException("candidate algorithm crashed");

            var shadowDisp = frame.CycleId == "cyc-diff" ? "OK" : frame.PrimaryDisposition;
            return Task.FromResult(new WorkflowRunResult(
                $"sh-{frame.CycleId}", true, 12.0, false, 0, 0, [], [], null, QualityDisposition: shadowDisp));
        });

        var availableMemoryMb = 1024.0;
        var service = new ShadowRunService(
            executor, disagreements, datasets, NullLogger<ShadowRunService>.Instance, () => availableMemoryMb);

        var safeWorkflow = new WorkflowDefinition("wf-safe", "Safe Candidate", [
            new NodeDefinition("n1", "image.synthetic", "Source", null, new())
        ], []);
        service.StartShadow(new StartShadowRunRequest(
            "st-shadow", "job-s", 10, "job-s", 11, safeWorkflow, MinAvailableMemoryMb: 256));

        // 预先落盘一条可回放的正式追溯，供一键创建复核数据集使用
        var wfForTrace = new WorkflowDefinition("wf-primary", "Primary", [
            new NodeDefinition("n1", "image.synthetic", "Source", null, new())
        ], []);
        await traces.RecordAsync(
            new WorkflowRunResult("run-diff", true, 20.0, false, 0, 0, [], [], null,
                QualityDisposition: "NG",
                ReplayInput: new ReplayInputArtifact([1, 2, 3, 4], "n1", 2, 2)),
            wfForTrace,
            new RunTraceContext("AdHoc"),
            default);
        await traces.RecordAsync(
            new WorkflowRunResult("run-err", true, 20.0, false, 0, 0, [], [], null,
                QualityDisposition: "OK",
                ReplayInput: new ReplayInputArtifact([1, 2, 3, 4], "n1", 2, 2)),
            wfForTrace,
            new RunTraceContext("AdHoc"),
            default);

        // 1. 正常一致帧
        Assert.True(await service.EvaluateShadowFrameAsync(new ShadowPrimaryCycleInput(
            "st-shadow", "cyc-ok", "run-ok", "OK", 35.0, FrameReference: "frame-100")));
        // 2. 判定不一致帧（正式 NG vs 候选 OK）
        Assert.True(await service.EvaluateShadowFrameAsync(new ShadowPrimaryCycleInput(
            "st-shadow", "cyc-diff", "run-diff", "NG", 35.0, FrameReference: "frame-101")));
        // 3. 候选异常帧：不抛异常、不阻塞正式生产
        Assert.True(await service.EvaluateShadowFrameAsync(new ShadowPrimaryCycleInput(
            "st-shadow", "cyc-err", "run-err", "OK", 35.0, FrameReference: "frame-102")));
        // 4. 资源不足时自动暂停影子运行
        availableMemoryMb = 128.0;
        Assert.False(await service.EvaluateShadowFrameAsync(new ShadowPrimaryCycleInput(
            "st-shadow", "cyc-paused", "run-paused", "OK", 35.0, FrameReference: "frame-103")));

        Assert.Equal(["frame-100", "frame-101", "frame-102"], seenFrameIds);

        var report = service.GetReport("st-shadow");
        Assert.Equal(3, report.Metrics.TotalCompared);
        Assert.Equal(2, report.Metrics.DisagreementCount); // cyc-diff (NG vs OK) + cyc-err (OK vs ERROR)
        Assert.Equal(1, report.Metrics.ShadowError);
        Assert.True(report.ResourceStatus.PausedDueToResourcePressure);
        Assert.Equal(1, report.ResourceStatus.SkippedCount);

        // 导出 Markdown 与 JSON 报告
        var md = report.ExportMarkdown();
        var json = report.ExportJson();
        Assert.Contains("Shadow Mode 配方验证报告", md);
        Assert.Contains("判定不一致", md);
        Assert.Contains("shadowSessionId", json);

        // 一键创建差异复核数据集
        var reviewDataset = await service.CreateReviewDatasetAsync("st-shadow", "shadow-review-ds", default);
        Assert.Equal("shadow-review-ds", reviewDataset.Dataset.Name);
        Assert.Equal(2, reviewDataset.Items.Count);
    }

    [Fact]
    public async Task ShadowRun_BoundedQueue_And_SharedFrameConsistency_Handles10000FramesWithoutBlocking()
    {
        var seenHashes = new System.Collections.Concurrent.ConcurrentBag<string>();
        var executor = new FakeShadowExecutor((wf, frame) =>
        {
            Assert.NotNull(frame.SharedFrame);
            using var img = frame.SharedFrame!.AcquireVisionImage();
            seenHashes.Add(VisionStudio.Imaging.SharedImageFrame.ComputeContentHash(img.Mat));
            return Task.FromResult(new WorkflowRunResult(
                $"sh-{frame.CycleId}", true, 1.0, false, 0, 0, [], [], null,
                QualityDisposition: "OK")
            {
                InputFrameHash = VisionStudio.Imaging.SharedImageFrame.ComputeContentHash(img.Mat)
            });
        });

        var service = new ShadowRunService(executor, new ShadowDisagreementStore());
        var safeWorkflow = new WorkflowDefinition("wf-safe", "Safe Candidate", [
            new NodeDefinition("n1", "image.acquire", "Acquire", null, new())
        ], []);
        service.StartShadow(new StartShadowRunRequest(
            "st-10k", "job-p", 1, "job-c", 2, safeWorkflow,
            MaxConcurrentShadowRuns: 2, MaxQueueDepth: 10_000, MinAvailableMemoryMb: 0));

        var pixels = new byte[32 * 32];
        Array.Fill(pixels, (byte)180);
        using var sharedFrame = VisionStudio.Imaging.SharedImageFrame.FromRawGray8(pixels, 32, 32);
        var expectedHash = sharedFrame.ContentHash;

        for (var i = 0; i < 10_000; i++)
        {
            Assert.True(service.TryEnqueueShadowFrame(new ShadowPrimaryCycleInput(
                "st-10k", $"cyc-{i}", $"run-{i}", "OK", 10.0,
                FrameReference: $"f-{i}", SharedFrame: sharedFrame, PrimaryFrameHash: expectedHash)));
        }

        await service.WaitForIdleAsync("st-10k", CancellationToken.None);
        var report = service.GetReport("st-10k");
        Assert.Equal(10_000, report.Metrics.TotalCompared);
        Assert.Equal(10_000, report.Metrics.FrameConsistencyChecked);
        Assert.Equal(10_000, report.Metrics.FrameConsistencyMatched);
        Assert.Equal(0, report.Metrics.FrameConsistencyMismatched);
        Assert.Equal(1.0, report.Metrics.FrameConsistencyRate);
        Assert.All(seenHashes, h => Assert.Equal(expectedHash, h));
    }

    [Fact]
    public void ShadowResultComparer_ZeroSamplesReturnsNullAgreementRate_AndDurationWindowIsBounded()
    {
        var comparer = new ShadowResultComparer(durationWindowSize: 128);
        var empty = comparer.Snapshot();
        Assert.Equal(0, empty.TotalCompared);
        Assert.Null(empty.AgreementRate);

        for (var i = 0; i < 20_000; i++)
            comparer.RecordComparison("OK", 10.0 + (i % 5), "OK", 12.0 + (i % 5), true);

        var snapshot = comparer.Snapshot();
        Assert.Equal(20_000, snapshot.TotalCompared);
        Assert.Null(snapshot.AgreementRate);
        Assert.Equal(0, snapshot.ValidComparableCount);
        Assert.Equal(20_000, snapshot.FrameMissingCount);
        Assert.Equal(0.0, snapshot.FrameVerificationCoverageRate);
        Assert.Null(snapshot.FrameSameRate);
        Assert.InRange(snapshot.PrimaryAverageDurationMs, 11.9, 12.1);
        Assert.InRange(snapshot.PrimaryP99DurationMs, 13.0, 14.1);
    }

    [Fact]
    public void ShadowResultComparer_ReportsValidDenominatorCoverageAndSameFrameRateSeparately()
    {
        var withMismatch = new ShadowResultComparer();
        for (var i = 0; i < 100; i++)
        {
            var primaryHash = $"primary-{i}";
            var shadowHash = i switch
            {
                < 90 => primaryHash,
                < 95 => $"shadow-{i}",
                _ => null
            };
            withMismatch.RecordComparison("OK", 10, i < 9 ? "NG" : "OK", 12, true, primaryHash, shadowHash);
        }

        var snapshot = withMismatch.Snapshot();
        Assert.Equal(100, snapshot.TotalCompared);
        Assert.Equal(90, snapshot.ValidComparableCount);
        Assert.Equal(9, snapshot.ComparableDisagreementCount);
        Assert.Equal(81.0 / 90.0, snapshot.AgreementRate!.Value, 6);
        Assert.Equal(95, snapshot.FrameConsistencyChecked);
        Assert.Equal(90, snapshot.FrameConsistencyMatched);
        Assert.Equal(5, snapshot.FrameConsistencyMismatched);
        Assert.Equal(5, snapshot.FrameMissingCount);
        Assert.Equal(0.95, snapshot.FrameVerificationCoverageRate!.Value, 6);
        Assert.Equal(90.0 / 95.0, snapshot.FrameSameRate!.Value, 6);
        Assert.Equal(90.0 / 95.0, snapshot.FrameConsistencyRate!.Value, 6);
    }

    [Fact]
    public async Task ShadowRun_DoesNotFallBackToSharedFrameHash_WhenCandidateOmitsInputHash()
    {
        var executor = new FakeShadowExecutor((_, _) => Task.FromResult(
            new WorkflowRunResult("sh-no-hash", true, 1.0, false, 0, 0, [], [], null, QualityDisposition: "OK")));
        var service = new ShadowRunService(executor, new ShadowDisagreementStore());
        service.StartShadow(new StartShadowRunRequest(
            "st-hash", "job-p", 1, "job-c", 2,
            new WorkflowDefinition("wf-safe", "Safe Candidate",
                [new NodeDefinition("n1", "image.acquire", "Acquire", null, new())], []),
            MinAvailableMemoryMb: 0));

        var pixels = new byte[16 * 16];
        Array.Fill(pixels, (byte)180);
        using var frame = VisionStudio.Imaging.SharedImageFrame.FromRawGray8(pixels, 16, 16);
        Assert.True(await service.EvaluateShadowFrameAsync(new ShadowPrimaryCycleInput(
            "st-hash", "cyc-1", "run-1", "OK", 5.0,
            SharedFrame: frame, PrimaryFrameHash: frame.ContentHash)));

        var report = service.GetReport("st-hash");
        Assert.Equal(0, report.Metrics.FrameConsistencyChecked);
        Assert.Equal(1, report.Metrics.FrameMissingCount);
        Assert.Equal(0.0, report.Metrics.FrameVerificationCoverageRate);
        Assert.Null(report.Metrics.AgreementRate);
        Assert.Null(report.Metrics.FrameSameRate);
        Assert.Contains("未核验 1 帧", report.Summary);
    }

    [Fact]
    public async Task ShadowDisagreementStore_PersistsInSqlite_LabelsUnreviewedAsUnlabeled_AndGatesAcceptanceDatasetToConfirmed()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var traces = new TraceabilityStore(db, env, new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions { OkReplaySampleEvery = 1 }));
        var datasets = new DatasetValidationStore(db, traces, null!);

        var wf = new WorkflowDefinition("wf-gt", "GT", [
            new NodeDefinition("n1", "image.synthetic", "Source", null, new())
        ], []);
        await traces.RecordAsync(
            new WorkflowRunResult("run-gt-1", true, 10, false, 0, 0, [], [], null, QualityDisposition: "NG",
                ReplayInput: new ReplayInputArtifact([1, 2, 3, 4], "n1", 2, 2)),
            wf, new RunTraceContext("AdHoc"), default);
        await traces.RecordAsync(
            new WorkflowRunResult("run-gt-2", true, 10, false, 0, 0, [], [], null, QualityDisposition: "REVIEW",
                ReplayInput: new ReplayInputArtifact([1, 2, 3, 4], "n1", 2, 2)),
            wf, new RunTraceContext("AdHoc"), default);

        var store1 = new ShadowDisagreementStore(db);
        store1.Record(new ShadowDisagreementRecord(
            "diff-1", "sess-1", "st-1", "cyc-1", "run-gt-1", "frame-1", "NG", "OK", 10, 12, DateTimeOffset.UtcNow));
        store1.Record(new ShadowDisagreementRecord(
            "diff-2", "sess-1", "st-1", "cyc-2", "run-gt-2", "frame-2", "REVIEW", "OK", 10, 12, DateTimeOffset.UtcNow));

        // 未人工确认前：不能创建正式验收数据集，但可创建待标注复核数据集（全部标记为 UNLABELED）
        await Assert.ThrowsAsync<ApiConflictException>(() =>
            store1.CreateReviewDatasetAsync(datasets, "acceptance-empty", "sess-1", default, confirmedOnly: true));

        var pendingDs = await store1.CreateReviewDatasetAsync(datasets, "pending-review-ds", "sess-1", default, confirmedOnly: false);
        Assert.Equal(2, pendingDs.Items.Count);
        Assert.All(pendingDs.Items, item => Assert.Equal("UNLABELED", item.ExpectedDisposition));

        // 人工复核第一条：实际产品合格（候选 OK 才是真值，正式 NG 属于误判）
        store1.ReviewDisagreement("diff-1", new ReviewShadowDisagreementRequest(
            HumanDisposition: "OK",
            ReviewedBy: "qa-engineer",
            DefectCategory: "false-reject",
            ReviewNote: "Confirmed good part; primary threshold too strict",
            Confirm: true));

        // 模拟软件重启：新建 ShadowDisagreementStore 实例从 SQLite 恢复
        var store2 = new ShadowDisagreementStore(db);
        var restored = store2.List("sess-1");
        Assert.Equal(2, restored.Count);
        var confirmed = Assert.Single(restored, x => x.DisagreementId == "diff-1");
        Assert.Equal(ShadowReviewStatus.Confirmed, confirmed.ReviewStatus);
        Assert.Equal("OK", confirmed.HumanDisposition);
        Assert.Equal("qa-engineer", confirmed.ReviewedBy);
        Assert.Equal("false-reject", confirmed.DefectCategory);

        // 只有经过人工确认的样本才能进入正式验收数据集，且 ExpectedDisposition 使用人工真值 OK
        var acceptanceDs = await store2.CreateReviewDatasetAsync(datasets, "acceptance-confirmed", "sess-1", default, confirmedOnly: true);
        var acceptedItem = Assert.Single(acceptanceDs.Items);
        Assert.Equal("run-gt-1", acceptedItem.SourceRef);
        Assert.Equal("OK", acceptedItem.ExpectedDisposition);
    }

    private static WorkflowRunResult OkResult(double ms)
        => new("sh-ok", true, ms, false, 0, 0, [], [], null, QualityDisposition: "OK");

    private sealed class FakeShadowExecutor(
        Func<WorkflowDefinition, ShadowPrimaryCycleInput, Task<WorkflowRunResult>> run) : IShadowWorkflowExecutor
    {
        public Task<WorkflowRunResult> ExecuteShadowAsync(
            WorkflowDefinition candidateWorkflow, ShadowPrimaryCycleInput frameInput, CancellationToken ct)
            => run(candidateWorkflow, frameInput);
    }
}
