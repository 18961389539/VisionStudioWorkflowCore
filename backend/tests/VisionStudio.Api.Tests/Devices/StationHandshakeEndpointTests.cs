using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using VisionStudio.Engine.Device;

namespace VisionStudio.Api.Tests;

public sealed class StationHandshakeEndpointTests : IClassFixture<VisionStudioApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly HttpClient _client;
    public StationHandshakeEndpointTests(VisionStudioApiFactory factory) => _client = factory.CreateClient();

    private static async Task<VisionStationHandshakeDecision> Decision(HttpResponseMessage response)
        => (await response.Content.ReadFromJsonAsync<VisionStationHandshakeDecision>(Json))!;

    [Fact]
    public async Task HandshakeEndpoints_MapUnifiedCycleProtocol_AndExposeExplicitStatusCodes()
    {
        var station = "HS" + Guid.NewGuid().ToString("N")[..8];
        var trigger = await _client.PostAsJsonAsync($"/api/station-handshake/{station}/trigger",
            new { cycleId = "C-API-1", recipeVersion = "R1", cameraSerialNumber = "CAM-1", expectedFrameId = 10, partId = "P1" });
        trigger.EnsureSuccessStatusCode();
        var accepted = await Decision(trigger);
        Assert.True(accepted.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.AcceptedTrigger, accepted.StatusCode);
        Assert.True(accepted.View!.Busy && accepted.View.Ack);

        var duplicateResponse = await _client.PostAsJsonAsync($"/api/station-handshake/{station}/trigger",
            new { cycleId = "C-API-1", recipeVersion = "R1", cameraSerialNumber = "CAM-1", expectedFrameId = 10 });
        var duplicate = await Decision(duplicateResponse);
        Assert.False(duplicate.Accepted);
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, duplicate.StatusCode);

        var connect = await _client.PostAsJsonAsync($"/api/station-handshake/{station}/frame-acquired", new { cycleId = "C-API-1", frameId = 10 });
        Assert.Equal(StationHandshakeStatusCodes.FrameAccepted, (await Decision(connect)).StatusCode);
        var done = await _client.PostAsJsonAsync($"/api/station-handshake/{station}/complete",
            new { cycleId = "C-API-1", result = new VisionStationResult("RES-API-1", "OK") });
        Assert.Equal(StationHandshakeStatusCodes.ResultReady, (await Decision(done)).StatusCode);
        var publish = await _client.PostAsJsonAsync($"/api/station-handshake/{station}/publish", new { cycleId = "C-API-1" });
        Assert.Equal(StationHandshakeStatusCodes.AwaitingResultAck, (await Decision(publish)).StatusCode);
        var read = await _client.PostAsJsonAsync($"/api/station-handshake/{station}/read-result", new { cycleId = "C-API-1" });
        var readDecision = await Decision(read);
        Assert.Equal(StationHandshakeStatusCodes.ResultForCycle, readDecision.StatusCode);
        Assert.Equal("RES-API-1", readDecision.Result!.ResultId);

        var ack = await _client.PostAsJsonAsync($"/api/station-handshake/{station}/ack", new { cycleId = "C-API-1", resultId = "RES-API-1" });
        Assert.Equal(StationHandshakeStatusCodes.Acknowledged, (await Decision(ack)).StatusCode);

        var status = await _client.GetFromJsonAsync<VisionStationHandshakeView>($"/api/station-handshake/{station}", Json);
        Assert.NotNull(status);
        Assert.Equal(VisionStationHandshakeState.Ready, status!.State);
        Assert.True(status.Ready);
        var stale = await _client.PostAsJsonAsync($"/api/station-handshake/{station}/trigger",
            new { cycleId = "C-API-1", recipeVersion = "R1", cameraSerialNumber = "CAM-1" });
        Assert.Equal(StationHandshakeStatusCodes.DuplicateCycle, (await Decision(stale)).StatusCode);
    }
}
