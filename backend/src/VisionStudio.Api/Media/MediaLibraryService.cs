using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Media;

public sealed record MediaLibraryStatus(
    string Root,
    int CollectionCount,
    int ItemCount,
    int NgItemCount,
    long TotalBytes,
    long MaxImportBytes,
    long MaxLibraryBytes,
    IReadOnlyList<string> AllowedExtensions);

public sealed record MediaCollectionDescriptor(
    string Name,
    string Source,
    int ItemCount,
    int NgItemCount,
    long TotalBytes,
    DateTimeOffset? LastModifiedAt);

public sealed record MediaItemDescriptor(
    string RelativePath,
    string Source,
    string Collection,
    string Label,
    string Name,
    string Extension,
    long Bytes,
    DateTimeOffset ModifiedAt,
    int? Width = null,
    int? Height = null,
    int? Channels = null,
    int? BitDepth = null,
    string? Sha256 = null,
    string? OriginPath = null,
    string? SourceKind = null,
    DateTimeOffset? ImportedAt = null,
    string? ImportedBy = null,
    string? DuplicateOf = null);

/// <summary>媒体项分页结果；Total 是 skip/take 之前的过滤后条数。</summary>
public sealed record MediaItemPage(IReadOnlyList<MediaItemDescriptor> Items, int Total);

public sealed record ResolvedMediaSource(string Source, string RelativePath, string PhysicalPath, bool IsDirectory);

public sealed record MediaLinkedSourceDescriptor(
    string Name,
    string Path,
    int ItemCount,
    long TotalBytes,
    DateTimeOffset LastModifiedAt,
    DateTimeOffset? AuthorizedAt = null,
    string? AuthorizedBy = null);

public sealed record MediaSourceDescriptor(
    string Name,
    string Source,
    bool IsDirectory,
    int ItemCount,
    string Kind);

public sealed record MediaBulkRequest(
    string Action,
    string[] Paths,
    string? TargetCollection = null,
    string? TargetLabel = null,
    string? TargetName = null);

public sealed record MediaBulkFailure(string Path, string Error);
public sealed record MediaBulkResult(int Succeeded, IReadOnlyList<MediaItemDescriptor> Items, IReadOnlyList<MediaBulkFailure> Failures);
public sealed record MediaManifestEntry(string Path, string Sha256, long Bytes);
public sealed record MediaManifest(
    int Version,
    string Collection,
    DateTimeOffset CreatedAt,
    IReadOnlyList<MediaManifestEntry> Files);
public sealed record MediaManifestIssue(string Path, string Kind, string? ExpectedSha256 = null, string? ActualSha256 = null);
public sealed record MediaManifestVerification(
    bool Valid,
    int Checked,
    IReadOnlyList<MediaManifestIssue> Issues);
public sealed record MediaIntegrityIssue(string Path, string Kind, string? Detail = null);
public sealed record MediaIntegrityReport(
    DateTimeOffset ScannedAt,
    int FileCount,
    int IndexedCount,
    int DuplicateGroups,
    IReadOnlyList<MediaIntegrityIssue> Issues);
public sealed record MediaMaintenanceResult(int RemovedIndexRows, int RemovedThumbnails, MediaIntegrityReport Report);

