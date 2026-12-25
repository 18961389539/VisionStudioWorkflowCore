using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionStudio.Api.Tests.Modules.Camera;

public sealed class CameraModuleIntegrationTests
{
    [Fact]
    public async Task CameraModuleEndpoints_ValidateRegistrationsAndExposeBoundaries()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var invalidVendorResp = await client.PostAsJsonAsync("/api/cameras/vendor", new
        {
            driver = "",
            id = ""
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidVendorResp.StatusCode);

        var invalidFileResp = await client.PostAsJsonAsync("/api/cameras/file", new
        {
            id = "file-cam-invalid",
            source = ""
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidFileResp.StatusCode);

        var cameras = await client.GetFromJsonAsync<List<JsonElement>>("/api/cameras");
        Assert.NotNull(cameras);

        var adaptersResp = await client.GetAsync("/api/cameras/adapters");
        Assert.Equal(HttpStatusCode.OK, adaptersResp.StatusCode);

        var opticalResp = await client.GetAsync("/api/optical-tuning/sessions");
        Assert.Equal(HttpStatusCode.OK, opticalResp.StatusCode);
    }
}
