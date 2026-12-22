using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Media;
using VisionStudio.Engine;
using VisionStudio.Optimization;

namespace VisionStudio.Api.Tests;

/// <summary>
/// AI 自动调参采纳幂等性与崩溃恢复 P0（2026-12-22）：
/// - 同一优化会话并发提交 100 次，只创建一个配方版本；
/// - 创建版本后模拟进程崩溃，重启恢复后状态为 Adopted 且不重复创建版本；
/// - 已采纳会话重复提交返回原有结果；
/// - 采纳和拒绝同时执行时只能有一个成功。
/// </summary>
public sealed class OptimizationAdoptionTests
{
    [Fact]
    public async Task AdoptAsync_100ConcurrentRequests_CreatesOnlyOneJobVersion_AndRepeatReturnsSameResult()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var jobs = new JobStore(db);
        var history = new OptimizationHistoryStore(Path.Combine(db.DataRoot, "optimization"));
        var service = CreateService(env, db, jobs, history);

        var workflow = SampleWorkflow(0.5);
        await jobs.CreateAsync(new CreateJobRequest("job-opt-100", "Opt Job", null, workflow, "initial"), default);
        var session = CreateAwaitingSession("opt-concurrent-100", workflow);
        await history.SaveAsync(session);

        // 并发提交 100 次采纳
        var tasks = Enumerable.Range(0, 100)
            .Select(i => service.AdoptAsync(
                session.SessionId,
                new OptimizationDecisionRequest($"concurrent-{i}", "job-opt-100"),
                $"engineer-{i}",
                default))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r =>
        {
            Assert.Equal(OptimizationSessionStatus.Adopted, r.Session.Status);
            Assert.Equal(2, r.CreatedJobVersion);
        });

        var job = await jobs.GetAsync("job-opt-100", default);
        Assert.NotNull(job);
        Assert.Equal(2, job!.LatestVersion);

        // 已采纳会话重复提交返回原有结果，不新增版本
        var repeated = await service.AdoptAsync(
            session.SessionId,
            new OptimizationDecisionRequest("repeat", "job-opt-100"),
            "engineer-repeat",
            default);
        Assert.Equal(2, repeated.CreatedJobVersion);
        Assert.Equal(OptimizationSessionStatus.Adopted, repeated.Session.Status);
        var jobAfterRepeat = await jobs.GetAsync("job-opt-100", default);
        Assert.Equal(2, jobAfterRepeat!.LatestVersion);
    }

    [Fact]
    public async Task AdoptAsync_CrashAfterVersionCreation_RecoversToAdoptedWithoutDuplicateVersion()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var jobs = new JobStore(db);
        var optDir = Path.Combine(db.DataRoot, "optimization");
        var history = new OptimizationHistoryStore(optDir);

        var workflow = SampleWorkflow(0.5);
        await jobs.CreateAsync(new CreateJobRequest("job-opt-crash", "Crash Recovery Job", null, workflow, "initial"), default);

        // 模拟崩溃现场：
        // 1. 配方版本 v2 已在 JobStore 创建成功（带有幂等备注前缀）；
        // 2. 采纳账本已记录 VersionCreated；
        // 3. 会话状态尚未更新为 Adopted，仍停留在 Adopting。
        var session = CreateAwaitingSession("opt-crash-1", workflow);
        var patched = OptimizationWorkflowSupport.WithNodeParameters(workflow, "node-1", new Dictionary<string, double> { ["threshold"] = 0.35 });
        var notePrefix = OptimizationAdoptionTransaction.BuildVersionNotePrefix(session.SessionId, "cand-1");
        var v2 = await jobs.AddVersionAsync("job-opt-crash", new SaveJobVersionRequest(patched, $"{notePrefix}：summary"), default);
        Assert.Equal(2, v2.Version);

        await history.SaveAsync(session with
        {
            Status = OptimizationSessionStatus.Adopting,
            AdoptedCandidateId = "cand-1",
            AdoptedJobId = "job-opt-crash",
            AdoptionIdempotencyKey = OptimizationAdoptionTransaction.BuildIdempotencyKey(session.SessionId, "cand-1", "job-opt-crash")
        });
        var txStore = new OptimizationAdoptionTransaction(optDir);
        var tx = await txStore.BeginOrGetAsync(session.SessionId, "cand-1", "job-opt-crash", "engineer-1", "note", default);
        await txStore.MarkVersionCreatedAsync(tx.IdempotencyKey, v2.Version, default);

        // 模拟进程重启：新建 OptimizationSessionService 实例
        var restartedService = CreateService(env, db, jobs, new OptimizationHistoryStore(optDir));
        var recovered = await restartedService.GetAsync(session.SessionId, default);
        Assert.Equal(OptimizationSessionStatus.Adopted, recovered.Status);
        Assert.Equal(2, recovered.AdoptedJobVersion);
        Assert.Equal("job-opt-crash", recovered.AdoptedJobId);

        // 重启后再次采纳也直接返回 v2，不新建 v3
        var reAdopted = await restartedService.AdoptAsync(
            session.SessionId, new OptimizationDecisionRequest("retry", "job-opt-crash"), "engineer-1", default);
        Assert.Equal(2, reAdopted.CreatedJobVersion);
        var job = await jobs.GetAsync("job-opt-crash", default);
        Assert.Equal(2, job!.LatestVersion);
    }

    [Fact]
    public async Task AdoptAndReject_ConcurrentExecution_OnlyOneSucceeds()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var jobs = new JobStore(db);
        var history = new OptimizationHistoryStore(Path.Combine(db.DataRoot, "optimization"));
        var service = CreateService(env, db, jobs, history);

        var workflow = SampleWorkflow(0.5);
        await jobs.CreateAsync(new CreateJobRequest("job-opt-race", "Race Job", null, workflow, "initial"), default);

        for (var round = 0; round < 10; round++)
        {
            var session = CreateAwaitingSession($"opt-race-{round}", workflow);
            await history.SaveAsync(session);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var adoptTask = Task.Run(async () =>
            {
                await gate.Task;
                return await service.AdoptAsync(
                    session.SessionId, new OptimizationDecisionRequest("adopt", "job-opt-race"), "eng-a", default);
            });
            var rejectTask = Task.Run(async () =>
            {
                await gate.Task;
                return await service.RejectAsync(
                    session.SessionId, new OptimizationDecisionRequest("reject"), "eng-b", default);
            });

            gate.SetResult();

            var adoptSucceeded = false;
            var rejectSucceeded = false;
            try { await adoptTask; adoptSucceeded = true; }
            catch (ApiConflictException) { }

            try { await rejectTask; rejectSucceeded = true; }
            catch (ApiConflictException) { }

            Assert.True(adoptSucceeded ^ rejectSucceeded, $"Exactly one of Adopt/Reject must succeed (round {round}).");
            var final = await service.GetAsync(session.SessionId, default);
            Assert.Equal(
                adoptSucceeded ? OptimizationSessionStatus.Adopted : OptimizationSessionStatus.Rejected,
                final.Status);
        }
    }

    [Fact]
    public async Task AdoptAsync_PreservesNonTargetNodeEdits_AndDetectsVersionChange()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var jobs = new JobStore(db);
        var history = new OptimizationHistoryStore(Path.Combine(db.DataRoot, "optimization"));
        var service = CreateService(env, db, jobs, history);

        var baseWorkflow = MultiNodeWorkflow(threshold: 0.5, kernelSize: 3);
        await jobs.CreateAsync(new CreateJobRequest("job-merge-1", "Merge Job", null, baseWorkflow, "v1"), default);

        // 工程师在 AI 后台运行期间修改非目标节点 filter-1 并保存 v2
        var v2Workflow = MultiNodeWorkflow(threshold: 0.5, kernelSize: 7);
        await jobs.AddVersionAsync("job-merge-1", new SaveJobVersionRequest(v2Workflow, "engineer updated filter"), default);

        var session = CreateAwaitingSession("opt-merge-1", baseWorkflow, baseJobId: "job-merge-1", baseJobVersion: 1);
        await history.SaveAsync(session);

        var result = await service.AdoptAsync(
            session.SessionId, new OptimizationDecisionRequest("merge", "job-merge-1"), "eng-1", default);

        Assert.Equal(3, result.CreatedJobVersion);
        Assert.NotNull(result.MergeResult);
        Assert.True(result.MergeResult!.VersionChanged);
        Assert.Equal(1, result.MergeResult.BaseJobVersion);
        Assert.Equal(2, result.MergeResult.CurrentJobVersion);
        Assert.Contains("filter-1", result.MergeResult.PreservedNonTargetNodeIds);

        var v3 = await jobs.GetVersionAsync("job-merge-1", 3, default);
        var node1 = v3!.Workflow.Nodes.Single(n => n.Id == "node-1");
        var filter1 = v3.Workflow.Nodes.Single(n => n.Id == "filter-1");
        Assert.Equal(0.35, node1.Parameters!["threshold"].GetDouble(), 6);
        Assert.Equal(7, filter1.Parameters!["kernelSize"].GetInt32());
    }

    [Fact]
    public async Task AdoptAsync_SameParameterConflict_ReportsBaseCurrentSuggestedDiff_UntilConfirmed()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var jobs = new JobStore(db);
        var history = new OptimizationHistoryStore(Path.Combine(db.DataRoot, "optimization"));
        var service = CreateService(env, db, jobs, history);

        var baseWorkflow = MultiNodeWorkflow(threshold: 0.5, kernelSize: 3);
        await jobs.CreateAsync(new CreateJobRequest("job-conflict", "Conflict Job", null, baseWorkflow, "v1"), default);
        var v2Workflow = MultiNodeWorkflow(threshold: 0.4, kernelSize: 3);
        await jobs.AddVersionAsync("job-conflict", new SaveJobVersionRequest(v2Workflow, "engineer tuned threshold"), default);

        var session = CreateAwaitingSession("opt-conflict", baseWorkflow, baseJobId: "job-conflict", baseJobVersion: 1);
        await history.SaveAsync(session);

        var ex = await Assert.ThrowsAsync<ApiConflictException>(() => service.AdoptAsync(
            session.SessionId, new OptimizationDecisionRequest("adopt", "job-conflict"), "eng-1", default));
        Assert.Contains("threshold", ex.Message);
        Assert.Contains("Base=0.5", ex.Message);
        Assert.Contains("Current=0.4", ex.Message);
        Assert.Contains("Suggested=0.35", ex.Message);

        // 未确认冲突时，会话仍为 AwaitingApproval 且未生成新版本
        var stillAwaiting = await service.GetAsync(session.SessionId, default);
        Assert.Equal(OptimizationSessionStatus.AwaitingApproval, stillAwaiting.Status);
        Assert.Equal(2, (await jobs.GetAsync("job-conflict", default))!.LatestVersion);

        // 显式确认冲突后允许合并
        var confirmed = await service.AdoptAsync(
            session.SessionId,
            new OptimizationDecisionRequest("confirmed", "job-conflict", ConfirmConflicts: true),
            "eng-1",
            default);
        Assert.Equal(3, confirmed.CreatedJobVersion);
        Assert.Single(confirmed.MergeResult!.Conflicts);
    }

    [Fact]
    public async Task AdoptAsync_RoiCalibrationOrModelChange_InvalidatesOldValidation_AndBlocksDeletedTargetOrJobMismatch()
    {
        using var env = new TempWebHostEnvironment();
        var db = new SqliteMetadataDatabase(env);
        var jobs = new JobStore(db);
        var history = new OptimizationHistoryStore(Path.Combine(db.DataRoot, "optimization"));
        var service = CreateService(env, db, jobs, history);

        var baseWorkflow = MultiNodeWorkflow(threshold: 0.5, kernelSize: 3, roiWidth: 100);
        await jobs.CreateAsync(new CreateJobRequest("job-dep", "Dep Job", null, baseWorkflow, "v1"), default);
        var v2Workflow = MultiNodeWorkflow(threshold: 0.5, kernelSize: 3, roiWidth: 220);
        await jobs.AddVersionAsync("job-dep", new SaveJobVersionRequest(v2Workflow, "roi changed"), default);

        var session = CreateAwaitingSession("opt-dep", baseWorkflow, baseJobId: "job-dep", baseJobVersion: 1);
        await history.SaveAsync(session);

        // ROI 变更导致旧验证结论失效，禁止直接采纳
        var depEx = await Assert.ThrowsAsync<ApiConflictException>(() => service.AdoptAsync(
            session.SessionId, new OptimizationDecisionRequest("adopt", "job-dep"), "eng-1", default));
        Assert.Contains("ROI", depEx.Message);
        Assert.Contains("失效", depEx.Message);

        // 目标配方不匹配时禁止保存
        await jobs.CreateAsync(new CreateJobRequest("job-other", "Other Job", null, baseWorkflow, "v1"), default);
        var mismatchEx = await Assert.ThrowsAsync<ApiConflictException>(() => service.AdoptAsync(
            session.SessionId, new OptimizationDecisionRequest("adopt", "job-other"), "eng-1", default));
        Assert.Contains("不匹配", mismatchEx.Message);

        // 目标节点被删除时禁止直接采纳
        var deletedTargetWorkflow = new WorkflowDefinition("wf-opt", "Optimization Workflow", [
            new NodeDefinition("filter-1", "image.blur", "Filter", null, new())
        ], []);
        await jobs.CreateAsync(new CreateJobRequest("job-deleted", "Deleted Node Job", null, baseWorkflow, "v1"), default);
        await jobs.AddVersionAsync("job-deleted", new SaveJobVersionRequest(deletedTargetWorkflow, "deleted node-1"), default);
        var deletedSession = CreateAwaitingSession("opt-deleted", baseWorkflow, baseJobId: "job-deleted", baseJobVersion: 1);
        await history.SaveAsync(deletedSession);
        var delEx = await Assert.ThrowsAsync<ApiConflictException>(() => service.AdoptAsync(
            deletedSession.SessionId, new OptimizationDecisionRequest("adopt", "job-deleted"), "eng-1", default));
        Assert.Contains("已被删除", delEx.Message);
    }

    [Fact]
    public void ExtractDetectedDefectTypes_IgnoresDefectNodeThatExecutedSuccessfullyWithoutDetectingDefects()
    {
        var reports = new[]
        {
            // 缺陷节点执行成功，但未检出任何缺陷（count=0, found=false, passed=true）
            new NodeRunReport("d-none-1", "defect.scratch", true, 2.0, new Dictionary<string, object?>
            {
                ["defectCount"] = 0,
                ["found"] = false,
                ["passed"] = true
            }),
            new NodeRunReport("d-none-2", "defect.crack", true, 2.0, new Dictionary<string, object?>
            {
                ["count"] = 0
            }),
            // 实际检出缺陷的节点才计入缺陷覆盖
            new NodeRunReport("d-hit", "defect.stain", true, 3.0, new Dictionary<string, object?>
            {
                ["defectCount"] = 2,
                ["detected"] = true,
                ["defectType"] = "stain"
            })
        };

        var detected = ReplayOptimizationSampleRunner.ExtractDetectedDefectTypes(reports);
        var single = Assert.Single(detected);
        Assert.Equal("stain", single);
    }

    private static OptimizationSessionService CreateService(
        TempWebHostEnvironment env,
        SqliteMetadataDatabase db,
        JobStore jobs,
        OptimizationHistoryStore history)
    {
        var traces = new TraceabilityStore(db, env, new FixedOptionsMonitor<TraceRetentionOptions>(new TraceRetentionOptions()));
        var datasets = new DatasetValidationStore(db, traces, null!);
        return new OptimizationSessionService(
            datasets, null!, null!, history, jobs,
            new NoopHostApplicationLifetime(), NullLogger<OptimizationSessionService>.Instance);
    }

    private static WorkflowDefinition SampleWorkflow(double threshold)
        => new("wf-opt", "Optimization Workflow", [
            new NodeDefinition("node-1", "image.synthetic", "Source", null, new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["threshold"] = System.Text.Json.JsonSerializer.SerializeToElement(threshold)
            })
        ], []);

    private static WorkflowDefinition MultiNodeWorkflow(double threshold, int kernelSize, int roiWidth = 100)
        => new("wf-opt", "Optimization Workflow", [
            new NodeDefinition("node-1", "image.synthetic", "Source", null, new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["threshold"] = System.Text.Json.JsonSerializer.SerializeToElement(threshold)
            }),
            new NodeDefinition("filter-1", "image.blur", "Filter", null, new Dictionary<string, System.Text.Json.JsonElement>
            {
                ["kernelSize"] = System.Text.Json.JsonSerializer.SerializeToElement(kernelSize),
                ["roiWidth"] = System.Text.Json.JsonSerializer.SerializeToElement(roiWidth)
            })
        ], []);

    private static OptimizationSession CreateAwaitingSession(
        string sessionId, WorkflowDefinition workflow, string? baseJobId = null, int? baseJobVersion = null)
    {
        var now = DateTimeOffset.UtcNow;
        var values = new Dictionary<string, double> { ["threshold"] = 0.35 };
        var range = new ParameterRange("threshold", 0.1, 0.9, 0.05, 0.5);
        var candidate = new OptimizationCandidate("cand-1", values);
        var plan = new OptimizationPlan("plan-1", "node-1", OptimizationObjective.MinimizeFalseNegatives, [range], [candidate], 1, "Grid", "test");
        var entry = new OptimizationRankEntry(1, "cand-1", values, 1.0, [], "best", EvaluationEvidenceStatus.Valid);
        var ranking = new OptimizationRanking("plan-1", OptimizationObjective.MinimizeFalseNegatives, [entry], "ok", "cand-1");
        var metrics = new OptimizationMetricsSnapshot("cand-1", 10, 5, 5, 0, 0, 0, 0, 0, 0, 0, 5, 5, 5, 1, 0, 0, EvaluationEvidenceStatus.Valid);
        var reportCandidate = new OptimizationCandidateReport(
            "cand-1", values, EvaluationEvidenceStatus.Valid, true, true, true, true, true, 1.0, metrics, [], [], []);
        var report = new OptimizationReport(
            sessionId, "node-1", "ds-1", "降低漏检", OptimizationObjective.MinimizeFalseNegatives,
            "reason", new OptimizationConstraints(), [], [], plan, ranking, reportCandidate, reportCandidate,
            [], ["cand-1"], null, [], [reportCandidate], "summary", now);
        var request = new OptimizationSessionRequest(
            "node-1", "ds-1", "降低漏检", [range], 8, OptimizationObjective.MinimizeFalseNegatives, 0.3,
            new Dictionary<string, double> { ["threshold"] = 0.5 }, workflow.Id,
            OptimizationWorkflowSupport.SerializeWorkflow(workflow), sessionId,
            BaseJobId: baseJobId,
            BaseJobVersion: baseJobVersion,
            BaseWorkflowHash: WorkflowFingerprint.Compute(workflow));
        return new OptimizationSession(sessionId, OptimizationSessionStatus.AwaitingApproval, request, report, null, now, now);
    }

    private sealed class NoopHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