/// <summary>
/// Owns the only user-facing filesystem namespace for offline vision images.
/// Browser/API callers receive media:// logical references and never server absolute paths.
/// </summary>
public sealed partial class MediaLibraryService
{
    private static readonly string[] SupportedExtensions = [".bmp", ".png", ".jpg", ".jpeg", ".tif", ".tiff"];
    private static readonly HashSet<string> Supported = new(SupportedExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> Labels = new(new[] { "Unlabeled", "OK", "NG", "Review" }, StringComparer.OrdinalIgnoreCase);

    private readonly string _root;
    private readonly string _thumbnailRoot;
    private readonly string _linkedSourcesPath;
    private readonly IReplayInputResolver? _replayInputResolver;
    private readonly MediaLibraryIndex? _index;
    private readonly SemaphoreSlim _mutationGate = new(1, 1);
    private readonly long _criticalFreeBytes;
    private readonly StringComparison _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public MediaLibraryService(
        IWebHostEnvironment environment,
        IConfiguration configuration,
        IReplayInputResolver? replayInputResolver = null,
        SqliteMetadataDatabase? database = null)
    {
        var configured = configuration.GetValue<string>("MediaLibrary:RootPath");
        // R05：相对配置路径也必须相对**数据根**解析（而非打包目录）；否则发布后媒体库会落在包内，
        // 与备份的 system/media 段（数据根/media）不一致 —— 备份清单与还原目标就此错位。
        _root = VisionStudioDataRoot.ResolveMediaRoot(environment.ContentRootPath, configured, configuration);
        Directory.CreateDirectory(_root);
        _thumbnailRoot = Path.Combine(Path.GetDirectoryName(_root)!, "media-thumbnails");
        Directory.CreateDirectory(_thumbnailRoot);
        EnsureNoReparsePoint(_thumbnailRoot);
        EnsureNoReparsePoint(_root);
        _linkedSourcesPath = Path.Combine(_root, ".linked-sources.json");
        _replayInputResolver = replayInputResolver;
        _index = database is null ? null : new MediaLibraryIndex(database);
        MaxImportBytes = Math.Max(1_048_576, configuration.GetValue<long?>("MediaLibrary:MaxImportBytes") ?? 104_857_600);
        MaxLibraryBytes = Math.Max(MaxImportBytes, configuration.GetValue<long?>("MediaLibrary:MaxLibraryBytes") ?? 20L * 1024 * 1024 * 1024);
        MaxBatchBytes = Math.Max(MaxImportBytes, configuration.GetValue<long?>("MediaLibrary:MaxBatchBytes") ?? 512L * 1024 * 1024);
        MaxBatchFiles = Math.Clamp(configuration.GetValue<int?>("MediaLibrary:MaxBatchFiles") ?? 200, 1, 1000);
        _criticalFreeBytes = Math.Max(0, configuration.GetValue<long?>("Storage:CriticalFreeBytes") ?? 512L * 1024 * 1024);
    }

    public long MaxImportBytes { get; }
    public long MaxLibraryBytes { get; }
    public long MaxBatchBytes { get; }
    public int MaxBatchFiles { get; }
    public IReadOnlyList<string> AllowedExtensions => SupportedExtensions;

    public void EnsureIncomingRequestCapacity(long contentLength)
    {
        if (contentLength <= 0) return;
        if (contentLength > MaxBatchBytes + 1024 * 1024)
            throw new ApiValidationException($"Media request exceeds configured MaxBatchBytes ({MaxBatchBytes}) plus multipart overhead.");
        EnsureImportCapacity(contentLength);
    }

    public MediaLibraryStatus Status()
    {
        var limits = new MediaLibraryStatus(
            "media://",
            0,
            0,
            0,
            0,
            MaxImportBytes,
            MaxLibraryBytes,
            SupportedExtensions);
        if (_index is null)
        {
            var items = EnumerateItems(null, null).ToArray();
            return limits with
            {
                CollectionCount = ListCollections().Count,
                ItemCount = items.Length,
                NgItemCount = items.Count(x => x.Label.Equals("NG", StringComparison.OrdinalIgnoreCase)),
                TotalBytes = items.Sum(x => x.Bytes)
            };
        }
        EnsureIndex();
        var status = _index.Status(limits);
        return status with
        {
            CollectionCount = Directory.EnumerateDirectories(_root, "*", SearchOption.TopDirectoryOnly)
                .Count(path => !IsReparsePoint(path))
        };
    }

    public IReadOnlyList<MediaCollectionDescriptor> ListCollections()
    {
        if (_index is not null)
        {
            EnsureIndex();
            var indexed = _index.Collections().ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateDirectories(_root, "*", SearchOption.TopDirectoryOnly)
                .Where(path => !IsReparsePoint(path)))
            {
                var name = Path.GetFileName(path);
                if (!indexed.ContainsKey(name))
                    indexed[name] = new MediaCollectionDescriptor(name, ToMediaUri(name), 0, 0, 0, null);
            }
            return indexed.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        Directory.CreateDirectory(_root);
        EnsureNoReparsePoint(_root);
        return Directory.EnumerateDirectories(_root, "*", SearchOption.TopDirectoryOnly)
            .Where(path => !IsReparsePoint(path))
            .Select(path =>
            {
                var name = Path.GetFileName(path);
                var items = EnumerateItems(name, null).ToArray();
                return new MediaCollectionDescriptor(
                    name,
                    ToMediaUri(name),
                    items.Length,
                    items.Count(x => x.Label.Equals("NG", StringComparison.OrdinalIgnoreCase)),
                    items.Sum(x => x.Bytes),
                    items.Length == 0 ? null : items.Max(x => x.ModifiedAt));
            })
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public MediaItemPage ListItems(
        string? collection,
        string? label,
        int skip = 0,
        int take = 200,
        string? search = null,
        int? minWidth = null,
        int? maxWidth = null,
        DateTimeOffset? modifiedAfter = null,
        DateTimeOffset? modifiedBefore = null)
    {
        if (_index is not null)
        {
            EnsureIndex();
            return _index.Query(new MediaItemQuery(
                collection,
                string.IsNullOrWhiteSpace(label) ? null : NormalizeLabel(label),
                search,
                minWidth,
                maxWidth,
                modifiedAfter,
                modifiedBefore,
                skip,
                take));
        }
        var filtered = EnumerateItems(collection, label)
            .Where(item => string.IsNullOrWhiteSpace(search)
                || item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.RelativePath.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Where(item => minWidth is null || item.Width >= minWidth)
            .Where(item => maxWidth is null || item.Width <= maxWidth)
            .Where(item => modifiedAfter is null || item.ModifiedAt >= modifiedAfter)
            .Where(item => modifiedBefore is null || item.ModifiedAt <= modifiedBefore)
            .OrderByDescending(x => x.ModifiedAt)
            .ThenBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var effectiveSkip = Math.Max(0, skip);
        var effectiveTake = Math.Clamp(take, 1, 1000);
        return new MediaItemPage(filtered.Skip(effectiveSkip).Take(effectiveTake).ToArray(), filtered.Length);
    }

    public async Task<MediaCollectionDescriptor> CreateCollectionAsync(string name, CancellationToken ct = default)
    {
        await _mutationGate.WaitAsync(ct);
        try
        {
            var safe = NormalizeSegment(name, "collection");
            var path = ResolveRelativePath(safe, allowMissingLeaf: true);
            Directory.CreateDirectory(path);
            EnsureNoReparseTraversal(path);
            return ListCollections().Single(x => x.Name.Equals(safe, StringComparison.OrdinalIgnoreCase));
        }
        finally { _mutationGate.Release(); }
    }

    public async Task<MediaItemDescriptor> ImportAsync(
        string collection,
        string? label,
        string relativeName,
        Stream input,
        long length,
        CancellationToken ct,
        bool idempotentRelativePath = false,
        string? importedBy = null)
    {
        if (length <= 0) throw new ApiValidationException("Uploaded image is empty.");
        if (length > MaxImportBytes) throw new ApiValidationException($"Image exceeds MediaLibrary MaxImportBytes ({MaxImportBytes} bytes).");

        await _mutationGate.WaitAsync(ct);
        try
        {
        EnsureImportCapacity(length);
        var safeCollection = NormalizeSegment(collection, "collection");
        var safeLabel = NormalizeLabel(label);
        var safeRelativeName = NormalizeRelative(relativeName);
        var fileName = Path.GetFileName(safeRelativeName.Replace('/', Path.DirectorySeparatorChar));
        if (!Supported.Contains(Path.GetExtension(fileName)))
            throw new ApiValidationException($"Unsupported media extension '{Path.GetExtension(fileName)}'. Allowed: {string.Join(", ", SupportedExtensions)}.");

        var relativeDirectory = Path.GetDirectoryName(safeRelativeName.Replace('/', Path.DirectorySeparatorChar));
        var folderRelative = string.IsNullOrWhiteSpace(relativeDirectory)
            ? $"{safeCollection}/{safeLabel}"
            : $"{safeCollection}/{safeLabel}/{relativeDirectory.Replace(Path.DirectorySeparatorChar, '/')}";
        var folder = ResolveRelativePath(folderRelative, allowMissingLeaf: true);
        Directory.CreateDirectory(folder);
        EnsureNoReparseTraversal(folder);

        var destination = idempotentRelativePath ? Path.Combine(folder, fileName) : UniqueDestination(folder, fileName);
        var temp = destination + ".upload-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await input.CopyToAsync(output, 64 * 1024, ct);
                await output.FlushAsync(ct);
                if (output.Length > MaxImportBytes)
                    throw new ApiValidationException($"Uploaded image exceeds MediaLibrary MaxImportBytes ({MaxImportBytes} bytes).");
            }
            ValidateImageSignature(temp, Path.GetExtension(fileName));
            ValidateImageDecodable(temp, fileName);
            if (idempotentRelativePath && File.Exists(destination) && await FilesEqualAsync(temp, destination, ct))
            {
                File.Delete(temp);
                var existing = Describe(destination);
                _index?.Upsert(existing);
                return existing;
            }
            if (File.Exists(destination)) destination = UniqueDestination(folder, fileName);
            File.Move(temp, destination);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 上传临时文件清理失败：保留原异常，不覆盖导入错误 */ }
            throw;
        }

        var hash = await FileSha256Async(destination, ct);
        EnsureIndex();
        var duplicate = _index?.FindDuplicate(hash, NormalizeRelative(Path.GetRelativePath(_root, destination).Replace('\\', '/')));
        var imported = Describe(destination) with
        {
        Sha256 = hash,
        OriginPath = safeRelativeName,
        SourceKind = "upload",
        ImportedAt = DateTimeOffset.UtcNow,
        ImportedBy = importedBy,
        DuplicateOf = duplicate
        };
        _index?.Upsert(imported);
        return imported;
        }
        finally { _mutationGate.Release(); }
    }

