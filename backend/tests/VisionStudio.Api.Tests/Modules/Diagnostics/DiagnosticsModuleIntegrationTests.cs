using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionStudio.Api.Tests.Modules.Diagnostics;

public sealed class DiagnosticsModuleIntegrationTests
{
    [Fact]
    public async Task DiagnosticsSummaryObservabilityAndCredentials_RespondOk()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var summary = await client.GetFromJsonAsync<JsonElement>("/api/diagnostics/summary");
        Assert.Equal(JsonValueKind.Object, summary.ValueKind);

        var field = await client.GetAsync("/api/observability/field?take=10");
        Assert.Equal(HttpStatusCode.OK, field.StatusCode);

        var creds = await client.GetAsync("/api/notifications/credentials");
        Assert.Equal(HttpStatusCode.OK, creds.StatusCode);
    }
}
