using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VisionStudio.Api.Modules.Station;

namespace VisionStudio.Api.Tests.Modules.Station;

public sealed class StationModuleIntegrationTests
{
    [Fact]
    public async Task StationModuleEndpoints_ListAndTriggerHandshakeCycle()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var listResp = await client.GetAsync("/api/station-handshake");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);

        var triggerResp = await client.PostAsJsonAsync(
            "/api/station-handshake/station-module-test/trigger",
            new StationHandshakeTriggerRequest(
                CycleId: "cycle-module-1",
                RecipeVersion: "v1",
                CameraSerialNumber: "cam-sn-1"));
        Assert.Equal(HttpStatusCode.OK, triggerResp.StatusCode);

        var decision = await triggerResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(decision.GetProperty("accepted").GetBoolean());

        var snapshotResp = await client.GetAsync("/api/station-handshake/station-module-test");
        Assert.Equal(HttpStatusCode.OK, snapshotResp.StatusCode);
    }
}
