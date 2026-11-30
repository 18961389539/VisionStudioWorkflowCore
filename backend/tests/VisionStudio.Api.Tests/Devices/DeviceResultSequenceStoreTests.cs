using Microsoft.Extensions.Configuration;
using VisionStudio.Api;

namespace VisionStudio.Api.Tests;

public sealed class DeviceResultSequenceStoreTests
{
    [Fact]
    public async Task AllocatesMonotonicPersistentSequencesAndReusesResultId()
    {
        using var environment = new TempWebHostEnvironment();
        var path = Path.Combine(environment.ContentRootPath, "runtime", $"sequences-{Guid.NewGuid():N}.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FileDeviceResultSequenceStore.PathConfigurationKey] = path })
            .Build();

        var store = new FileDeviceResultSequenceStore(environment, configuration);
        var first = await store.AllocateAsync("plc|resultSeq", "part-1", null);
        Assert.Equal(1, first.Sequence);
        Assert.False(first.Reused);

        var retried = await store.AllocateAsync("plc|resultSeq", "part-1", null);
        Assert.Equal(1, retried.Sequence);
        Assert.True(retried.Reused);

        var second = await store.AllocateAsync("plc|resultSeq", "part-2", null);
        Assert.Equal(2, second.Sequence);

        // A new store instance must continue after the persisted maximum, not restart at 1.
        var reopened = new FileDeviceResultSequenceStore(environment, configuration);
        var third = await reopened.AllocateAsync("plc|resultSeq", "part-3", null);
        Assert.Equal(3, third.Sequence);
        Assert.Equal(1, (await reopened.AllocateAsync("plc|resultSeq", "part-1", null)).Sequence);

        // Explicit upstream sequences are recorded and returned as-is.
        var explicitSequence = await reopened.AllocateAsync("plc|resultSeq", "part-4", 42);
        Assert.Equal(42, explicitSequence.Sequence);
        Assert.Equal(43, (await reopened.AllocateAsync("plc|resultSeq", "part-5", null)).Sequence);
    }

    [Fact]
    public async Task RejectsConflictingIdempotencyReuseAndCorruptFiles()
    {
        using var environment = new TempWebHostEnvironment();
        var path = Path.Combine(environment.ContentRootPath, "runtime", $"sequences-{Guid.NewGuid():N}.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FileDeviceResultSequenceStore.PathConfigurationKey] = path })
            .Build();
        var store = new FileDeviceResultSequenceStore(environment, configuration);
        await store.AllocateAsync("plc|resultSeq", "part-1", 7);

        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AllocateAsync("plc|resultSeq", "part-1", 8));
        Assert.Contains("idempotency conflict", conflict.Message);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AllocateAsync("", null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AllocateAsync("plc|resultSeq", new string('k', 257), null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AllocateAsync("plc|resultSeq", null, -1));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{not json");
        var corrupt = await Assert.ThrowsAsync<InvalidOperationException>(() => store.AllocateAsync("plc|resultSeq", "part-2", null));
        Assert.Contains("corrupt", corrupt.Message);
    }
}
