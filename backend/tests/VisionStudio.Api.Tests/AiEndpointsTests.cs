using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace VisionStudio.Api.Tests;

/// <summary>
/// AI 视觉调试助手的端到端契约：状态、诊断、建议存证、工作流草案与优化排名。
/// 测试宿主关闭认证（系统管理员身份），与其它 API 冒烟测试一致。
/// </summary>
public sealed class AiEndpointsTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly HttpClient _client;

    public AiEndpointsTests(VisionStudioApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Status_DefaultsToLocalRulesAndNeverUploadsImages()
    {
        var response = await _client.GetAsync("/api/ai/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var status = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(status.GetProperty("enabled").GetBoolean());
        Assert.False(status.GetProperty("imageLeavesHost").GetBoolean());
        Assert.Equal("local-only", status.GetProperty("privacy").GetProperty("dataResidency").GetString());
        var providers = status.GetProperty("providers").EnumerateArray().ToArray();
        Assert.Contains(providers, provider => provider.GetProperty("descriptor").GetProperty("id").GetString() == "local-rules"
            && provider.GetProperty("health").GetProperty("online").GetBoolean());
        Assert.True(status.GetProperty("guardrails").GetArrayLength() >= 4);
    }

    [Fact]
    public async Task CircleDiagnosis_CreatesTraceableSuggestionThatCanBeAppliedAndUndone()
    {
        var response = await _client.PostAsJsonAsync("/api/ai/diagnostics/circle", new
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
            useAiNarrative = true
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var suggestionId = payload.GetProperty("suggestionId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(suggestionId));
        Assert.True(payload.GetProperty("analysis").GetProperty("recommendations").GetArrayLength() > 0);
        Assert.Contains(payload.GetProperty("narrative").GetProperty("source").GetString(), new[] { "local-rules", "openai-compatible" });

        var suggestion = await _client.GetFromJsonAsync<JsonElement>($"/api/ai/suggestions/{suggestionId}");
        Assert.Equal("Proposed", suggestion.GetProperty("status").GetString());

        var applied = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/apply", new { note = "test apply" });
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Equal("Applied", (await applied.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var undone = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/undo", new { note = "test undo" });
        Assert.Equal(HttpStatusCode.OK, undone.StatusCode);
        var undoneBody = await undone.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Undone", undoneBody.GetProperty("status").GetString());
        Assert.Equal(3, undoneBody.GetProperty("history").GetArrayLength());
    }

    [Fact]
    public async Task WorkflowDraft_MustPassExistingCompilerBeforeItIsUsable()
    {
        var response = await _client.PostAsJsonAsync("/api/ai/workflows/draft", new
        {
            requirement = "我需要检测一个金属零件上的四个圆孔，测量孔径和孔间距，判断是否超差，并将结果发送给PLC。",
            holeCount = 4
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var draft = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Passed", draft.GetProperty("validation").GetProperty("status").GetString());
        Assert.Equal(4, draft.GetProperty("workflow").GetProperty("nodes").EnumerateArray()
            .Count(node => node.GetProperty("type").GetString() == "measure.caliperCircle"));
        Assert.True(draft.GetProperty("requiredConfirmations").GetArrayLength() > 0);

        var validate = await _client.PostAsJsonAsync("/api/ai/workflows/validate", new
        {
            workflow = draft.GetProperty("workflow")
        });
        Assert.Equal(HttpStatusCode.OK, validate.StatusCode);
        Assert.True((await validate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("valid").GetBoolean());
    }

    [Fact]
    public async Task OptimizationPlanAndRank_RemainDeterministicAdviceOnly()
    {
        var planResponse = await _client.PostAsJsonAsync("/api/ai/optimization/plan", new
        {
            nodeId = "circle-1",
            objective = "MinimizeFalseNegatives",
            parameters = new object[]
            {
                new { parameter = "minContrast", min = 1, max = 10, step = 1, current = 5 },
                new { parameter = "radialBand", min = 4, max = 20, step = 2, current = 8 }
            },
            maxCandidates = 12
        });
        Assert.Equal(HttpStatusCode.OK, planResponse.StatusCode);
        var plan = await planResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(12, plan.GetProperty("candidates").GetArrayLength());

        var rankResponse = await _client.PostAsJsonAsync("/api/ai/optimization/rank", new
        {
            plan,
            trials = new object[]
            {
                new { candidateId = "c001", falseNegatives = 3, falsePositives = 1, truePositives = 7, trueNegatives = 9 },
                new { candidateId = "c002", falseNegatives = 0, falsePositives = 4, truePositives = 10, trueNegatives = 6 }
            }
        });
        Assert.Equal(HttpStatusCode.OK, rankResponse.StatusCode);
        var ranked = await rankResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("c002", ranked.GetProperty("ranking").GetProperty("ranking")[0].GetProperty("candidateId").GetString());
        Assert.StartsWith("ai-opt-", ranked.GetProperty("suggestionId").GetString());
    }

    [Fact]
    public async Task NodeDiagnosisEndpoint_SupportsTwelveFamiliesBeyondCircle()
    {
        var advisors = await _client.GetFromJsonAsync<JsonElement>("/api/ai/diagnostics/advisors");
        Assert.Equal(16, advisors.GetArrayLength());
        Assert.Contains(advisors.EnumerateArray(), item => item.GetProperty("family").GetString() == "caliper");
        Assert.Contains(advisors.EnumerateArray(), item => item.GetProperty("family").GetString() == "onnx-detection");

        var response = await _client.PostAsJsonAsync("/api/ai/diagnostics/node", new
        {
            context = new
            {
                nodeId = "caliper-1",
                nodeType = "measure.caliperWidth",
                parameters = new { edgeThreshold = 12, polarity = "bright", sampleWidth = 5 },
                metrics = new
                {
                    validEdges = 10.0, expectedEdges = 20.0, meanContrast = 4.0,
                    polarityMismatchRatio = 0.6, edgeOffsetPx = 4.8
                }
            },
            useAiNarrative = true
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var result = body.GetProperty("result");
        Assert.Equal("caliper", result.GetProperty("advisorId").GetString());
        Assert.Equal("measure.caliperWidth", result.GetProperty("nodeType").GetString());
        Assert.Equal("Critical", result.GetProperty("severity").GetString());
        Assert.True(result.GetProperty("recommendations").GetArrayLength() > 0);
        var suggestionId = body.GetProperty("suggestionId").GetString();
        Assert.StartsWith("ai-node-diag-", suggestionId);
        var suggestion = await _client.GetFromJsonAsync<JsonElement>($"/api/ai/suggestions/{suggestionId}");
        Assert.Equal("NodeDiagnostic", suggestion.GetProperty("kind").GetString());
        Assert.Equal("caliper-1", suggestion.GetProperty("nodeId").GetString());

        var unsupported = await _client.PostAsJsonAsync("/api/ai/diagnostics/node", new
        {
            context = new { nodeId = "x-1", nodeType = "unknown.nodeType" },
            useAiNarrative = false
        });
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
    }

    [Fact]
    public async Task OptimizationSessions_AreListedValidatedAndRejectSideEffectWorkflows()
    {
        var list = await _client.GetAsync("/api/ai/optimization/sessions");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using (var document = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
            Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);

        var missing = await _client.GetAsync("/api/ai/optimization/sessions/opt-session-missing");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var invalid = await _client.PostAsJsonAsync("/api/ai/optimization/sessions", new
        {
            nodeId = "node-1",
            datasetId = "dataset-1",
            requirementText = ""
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // 含设备写入副作用的流程必须被拒绝：自动调参只能离线回放计算节点。
        var sideEffect = await _client.PostAsJsonAsync("/api/ai/optimization/sessions", new
        {
            nodeId = "write-1",
            datasetId = "dataset-1",
            requirementText = "优先降低漏检率，单次执行时间不能超过15ms",
            workflow = new
            {
                id = "wf-side-effect",
                name = "Side effect workflow",
                schemaVersion = 1,
                nodes = new object[]
                {
                    new { id = "write-1", type = "device.writeTag", name = "Write", parameters = new { deviceId = "plc-1", tagId = "tag-1" } }
                },
                edges = Array.Empty<object>()
            }
        });
        Assert.Equal(HttpStatusCode.Conflict, sideEffect.StatusCode);
        Assert.Contains("副作用", await sideEffect.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestionTransaction_ApplyAndUndo_RestoresOriginalParametersAndRecompiles()
    {
        var (beforeWorkflow, nodeId) = await CreateUndoDraftWorkflowAsync("tx");
        var afterWorkflow = WithNodeParameter(beforeWorkflow, nodeId, "minContrast", JsonValue.Create(12));
        var suggestionId = await CreateCircleSuggestionAsync(nodeId);

        var applied = await ApplySuggestionTransactionAsync(suggestionId, beforeWorkflow, afterWorkflow, nodeId);
        Assert.Equal("Applied", applied.GetProperty("status").GetString());
        Assert.Equal(afterWorkflow["id"]!.GetValue<string>(), applied.GetProperty("workflowId").GetString());
        Assert.Equal(nodeId, applied.GetProperty("nodeId").GetString());
        Assert.True(applied.GetProperty("hasChangeTransaction").GetBoolean());
        Assert.Equal("Available", applied.GetProperty("undoStatus").GetString());
        Assert.Equal(8, applied.GetProperty("beforeParameters").GetProperty("minContrast").GetInt32());
        Assert.Equal(12, applied.GetProperty("afterParameters").GetProperty("minContrast").GetInt32());
        var beforeVersion = applied.GetProperty("beforeVersion").GetString();
        var afterVersion = applied.GetProperty("afterVersion").GetString();
        Assert.False(string.IsNullOrWhiteSpace(beforeVersion));
        Assert.False(string.IsNullOrWhiteSpace(afterVersion));
        Assert.NotEqual(beforeVersion, afterVersion);
        Assert.Equal(JsonValueKind.String, applied.GetProperty("appliedAt").ValueKind);
        Assert.True(applied.TryGetProperty("appliedBy", out _));

        // 只改状态必须被拒绝：包含参数事务的建议不能绕过参数恢复。
        var statusOnlyUndo = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/undo", new { note = "status only" });
        Assert.Equal(HttpStatusCode.BadRequest, statusOnlyUndo.StatusCode);

        // 步骤 1-4：预览返回恢复差异与恢复后的工作流，不修改审计记录。
        var previewResponse = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/undo", new JsonObject
        {
            ["preview"] = true,
            ["workflow"] = afterWorkflow.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = await previewResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Preview", preview.GetProperty("status").GetString());
        Assert.Equal("preview-ready", preview.GetProperty("code").GetString());
        Assert.True(preview.GetProperty("nodeExists").GetBoolean());
        Assert.False(preview.GetProperty("hasManualEdits").GetBoolean());
        var previewDiff = Assert.Single(preview.GetProperty("differences").EnumerateArray());
        Assert.Equal("minContrast", previewDiff.GetProperty("parameter").GetString());
        Assert.Equal(12, previewDiff.GetProperty("currentValue").GetInt32());
        Assert.Equal(8, previewDiff.GetProperty("restoreValue").GetInt32());
        Assert.False(previewDiff.GetProperty("manuallyModified").GetBoolean());
        Assert.Equal("Restore", previewDiff.GetProperty("change").GetString());
        Assert.Equal(8, NodeParameter(preview.GetProperty("restoredWorkflow"), nodeId, "minContrast").GetInt32());
        Assert.Equal(0, preview.GetProperty("compileErrors").GetArrayLength());
        var stillApplied = await _client.GetFromJsonAsync<JsonElement>($"/api/ai/suggestions/{suggestionId}");
        Assert.Equal("Applied", stillApplied.GetProperty("status").GetString());
        Assert.Equal("Available", stillApplied.GetProperty("undoStatus").GetString());

        // 步骤 5-7：恢复原始参数、重新编译通过并更新审计记录。
        var undoResponse = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/undo", new JsonObject
        {
            ["preview"] = false,
            ["confirmManualEdits"] = false,
            ["note"] = "engineer undo",
            ["workflow"] = afterWorkflow.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, undoResponse.StatusCode);
        var undo = await undoResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Undone", undo.GetProperty("status").GetString());
        Assert.Equal("parameter-restored", undo.GetProperty("code").GetString());
        Assert.True(undo.GetProperty("preview").GetBoolean() == false);
        Assert.Equal(8, NodeParameter(undo.GetProperty("restoredWorkflow"), nodeId, "minContrast").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(undo.GetProperty("restoredVersion").GetString()));
        var record = undo.GetProperty("suggestion");
        Assert.Equal("Undone", record.GetProperty("status").GetString());
        Assert.Equal("Undone", record.GetProperty("undoStatus").GetString());
        Assert.Equal(beforeVersion, record.GetProperty("beforeVersion").GetString());
        Assert.Equal(afterVersion, record.GetProperty("afterVersion").GetString());
        Assert.Equal(new[] { "Proposed", "Applied", "Undone" },
            record.GetProperty("history").EnumerateArray().Select(item => item.GetProperty("action").GetString()).ToArray());
    }

    [Fact]
    public async Task SuggestionTransaction_Undo_DetectsManualEditsAndRequiresExplicitConfirmation()
    {
        var (beforeWorkflow, nodeId) = await CreateUndoDraftWorkflowAsync("manual");
        var afterWorkflow = WithNodeParameter(beforeWorkflow, nodeId, "minContrast", JsonValue.Create(12));
        var suggestionId = await CreateCircleSuggestionAsync(nodeId);
        await ApplySuggestionTransactionAsync(suggestionId, beforeWorkflow, afterWorkflow, nodeId);
        var manuallyEdited = WithNodeParameter(afterWorkflow, nodeId, "minContrast", JsonValue.Create(20));

        var previewResponse = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/undo", new JsonObject
        {
            ["preview"] = true,
            ["workflow"] = manuallyEdited.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = await previewResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Preview", preview.GetProperty("status").GetString());
        Assert.True(preview.GetProperty("hasManualEdits").GetBoolean());
        var previewDiff = Assert.Single(preview.GetProperty("differences").EnumerateArray());
        Assert.Equal("minContrast", previewDiff.GetProperty("parameter").GetString());
        Assert.Equal(20, previewDiff.GetProperty("currentValue").GetInt32());
        Assert.Equal(8, previewDiff.GetProperty("restoreValue").GetInt32());
        Assert.True(previewDiff.GetProperty("manuallyModified").GetBoolean());

        // 未确认覆盖人工修改：阻止恢复，审计记录标记冲突但状态保持 Applied。
        var blockedResponse = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/undo", new JsonObject
        {
            ["preview"] = false,
            ["confirmManualEdits"] = false,
            ["workflow"] = manuallyEdited.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, blockedResponse.StatusCode);
        var blocked = await blockedResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Blocked", blocked.GetProperty("status").GetString());
        Assert.Equal("manual-edits", blocked.GetProperty("code").GetString());
        Assert.True(blocked.GetProperty("hasManualEdits").GetBoolean());
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("restoredWorkflow").ValueKind);
        Assert.Equal("Applied", blocked.GetProperty("suggestion").GetProperty("status").GetString());
        Assert.Equal("Conflict", blocked.GetProperty("suggestion").GetProperty("undoStatus").GetString());
        var afterBlock = await _client.GetFromJsonAsync<JsonElement>($"/api/ai/suggestions/{suggestionId}");
        Assert.Equal("Applied", afterBlock.GetProperty("status").GetString());
        Assert.Equal("Conflict", afterBlock.GetProperty("undoStatus").GetString());
        Assert.Contains("人工修改", afterBlock.GetProperty("undoMessage").GetString()!, StringComparison.Ordinal);

        // 显式确认覆盖后恢复原始参数，人工修改被覆盖，历史保留 UndoBlocked 与 Undone。
        var confirmedResponse = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/undo", new JsonObject
        {
            ["preview"] = false,
            ["confirmManualEdits"] = true,
            ["note"] = "confirmed overwrite",
            ["workflow"] = manuallyEdited.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, confirmedResponse.StatusCode);
        var confirmed = await confirmedResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Undone", confirmed.GetProperty("status").GetString());
        Assert.Equal("parameter-restored", confirmed.GetProperty("code").GetString());
        Assert.True(confirmed.GetProperty("hasManualEdits").GetBoolean());
        Assert.Equal(8, NodeParameter(confirmed.GetProperty("restoredWorkflow"), nodeId, "minContrast").GetInt32());
        var actions = confirmed.GetProperty("suggestion").GetProperty("history").EnumerateArray()
            .Select(item => item.GetProperty("action").GetString()).ToArray();
        Assert.Equal(new[] { "Proposed", "Applied", "UndoBlocked", "Undone" }, actions);
    }

    [Fact]
    public async Task SuggestionTransaction_Undo_BlocksMissingNodeAndCompileFailureWithAuditState()
    {
        // 节点缺失：阻止撤销并记录 Conflict。
        var (beforeWorkflow, nodeId) = await CreateUndoDraftWorkflowAsync("missing");
        var afterWorkflow = WithNodeParameter(beforeWorkflow, nodeId, "minContrast", JsonValue.Create(12));
        var suggestionId = await CreateCircleSuggestionAsync(nodeId);
        await ApplySuggestionTransactionAsync(suggestionId, beforeWorkflow, afterWorkflow, nodeId);
        var withoutNode = WithoutNode(afterWorkflow, nodeId);

        var missingResponse = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/undo", new JsonObject
        {
            ["preview"] = false,
            ["workflow"] = withoutNode.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, missingResponse.StatusCode);
        var missing = await missingResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Blocked", missing.GetProperty("status").GetString());
        Assert.Equal("node-missing", missing.GetProperty("code").GetString());
        Assert.False(missing.GetProperty("nodeExists").GetBoolean());
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("restoredWorkflow").ValueKind);
        Assert.Equal("Applied", missing.GetProperty("suggestion").GetProperty("status").GetString());
        Assert.Equal("Conflict", missing.GetProperty("suggestion").GetProperty("undoStatus").GetString());

        // 编译失败：恢复原始参数后无法通过编译，阻止撤销并记录 Failed。
        var (before2, node2) = await CreateUndoDraftWorkflowAsync("compile");
        var invalidBefore = WithNodeParameter(before2, node2, "minContrast", JsonValue.Create("not-a-number"));
        var after2 = WithNodeParameter(invalidBefore, node2, "minContrast", JsonValue.Create(12));
        var suggestion2 = await CreateCircleSuggestionAsync(node2);
        await ApplySuggestionTransactionAsync(suggestion2, invalidBefore, after2, node2);

        var previewResponse = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestion2}/undo", new JsonObject
        {
            ["preview"] = true,
            ["workflow"] = after2.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, previewResponse.StatusCode);
        var preview = await previewResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Blocked", preview.GetProperty("status").GetString());
        Assert.Equal("compile-failed", preview.GetProperty("code").GetString());
        Assert.True(preview.GetProperty("compileErrors").GetArrayLength() > 0);
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("restoredWorkflow").ValueKind);

        var compileResponse = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestion2}/undo", new JsonObject
        {
            ["preview"] = false,
            ["workflow"] = after2.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, compileResponse.StatusCode);
        var compileFailed = await compileResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Blocked", compileFailed.GetProperty("status").GetString());
        Assert.Equal("compile-failed", compileFailed.GetProperty("code").GetString());
        Assert.Equal("Applied", compileFailed.GetProperty("suggestion").GetProperty("status").GetString());
        Assert.Equal("Failed", compileFailed.GetProperty("suggestion").GetProperty("undoStatus").GetString());
        Assert.Contains("编译", compileFailed.GetProperty("suggestion").GetProperty("undoMessage").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestionTransaction_Apply_ValidatesWorkflowsAndChangedParameters()
    {
        var (beforeWorkflow, nodeId) = await CreateUndoDraftWorkflowAsync("validate");
        var afterWorkflow = WithNodeParameter(beforeWorkflow, nodeId, "minContrast", JsonValue.Create(12));
        var suggestionId = await CreateCircleSuggestionAsync(nodeId);

        // 只提供一侧工作流：400。
        var half = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/apply", new JsonObject
        {
            ["beforeWorkflow"] = beforeWorkflow.DeepClone()
        });
        Assert.Equal(HttpStatusCode.BadRequest, half.StatusCode);

        // 参数没有变化：拒绝建立无意义事务。
        var unchanged = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/apply", new JsonObject
        {
            ["nodeId"] = nodeId,
            ["beforeWorkflow"] = beforeWorkflow.DeepClone(),
            ["afterWorkflow"] = beforeWorkflow.DeepClone()
        });
        Assert.Equal(HttpStatusCode.BadRequest, unchanged.StatusCode);

        // 节点不匹配/不存在：拒绝。
        var wrongNode = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/apply", new JsonObject
        {
            ["nodeId"] = "another-node",
            ["beforeWorkflow"] = beforeWorkflow.DeepClone(),
            ["afterWorkflow"] = afterWorkflow.DeepClone()
        });
        Assert.Equal(HttpStatusCode.BadRequest, wrongNode.StatusCode);

        // 非法请求不应把建议状态改成 Applied。
        var suggestion = await _client.GetFromJsonAsync<JsonElement>($"/api/ai/suggestions/{suggestionId}");
        Assert.Equal("Proposed", suggestion.GetProperty("status").GetString());
        Assert.False(suggestion.GetProperty("hasChangeTransaction").GetBoolean());
    }

    private async Task<(JsonObject Workflow, string NodeId)> CreateUndoDraftWorkflowAsync(string suffix)
    {
        var response = await _client.PostAsJsonAsync("/api/ai/workflows/draft", new
        {
            requirement = "检测一个圆孔",
            holeCount = 1,
            workflowId = $"wf-ai-undo-{suffix}"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var draft = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Passed", draft.GetProperty("validation").GetProperty("status").GetString());
        var workflow = JsonNode.Parse(draft.GetProperty("workflow").GetRawText())!.AsObject();
        var node = workflow["nodes"]!.AsArray()
            .First(item => item!["type"]!.GetValue<string>() == "measure.caliperCircle")!;
        return (workflow, node["id"]!.GetValue<string>());
    }

    private async Task<string> CreateCircleSuggestionAsync(string nodeId)
    {
        var response = await _client.PostAsJsonAsync("/api/ai/diagnostics/circle", new
        {
            input = new
            {
                nodeId,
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
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        return payload.GetProperty("suggestionId").GetString()!;
    }

    private async Task<JsonElement> ApplySuggestionTransactionAsync(
        string suggestionId, JsonObject beforeWorkflow, JsonObject afterWorkflow, string nodeId)
    {
        var response = await _client.PostAsJsonAsync($"/api/ai/suggestions/{suggestionId}/apply", new JsonObject
        {
            ["note"] = "apply with transaction",
            ["workflowId"] = afterWorkflow["id"]!.GetValue<string>(),
            ["nodeId"] = nodeId,
            ["beforeWorkflow"] = beforeWorkflow.DeepClone(),
            ["afterWorkflow"] = afterWorkflow.DeepClone()
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static JsonObject WithNodeParameter(JsonObject workflow, string nodeId, string parameter, JsonNode? value)
    {
        var clone = workflow.DeepClone().AsObject();
        var node = clone["nodes"]!.AsArray()
            .First(item => item!["id"]!.GetValue<string>() == nodeId)!.AsObject();
        var parameters = node["parameters"]?.AsObject() ?? new JsonObject();
        parameters[parameter] = value?.DeepClone();
        node["parameters"] = parameters;
        return clone;
    }

    private static JsonObject WithoutNode(JsonObject workflow, string nodeId)
    {
        var clone = workflow.DeepClone().AsObject();
        var nodes = clone["nodes"]!.AsArray();
        var target = nodes.First(item => item!["id"]!.GetValue<string>() == nodeId);
        nodes.Remove(target);
        var edges = clone["edges"]!.AsArray();
        for (var index = edges.Count - 1; index >= 0; index--)
        {
            var edge = edges[index]!;
            if (edge["sourceNodeId"]!.GetValue<string>() == nodeId || edge["targetNodeId"]!.GetValue<string>() == nodeId)
                edges.RemoveAt(index);
        }
        return clone;
    }

    private static JsonElement NodeParameter(JsonElement workflow, string nodeId, string parameter)
        => workflow.GetProperty("nodes").EnumerateArray()
            .First(node => node.GetProperty("id").GetString() == nodeId)
            .GetProperty("parameters").GetProperty(parameter);
}