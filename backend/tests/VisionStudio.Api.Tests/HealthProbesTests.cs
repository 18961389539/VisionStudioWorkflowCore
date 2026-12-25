using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace VisionStudio.Api.Tests;

public sealed class HealthProbesTests
{
    [Fact]
    public async Task HealthLive_ReturnsOkAndLiveTrue_Anonymously()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();

        var response = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("live").GetBoolean());
    }

    [Fact]
    public async Task HealthReady_ReturnsOkWithStructuredChecks_Anonymously()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();

        var response = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("ready").GetBoolean());

        var checks = body.GetProperty("checks");
        foreach (var key in new[] { "database", "storage", "configuration", "plugins", "models", "apiDependencies" })
        {
            Assert.True(checks.TryGetProperty(key, out var check), $"Missing readiness check '{key}'");
            Assert.True(check.GetProperty("ok").GetBoolean(), $"Expected check '{key}' to be ok");
        }
    }

    [Fact]
    public async Task HealthProductionReady_ReturnsOkWithStructuredChecksAndEmptyBlockers_Anonymously()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();

        var response = await client.GetAsync("/health/production-ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("productionReady").GetBoolean());
        Assert.Equal(0, body.GetProperty("blockers").GetArrayLength());

        var checks = body.GetProperty("checks");
        foreach (var key in new[]
        {
            "camera", "plcRobot", "stationHandshake", "calibration",
            "currentRecipeJob", "nodeMaturity", "resourceBudget", "diskSpace",
            "modelVerification", "license", "productionQueue", "auditWrite"
        })
        {
            Assert.True(checks.TryGetProperty(key, out var check), $"Missing production-ready check '{key}'");
            Assert.True(check.GetProperty("ok").GetBoolean(), $"Expected check '{key}' to be ok");
        }
    }

    [Fact]
    public async Task Healthz_RemainsBackwardCompatibleAnonymousAlias()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();

        var response = await client.GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("ready").GetBoolean());
        Assert.True(body.GetProperty("productionReady").GetBoolean());

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/health")).StatusCode);
    }

    [Fact]
    public async Task HealthReadyAndProductionReady_Return503AndSanitizedBody_WhenStorageFailureLocked()
    {
        using var factory = new IsolatedApiFactory();
        using var client = factory.CreateClient();

        var coordinator = factory.Services.GetRequiredService<StorageMaintenanceCoordinator>();
        coordinator.EnterFailureLock(@"C:\secret\internal\path\corrupt.db");

        var liveResp = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);

        var readyResp = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readyResp.StatusCode);
        var readyText = await readyResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret", readyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("corrupt.db", readyText, StringComparison.OrdinalIgnoreCase);
        using (var readyDoc = JsonDocument.Parse(readyText))
        {
            Assert.False(readyDoc.RootElement.GetProperty("ready").GetBoolean());
            Assert.False(readyDoc.RootElement.GetProperty("checks").GetProperty("storage").GetProperty("ok").GetBoolean());
        }

        var prodResp = await client.GetAsync("/health/production-ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, prodResp.StatusCode);
        var prodText = await prodResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("secret", prodText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("corrupt.db", prodText, StringComparison.OrdinalIgnoreCase);
        using (var prodDoc = JsonDocument.Parse(prodText))
        {
            Assert.False(prodDoc.RootElement.GetProperty("productionReady").GetBoolean());
            var blockers = prodDoc.RootElement.GetProperty("blockers").EnumerateArray().Select(x => x.GetString()).ToArray();
            Assert.Contains("storage_failure_locked", blockers);
        }
    }
}
