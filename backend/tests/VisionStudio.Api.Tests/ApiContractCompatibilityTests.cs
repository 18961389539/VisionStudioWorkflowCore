using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Tests;

public sealed class ApiContractCompatibilityTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly VisionStudioApiFactory _factory;
    private readonly HttpClient _client;

    public ApiContractCompatibilityTests(VisionStudioApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task VersionedAndLegacyPaths_BothWork_AndEmitVersionHeaders()
    {
        var v1Response = await _client.GetAsync("/api/v1/health");
        Assert.Equal(HttpStatusCode.OK, v1Response.StatusCode);
        Assert.Equal("1.0", v1Response.Headers.GetValues("X-API-Version").Single());
        Assert.Equal("1.0", v1Response.Headers.GetValues("api-supported-versions").Single());
        Assert.False(v1Response.Headers.Contains("X-API-Deprecated-Alias"));

        var legacyResponse = await _client.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, legacyResponse.StatusCode);
        Assert.Equal("1.0", legacyResponse.Headers.GetValues("X-API-Version").Single());
        Assert.Equal("true", legacyResponse.Headers.GetValues("X-API-Deprecated-Alias").Single());
    }

    [Fact]
    public async Task UnsupportedApiVersion_ReturnsUnifiedProblemDetails()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        request.Headers.Add("X-API-Version", "99.0");
        request.Headers.Add("X-Correlation-ID", "corr-ver-99");

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("corr-ver-99", response.Headers.GetValues("X-Correlation-ID").Single());

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("unsupported_api_version", problem.GetProperty("code").GetString());
        Assert.Equal("corr-ver-99", problem.GetProperty("correlationId").GetString());
        Assert.False(problem.GetProperty("retryable").GetBoolean());
        Assert.True(problem.TryGetProperty("timestamp", out _));
    }

    [Fact]
    public async Task OpenApi_ExposesVersionedV1Paths()
    {
        var doc = await _client.GetFromJsonAsync<JsonElement>("/openapi/v1.json");
        var paths = doc.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/v1/health", out _));
        Assert.True(paths.TryGetProperty("/api/v1/tasks", out _));
        Assert.True(paths.TryGetProperty("/api/v1/tasks/{taskId}", out _));
        Assert.True(paths.TryGetProperty("/api/v1/production/start", out _));
        Assert.True(paths.TryGetProperty("/api/v1/production/stop", out _));
    }

    [Fact]
    public async Task CorrelationId_PropagatesAcrossResponsesAndErrors()
    {
        using var okReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/production/status");
        okReq.Headers.Add("X-Correlation-ID", "corr-ok-123");
        var okRes = await _client.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        Assert.Equal("corr-ok-123", okRes.Headers.GetValues("X-Correlation-ID").Single());

        using var notFoundReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/tasks/nonexistent-task");
        notFoundReq.Headers.Add("X-Correlation-ID", "corr-404-123");
        var notFoundRes = await _client.SendAsync(notFoundReq);
        Assert.Equal(HttpStatusCode.NotFound, notFoundRes.StatusCode);
        Assert.Equal("corr-404-123", notFoundRes.Headers.GetValues("X-Correlation-ID").Single());
        var problem = await notFoundRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("task_not_found", problem.GetProperty("code").GetString());
        Assert.Equal("corr-404-123", problem.GetProperty("correlationId").GetString());
        Assert.False(problem.GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task IdempotencyKey_ReplaysSamePayload_AndRejectsPayloadConflict()
    {
        var key = $"idem-stop-{Guid.NewGuid():N}";

        using var firstReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/production/stop");
        firstReq.Headers.Add("Idempotency-Key", key);
        firstReq.Headers.Add("X-Device-Id", "hmi-station-01");
        firstReq.Headers.Add("X-Device-Name", "Line1-HMI");
        firstReq.Headers.Add("X-Correlation-ID", "corr-stop-1");
        var firstRes = await _client.SendAsync(firstReq);
        Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);
        Assert.False(firstRes.Headers.Contains("X-Idempotent-Replayed"));
        var taskId = firstRes.Headers.GetValues("X-Task-Id").Single();

        // Replay via legacy alias /api/production/stop shares the same idempotency scope!
        using var replayReq = new HttpRequestMessage(HttpMethod.Post, "/api/production/stop");
        replayReq.Headers.Add("Idempotency-Key", key);
        var replayRes = await _client.SendAsync(replayReq);
        var replayBody = await replayRes.Content.ReadAsStringAsync();
        Assert.True(replayRes.StatusCode == HttpStatusCode.OK, $"Expected 200 OK on replay, got {(int)replayRes.StatusCode} {replayRes.StatusCode}: {replayBody}");
        Assert.Equal("true", replayRes.Headers.GetValues("X-Idempotent-Replayed").Single());

        // Task status query endpoint returns the tracked task with correlationId & deviceId
        var task = await _client.GetFromJsonAsync<TaskStatusDto>($"/api/v1/tasks/{taskId}");
        Assert.NotNull(task);
        Assert.Equal("production.stop", task!.TaskType);
        Assert.Equal(ApiTaskStatuses.Succeeded, task.Status);
        Assert.Equal("corr-stop-1", task.CorrelationId);
        Assert.Equal(key, task.IdempotencyKey);
        Assert.Equal("hmi-station-01", task.DeviceId);

        // Payload conflict on workflow overwrite using the same key
        var wf = new WorkflowDefinition("wf-idem", "IdemWf", [], []);
        var key2 = $"idem-wf-{Guid.NewGuid():N}";
        using var wfFirst = new HttpRequestMessage(HttpMethod.Post, "/api/v1/workflows/wf-idem/overwrite")
        {
            Content = JsonContent.Create(new { workflow = wf, reason = "first" })
        };
        wfFirst.Headers.Add("Idempotency-Key", key2);
        var wfFirstRes = await _client.SendAsync(wfFirst);
        Assert.Equal(HttpStatusCode.NoContent, wfFirstRes.StatusCode);

        using var wfConflict = new HttpRequestMessage(HttpMethod.Post, "/api/v1/workflows/wf-idem/overwrite")
        {
            Content = JsonContent.Create(new { workflow = wf, reason = "mutated-reason" })
        };
        wfConflict.Headers.Add("Idempotency-Key", key2);
        var wfConflictRes = await _client.SendAsync(wfConflict);
        Assert.Equal(HttpStatusCode.Conflict, wfConflictRes.StatusCode);
        var conflictProblem = await wfConflictRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("idempotency_key_conflict", conflictProblem.GetProperty("code").GetString());
        Assert.False(conflictProblem.GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public async Task StrictIdempotencyMode_RequiresIdempotencyKeyHeader()
    {
        using var baseFactory = new VisionStudioApiFactory();
        using var strictFactory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ApiContract:RequireIdempotencyKey"] = "true"
                })));
        using var strictClient = strictFactory.CreateClient();

        var response = await strictClient.PostAsync("/api/v1/production/stop", null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("idempotency_key_required", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task AuditTrail_RecordsDeviceIdentity_AndVerifiesV2HashChain()
    {
        var key = $"idem-audit-{Guid.NewGuid():N}";
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/production/stop");
        req.Headers.Add("Idempotency-Key", key);
        req.Headers.Add("X-Device-Id", "ipc-line2-03");
        req.Headers.Add("X-Device-Name", "Station-2-IPC");
        req.Headers.Add("X-Correlation-ID", "corr-audit-v2");

        var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var audit = _factory.Services.GetRequiredService<AuditEventStore>();

        var events = await audit.ListAsync(0, 20, null, "production.stop");
        var matched = events.FirstOrDefault(e => e.CorrelationId == "corr-audit-v2");
        Assert.NotNull(matched);
        Assert.Equal("ipc-line2-03", matched!.DeviceId);
        Assert.Equal("Station-2-IPC", matched.DeviceName);
        Assert.Equal("1.0", matched.ApiVersion);
        Assert.Equal(key, matched.IdempotencyKey);

        var verification = await audit.VerifyChainAsync();
        Assert.True(verification.Valid, $"Audit chain verification failed at seq {verification.FirstInvalidSeq}: {verification.FirstInvalidReason}");
    }
}