    public async Task DeleteItemAsync(string relativePath, CancellationToken ct = default)
    {
        await _mutationGate.WaitAsync(ct);
        try
        {
            var full = ResolveRelativePath(relativePath, allowMissingLeaf: false);
            if (!File.Exists(full)) throw new ApiNotFoundException($"Media item '{relativePath}' does not exist.");
            if (!Supported.Contains(Path.GetExtension(full))) throw new ApiValidationException("Only supported image files can be removed through the media API.");
            File.Delete(full);
            _index?.Remove(NormalizeRelative(relativePath));
            RemoveEmptyParents(Path.GetDirectoryName(full));
        }
        finally { _mutationGate.Release(); }
    }

    public ResolvedMediaSource ResolveSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new ApiValidationException("Media source is required.");
        var relative = NormalizeSource(source);
        var full = ResolveRelativePath(relative, allowMissingLeaf: false);
        var isDirectory = Directory.Exists(full);
        if (!isDirectory && !File.Exists(full)) throw new ApiNotFoundException($"Media source '{ToMediaUri(relative)}' does not exist.");
        if (!isDirectory && !Supported.Contains(Path.GetExtension(full))) throw new ApiValidationException("Media source is not a supported image.");
        if (isDirectory && !EnumerateSupportedFiles(full).Any()) throw new ApiValidationException($"Media source '{ToMediaUri(relative)}' contains no supported images.");
        return new ResolvedMediaSource(ToMediaUri(relative), relative, full, isDirectory);
    }

    public string ResolveItemPath(string relativePath)
    {
        var full = ResolveRelativePath(relativePath, allowMissingLeaf: false);
        if (!File.Exists(full) || !Supported.Contains(Path.GetExtension(full)))
            throw new ApiNotFoundException($"Media item '{relativePath}' does not exist.");
        return full;
    }

    public async Task<MediaManifest> CreateManifestAsync(string collection, CancellationToken ct = default)
    {
        var safeCollection = NormalizeSegment(collection, "collection");
        var entries = new List<MediaManifestEntry>();
        foreach (var item in EnumerateItems(safeCollection, null).OrderBy(x => x.RelativePath, NaturalPathComparer.Instance))
        {
            ct.ThrowIfCancellationRequested();
            var sha256 = await FileSha256Async(ResolveItemPath(item.RelativePath), ct);
            var enriched = item with
            {
                Sha256 = sha256,
                SourceKind = item.SourceKind ?? "upload"
            };
            _index?.Upsert(enriched);
            entries.Add(new MediaManifestEntry(item.RelativePath, sha256, item.Bytes));
        }
        return new MediaManifest(1, safeCollection, DateTimeOffset.UtcNow, entries);
    }

    public async Task<MediaManifestVerification> VerifyManifestAsync(
        string collection,
        MediaManifest manifest,
        CancellationToken ct = default)
    {
        var safeCollection = NormalizeSegment(collection, "collection");
        var issues = new List<MediaManifestIssue>();
        if (manifest.Version != 1)
            issues.Add(new MediaManifestIssue("", "unsupported-version"));
        if (!string.Equals(manifest.Collection, safeCollection, StringComparison.OrdinalIgnoreCase))
            issues.Add(new MediaManifestIssue("", "collection-mismatch"));

        var actual = EnumerateItems(safeCollection, null)
            .ToDictionary(item => item.RelativePath, StringComparer.OrdinalIgnoreCase);
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            if (!expected.Add(entry.Path))
            {
                issues.Add(new MediaManifestIssue(entry.Path, "duplicate-entry"));
                continue;
            }
            if (!entry.Path.StartsWith(safeCollection + "/", StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new MediaManifestIssue(entry.Path, "path-outside-collection"));
                continue;
            }
            if (!actual.Remove(entry.Path, out var item))
            {
                issues.Add(new MediaManifestIssue(entry.Path, "missing", entry.Sha256));
                continue;
            }
            var actualSha256 = await FileSha256Async(ResolveItemPath(item.RelativePath), ct);
            if (!string.Equals(actualSha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                issues.Add(new MediaManifestIssue(entry.Path, "content-changed", entry.Sha256, actualSha256));
            else if (item.Bytes != entry.Bytes)
                issues.Add(new MediaManifestIssue(entry.Path, "size-changed"));
            _index?.Upsert(item with { Sha256 = actualSha256, SourceKind = item.SourceKind ?? "upload" });
        }
        foreach (var unexpected in actual.Keys)
            issues.Add(new MediaManifestIssue(unexpected, "unexpected"));
        return new MediaManifestVerification(issues.Count == 0, manifest.Files.Count, issues);
    }

    public async Task<MediaIntegrityReport> AuditIntegrityAsync(CancellationToken ct = default)
    {
        EnsureIndex();
        var indexed = _index?.AllItems().ToDictionary(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, MediaItemDescriptor>(StringComparer.OrdinalIgnoreCase);
        var actual = new Dictionary<string, MediaItemDescriptor>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<MediaIntegrityIssue>();
        var hashes = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in EnumerateItems(null, null))
        {
            ct.ThrowIfCancellationRequested();
            actual[item.RelativePath] = item;
            var physical = ResolveItemPath(item.RelativePath);
            string sha256;
            try
            {
                sha256 = await FileSha256Async(physical, ct);
                ValidateImageDecodable(physical, item.Name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ApiProblemException)
            {
                issues.Add(new MediaIntegrityIssue(item.RelativePath, "undecodable", ex.Message));
                continue;
            }
            if (!indexed.TryGetValue(item.RelativePath, out var indexedItem))
            {
                issues.Add(new MediaIntegrityIssue(item.RelativePath, "missing-index"));
            }
            else if (indexedItem.Sha256 is not null
                && !indexedItem.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(new MediaIntegrityIssue(item.RelativePath, "content-changed", "当前 SHA-256 与索引留证不一致"));
            }
            if (!hashes.TryGetValue(sha256, out var paths))
                hashes[sha256] = paths = [];
            paths.Add(item.RelativePath);
            _index?.Upsert(item with
            {
                Sha256 = sha256,
                SourceKind = indexedItem?.SourceKind ?? item.SourceKind ?? "upload"
            });
        }
        foreach (var orphan in indexed.Keys.Where(path => !actual.ContainsKey(path)))
            issues.Add(new MediaIntegrityIssue(orphan, "missing-file"));
        var duplicateGroups = hashes.Values.Count(paths => paths.Count > 1);
        foreach (var group in hashes.Values.Where(paths => paths.Count > 1))
            foreach (var path in group.Skip(1))
                issues.Add(new MediaIntegrityIssue(path, "duplicate-content", $"与 {group[0]} 内容相同"));
        var expectedThumbnails = actual
            .Select(pair => ThumbnailKey(pair.Key, new FileInfo(ResolveItemPath(pair.Key))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var thumbnail in Directory.EnumerateFiles(_thumbnailRoot, "*.jpg", SearchOption.TopDirectoryOnly))
        {
            var key = Path.GetFileNameWithoutExtension(thumbnail);
            if (!expectedThumbnails.Contains(key))
                issues.Add(new MediaIntegrityIssue(Path.GetFileName(thumbnail), "orphan-thumbnail"));
        }
        return new MediaIntegrityReport(
            DateTimeOffset.UtcNow,
            actual.Count,
            indexed.Count,
            duplicateGroups,
            issues);
    }

    public async Task<MediaMaintenanceResult> RepairIndexAsync(CancellationToken ct = default)
    {
        EnsureIndex();
        var before = _index?.AllItems().Count ?? 0;
        var actual = new List<MediaItemDescriptor>();
        foreach (var item in EnumerateItems(null, null))
        {
            ct.ThrowIfCancellationRequested();
            var sha256 = await FileSha256Async(ResolveItemPath(item.RelativePath), ct);
            actual.Add(item with { Sha256 = sha256, SourceKind = item.SourceKind ?? "upload" });
        }
        _index?.Rebuild(actual);
        var after = _index?.AllItems().Count ?? actual.Count;
        var expected = actual
            .Select(item => ThumbnailKey(item.RelativePath, new FileInfo(ResolveItemPath(item.RelativePath))))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var removedThumbnails = 0;
        foreach (var thumbnail in Directory.EnumerateFiles(_thumbnailRoot, "*.jpg", SearchOption.TopDirectoryOnly))
        {
            if (expected.Contains(Path.GetFileNameWithoutExtension(thumbnail))) continue;
            File.Delete(thumbnail);
            removedThumbnails++;
        }
        return new MediaMaintenanceResult(
            Math.Max(0, before - after),
            removedThumbnails,
            await AuditIntegrityAsync(ct));
    }

    public async Task<MediaLinkedSourceDescriptor> LinkDirectoryAsync(
        string name,
        string path,
        CancellationToken ct = default,
        string? authorizedBy = null)
    {
        var safeName = NormalizeSegment(name, "linked source name");
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ApiValidationException("Linked directory path must be absolute.");
        var resolver = _replayInputResolver ?? throw new ApiValidationException(
            "Linked directories require host file-read authorization.");
        var resolved = resolver.Resolve(path) ?? throw new ApiValidationException(
            $"Directory '{path}' is outside the authorized read roots.");
        if (!Directory.Exists(resolved))
            throw new ApiNotFoundException($"Linked directory '{resolved}' does not exist.");
        var files = EnumerateSupportedExternalFiles(resolved);
        if (files.Length == 0)
            throw new ApiValidationException("Linked directory contains no supported images.");
        var linked = new MediaLinkedSourceDescriptor(
            safeName,
            Path.GetFullPath(resolved),
            files.Length,
            files.Sum(x => x.Length),
            files.Max(x => new DateTimeOffset(x.LastWriteTimeUtc)),
            DateTimeOffset.UtcNow,
            authorizedBy);

        await _mutationGate.WaitAsync(ct);
        try
        {
            var links = ReadLinkedSources()
                .Where(item => !item.Name.Equals(safeName, StringComparison.OrdinalIgnoreCase))
                .Append(linked)
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            await WriteLinkedSourcesAsync(links, ct);
            return linked;
        }
        finally { _mutationGate.Release(); }
    }

    public async Task<bool> UnlinkDirectoryAsync(string name, CancellationToken ct = default)
    {
        var safeName = NormalizeSegment(name, "linked source name");
        await _mutationGate.WaitAsync(ct);
        try
        {
            var links = ReadLinkedSources();
            var next = links.Where(link => !link.Name.Equals(safeName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (next.Length == links.Length) return false;
            await WriteLinkedSourcesAsync(next, ct);
            return true;
        }
        finally { _mutationGate.Release(); }
    }

    public async Task<MediaBulkResult> BulkUpdateAsync(MediaBulkRequest request, CancellationToken ct = default)
    {
        if (request.Paths.Length == 0)
            throw new ApiValidationException("At least one media path is required.");
        var action = request.Action.Trim().ToLowerInvariant();
        if (action is not ("delete" or "move" or "relabel" or "rename"))
            throw new ApiValidationException("Media bulk action must be delete, move, relabel or rename.");
        if (action == "rename" && request.Paths.Length != 1)
            throw new ApiValidationException("Rename accepts exactly one media path.");

        var items = new List<MediaItemDescriptor>();
        var failures = new List<MediaBulkFailure>();
        await _mutationGate.WaitAsync(ct);
        try
        {
            foreach (var requestedPath in request.Paths)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var relative = NormalizeRelative(requestedPath);
                    var source = ResolveRelativePath(relative, allowMissingLeaf: false);
                    if (!File.Exists(source)) throw new ApiNotFoundException($"Media item '{relative}' does not exist.");
                    if (action == "delete")
                    {
                        File.Delete(source);
                        _index?.Remove(relative);
                        RemoveEmptyParents(Path.GetDirectoryName(source));
                        items.Add(DescribeDeleted(relative));
                        continue;
                    }

                    var destination = action == "rename"
                        ? RenamedDestination(source, request.TargetName)
                        : MovedDestination(relative, request.TargetCollection, request.TargetLabel);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    EnsureNoReparseTraversal(Path.GetDirectoryName(destination)!);
                    if (File.Exists(destination) && !string.Equals(destination, source, _pathComparison))
                        destination = UniqueDestination(Path.GetDirectoryName(destination)!, Path.GetFileName(destination));
                    if (!string.Equals(destination, source, _pathComparison))
                        File.Move(source, destination);
                    _index?.Remove(relative);
                    RemoveEmptyParents(Path.GetDirectoryName(source));
                    var updated = Describe(destination);
                    _index?.Upsert(updated);
                    items.Add(updated);
                }
                catch (Exception ex) when (ex is ApiProblemException or IOException or UnauthorizedAccessException)
                {
                    failures.Add(new MediaBulkFailure(requestedPath, ex.Message));
                }
            }
        }
        finally { _mutationGate.Release(); }
        return new MediaBulkResult(items.Count, items, failures);
    }

    public void SeedCollectionFromDirectory(string collection, string sourceDirectory)
    {
        if (!Directory.Exists(sourceDirectory)) return;
        var safeCollection = NormalizeSegment(collection, "collection");
        var target = ResolveRelativePath($"{safeCollection}/Unlabeled", allowMissingLeaf: true);
        Directory.CreateDirectory(target);
        if (EnumerateSupportedFiles(target).Any()) return;
        foreach (var source in EnumerateSupportedFiles(sourceDirectory))
        {
            var destination = Path.Combine(target, Path.GetFileName(source));
            if (!File.Exists(destination)) File.Copy(source, destination, overwrite: false);
        }
    }

    public string ToMediaUri(string relativePath) => "media://" + NormalizeRelative(relativePath);



}
