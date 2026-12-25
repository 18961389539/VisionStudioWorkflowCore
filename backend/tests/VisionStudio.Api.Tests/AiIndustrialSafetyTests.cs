using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Tests;

public sealed class AiIndustrialSafetyTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly VisionStudioApiFactory _factory;
    private readonly HttpClient _client;

    public AiIndustrialSafetyTests(VisionStudioApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static object BuildWorkflow(string id, int minContrast) => new
    {
        id,
        name = "Safety Test Flow",
        schemaVersion = 1,
        nodes = new object[]
        {
            new { id = "acq-1", type = "image.acquire", name = "采图", parameters = new { cameraId = "virtual-1" } },
            new { id = "circle-1", type = "measure.caliperCircle", name = "圆拟合", parameters = new { minContrast, sigma = 1.0 } },
            new { id = "judge-1", type = "flow.result", name = "判定", parameters = new { } }
        },
        edges = new object[]
        {
            new { id = "e0", sourceNodeId = "acq-1", targetNodeId = "circle-1", sourcePort = "next", targetPort = "exec", kind = "control" },
            new { id = "e1", sourceNodeId = "acq-1", targetNodeId = "circle-1", sourcePort = "image", targetPort = "image", kind = "data" },
            new { id = "e2", sourceNodeId = "circle-1", targetNodeId = "judge-1", sourcePort = "next", targetPort = "exec", kind = "control" },
            new { id = "e3", sourceNodeId = "circle-1", targetNodeId = "judge-1", sourcePort = "found", targetPort = "pass", kind = "data" }
        }
    };

    [Fact]
    public async Task CreatePlan_DefaultsToPlanned_DoesNotMutateWorkflow_AndComputesImpactScope()
    {
        var wfId = $"wf-plan-{Guid.NewGuid():N}"[..16];
        var beforeWf = BuildWorkflow(wfId, minContrast: 10);
        var afterWf = BuildWorkflow(wfId, minContrast: 25);

        // 先保存基线工作流（expectedRevision="" 表示新建）
        var saveRes = await _client.PutAsJsonAsync($"/api/workflows/{wfId}?expectedRevision=", beforeWf);
        Assert.Equal(HttpStatusCode.NoContent, saveRes.StatusCode);

        var planRes = await _client.PostAsJsonAsync("/api/ai/plans", new
        {
            title = "调整圆拟合最小对比度",
            sourceKind = "ManualPlan",
            workflowId = wfId,
            beforeWorkflow = beforeWf,
            proposedWorkflow = afterWf,
            systemPrompt = "system-test-prompt",
            userPrompt = "把 minContrast 从 10 调到 25",
            providerId = "local-rules",
            modelVersion = "rules-v2"
        });
        Assert.Equal(HttpStatusCode.OK, planRes.StatusCode);
        var plan = await planRes.Content.ReadFromJsonAsync<JsonElement>();

        // 1. 默认只生成计划（含阈值变更时为 PendingApproval），绝不直接执行
        Assert.True(plan.GetProperty("status").GetString() is "Planned" or "PendingApproval");
        Assert.True(plan.GetProperty("requiresApproval").GetBoolean());
        Assert.Equal(CriticalActionCatalog.AiPlanExecuteThresholds, plan.GetProperty("requiredCriticalActionId").GetString());

        // 2. 结构化参数变更清单
        var changes = plan.GetProperty("changes").EnumerateArray().ToArray();
        Assert.Single(changes);
        Assert.Equal("circle-1", changes[0].GetProperty("nodeId").GetString());
        Assert.Equal("minContrast", changes[0].GetProperty("parameter").GetString());
        Assert.Equal(10, changes[0].GetProperty("beforeValue").GetInt32());
        Assert.Equal(25, changes[0].GetProperty("afterValue").GetInt32());

        // 3. 影响范围包含下游节点 judge-1
        var downstream = plan.GetProperty("impactScope").GetProperty("downstreamNodeIds").EnumerateArray()
            .Select(x => x.GetString()).ToArray();
        Assert.Contains("judge-1", downstream);

        // 4. 工作流未被直接改写
        var loaded = await _client.GetFromJsonAsync<JsonElement>($"/api/workflows/{wfId}");
        var circleNode = loaded.GetProperty("nodes").EnumerateArray().First(n => n.GetProperty("id").GetString() == "circle-1");
        Assert.Equal(10, circleNode.GetProperty("parameters").GetProperty("minContrast").GetInt32());

        // 5. 审计追溯已记录提示词与模型版本
        var traceId = plan.GetProperty("auditTraceId").GetString();
        var trace = await _client.GetFromJsonAsync<JsonElement>($"/api/ai/audit/traces/{traceId}");
        Assert.Equal("rules-v2", trace.GetProperty("modelVersion").GetString());
        Assert.Equal("把 minContrast 从 10 调到 25", trace.GetProperty("userPrompt").GetString());
        Assert.True(trace.GetProperty("toolCalls").GetArrayLength() >= 1);
    }

    [Fact]
    public async Task ExecutePlan_CreatesPreExecutionVersion_RunsRegression_AndSupportsRollback()
    {
        var wfId = $"wf-exec-{Guid.NewGuid():N}"[..16];
        var beforeWf = new
        {
            id = wfId,
            name = "Offline Algo Flow",
            schemaVersion = 1,
            nodes = new object[]
            {
                new { id = "acq-1", type = "image.acquire", name = "采图", parameters = new { cameraId = "virtual-1" } },
                new { id = "circle-1", type = "measure.caliperCircle", name = "圆拟合", parameters = new { sigma = 1.0 } }
            },
            edges = new object[]
            {
                new { id = "e1", sourceNodeId = "acq-1", targetNodeId = "circle-1", sourcePort = "image", targetPort = "image" }
            }
        };
        var afterWf = new
        {
            id = wfId,
            name = "Offline Algo Flow",
            schemaVersion = 1,
            nodes = new object[]
            {
                new { id = "acq-1", type = "image.acquire", name = "采图", parameters = new { cameraId = "virtual-1" } },
                new { id = "circle-1", type = "measure.caliperCircle", name = "圆拟合", parameters = new { sigma = 1.8 } }
            },
            edges = new object[]
            {
                new { id = "e1", sourceNodeId = "acq-1", targetNodeId = "circle-1", sourcePort = "image", targetPort = "image" }
            }
        };

        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutAsJsonAsync($"/api/workflows/{wfId}?expectedRevision=", beforeWf)).StatusCode);

        var planRes = await _client.PostAsJsonAsync("/api/ai/plans", new
        {
            title = "调整高斯平滑 sigma",
            sourceKind = "ManualPlan",
            workflowId = wfId,
            beforeWorkflow = beforeWf,
            proposedWorkflow = afterWf
        });
        var plan = await planRes.Content.ReadFromJsonAsync<JsonElement>();
        var planId = plan.GetProperty("planId").GetString()!;
        Assert.False(plan.GetProperty("requiresApproval").GetBoolean());

        // 执行计划
        var execRes = await _client.PostAsJsonAsync($"/api/ai/plans/{planId}/execute", new { note = "go" });
        Assert.Equal(HttpStatusCode.OK, execRes.StatusCode);
        var executed = await execRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Executed", executed.GetProperty("status").GetString());
        var preVersionId = executed.GetProperty("preExecutionVersionId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(preVersionId));
        Assert.True(executed.GetProperty("regressionResult").GetProperty("compilePassed").GetBoolean());

        // 验证版本快照已持久化
        var versions = await _client.GetFromJsonAsync<JsonElement>($"/api/workflows/{wfId}/versions");
        Assert.Contains(versions.EnumerateArray(), v => v.GetProperty("versionId").GetString() == preVersionId);

        // 一键回滚
        var rollbackRes = await _client.PostAsJsonAsync($"/api/ai/plans/{planId}/rollback", new { note = "restore" });
        Assert.Equal(HttpStatusCode.OK, rollbackRes.StatusCode);
        var rolledBack = await rollbackRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("RolledBack", rolledBack.GetProperty("status").GetString());

        var loadedAfterRollback = await _client.GetFromJsonAsync<JsonElement>($"/api/workflows/{wfId}");
        var sigma = loadedAfterRollback.GetProperty("nodes").EnumerateArray()
            .First(n => n.GetProperty("id").GetString() == "circle-1")
            .GetProperty("parameters").GetProperty("sigma").GetDouble();
        Assert.Equal(1.0, sigma);
    }

    [Fact]
    public async Task ExecutePlan_WithSecurityEnabled_RequiresTwoPersonApproval_ForCalibrationAndProduction()
    {
        using var factory = new SecureVisionStudioApiFactory(enforceCriticalActions: true);
        using var admin = factory.CreateFreshClient();
        var bootstrapRes = await admin.PostAsJsonAsync("/api/auth/bootstrap",
            new { username = "admin", displayName = "Admin", password = "Pass!23456x" });
        Assert.Equal(HttpStatusCode.OK, bootstrapRes.StatusCode);
        var loginAdmin = await admin.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = "Pass!23456x" });
        Assert.Equal(HttpStatusCode.OK, loginAdmin.StatusCode);

        // 创建两个视觉工程师
        var securityStore = factory.Services.GetRequiredService<SecurityStore>();
        await securityStore.CreateUserAsync(new CreateSecurityUserRequest("vision1", "V1", "VisionEngineer", "Pass!23456x"));
        await securityStore.CreateUserAsync(new CreateSecurityUserRequest("vision2", "V2", "VisionEngineer", "Pass!23456x"));

        using var vision1 = factory.CreateFreshClient();
        Assert.Equal(HttpStatusCode.OK, (await vision1.PostAsJsonAsync("/api/auth/login",
            new { username = "vision1", password = "Pass!23456x" })).StatusCode);
        using var vision2 = factory.CreateFreshClient();
        Assert.Equal(HttpStatusCode.OK, (await vision2.PostAsJsonAsync("/api/auth/login",
            new { username = "vision2", password = "Pass!23456x" })).StatusCode);

        var wfId = $"wf-cal-{Guid.NewGuid():N}"[..16];
        var beforeWf = BuildWorkflow(wfId, minContrast: 10);
        var afterWf = BuildWorkflow(wfId, minContrast: 12);
        Assert.Equal(HttpStatusCode.NoContent, (await vision1.PutAsJsonAsync($"/api/workflows/{wfId}?expectedRevision=", beforeWf)).StatusCode);

        // 创建涉及标定的修改计划
        var planRes = await vision1.PostAsJsonAsync("/api/ai/plans", new
        {
            title = "标定参数修正",
            sourceKind = "ManualPlan",
            workflowId = wfId,
            beforeWorkflow = beforeWf,
            proposedWorkflow = afterWf,
            touchesCalibration = true
        });
        Assert.Equal(HttpStatusCode.OK, planRes.StatusCode);
        var planId = (await planRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planId").GetString()!;

        // 1. 无审批单执行 → 返回 202 Accepted + 审批单 ID
        var pendingRes = await vision1.PostAsJsonAsync($"/api/ai/plans/{planId}/execute", new { });
        Assert.Equal(HttpStatusCode.Accepted, pendingRes.StatusCode);
        var approvalId = (await pendingRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("approvalId").GetString()!;

        // 2. 申请人自己批准 → 被二人规则拒绝 (409)
        var selfApprove = await vision1.PostAsJsonAsync($"/api/critical-actions/approvals/{approvalId}/approve", new { note = "self" });
        Assert.Equal(HttpStatusCode.Conflict, selfApprove.StatusCode);

        // 3. 另一名同能力工程师批准 → 成功
        var otherApprove = await vision2.PostAsJsonAsync($"/api/critical-actions/approvals/{approvalId}/approve", new { note = "ok" });
        Assert.Equal(HttpStatusCode.OK, otherApprove.StatusCode);

        // 4. 携带审批单执行 → 成功
        using var execReq = new HttpRequestMessage(HttpMethod.Post, $"/api/ai/plans/{planId}/execute")
        {
            Content = JsonContent.Create(new { note = "approved" })
        };
        execReq.Headers.Add(CriticalActionMiddleware.ApprovalHeader, approvalId);
        var execRes = await vision1.SendAsync(execReq);
        Assert.Equal(HttpStatusCode.OK, execRes.StatusCode);
    }

    [Fact]
    public void AllAiEndpoints_EnforceAuthorization_AndWriteEndpointsHaveAuditMetadata()
    {
        var dataSource = _factory.Services.GetRequiredService<EndpointDataSource>();
        var aiEndpoints = dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.StartsWith("/api/ai/", StringComparison.OrdinalIgnoreCase) == true)
            .ToArray();

        Assert.NotEmpty(aiEndpoints);
        foreach (var endpoint in aiEndpoints)
        {
            var hasAuth = endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null;
            Assert.True(hasAuth, $"AI 端点 '{endpoint.RoutePattern.RawText}' 缺少授权策略。");

            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            var isWrite = methods.Any(m => !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m) && !HttpMethods.IsOptions(m));
            if (isWrite)
            {
                var hasAudit = endpoint.Metadata.GetMetadata<AuditActionMetadata>() is not null
                    || endpoint.Metadata.GetMetadata<ServiceUsageAuditMetadata>() is not null;
                Assert.True(hasAudit, $"AI 写端点 '{string.Join(",", methods)} {endpoint.RoutePattern.RawText}' 缺少 AuditActionMetadata。");
            }
        }
    }

    [Fact]
    public async Task CreatePlanFromSuggestion_BuildsStructuredPlan_FromCircleDiagnosisAndWorkflowDraft()
    {
        var wfId = $"wf-diagplan-{Guid.NewGuid():N}"[..16];
        var currentWf = BuildWorkflow(wfId, minContrast: 8);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutAsJsonAsync($"/api/workflows/{wfId}?expectedRevision=", currentWf)).StatusCode);

        // 1. 先跑圆拟合诊断生成建议
        var diagRes = await _client.PostAsJsonAsync("/api/ai/diagnostics/circle", new
        {
            input = new
            {
                nodeId = "circle-1",
                nodeType = "measure.caliperCircle",
                nominalRadius = 100,
                fitError = 0.8,
                caliperCount = 72,
                validCaliperCount = 12,
                minContrast = 8,
                meanEdgeContrast = 5,
                radialBand = 8,
                sigma = 1,
                maxFitErrorLimit = 0.5,
                overexposedRatio = 0.08,
                found = false,
                failureReason = "insufficient-valid-calipers"
            },
            useAiNarrative = false
        });
        Assert.Equal(HttpStatusCode.OK, diagRes.StatusCode);
        var suggestionId = (await diagRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("suggestionId").GetString()!;

        // 2. 从建议直接生成修改计划（不直接执行）
        var planRes = await _client.PostAsJsonAsync($"/api/ai/plans/from-suggestion/{suggestionId}", new
        {
            currentWorkflow = currentWf
        });
        Assert.Equal(HttpStatusCode.OK, planRes.StatusCode);
        var plan = await planRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Diagnostic", plan.GetProperty("sourceKind").GetString());
        Assert.Equal(suggestionId, plan.GetProperty("sourceId").GetString());
        Assert.True(plan.GetProperty("changes").GetArrayLength() > 0);
        Assert.True(plan.GetProperty("status").GetString() is "Planned" or "PendingApproval");

        // 3. 从自然语言工作流草案生成修改计划
        var draftRes = await _client.PostAsJsonAsync("/api/ai/workflows/draft", new
        {
            requirement = "检测产品圆孔直径并判定合格与否",
            cameraId = "virtual-1"
        });
        Assert.Equal(HttpStatusCode.OK, draftRes.StatusCode);
        var draftId = (await draftRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("draftId").GetString()!;

        var draftPlanRes = await _client.PostAsJsonAsync($"/api/ai/plans/from-suggestion/{draftId}", new { });
        Assert.Equal(HttpStatusCode.OK, draftPlanRes.StatusCode);
        var draftPlan = await draftPlanRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("WorkflowDraft", draftPlan.GetProperty("sourceKind").GetString());
        Assert.True(draftPlan.GetProperty("changes").GetArrayLength() > 0);
    }

    [Fact]
    public async Task Investigate_RunsReadOnlyToolChain_AndRecordsAuditTrace()
    {
        var wfId = $"wf-inv-{Guid.NewGuid():N}"[..16];
        var currentWf = BuildWorkflow(wfId, minContrast: 10);
        Assert.Equal(HttpStatusCode.NoContent, (await _client.PutAsJsonAsync($"/api/workflows/{wfId}?expectedRevision=", currentWf)).StatusCode);

        var res = await _client.PostAsJsonAsync("/api/ai/investigate", new
        {
            question = "为什么近期良率波动且是否有节点超时？",
            workflowId = wfId,
            lookbackDays = 7,
            useAiNarrative = false
        });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var report = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(report.GetProperty("investigationId").GetString()));
        Assert.True(report.GetProperty("toolCalls").GetArrayLength() >= 4);
        Assert.True(report.GetProperty("evidences").GetArrayLength() >= 2);

        var traceId = report.GetProperty("auditTraceId").GetString()!;
        var trace = await _client.GetFromJsonAsync<JsonElement>($"/api/ai/audit/traces/{traceId}");
        Assert.Equal("read-only-investigation", trace.GetProperty("purpose").GetString());
        Assert.True(trace.GetProperty("toolCalls").GetArrayLength() >= 4);
    }

    [Fact]
    public async Task RefactorWorkflow_AppliesConstrainedChanges_PassesCompiler_AndRecordsAudit()
    {
        var wfId = $"wf-ref-{Guid.NewGuid():N}"[..16];
        var currentWf = BuildWorkflow(wfId, minContrast: 10);

        var res = await _client.PostAsJsonAsync("/api/ai/workflows/refactor", new
        {
            instruction = "在测量前增加高斯滤波去噪并适当降低对比度阈值避免漏检",
            currentWorkflow = currentWf,
            useAiModel = false
        });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var result = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(result.GetProperty("validation").GetProperty("valid").GetBoolean(), result.GetProperty("validation").ToString());
        Assert.True(result.GetProperty("appliedOperations").GetArrayLength() >= 1);
        Assert.False(string.IsNullOrWhiteSpace(result.GetProperty("suggestionId").GetString()));
    }
}
