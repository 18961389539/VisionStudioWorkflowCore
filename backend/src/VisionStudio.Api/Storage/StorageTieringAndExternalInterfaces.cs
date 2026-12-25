using Microsoft.Extensions.Options;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api;

public enum StorageTier
{
    Hot = 0,
    Warm = 1,
    Cold = 2
}

public sealed class StorageTieringOptions
{
    public bool Enabled { get; set; } = true;
    public string? WarmRootPath { get; set; }
    public string? ColdRootPath { get; set; }
    public int HotToWarmOkHours { get; set; } = 24;
    public int HotToWarmIntermediateHours { get; set; } = 12;
    public int PreserveNgAndErrorInHotDays { get; set; } = 7;
    public int WarmToColdDays { get; set; } = 30;
}

public sealed class ExternalStorageOptions
{
    public bool ObjectStoreEnabled { get; set; } = false;
    public string ObjectStoreProvider { get; set; } = "LocalFilesystem";
    public string? ObjectStoreEndpoint { get; set; }
    public string? ObjectStoreBucket { get; set; }
    public bool ExternalTraceSinkEnabled { get; set; } = false;
    public string ExternalTraceSinkProvider { get; set; } = "NoOp";
    public string? ExternalTraceConnectionString { get; set; }
}

/// <summary>
/// Abstraction for tiered artifact storage (Hot/Warm/Cold) and optional external object storage.
/// </summary>
public interface IArtifactObjectStore
{
    string ProviderName { get; }
    Task PutAsync(string relativeKey, StorageTier tier, Stream content, CancellationToken ct = default);
    Task<Stream?> OpenReadAsync(string relativeKey, StorageTier tier, CancellationToken ct = default);
    Task<bool> ExistsAsync(string relativeKey, StorageTier tier, CancellationToken ct = default);
    string? TryResolveLocalPath(string relativeKey, StorageTier tier);
    Task<bool> MoveTierAsync(string relativeKey, StorageTier fromTier, StorageTier toTier, CancellationToken ct = default);
    Task<bool> DeleteAsync(string relativeKey, StorageTier tier, CancellationToken ct = default);
}

/// <summary>
/// Abstraction for optional external trace database or archive sink.
/// </summary>
public interface IExternalTraceSink
{
    string ProviderName { get; }
    bool IsEnabled { get; }
    Task PublishTraceAsync(RunTraceRecord record, CancellationToken ct = default);
    Task PublishArchiveAsync(string archiveId, string archivePath, int traceCount, CancellationToken ct = default);
    Task<bool> ProbeHealthAsync(CancellationToken ct = default);
}

public sealed class LocalFilesystemArtifactObjectStore : IArtifactObjectStore
{
    private readonly string _hotRoot;
    private readonly string _warmRoot;
    private readonly string _coldRoot;

    public LocalFilesystemArtifactObjectStore(
        SqliteMetadataDatabase database,
        IOptionsMonitor<StorageTieringOptions> tieringOptions)
    {
        var dataRoot = database.DataRoot;
        var opts = tieringOptions.CurrentValue;
        _hotRoot = Path.GetFullPath(Path.Combine(dataRoot, "artifacts"));
        _warmRoot = string.IsNullOrWhiteSpace(opts.WarmRootPath)
            ? Path.GetFullPath(Path.Combine(dataRoot, "artifacts-warm"))
            : Path.GetFullPath(opts.WarmRootPath);
        _coldRoot = string.IsNullOrWhiteSpace(opts.ColdRootPath)
            ? Path.GetFullPath(Path.Combine(dataRoot, "artifacts-cold"))
            : Path.GetFullPath(opts.ColdRootPath);
        Directory.CreateDirectory(_hotRoot);
        Directory.CreateDirectory(_warmRoot);
        Directory.CreateDirectory(_coldRoot);
    }

    public string ProviderName => "LocalFilesystem";

    public string GetTierRoot(StorageTier tier) => tier switch
    {
        StorageTier.Hot => _hotRoot,
        StorageTier.Warm => _warmRoot,
        StorageTier.Cold => _coldRoot,
        _ => _hotRoot
    };

