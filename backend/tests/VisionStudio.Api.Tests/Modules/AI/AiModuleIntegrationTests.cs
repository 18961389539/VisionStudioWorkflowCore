using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.AI.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Modules.AI;

namespace VisionStudio.Api.Tests.Modules.AI;

public sealed class AiModuleIntegrationTests
{
    [Fact]
    public void AiValidator_ValidatesWorkflowRequest_AndNormalizesNodeTypes()
    {
        var validator = new AiValidator();

        Assert.Throws<ApiValidationException>(() =>
            validator.ValidateWorkflowRequest(new WorkflowValidateRequest(null!)));

        Assert.Null(validator.NormalizeNodeTypes("   "));
        Assert.Equal(["measure.caliperCircle"], validator.NormalizeNodeTypes("  measure.caliperCircle  ")!);
    }

    [Fact]
    public void AiModule_RegistersValidatorAndApplicationService()
    {
        using var factory = new VisionStudioApiFactory();
        using var scope = factory.Services.CreateScope();

        Assert.Equal("Ai", AiModule.ModuleName);
        Assert.NotNull(scope.ServiceProvider.GetService<AiValidator>());
        Assert.NotNull(scope.ServiceProvider.GetService<AiApplicationService>());
    }

    [Fact]
    public async Task AiEndpoints_StatusAdvisorsAndValidateWorkflow_WorkThroughModule()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var statusResp = await client.GetAsync("/api/ai/status");
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
        var status = await statusResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(status.GetProperty("enabled").GetBoolean());

        var advisorsResp = await client.GetAsync("/api/ai/diagnostics/advisors");
        Assert.Equal(HttpStatusCode.OK, advisorsResp.StatusCode);
        var advisors = await advisorsResp.Content.ReadFromJsonAsync<List<JsonElement>>();
        Assert.NotNull(advisors);
        Assert.NotEmpty(advisors);

        var invalidValidateResp = await client.PostAsJsonAsync("/api/ai/workflows/validate", new { workflow = (object?)null });
        Assert.Equal(HttpStatusCode.BadRequest, invalidValidateResp.StatusCode);
    }
}
