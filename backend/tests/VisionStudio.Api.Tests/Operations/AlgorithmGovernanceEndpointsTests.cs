using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VisionStudio.Api.Tests.Operations;

public sealed class AlgorithmGovernanceEndpointsTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly HttpClient _client;

    public AlgorithmGovernanceEndpointsTests(VisionStudioApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task DefectThresholds_CreateActivateAndAudit_EndToEnd()
    {
        var create1 = await _client.PostAsJsonAsync("/api/defect/thresholds", new
        {
            recipeId = "recipe-defect-1",
            nodeId = "defect-node-1",
            thresholdJson = "{\"minArea\":12,\"scoreThreshold\":0.55}",
            author = "alice",
            note = "initial",
            activate = true
        });
        Assert.Equal(HttpStatusCode.Created, create1.StatusCode);
        var v1 = await create1.Content.ReadFromJsonAsync<JsonElement>();
        var id1 = v1.GetProperty("id").GetString()!;
        Assert.Equal(1, v1.GetProperty("version").GetInt32());
        Assert.True(v1.GetProperty("isActive").GetBoolean());

        var create2 = await _client.PostAsJsonAsync("/api/defect/thresholds", new
        {
            recipeId = "recipe-defect-1",
            nodeId = "defect-node-1",
            thresholdJson = "{\"minArea\":15,\"scoreThreshold\":0.62}",
            author = "bob",
            note = "tighter",
            activate = false
        });
        Assert.Equal(HttpStatusCode.Created, create2.StatusCode);
        var v2 = await create2.Content.ReadFromJsonAsync<JsonElement>();
        var id2 = v2.GetProperty("id").GetString()!;
        Assert.Equal(2, v2.GetProperty("version").GetInt32());
        Assert.False(v2.GetProperty("isActive").GetBoolean());

        var activate2 = await _client.PostAsync($"/api/defect/thresholds/{id2}/activate", null);
        Assert.Equal(HttpStatusCode.OK, activate2.StatusCode);
        var activated = await activate2.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(activated.GetProperty("isActive").GetBoolean());

        var activeList = await _client.GetFromJsonAsync<JsonElement>("/api/defect/thresholds?recipeId=recipe-defect-1&activeOnly=true");
        Assert.Single(activeList.EnumerateArray());
        Assert.Equal(id2, activeList.EnumerateArray().First().GetProperty("id").GetString());

        var audits = await _client.GetFromJsonAsync<JsonElement>($"/api/defect/thresholds/audits?versionId={id2}");
        Assert.Contains(audits.EnumerateArray(), a => a.GetProperty("action").GetString() == "Activated");
    }

    [Fact]
    public async Task DefectReviews_DecideFalsePositiveWithDatasetFeedback_PersistsToValidationDataset()
    {
        var createResp = await _client.PostAsJsonAsync("/api/defect/reviews", new
        {
            sampleRef = "sample-fp-001",
            imagePath = "media/sample-fp-001.png",
            datasetName = "defect-feedback-ds",
            confidence = 0.51,
            predictedLabel = "Scratch"
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var created = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var reviewId = created.GetProperty("id").GetString()!;

        var decideResp = await _client.PostAsJsonAsync($"/api/defect/reviews/{reviewId}/decide", new
        {
            decision = "FalsePositive",
            reviewer = "qa-lead",
            note = "specular reflection",
            feedBackToDataset = true,
            targetDatasetName = "defect-feedback-ds"
        });
        Assert.Equal(HttpStatusCode.OK, decideResp.StatusCode);
        var decided = await decideResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("FalsePositive", decided.GetProperty("reviewStatus").GetString());
        Assert.True(decided.GetProperty("fedBackToDataset").GetBoolean());

        var datasets = await _client.GetFromJsonAsync<JsonElement>("/api/validation/datasets");
        Assert.Contains(datasets.EnumerateArray(), d => d.GetProperty("name").GetString() == "defect-feedback-ds");
    }

    [Fact]
    public async Task OcrTemplates_CreateAndActivate_EndToEnd()
    {
        var c1 = await _client.PostAsJsonAsync("/api/ocr/templates", new
        {
            templateName = "lot-code-v1",
            expectedText = "LOT-2026-001",
            charset = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-",
            regexPattern = "^LOT-\\d{4}-\\d{3}$",
            positionalPattern = "LLL-DDDD-DDD",
            minCharConfidence = 0.72,
            activate = true,
            author = "eng"
        });
        Assert.Equal(HttpStatusCode.Created, c1.StatusCode);
        var t1 = await c1.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, t1.GetProperty("version").GetInt32());
        Assert.True(t1.GetProperty("isActive").GetBoolean());

        var c2 = await _client.PostAsJsonAsync("/api/ocr/templates", new
        {
            templateName = "lot-code-v1",
            expectedText = "LOT-2026-002",
            minCharConfidence = 0.80,
            activate = false,
            author = "eng"
        });
        Assert.Equal(HttpStatusCode.Created, c2.StatusCode);
        var t2 = await c2.Content.ReadFromJsonAsync<JsonElement>();
        var t2Id = t2.GetProperty("id").GetString()!;

        var act2 = await _client.PostAsync($"/api/ocr/templates/{t2Id}/activate", null);
        Assert.Equal(HttpStatusCode.OK, act2.StatusCode);

        var active = await _client.GetFromJsonAsync<JsonElement>("/api/ocr/templates?templateName=lot-code-v1&activeOnly=true");
        Assert.Single(active.EnumerateArray());
        Assert.Equal(t2Id, active.EnumerateArray().First().GetProperty("id").GetString());
    }

    [Fact]
    public async Task OnnxModels_VersionVerifySha256RollbackAndShadowComparisons_EndToEnd()
    {
        var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("onnx-v1"))).ToLowerInvariant();
        var r1 = await _client.PostAsJsonAsync("/api/model-packages/versions", new
        {
            packageId = "pkg-defect-1",
            modelName = "defect-classifier",
            version = "1.0.0",
            expectedSha256 = sha,
            activate = true,
            author = "ml-ops"
        });
        Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
        var m1 = await r1.Content.ReadFromJsonAsync<JsonElement>();
        var m1Id = m1.GetProperty("id").GetString()!;

        var r2 = await _client.PostAsJsonAsync("/api/model-packages/versions", new
        {
            packageId = "pkg-defect-2",
            modelName = "defect-classifier",
            version = "2.0.0",
            expectedSha256 = sha,
            activate = true,
            author = "ml-ops"
        });
        Assert.Equal(HttpStatusCode.Created, r2.StatusCode);

        var verify = await _client.GetFromJsonAsync<JsonElement>($"/api/model-packages/{m1Id}/verify-sha256");
        Assert.False(verify.GetProperty("isTampered").GetBoolean());

        var rollback = await _client.PostAsync($"/api/model-packages/{m1Id}/rollback", null);
        Assert.Equal(HttpStatusCode.OK, rollback.StatusCode);
        var rolled = await rollback.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(rolled.GetProperty("isActive").GetBoolean());

        var shadow = await _client.PostAsJsonAsync("/api/onnx/shadow-comparisons", new
        {
            primaryModelId = "defect-classifier:1.0.0",
            shadowModelId = "defect-classifier:2.0.0",
            sampleRef = "frame-101",
            primaryLabel = "OK",
            shadowLabel = "NG",
            primaryConfidence = 0.88,
            shadowConfidence = 0.61,
            primaryLatencyMs = 8.5,
            shadowLatencyMs = 11.2
        });
        Assert.Equal(HttpStatusCode.Created, shadow.StatusCode);

        var disagreements = await _client.GetFromJsonAsync<JsonElement>("/api/onnx/shadow-comparisons?disagreementsOnly=true");
        Assert.Contains(disagreements.EnumerateArray(), s => s.GetProperty("sampleRef").GetString() == "frame-101" && !s.GetProperty("agreed").GetBoolean());
    }

    [Fact]
    public async Task ThreeDReports_ExportJsonAndMarkdown_EndToEnd()
    {
        var req = new
        {
            name = "Bracket-3D-Check",
            measuredPoints = new[]
            {
                new { x = 0.0, y = 0.0, z = 0.05 },
                new { x = 1.0, y = 0.0, z = -0.04 },
                new { x = 0.0, y = 1.0, z = 0.12 }
            },
            referencePoints = new[]
            {
                new { x = 0.0, y = 0.0, z = 0.0 },
                new { x = 1.0, y = 0.0, z = 0.0 },
                new { x = 0.0, y = 1.0, z = 0.0 }
            },
            tolerance = 0.5,
            colorScale = "coolwarm"
        };

        var jsonResp = await _client.PostAsJsonAsync("/api/metrology/3d/deviation-report", req);
        Assert.Equal(HttpStatusCode.OK, jsonResp.StatusCode);
        var payload = await jsonResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Bracket-3D-Check", payload.GetProperty("name").GetString());
        Assert.True(payload.GetProperty("heatmap").GetProperty("points").GetArrayLength() == 3);

        var mdResp = await _client.PostAsJsonAsync("/api/metrology/3d/deviation-report?format=markdown", req);
        Assert.Equal(HttpStatusCode.OK, mdResp.StatusCode);
        var md = await mdResp.Content.ReadAsStringAsync();
        Assert.Contains("# 3D CAD Deviation Report: Bracket-3D-Check", md);
    }
}
