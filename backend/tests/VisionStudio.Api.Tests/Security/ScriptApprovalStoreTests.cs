using Microsoft.Extensions.Configuration;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Tests;

public sealed class ScriptApprovalStoreTests
{
    [Fact]
    public async Task ApproveFindRevoke_KeepsAuditRecord()
    {
        using var environment = new TempWebHostEnvironment();
        var path = Path.Combine(environment.ContentRootPath, "security", $"approvals-{Guid.NewGuid():N}.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FileScriptApprovalStore.PathConfigurationKey] = path })
            .Build();
        var store = new FileScriptApprovalStore(environment, configuration);
        var hash = new string('A', 64);

        Assert.Null(await store.FindAsync(hash));
        var approved = await store.ApproveAsync(hash, "engineer@plant", "Engineer", "validated on sample batch");
        Assert.False(approved.Revoked);
        Assert.Equal(hash, approved.SourceSha256);
        Assert.Equal("engineer@plant", approved.ApprovedBy);

        var found = await store.FindAsync(hash.ToLowerInvariant());
        Assert.NotNull(found);
        Assert.Equal("Engineer", found.Role);

        var revoked = await store.RevokeAsync(hash, "admin@plant", "source retired");
        Assert.NotNull(revoked);
        Assert.True(revoked.Revoked);
        Assert.Equal("admin@plant", revoked.RevokedBy);
        Assert.NotNull(revoked.RevokedAt);

        var reread = await store.FindAsync(hash);
        Assert.True(reread!.Revoked);
        Assert.Equal("source retired", reread.Note);
    }

    [Fact]
    public async Task RejectsInvalidHashesAndCorruptFiles()
    {
        using var environment = new TempWebHostEnvironment();
        var path = Path.Combine(environment.ContentRootPath, "security", $"approvals-{Guid.NewGuid():N}.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FileScriptApprovalStore.PathConfigurationKey] = path })
            .Build();
        var store = new FileScriptApprovalStore(environment, configuration);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApproveAsync("not-a-hash", "approver", null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ApproveAsync(new string('A', 64), "", null, null));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{not json");
        var corrupt = await Assert.ThrowsAsync<InvalidOperationException>(() => store.FindAsync(new string('B', 64)));
        Assert.Contains("corrupt", corrupt.Message);
    }
}
