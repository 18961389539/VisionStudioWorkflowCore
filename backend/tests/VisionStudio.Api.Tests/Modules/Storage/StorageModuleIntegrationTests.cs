using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace VisionStudio.Api.Tests.Modules.Storage;

public sealed class StorageModuleIntegrationTests
{
    [Fact]
    public async Task StorageStatusCapacityAndMediaStatus_RespondOk()
    {
        using var factory = new VisionStudioApiFactory();
        using var client = factory.CreateClient();

        var storageStatus = await client.GetAsync("/api/storage/status");
        Assert.Equal(HttpStatusCode.OK, storageStatus.StatusCode);

        var capacity = await client.GetAsync("/api/storage/capacity");
        Assert.Equal(HttpStatusCode.OK, capacity.StatusCode);

        var mediaStatus = await client.GetFromJsonAsync<JsonElement>("/api/media/status");
        Assert.True(mediaStatus.ValueKind == JsonValueKind.Object);
    }
}
