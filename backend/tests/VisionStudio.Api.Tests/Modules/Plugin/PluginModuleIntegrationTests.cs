using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Modules.Plugin;

namespace VisionStudio.Api.Tests.Modules.Plugin;

public sealed class PluginModuleIntegrationTests
{
    [Fact]
    public void PluginValidator_ValidatesPackageCertificateAndProductionLock()
    {
        var validator = new PluginValidator();

        Assert.Throws<ApiValidationException>(() => validator.ValidatePackageFile("bad.txt", 100));
        Assert.Throws<ApiValidationException>(() => validator.ValidatePackageFile("plugin.vspkg", 0));
        validator.ValidatePackageFile("plugin.vspkg", 1024);

        Assert.Throws<ApiValidationException>(() => validator.ValidateCertificateFile(0));
        Assert.Throws<ApiValidationException>(() => validator.ValidateCertificateFile(2 * 1024 * 1024));
        validator.ValidateCertificateFile(512);

        Assert.Throws<ApiConflictException>(() =>
            validator.EnsureProductionUnlocked(true, "Production locked"));
        validator.EnsureProductionUnlocked(false, "Production locked");
    }

    [Fact]
    public async Task PluginModule_RegistersServicesAndQueriesPluginRuntime()
    {
        using var baseFactory = new VisionStudioApiFactory();
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                PluginModule.ConfigureServices(
                    services,
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
                    null!,
                    AppContext.BaseDirectory)));

        using var scope = factory.Services.CreateScope();
        Assert.Equal("Plugin", PluginModule.ModuleName);
        Assert.NotNull(scope.ServiceProvider.GetService<PluginValidator>());
        var appService = scope.ServiceProvider.GetRequiredService<PluginApplicationService>();

        Assert.NotNull(appService.ListPlugins());
        Assert.NotNull(appService.GetSdkInfo());
        Assert.NotNull(appService.ListPackages());
        Assert.NotNull(appService.ListTrustedPublishers());
        Assert.NotNull(appService.ListAllowlist());
        Assert.NotNull(appService.ListPluginWorkers());
        Assert.NotNull(appService.GetScriptWorkerStatus());

        using var client = baseFactory.CreateClient();
        var pluginsResp = await client.GetAsync("/api/plugins");
        Assert.Equal(HttpStatusCode.OK, pluginsResp.StatusCode);

        var workers = await client.GetFromJsonAsync<List<JsonElement>>("/api/plugin-workers");
        Assert.NotNull(workers);

        var scriptWorkerResp = await client.GetAsync("/api/script-workers");
        Assert.Equal(HttpStatusCode.OK, scriptWorkerResp.StatusCode);
    }
}
