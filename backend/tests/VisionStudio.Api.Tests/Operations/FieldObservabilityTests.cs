using System.Net;
using System.Text.Json;

namespace VisionStudio.Api.Tests;

public sealed class FieldObservabilityTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly HttpClient _client;

    public FieldObservabilityTests(VisionStudioApiFactory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task FieldSnapshot_ExposesRuntimeFailuresExecutionsReconnectsRankingRecipesAndTrace()
    {
        var response = await _client.GetAsync("/api/observability/field?take=100");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        Assert.True(root.TryGetProperty("runtime", out var runtime));
        Assert.True(runtime.TryGetProperty("state", out _));
        Assert.True(runtime.TryGetProperty("connectedDevices", out _));
        Assert.True(root.TryGetProperty("lastFailure", out _));
        Assert.True(root.TryGetProperty("recentExecutions", out var executions));
        Assert.Equal(JsonValueKind.Array, executions.ValueKind);
        Assert.True(root.TryGetProperty("deviceReconnects", out _));
        Assert.True(root.TryGetProperty("nodeDurationRanking", out _));
        Assert.True(root.TryGetProperty("recipeChanges", out _));
        Assert.True(root.TryGetProperty("resources", out var resources));
        Assert.True(resources.TryGetProperty("memoryBytes", out _));
        Assert.True(resources.TryGetProperty("sqliteWalBytes", out _));
        Assert.True(resources.TryGetProperty("diskFreeBytes", out var disk));
        Assert.True(disk.GetInt64() >= 0);
        Assert.True(root.TryGetProperty("algorithmBackends", out _));
        Assert.True(root.TryGetProperty("quality", out var quality));
        Assert.True(quality.TryGetProperty("falsePositivesSinceStart", out _));
        Assert.True(quality.TryGetProperty("manualReviewsSinceStart", out _));
        Assert.True(quality.TryGetProperty("persistedReviewCount", out _));
    }

    [Fact]
    public async Task MissingTraceChain_IsNotFound()
    {
        var response = await _client.GetAsync("/api/observability/traces/missing-observability-run");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Metrics_IncludeUnifiedObservabilitySeries()
    {
        var metrics = await _client.GetStringAsync("/api/diagnostics/metrics");
        Assert.Contains("visionstudio_process_memory_bytes", metrics);
        Assert.Contains("visionstudio_sqlite_wal_bytes", metrics);
        Assert.Contains("visionstudio_disk_free_bytes", metrics);
        Assert.Contains("visionstudio_camera_fps", metrics);
        Assert.Contains("visionstudio_device_connected", metrics);
        Assert.Contains("visionstudio_plugin_worker_up", metrics);
        Assert.Contains("visionstudio_quality_false_positives_total", metrics);
        Assert.Contains("visionstudio_quality_manual_reviews_total", metrics);
        Assert.Contains("# TYPE visionstudio_workflow_executions_total counter", metrics);
        Assert.Contains("# TYPE visionstudio_node_failures_total counter", metrics);
        Assert.Contains("# TYPE visionstudio_algorithm_backend_executions_total counter", metrics);
        Assert.Contains("# TYPE visionstudio_recipe_publishes_total counter", metrics);
        Assert.Contains("# TYPE visionstudio_plc_transactions_total counter", metrics);
    }
}
