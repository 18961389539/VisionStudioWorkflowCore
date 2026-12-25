using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionStudio.Api.Tests.Modules.Traceability;

public sealed class TraceabilityModuleIntegrationTests
{
    [Fact]
    public async Task TraceListStatsAndInvestigations_RespondOk()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var traces = await client.GetAsync("/api/traces?take=10");
        Assert.Equal(HttpStatusCode.OK, traces.StatusCode);

        var stats = await client.GetFromJsonAsync<JsonElement>("/api/traces/stats");
        Assert.Equal(JsonValueKind.Object, stats.ValueKind);

        var investigations = await client.GetAsync("/api/investigations?take=10");
        Assert.Equal(HttpStatusCode.OK, investigations.StatusCode);
    }
}
