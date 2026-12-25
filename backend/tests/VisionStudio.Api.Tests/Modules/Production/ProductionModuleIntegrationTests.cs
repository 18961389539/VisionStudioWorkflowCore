using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VisionStudio.Api.Modules.Production;

namespace VisionStudio.Api.Tests.Modules.Production;

public sealed class ProductionModuleIntegrationTests
{
    [Fact]
    public async Task ProductionStatusAndConfigETag_AreEnforcedThroughModule()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var statusResp = await client.GetAsync("/api/production/status");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);

        var configResp = await client.GetAsync("/api/production/config");
        Assert.Equal(HttpStatusCode.OK, configResp.StatusCode);
        Assert.True(configResp.Headers.ETag is not null);

        var config = await configResp.Content.ReadFromJsonAsync<JsonElement>();
        var missingIfMatchResp = await client.PutAsJsonAsync("/api/production/config", config);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missingIfMatchResp.StatusCode);

        using var putReq = new HttpRequestMessage(HttpMethod.Put, "/api/production/config")
        {
            Content = JsonContent.Create(config)
        };
        putReq.Headers.TryAddWithoutValidation("If-Match", configResp.Headers.ETag!.Tag);
        var updatedResp = await client.SendAsync(putReq);
        Assert.Equal(HttpStatusCode.OK, updatedResp.StatusCode);
    }

    [Fact]
    public async Task JobsTasksAndOperatorConsoleEndpoints_AreMappedAndReachable()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var jobsResp = await client.GetAsync("/api/jobs");
        Assert.Equal(HttpStatusCode.OK, jobsResp.StatusCode);

        var tasksResp = await client.GetAsync("/api/tasks");
        Assert.Equal(HttpStatusCode.OK, tasksResp.StatusCode);

        var missingTaskResp = await client.GetAsync("/api/tasks/nonexistent-task-id");
        Assert.Equal(HttpStatusCode.NotFound, missingTaskResp.StatusCode);

        var consoleResp = await client.GetAsync("/api/production/operator-console");
        Assert.Equal(HttpStatusCode.OK, consoleResp.StatusCode);

        var operatorCallResp = await client.PostAsJsonAsync("/api/alarms/operator-call", new OperatorCallRequest("Need check"));
        Assert.Equal(HttpStatusCode.OK, operatorCallResp.StatusCode);
    }
}
