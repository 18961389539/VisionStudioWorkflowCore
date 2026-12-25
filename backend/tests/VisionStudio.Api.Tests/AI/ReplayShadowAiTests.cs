using System.Security.Claims;
using VisionStudio.AI.Knowledge;
using VisionStudio.AI.Providers;
using VisionStudio.Api.AI;
using VisionStudio.Api.Shadow;
using VisionStudio.Engine;
using VisionStudio.Engine.Runtime;

namespace VisionStudio.Api.Tests.AI;

public sealed class ReplayShadowAiTests
{
    private sealed class StubShadowExecutor(Func<ShadowPrimaryCycleInput, WorkflowRunResult> handler) : IShadowWorkflowExecutor
    {
        public Task<WorkflowRunResult> ExecuteShadowAsync(
            WorkflowDefinition candidateWorkflow,
            ShadowPrimaryCycleInput frameInput,
            CancellationToken ct)
            => Task.FromResult(handler(frameInput));
    }

    private static (
        ReplayShadowAiService Service,
        ShadowRunService ShadowRunService,
        ShadowDisagreementStore DisagreementStore,
        AiInvocationAuditStore AuditStore,
        TempWebHostEnvironment Env) CreateSut(Func<ShadowPrimaryCycleInput, WorkflowRunResult>? executorHandler = null)
    {
        var env = new TempWebHostEnvironment();
        var disagreementStore = new ShadowDisagreementStore();
        var effectiveHandler = executorHandler ?? new Func<ShadowPrimaryCycleInput, WorkflowRunResult>(input => new WorkflowRunResult(
            RunId: $"shadow-{input.CycleId}",
            Success: true,
            TotalDurationMs: 12.0,
            PreviewAvailable: false,
            PreviewWidth: 0,
            PreviewHeight: 0,
            Overlays: [],
            PreviewJpeg: null,
            NodeReports: [],
            Error: null,
            QualityDisposition: input.PrimaryDisposition));
        var executor = new StubShadowExecutor(effectiveHandler);

        var shadowRunService = new ShadowRunService(executor, disagreementStore);
        var providers = new AiProviderRegistry(new AiProviderOptions { Enabled = true });
        var auditPath = Path.Combine(env.ContentRootPath, "ai-replay-shadow-audit.json");
        var auditStore = new AiInvocationAuditStore(auditPath);
        var service = new ReplayShadowAiService(shadowRunService, providers, auditStore);
        return (service, shadowRunService, disagreementStore, auditStore, env);
    }

    private static WorkflowDefinition CreateEmptyCandidateWorkflow() =>
        new(
            Id: "wf-candidate-1",
            Name: "Candidate Workflow",
            Nodes: [],
            Edges: []);

