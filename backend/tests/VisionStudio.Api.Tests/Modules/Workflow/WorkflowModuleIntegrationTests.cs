using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VisionStudio.Api.Modules.Workflow;

namespace VisionStudio.Api.Tests.Modules.Workflow;

public sealed class WorkflowModuleIntegrationTests
{
    [Fact]
    public async Task WorkflowStoreAndCatalogContracts_AreMappedThroughModule()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var workflowsResp = await client.GetAsync("/api/workflows");
        Assert.Equal(HttpStatusCode.OK, workflowsResp.StatusCode);

        var contractsResp = await client.GetAsync("/api/catalog/contracts");
        Assert.Equal(HttpStatusCode.OK, contractsResp.StatusCode);
        var contracts = await contractsResp.Content.ReadFromJsonAsync<List<JsonElement>>();
        Assert.NotNull(contracts);
        Assert.NotEmpty(contracts);

        var missingWorkflowResp = await client.GetAsync("/api/workflows/does-not-exist-workflow");
        Assert.Equal(HttpStatusCode.NotFound, missingWorkflowResp.StatusCode);
    }

    [Fact]
    public async Task ScriptValidateAndModuleListEndpoints_WorkThroughModule()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var modulesResp = await client.GetAsync("/api/modules");
        Assert.Equal(HttpStatusCode.OK, modulesResp.StatusCode);

        var templatesResp = await client.GetAsync("/api/templates");
        Assert.Equal(HttpStatusCode.OK, templatesResp.StatusCode);

        var validateResp = await client.PostAsJsonAsync("/api/scripts/validate", new ScriptValidateRequest("return 1;"));
        Assert.Equal(HttpStatusCode.OK, validateResp.StatusCode);
    }
}
