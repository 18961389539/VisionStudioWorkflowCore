using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionStudio.Api.Tests.Modules.Security;

public sealed class SecurityModuleIntegrationTests
{
    [Fact]
    public async Task AuthStatusAndCriticalApprovals_RespondConsistently()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var status = await client.GetFromJsonAsync<JsonElement>("/api/auth/status");
        Assert.True(status.TryGetProperty("enabled", out _));

        var approvals = await client.GetAsync("/api/critical-actions/approvals");
        Assert.Equal(HttpStatusCode.OK, approvals.StatusCode);

        var fingerprint = await client.GetAsync("/api/license/fingerprint");
        Assert.Equal(HttpStatusCode.OK, fingerprint.StatusCode);
    }
}