    private static ClaimsPrincipal CreateEngineerPrincipal(string name = "qa-engineer") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    [Fact]
    public async Task ExplainShadowDisagreements_NoDisagreements_ReturnsNoneTendency_AndWritesAudit()
    {
        var (service, shadowRunService, _, auditStore, env) = CreateSut();
        try
        {
            shadowRunService.StartShadow(new StartShadowRunRequest(
                StationId: "station-a",
                PrimaryJobId: "job-1",
                PrimaryJobVersion: 1,
                CandidateJobId: "job-1",
                CandidateJobVersion: 2,
                CandidateWorkflow: CreateEmptyCandidateWorkflow()));

            var executed = await shadowRunService.EvaluateShadowFrameAsync(
                new ShadowPrimaryCycleInput(
                    StationId: "station-a",
                    CycleId: "cycle-ok-1",
                    PrimaryRunId: "run-ok-1",
                    PrimaryDisposition: "OK",
                    PrimaryDurationMs: 10.0));
            Assert.True(executed);

            var result = await service.ExplainShadowDisagreementsAsync(
                new ShadowDisagreementExplainRequest(StationId: "station-a", Take: 100, UseAiNarrative: false),
                CreateEngineerPrincipal("alice"));

            Assert.Equal("station-a", result.StationId);
            Assert.True(result.SessionActive);
            Assert.Equal(1, result.TotalCompared);
            Assert.Equal(0, result.TotalDisagreements);
            Assert.Equal(0, result.OverkillRiskCount);
            Assert.Equal(0, result.MissRiskCount);
            Assert.Equal("None", result.DominantTendency);
            Assert.Empty(result.Clusters);
            Assert.NotEmpty(result.ReviewRecommendations);
            Assert.False(string.IsNullOrWhiteSpace(result.Narrative));
            Assert.Equal("local-rules", result.ProviderId);
            Assert.False(result.AiUsed);

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("shadow-disagreement-explain", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
            Assert.Equal(2, trace.ToolCalls.Count);
        }
        finally
        {
            env.Dispose();
        }
    }

    [Fact]
    public async Task ExplainShadowDisagreements_OverkillCluster_IdentifiesOverkillRisk_AndWritesAudit()
    {
        var (service, shadowRunService, disagreementStore, auditStore, env) = CreateSut();
        try
        {
            var report = shadowRunService.StartShadow(new StartShadowRunRequest(
                StationId: "station-overkill",
                PrimaryJobId: "job-2",
                PrimaryJobVersion: 1,
                CandidateJobId: "job-2",
                CandidateJobVersion: 2,
                CandidateWorkflow: CreateEmptyCandidateWorkflow()));

            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 4; i++)
            {
                disagreementStore.Record(new ShadowDisagreementRecord(
                    DisagreementId: $"diff-ok-ng-{i}",
                    ShadowSessionId: report.ShadowSessionId,
                    StationId: "station-overkill",
                    CycleId: $"cyc-{i}",
                    PrimaryRunId: $"run-{i}",
                    FrameReference: $"frame-{i}",
                    PrimaryDisposition: "OK",
                    ShadowDisposition: "NG",
                    PrimaryDurationMs: 12.0,
                    ShadowDurationMs: 18.0,
                    CapturedAt: now.AddMinutes(-i),
                    DefectCategory: "Scratch"));
            }

            disagreementStore.Record(new ShadowDisagreementRecord(
                DisagreementId: "diff-ng-ok-1",
                ShadowSessionId: report.ShadowSessionId,
                StationId: "station-overkill",
                CycleId: "cyc-miss-1",
                PrimaryRunId: "run-miss-1",
                FrameReference: "frame-miss-1",
                PrimaryDisposition: "NG",
                ShadowDisposition: "OK",
                PrimaryDurationMs: 11.0,
                ShadowDurationMs: 12.0,
                CapturedAt: now));

            var result = await service.ExplainShadowDisagreementsAsync(
                new ShadowDisagreementExplainRequest(StationId: "station-overkill", Take: 50, UseAiNarrative: false),
                CreateEngineerPrincipal("bob"));

            Assert.Equal(5, result.TotalDisagreements);
            Assert.Equal(4, result.OverkillRiskCount);
            Assert.Equal(1, result.MissRiskCount);
            Assert.Equal("OverkillRisk", result.DominantTendency);
            Assert.Equal(2, result.Clusters.Count);

            var topCluster = result.Clusters[0];
            Assert.Equal("PrimaryOK_ShadowNG", topCluster.Direction);
            Assert.Equal("OverkillRisk", topCluster.Tendency);
            Assert.Equal("类别:Scratch", topCluster.DifferenceHint);
            Assert.Equal(4, topCluster.Count);
            Assert.Equal(4, topCluster.PendingReviewCount);
            Assert.Contains("过杀", topCluster.ReviewAdvice);

            Assert.Contains(result.ReviewRecommendations, r => r.Contains("过杀"));

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("bob", trace.Actor);
            Assert.Equal("Completed", trace.FinalStatus);
        }
        finally
        {
            env.Dispose();
        }
    }

    [Fact]
    public async Task ExplainShadowDisagreements_MissAndNoSession_IdentifiesMissRisk_AndHandlesMissingReport()
    {
        var (service, _, disagreementStore, auditStore, env) = CreateSut();
        try
        {
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 3; i++)
            {
                disagreementStore.Record(new ShadowDisagreementRecord(
                    DisagreementId: $"diff-miss-{i}",
                    ShadowSessionId: "hist-sess-1",
                    StationId: "station-miss",
                    CycleId: $"cyc-m-{i}",
                    PrimaryRunId: $"run-m-{i}",
                    FrameReference: $"frame-m-{i}",
                    PrimaryDisposition: "NG",
                    ShadowDisposition: "OK",
                    PrimaryDurationMs: 15.0,
                    ShadowDurationMs: 14.0,
                    CapturedAt: now.AddMinutes(-i)));
            }

            disagreementStore.Record(new ShadowDisagreementRecord(
                DisagreementId: "diff-err-1",
                ShadowSessionId: "hist-sess-1",
                StationId: "station-miss",
                CycleId: "cyc-err",
                PrimaryRunId: "run-err",
                FrameReference: "frame-err",
                PrimaryDisposition: "OK",
                ShadowDisposition: "ERROR",
                PrimaryDurationMs: 15.0,
                ShadowDurationMs: 500.0,
                CapturedAt: now,
                ShadowError: "Node timeout exceeded"));

            var result = await service.ExplainShadowDisagreementsAsync(
                new ShadowDisagreementExplainRequest(StationId: "station-miss", Take: 50, UseAiNarrative: false),
                CreateEngineerPrincipal("carol"));

            Assert.Null(result.ShadowSessionId);
            Assert.False(result.SessionActive);
            Assert.Equal(4, result.TotalDisagreements);
            Assert.Equal(3, result.MissRiskCount);
            Assert.Equal(1, result.ErrorDisagreementCount);
            Assert.Equal("MissRisk", result.DominantTendency);
            Assert.Contains(result.Clusters, c => c.Direction == "PrimaryNG_ShadowOK" && c.Tendency == "MissRisk");
            Assert.Contains(result.Clusters, c => c.Tendency == "ExecutionError" && c.DifferenceHint.Contains("Node timeout exceeded"));
            Assert.Contains(result.ReviewRecommendations, r => r.Contains("漏检"));

            var trace = await auditStore.GetAsync(result.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal("NotFound", trace.ToolCalls[0].Status);
            Assert.Equal("Success", trace.ToolCalls[1].Status);
        }
        finally
        {
            env.Dispose();
        }
    }
}
