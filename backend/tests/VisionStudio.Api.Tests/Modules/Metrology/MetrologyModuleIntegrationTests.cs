using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Algorithms.Contracts;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Modules.Metrology;

namespace VisionStudio.Api.Tests.Modules.Metrology;

public sealed class MetrologyModuleIntegrationTests
{
    [Fact]
    public void MetrologyValidator_ValidatesOcr3DAndMatchingRequests()
    {
        var validator = new MetrologyValidator();

        Assert.Throws<ApiValidationException>(() =>
            validator.ValidateCreateOcrTemplate(new CreateOcrTemplateRequest("   ")));
        Assert.Throws<ApiValidationException>(() =>
            validator.ValidateCreateOcrTemplate(new CreateOcrTemplateRequest("lot-code", ExpectedPositionsJson: "{bad-json")));
        Assert.Equal("[]", validator.ValidateCreateOcrTemplate(new CreateOcrTemplateRequest("lot-code")));

        Assert.Throws<ApiValidationException>(() =>
            validator.ValidateThreeDDeviationRequest(new ThreeDDeviationReportRequest(
                "",
                [new Vec3dInput(0, 0, 0)],
                [new Vec3dInput(0, 0, 0)])));

        Assert.Throws<ApiValidationException>(() =>
            validator.ValidateMatchingRequest(new MatchingAutoTuneHttpRequest(TemplatePath: null)));

        var (nodeType, profile) = validator.ValidateMatchingRequest(new MatchingAutoTuneHttpRequest(
            NodeType: "MATCH.SHAPE",
            TemplatePath: "sample.png",
            Profile: "speed"));
        Assert.Equal("match.shape", nodeType);
        Assert.Equal("Speed", profile.ToString());
    }

    [Fact]
    public async Task MetrologyModule_RegistersServicesAndHandlesOcrAndSpcWorkflow()
    {
        using var baseFactory = new VisionStudioApiFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                MetrologyModule.ConfigureServices(
                    services,
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                    null!,
                    AppContext.BaseDirectory)));

        using var scope = factory.Services.CreateScope();
        Assert.Equal("Metrology", MetrologyModule.ModuleName);
        Assert.NotNull(scope.ServiceProvider.GetService<MetrologyValidator>());
        var appService = scope.ServiceProvider.GetRequiredService<MetrologyApplicationService>();

        var created = await appService.CreateOcrTemplateAsync(
            new CreateOcrTemplateRequest("lot-ocr-module-test", ExpectedText: "ABC123", Activate: true),
            "tester",
            CancellationToken.None);
        Assert.Equal("lot-ocr-module-test", created.TemplateName);
        Assert.True(created.IsActive);

        var (updated, prevVersion) = await appService.UpdateOcrTemplateRulesAsync(
            created.Id,
            new UpdateOcrTemplateRulesRequest(ExpectedText: "ABC124", Activate: true),
            "tester",
            CancellationToken.None);
        Assert.NotNull(updated);
        Assert.Equal(1, prevVersion);
        Assert.Equal(2, updated!.Version);

        var (deviation, markdown) = appService.BuildThreeDDeviationReport(
            new ThreeDDeviationReportRequest(
                "3d-module-test",
                [new Vec3dInput(0, 0, 0.05), new Vec3dInput(1, 0, -0.04)],
                [new Vec3dInput(0, 0, 0), new Vec3dInput(1, 0, 0)],
                Tolerance: 0.2),
            "markdown");
        Assert.True(deviation.Deviation.Passed);
        Assert.Contains("3D CAD Deviation Report: 3d-module-test", markdown);

        using var client = baseFactory.CreateClient();
        var spcResp = await client.GetAsync("/api/spc/datasets");
        Assert.Equal(HttpStatusCode.OK, spcResp.StatusCode);

        var providers = await client.GetFromJsonAsync<List<JsonElement>>("/api/calibration/providers");
        Assert.NotNull(providers);
    }
}
