using System.Security.Claims;
using System.Text.Json;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.AI.Knowledge;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Tests.AI;

public sealed class CasePromotionAndSampleTests
{
    private static readonly JsonSerializerOptions WebJsonOptions = new(JsonSerializerDefaults.Web);

    private static (AiCasePromotionService Service, AiCaseMemoryStore CaseMemory, AiInvocationAuditStore AuditStore, TempWebHostEnvironment Env) CreateSut()
    {
        var env = new TempWebHostEnvironment();
        var caseMemory = new AiCaseMemoryStore(Path.Combine(env.ContentRootPath, "ai-case-memory.json"));
        var auditStore = new AiInvocationAuditStore(Path.Combine(env.ContentRootPath, "ai-audit-traces.json"));
        var service = new AiCasePromotionService(caseMemory, auditStore);
        return (service, caseMemory, auditStore, env);
    }

    private static ClaimsPrincipal CreateEngineerPrincipal(string name = "qa-engineer") =>
        new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, name),
                new Claim(ClaimTypes.Role, "Engineer")
            ],
            "TestAuth"));

    [Fact]
    public async Task PromoteAsync_RecordsSanitizedCaseInMemoryStore_SearchableAndAudited()
    {
        var (service, caseMemory, auditStore, env) = CreateSut();
        try
        {
            var change = new AiStructuredParameterChange(
                ChangeId: "chg-1",
                NodeId: "anomaly",
                NodeType: "ai.anomalyDetection",
                NodeLabel: "Anomaly Heatmap Scoring",
                Parameter: "anomalyThreshold",
                BeforeValue: JsonSerializer.SerializeToElement(0.5),
                AfterValue: JsonSerializer.SerializeToElement(0.62),
                ChangeType: "Update",
                RiskLevel: AiRiskLevels.Medium,
                SafetyDomain: AiSafetyDomains.JudgmentThreshold,
                Reason: @"Adjusted threshold after inspecting C:\Users\operator\images\part01.png with Bearer secret-abc-12345",
                AffectedNodeIds: ["anomaly", "vlm_review"]);

            var request = new PromoteAiCaseRequest(
                Title: "降低金属反光误报阈值",
                Symptom: @"在路径 C:\Users\alice\data\batch1.png 下出现高反光误报，token=my-secret-token",
                NodeTypes: ["ai.anomalyDetection", "ai.vlmSemanticReview"],
                Tags: ["anomaly", "false-positive"],
                ParameterChanges: [change],
                VerifiedMetricsSummary: "FalseNgRate=0.01, Accuracy=0.985",
                SourceType: "plan",
                SourceId: "plan-1001",
                Note: "Verified on 200 golden samples");

            var response = await service.PromoteAsync(request, CreateEngineerPrincipal("alice"));

            Assert.StartsWith("case-", response.CaseId);
            Assert.StartsWith("ai-case-", response.AuditTraceId);
            Assert.Equal(response.CaseId, response.Entry.CaseId);
            Assert.Equal("alice", response.Entry.CreatedBy);
            Assert.Equal("plan-1001", response.Entry.PlanId);

            // 验证敏感路径与令牌已脱敏
            Assert.DoesNotContain(@"C:\Users\alice", response.Entry.SymptomSummary);
            Assert.DoesNotContain("my-secret-token", response.Entry.SymptomSummary);
            Assert.DoesNotContain(@"C:\Users\operator", response.Entry.Changes[0].Reason);
            Assert.DoesNotContain("secret-abc-12345", response.Entry.Changes[0].Reason);

            // 验证可被 AiCaseMemoryStore.SearchAsync 检索到
            var matches = await caseMemory.SearchAsync(
                "金属反光误报",
                ["ai.anomalyDetection"]);
            var matched = Assert.Single(matches);
            Assert.Equal(response.CaseId, matched.Case.CaseId);
            Assert.Contains("ai.vlmSemanticReview", matched.Case.NodeTypes);

            // 验证审计写入 AiInvocationAuditStore 且 Purpose = "case-memory-promote"
            var trace = await auditStore.GetAsync(response.AuditTraceId);
            Assert.NotNull(trace);
            Assert.Equal(AiCasePromotionService.AuditPurpose, trace.Purpose);
            Assert.Equal("case-memory-promote", trace.Purpose);
            Assert.Equal("alice", trace.Actor);
            Assert.Equal("Success", trace.FinalStatus);
        }
        finally
        {
            env.Dispose();
        }
    }

    [Fact]
    public async Task PromoteAsync_RejectsMissingTitleOrSymptom()
    {
        var (service, _, _, env) = CreateSut();
        try
        {
            await Assert.ThrowsAsync<ApiValidationException>(() =>
                service.PromoteAsync(new PromoteAiCaseRequest("  ", "valid symptom"), CreateEngineerPrincipal()));

            await Assert.ThrowsAsync<ApiValidationException>(() =>
                service.PromoteAsync(new PromoteAiCaseRequest("valid title", ""), CreateEngineerPrincipal()));
        }
        finally
        {
            env.Dispose();
        }
    }

    [Fact]
    public async Task VisualAiCascadedReviewSample_DeserializesAndContainsExpectedNodesAndPrivacyDefaults()
    {
        var samplePath = Path.Combine(AppContext.BaseDirectory, "samples", "experimental", "visual-ai-cascaded-review-workflow.json");
        Assert.True(File.Exists(samplePath), $"Sample workflow file not found at '{samplePath}'.");

        var json = await File.ReadAllTextAsync(samplePath);
        var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(json, WebJsonOptions);

        Assert.NotNull(workflow);
        Assert.Equal("visual-ai-cascaded-review", workflow.Id);
        Assert.Contains(workflow.Nodes, n => n.Type == "image.synthetic");
        Assert.Contains(workflow.Nodes, n => n.Type == "image.threshold");

        var anomalyNode = Assert.Single(workflow.Nodes, n => n.Type == "ai.anomalyDetection");
        Assert.NotNull(anomalyNode.Parameters);
        Assert.True(anomalyNode.Parameters.ContainsKey("anomalyThreshold"));

        var vlmNode = Assert.Single(workflow.Nodes, n => n.Type == "ai.vlmSemanticReview");
        Assert.NotNull(vlmNode.Parameters);
        var endpointUrl = vlmNode.Parameters["endpointUrl"].GetString();
        Assert.NotNull(endpointUrl);
        Assert.True(Uri.TryCreate(endpointUrl, UriKind.Absolute, out var uri) && uri.IsLoopback,
            $"Expected loopback endpointUrl, got '{endpointUrl}'.");
        Assert.False(vlmNode.Parameters["allowRemoteUpload"].GetBoolean());
    }
}
