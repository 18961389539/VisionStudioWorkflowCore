using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionStudio.Api.Tests.Modules.Device;

public sealed class DeviceModuleIntegrationTests
{
    [Fact]
    public async Task DeviceModuleEndpoints_ExposeTemplatesAndEnforceVirtualBaselineDeleteGuard()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var templates = await client.GetFromJsonAsync<List<JsonElement>>("/api/device-address-templates");
        Assert.NotNull(templates);
        Assert.True(templates.Count >= 2);

        var deleteBaselineResp = await client.DeleteAsync("/api/devices/virtual-modbus-1");
        Assert.Equal(HttpStatusCode.Conflict, deleteBaselineResp.StatusCode);

        var lightsResp = await client.GetAsync("/api/lights");
        Assert.Equal(HttpStatusCode.OK, lightsResp.StatusCode);

        var provenanceResp = await client.GetAsync("/api/hardware-provenance");
        Assert.Equal(HttpStatusCode.OK, provenanceResp.StatusCode);
    }
}
