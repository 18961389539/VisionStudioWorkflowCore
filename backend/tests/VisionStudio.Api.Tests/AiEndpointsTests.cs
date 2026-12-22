using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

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
        Assert.Equal("local-rules", payload.GetProperty("narrative").GetProperty("source").GetString());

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
}