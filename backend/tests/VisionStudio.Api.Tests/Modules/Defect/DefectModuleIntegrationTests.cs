using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VisionStudio.Api.Modules.Defect;

namespace VisionStudio.Api.Tests.Modules.Defect;

public sealed class DefectModuleIntegrationTests
{
    [Fact]
    public async Task ThresholdLifecycle_ValidatesAndPersistsVersions()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var invalidResp = await client.PostAsJsonAsync("/api/defect/thresholds", new CreateDefectThresholdRequest(
            RecipeId: "recipe-1",
            NodeId: "node-1",
            ThresholdJson: "{invalid-json"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidResp.StatusCode);

        var createResp = await client.PostAsJsonAsync("/api/defect/thresholds", new CreateDefectThresholdRequest(
            RecipeId: "recipe-1",
            NodeId: "node-1",
            ThresholdJson: """{"minArea":12}""",
            Activate: true));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var list = await client.GetFromJsonAsync<List<JsonElement>>("/api/defect/thresholds?recipeId=recipe-1&activeOnly=true");
        Assert.NotNull(list);
        Assert.Single(list);
        Assert.Equal(1, list[0].GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task ReviewDecideAndMetricsEndpoints_ReturnConsistentSummary()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var createResp = await client.PostAsJsonAsync("/api/defect/reviews", new CreateDefectReviewItemRequest(
            SampleRef: "sample-001",
            Confidence: 0.88,
            PredictedLabel: "Scratch"));
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString()!;

        var decideResp = await client.PostAsJsonAsync($"/api/defect/reviews/{id}/decide", new DecideDefectReviewRequest(
            Decision: "FalsePositive",
            FeedBackToDataset: true,
            TargetDatasetName: "defect-feedback-test"));
        Assert.Equal(HttpStatusCode.OK, decideResp.StatusCode);

        var rates = await client.GetFromJsonAsync<DefectErrorRateSummary>("/api/defect/metrics/error-rates");
        Assert.NotNull(rates);
        Assert.True(rates.FalsePositiveCount >= 1);

        var drift = await client.GetFromJsonAsync<JsonElement>("/api/defect/drift?modelId=defect-test");
        Assert.True(drift.TryGetProperty("overall", out _));
        Assert.True(drift.TryGetProperty("summary", out _));
    }
}
