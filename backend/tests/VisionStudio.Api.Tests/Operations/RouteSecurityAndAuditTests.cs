using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Tests;

public sealed class RouteSecurityAndAuditTests
{
    [Theory]
    [InlineData("POST", "/api/ai/plans/nonexistent/execute")]
    [InlineData("POST", "/api/ai/plans/nonexistent/rollback")]
    [InlineData("POST", "/api/workflows/demo/versions/v1/restore")]
    [InlineData("POST", "/api/traces/archive")]
    [InlineData("POST", "/api/storage/backups/missing/drill")]
    [InlineData("POST", "/api/storage/tiering/run")]
    [InlineData("POST", "/api/production/maturity-policy")]
    [InlineData("PUT", "/api/diagnostics/log-level")]
    [InlineData("DELETE", "/api/workflows/demo")]
    public async Task HighRiskWriteRoutes_RequireAuthentication(string method, string path)
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();

        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method is "POST" or "PUT" ? JsonContent.Create(new { }) : null
        };
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/ai/plans/nonexistent/execute")]
    [InlineData("POST", "/api/ai/plans/nonexistent/rollback")]
    [InlineData("POST", "/api/workflows/demo/versions/v1/restore")]
    [InlineData("POST", "/api/traces/archive")]
    [InlineData("POST", "/api/storage/backups/missing/drill")]
    [InlineData("POST", "/api/storage/tiering/run")]
    [InlineData("POST", "/api/production/maturity-policy")]
    [InlineData("PUT", "/api/diagnostics/log-level")]
    [InlineData("DELETE", "/api/workflows/demo")]
    public async Task HighRiskWriteRoutes_ForbidOperatorRole(string method, string path)
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        await admin.PostAsJsonAsync("/api/auth/bootstrap", new { username = "admin", displayName = "Admin", password = "AdminPass!234" });
        await admin.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "AdminPass!234" });
        await admin.PostAsJsonAsync("/api/security/users", new
        {
            username = "op1",
            displayName = "Operator",
            role = SecurityRoles.Operator,
            password = "OperatorPass!234"
        });

        using var operatorClient = factory.CreateFreshClient();
        var login = await operatorClient.PostAsJsonAsync("/api/auth/login", new { username = "op1", password = "OperatorPass!234" });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method is "POST" or "PUT" ? JsonContent.Create(new { }) : null
        };
        var response = await operatorClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task DestructiveAndStateChangingRoutes_RecordAuditEntries_AndSupportIdempotency()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var admin = factory.CreateFreshClient();
        await admin.PostAsJsonAsync("/api/auth/bootstrap", new { username = "admin", displayName = "Admin", password = "AdminPass!234" });
        await admin.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "AdminPass!234" });

        // 1. PUT /api/diagnostics/log-level records audit entry
        var logUpdate = await admin.PutAsJsonAsync("/api/diagnostics/log-level", new { defaultLevel = "Information" });
        Assert.Equal(HttpStatusCode.OK, logUpdate.StatusCode);

        // 2. POST /api/production/maturity-policy supports Idempotency-Key and records audit entry
        using (var first = new HttpRequestMessage(HttpMethod.Post, "/api/production/maturity-policy")
        {
            Content = JsonContent.Create(new { allowUnapprovedNodesInProduction = false })
        })
        {
            first.Headers.Add("Idempotency-Key", "maturity-policy-test-key-1");
            var res1 = await admin.SendAsync(first);
            Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
        }

        using (var replay = new HttpRequestMessage(HttpMethod.Post, "/api/production/maturity-policy")
        {
            Content = JsonContent.Create(new { allowUnapprovedNodesInProduction = false })
        })
        {
            replay.Headers.Add("Idempotency-Key", "maturity-policy-test-key-1");
            var res2 = await admin.SendAsync(replay);
            Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
        }

        // 3. DELETE /api/workflows/{id} records audit entry even on missing target
        var delResponse = await admin.DeleteAsync("/api/workflows/nonexistent-wf");
        Assert.Equal(HttpStatusCode.NotFound, delResponse.StatusCode);

        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/security/audit?take=50");
        var actions = audit.EnumerateArray()
            .Select(item => item.GetProperty("action").GetString())
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .ToArray();

        Assert.Contains("diagnostics.log_level.update", actions);
        Assert.Contains("production.maturity-policy.update", actions);
        Assert.Contains("workflow.delete", actions);
    }
}
