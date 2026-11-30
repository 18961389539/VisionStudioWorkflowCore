using Microsoft.Extensions.Configuration;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Tests;

public sealed class NotificationCredentialStoreTests
{
    [Fact]
    public async Task UpsertFindListDelete_RoundTripsWithoutLosingSecrets()
    {
        using var environment = new TempWebHostEnvironment();
        var path = Path.Combine(environment.ContentRootPath, "security", $"notify-{Guid.NewGuid():N}.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FileNotificationCredentialStore.PathConfigurationKey] = path })
            .Build();
        var store = new FileNotificationCredentialStore(environment, configuration);

        Assert.Null(await store.FindAsync("alarm"));

        var webhook = await store.UpsertAsync("alarm", "webhook", "http://plant.local/alarm?key=url-secret", null, null);
        Assert.Equal("webhook", webhook.Kind);
        Assert.Equal("http://plant.local/alarm?key=url-secret", webhook.Url);

        var found = await store.FindAsync("ALARM");
        Assert.NotNull(found);
        Assert.Equal("alarm", found.Name);

        var smtp = await store.UpsertAsync("mail", "smtp", null, "vision", "smtp-secret");
        Assert.Equal("smtp-secret", smtp.Secret);
        Assert.Equal("vision", smtp.User);

        var listed = await store.ListAsync();
        Assert.Equal(2, listed.Count);

        Assert.True(await store.DeleteAsync("alarm"));
        Assert.False(await store.DeleteAsync("alarm"));
        Assert.Null(await store.FindAsync("alarm"));
        Assert.NotNull(await store.FindAsync("mail"));
    }

    [Fact]
    public async Task RejectsInvalidNamesKindsAndIncompleteCredentials()
    {
        using var environment = new TempWebHostEnvironment();
        var path = Path.Combine(environment.ContentRootPath, "security", $"notify-{Guid.NewGuid():N}.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FileNotificationCredentialStore.PathConfigurationKey] = path })
            .Build();
        var store = new FileNotificationCredentialStore(environment, configuration);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertAsync("../escape", "webhook", "http://plant.local", null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertAsync("alarm", "ftp", "http://plant.local", null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertAsync("alarm", "webhook", "ftp://plant.local", null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpsertAsync("mail", "smtp", null, "vision", null));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{not json");
        var corrupt = await Assert.ThrowsAsync<InvalidOperationException>(() => store.FindAsync("alarm"));
        Assert.Contains("corrupt", corrupt.Message);
    }
}