    public string? TryResolveLocalPath(string relativeKey, StorageTier tier)
    {
        var path = ResolveSafePath(GetTierRoot(tier), relativeKey);
        if (File.Exists(path)) return path;
        if (Directory.Exists(path)) return path;
        return null;
    }

    public async Task PutAsync(string relativeKey, StorageTier tier, Stream content, CancellationToken ct = default)
    {
        var destination = ResolveSafePath(GetTierRoot(tier), relativeKey);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = destination + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = File.Create(temp))
                await content.CopyToAsync(fs, ct);
            File.Move(temp, destination, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* ignore temp cleanup failure */ }
        }
    }

    public Task<Stream?> OpenReadAsync(string relativeKey, StorageTier tier, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = ResolveSafePath(GetTierRoot(tier), relativeKey);
        if (!File.Exists(path)) return Task.FromResult<Stream?>(null);
        Stream stream = File.OpenRead(path);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<bool> ExistsAsync(string relativeKey, StorageTier tier, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = ResolveSafePath(GetTierRoot(tier), relativeKey);
        return Task.FromResult(File.Exists(path) || Directory.Exists(path));
    }

    public Task<bool> MoveTierAsync(string relativeKey, StorageTier fromTier, StorageTier toTier, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (fromTier == toTier) return Task.FromResult(false);
        var source = ResolveSafePath(GetTierRoot(fromTier), relativeKey);
        var destination = ResolveSafePath(GetTierRoot(toTier), relativeKey);

        if (File.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(source, destination, true);
            RemoveEmptyParents(Path.GetDirectoryName(source), GetTierRoot(fromTier));
            return Task.FromResult(true);
        }
        if (Directory.Exists(source))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (Directory.Exists(destination)) Directory.Delete(destination, true);
            CopyDirectory(source, destination);
            Directory.Delete(source, true);
            RemoveEmptyParents(Path.GetDirectoryName(source), GetTierRoot(fromTier));
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task<bool> DeleteAsync(string relativeKey, StorageTier tier, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = ResolveSafePath(GetTierRoot(tier), relativeKey);
        if (File.Exists(path))
        {
            File.Delete(path);
            RemoveEmptyParents(Path.GetDirectoryName(path), GetTierRoot(tier));
            return Task.FromResult(true);
        }
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
            RemoveEmptyParents(Path.GetDirectoryName(path), GetTierRoot(tier));
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    private static string ResolveSafePath(string root, string relativeKey)
    {
        var normalized = relativeKey.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, normalized));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison))
            throw new ApiValidationException($"Artifact key '{relativeKey}' escapes storage root.");
        return candidate;
    }

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        foreach (var dir in Directory.GetDirectories(sourceDir))
            CopyDirectory(dir, Path.Combine(destDir, Path.GetFileName(dir)));
    }

    private static void RemoveEmptyParents(string? dir, string stopRoot)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopRoot));
        while (!string.IsNullOrWhiteSpace(dir))
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            if (full.Equals(root, comparison)) break;
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, comparison)) break;
            if (!Directory.Exists(full) || Directory.EnumerateFileSystemEntries(full).Any()) break;
            try { Directory.Delete(full); } catch { break; }
            dir = Path.GetDirectoryName(full);
        }
    }
}

public sealed class NoOpExternalTraceSink(IOptionsMonitor<ExternalStorageOptions> options) : IExternalTraceSink
{
    public string ProviderName => options.CurrentValue.ExternalTraceSinkProvider;
    public bool IsEnabled => options.CurrentValue.ExternalTraceSinkEnabled;
    public Task PublishTraceAsync(RunTraceRecord record, CancellationToken ct = default) => Task.CompletedTask;
    public Task PublishArchiveAsync(string archiveId, string archivePath, int traceCount, CancellationToken ct = default) => Task.CompletedTask;
    public Task<bool> ProbeHealthAsync(CancellationToken ct = default) => Task.FromResult(true);
}
