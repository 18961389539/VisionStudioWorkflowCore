using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Modules.ModelPackage;

namespace VisionStudio.Api.Tests.Modules.ModelPackage;

public sealed class ModelPackageModuleIntegrationTests
{
    [Fact]
    public void ModelPackageValidator_ValidatesGovernanceAndGcRequests()
    {
        var validator = new ModelPackageValidator();

        Assert.Throws<ApiValidationException>(() =>
            validator.ValidateGcApply(new GcApplyRequest(Confirm: false)));
        validator.ValidateGcApply(new GcApplyRequest(Confirm: true));

        Assert.Throws<ApiValidationException>(() =>
            validator.ValidateRegisterOnnxModelVersion(new RegisterOnnxModelVersionRequest(
                PackageId: "",
                ModelName: "defect-net",
                Version: "1.0.0",
                ExpectedSha256: "abc")));

        Assert.Throws<ApiValidationException>(() =>
            validator.ValidateCreateShadowComparison(new CreateOnnxShadowComparisonRequest(
                PrimaryModelId: "m1",
                ShadowModelId: "m2",
                SampleRef: "",
                PrimaryLabel: "OK",
                ShadowLabel: "OK",
                PrimaryConfidence: 0.99,
                ShadowConfidence: 0.98)));
    }

    [Fact]
    public async Task ModelPackageModule_RegistersServicesAndPersistsOnnxGovernance()
    {
        using var baseFactory = new VisionStudioApiFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                ModelPackageModule.ConfigureServices(
                    services,
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                    null!,
                    AppContext.BaseDirectory)));

        using var scope = factory.Services.CreateScope();
        Assert.Equal("ModelPackage", ModelPackageModule.ModuleName);
        Assert.NotNull(scope.ServiceProvider.GetService<ModelPackageValidator>());
        var appService = scope.ServiceProvider.GetRequiredService<ModelPackageApplicationService>();

        var registered = await appService.RegisterOnnxModelVersionAsync(
            new RegisterOnnxModelVersionRequest(
                PackageId: "pkg-mod-1",
                ModelName: "defect-onnx-mod",
                Version: "1.0.0",
                ExpectedSha256: new string('a', 64)),
            "engineer",
            CancellationToken.None);
        Assert.Equal("Candidate", registered.PromotionStatus);
        Assert.False(registered.IsActive);

        var promoted = await appService.PromoteOnnxModelAsync(registered.Id, "engineer", CancellationToken.None);
        Assert.NotNull(promoted);
        Assert.True(promoted!.IsActive);
        Assert.Equal("Active", promoted.PromotionStatus);

        var gcPreview = await appService.PreviewShapeModelGcAsync(CancellationToken.None);
        Assert.NotNull(gcPreview);

        using var client = baseFactory.CreateClient();
        var packagesResp = await client.GetAsync("/api/model-packages");
        Assert.Equal(HttpStatusCode.OK, packagesResp.StatusCode);

        var assets = await client.GetFromJsonAsync<List<JsonElement>>("/api/model-assets");
        Assert.NotNull(assets);
    }
}
