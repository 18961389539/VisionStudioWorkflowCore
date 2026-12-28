using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Abstractions;
using VisionStudio.AI.Abstractions;
using VisionStudio.Api.AI;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Tests.Modules.AI;
using VisionStudio.Api.Workflow;

namespace VisionStudio.Api.Tests.AI;

public sealed class AiModificationPlanExecutionTests
{
    private static ClaimsPrincipal EngineerUser(string name = "engineer-a")
        => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, name),
            new Claim(ClaimTypes.Role, "Engineer")
        ], "TestAuth"));

    private static WorkflowDefinition ValidWorkflow(string id, double threshold = 80)
        => new(
            Id: id,
            Name: "Test Workflow",
            Nodes:
            [
                new NodeDefinition("acq", "image.acquire", "Acquire", new NodePosition(0, 0),
                    new Dictionary<string, JsonElement> { ["cameraId"] = JsonSerializer.SerializeToElement("virtual-1") }),
                new NodeDefinition("thr", "image.threshold", "Threshold", new NodePosition(200, 0),
                    new Dictionary<string, JsonElement> { ["threshold"] = JsonSerializer.SerializeToElement(threshold) })
            ],
            Edges:
            [
                new EdgeDefinition("e1", "acq", "image", "thr", "image", EdgeKinds.Data),
                new EdgeDefinition("c1", "acq", "next", "thr", "exec", EdgeKinds.Control)
            ]);

    [Fact]
    public async Task ExecutePlanAsync_FailedVerification_RetainsOriginalWorkflowWithoutWriting()
    {
        using var factory = new VisionStudioApiFactory();
        using var scope = factory.Services.CreateScope();
        var workflowStore = scope.ServiceProvider.GetRequiredService<WorkflowStore>();
        var planService = scope.ServiceProvider.GetRequiredService<AiModificationPlanService>();

        var original = ValidWorkflow("wf-verify-before-write", threshold: 80);
        var savedOriginal = await workflowStore.SaveAsync(original.Id, original, CancellationToken.None);

        var invalidProposed = original with
        {
            Nodes =
            [
                .. original.Nodes,
                new NodeDefinition("bad", "nonexistent.node", "Bad", new NodePosition(400, 0), new Dictionary<string, JsonElement>())
            ]
        };

        var user = EngineerUser();
        var plan = await planService.CreatePlanAsync(new CreateAiModificationPlanRequest(
            Title: "Invalid node test",
            Summary: "Should fail verification before write",
            SourceKind: "ManualPlan",
            SourceId: null,
            WorkflowId: original.Id,
            JobId: null,
            DatasetId: null,
            BeforeWorkflow: original,
            ProposedWorkflow: invalidProposed), user, CancellationToken.None);

        var executed = await planService.ExecutePlanAsync(plan.PlanId, new ExecuteAiModificationPlanRequest(), user, null, CancellationToken.None);

        Assert.Equal(AiPlanStatuses.Failed, executed.Status);
        Assert.NotNull(executed.RegressionResult);
        Assert.False(executed.RegressionResult!.CompilePassed);
        Assert.Null(executed.PreExecutionVersionId);
        Assert.Null(executed.PostExecutionRevision);

        var currentRev = await workflowStore.GetRevisionAsync(original.Id, CancellationToken.None);
        Assert.Equal(savedOriginal.Revision, currentRev);
    }

    [Fact]
    public async Task ExecutePlanAsync_ConcurrentWorkflowEdit_ThrowsApiConflictException()
    {
        using var factory = new VisionStudioApiFactory();
        using var scope = factory.Services.CreateScope();
        var workflowStore = scope.ServiceProvider.GetRequiredService<WorkflowStore>();
        var planService = scope.ServiceProvider.GetRequiredService<AiModificationPlanService>();

        var original = ValidWorkflow("wf-version-conflict", threshold: 80);
        await workflowStore.SaveAsync(original.Id, original, CancellationToken.None);

        var aiProposed = ValidWorkflow(original.Id, threshold: 90);
        var user = EngineerUser();
        var plan = await planService.CreatePlanAsync(new CreateAiModificationPlanRequest(
            Title: "Threshold tuning",
            Summary: "Adjust threshold 80 -> 90",
            SourceKind: "ManualPlan",
            SourceId: null,
            WorkflowId: original.Id,
            JobId: null,
            DatasetId: null,
            BeforeWorkflow: original,
            ProposedWorkflow: aiProposed), user, CancellationToken.None);

        // 模拟工程师在 AI 方案验证/审批期间并发修改了工作流
        var engineerEdit = ValidWorkflow(original.Id, threshold: 75);
        var concurrentOutcome = await workflowStore.SaveAsync(original.Id, engineerEdit, CancellationToken.None);

        await Assert.ThrowsAsync<ApiConflictException>(() =>
            planService.ExecutePlanAsync(plan.PlanId, new ExecuteAiModificationPlanRequest(), user, null, CancellationToken.None));

        var currentRev = await workflowStore.GetRevisionAsync(original.Id, CancellationToken.None);
        Assert.Equal(concurrentOutcome.Revision, currentRev);
    }
}
