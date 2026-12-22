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
