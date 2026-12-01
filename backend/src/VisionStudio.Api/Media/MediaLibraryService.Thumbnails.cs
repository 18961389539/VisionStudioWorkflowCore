using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Media;

public sealed partial class MediaLibraryService
{
    // 缩略图生成与解析（2026-12-01 从 MediaLibraryService.cs 拆出）：
    // 三个方法共享同一套"按源文件指纹命名 + 原子落盘"的缓存契约，与媒体库 CRUD 无关。
    public Task<string> ResolveThumbnailPathAsync(string relativePath, CancellationToken ct = default)
    {
        var physical = ResolveItemPath(relativePath);
        var normalized = NormalizeRelative(relativePath);
        var sourceInfo = new FileInfo(physical);
        var key = ThumbnailKey(normalized, sourceInfo);
        var thumbnail = Path.Combine(_thumbnailRoot, key + ".jpg");
        return ResolveOrCreateThumbnailAsync(thumbnail, physical, normalized, updateIndex: true, ct);
    }

    public MediaItemPage ListLinkedSourceItems(
        string name,
        string? search = null,
        int skip = 0,
        int take = 50)
    {
        var link = ResolveAuthorizedLinkedSource(name);
        var rootFull = Path.GetFullPath(link.Path);
        var query = EnumerateSupportedExternalFiles(rootFull)
            .Select(file =>
            {
                var relative = Path.GetRelativePath(rootFull, file.FullName).Replace('\\', '/');
                return new MediaItemDescriptor(
                    relative,
                    file.FullName,
                    link.Name,
                    "Unlabeled",
                    file.Name,
                    file.Extension.ToLowerInvariant(),
                    file.Length,
                    new DateTimeOffset(file.LastWriteTimeUtc),
                    SourceKind: "linked");
            })
            .Where(item => string.IsNullOrWhiteSpace(search)
                || item.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                || item.RelativePath.Contains(search, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.RelativePath, NaturalPathComparer.Instance)
            .ToArray();
        var effectiveSkip = Math.Max(0, skip);
        var effectiveTake = Math.Clamp(take, 1, 200);
        return new MediaItemPage(query.Skip(effectiveSkip).Take(effectiveTake).ToArray(), query.Length);
    }

    public string ResolveLinkedSourceItemPath(string name, string relativePath)
    {
        var link = ResolveAuthorizedLinkedSource(name);
        var rootFull = Path.GetFullPath(link.Path);
        var relative = NormalizeRelative(relativePath);
        var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
        var rootPrefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootPrefix, _pathComparison) || !File.Exists(full) || !Supported.Contains(Path.GetExtension(full)))
            throw new ApiNotFoundException($"Linked media item '{relativePath}' does not exist.");
        EnsureNoReparseTraversalUnder(rootFull, full);
        return full;
    }

    public Task<string> ResolveLinkedSourceThumbnailPathAsync(string name, string relativePath, CancellationToken ct = default)
    {
        var physical = ResolveLinkedSourceItemPath(name, relativePath);
        var safeName = NormalizeSegment(name, "linked source name");
        var normalized = NormalizeRelative(relativePath);
        var sourceInfo = new FileInfo(physical);
        var key = ThumbnailKey($"linked/{safeName}/{normalized}", sourceInfo);
        var linkedThumbDir = Path.Combine(_thumbnailRoot, "linked");
        Directory.CreateDirectory(linkedThumbDir);
        var thumbnail = Path.Combine(linkedThumbDir, key + ".jpg");
        return ResolveOrCreateThumbnailAsync(thumbnail, physical, normalized, updateIndex: false, ct);
    }

    private async Task<string> ResolveOrCreateThumbnailAsync(
        string thumbnail,
        string physical,
        string normalized,
        bool updateIndex,
        CancellationToken ct)
    {
        if (File.Exists(thumbnail)) return thumbnail;
        Directory.CreateDirectory(Path.GetDirectoryName(thumbnail)!);

        var metadata = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            using var image = Cv2.ImRead(physical, ImreadModes.Unchanged);
            if (image.Empty()) throw new ApiValidationException($"Media item '{normalized}' could not be decoded.");
            using var preview = new Mat();
            if (image.Depth() == MatType.CV_8U && image.Channels() is 1 or 3)
                image.CopyTo(preview);
            else if (image.Depth() == MatType.CV_8U && image.Channels() == 4)
                Cv2.CvtColor(image, preview, ColorConversionCodes.BGRA2BGR);
            else
                Cv2.Normalize(image, preview, 0, 255, NormTypes.MinMax, MatType.CV_8U);
            if (preview.Channels() == 4) Cv2.CvtColor(preview, preview, ColorConversionCodes.BGRA2BGR);
            var scale = Math.Min(1d, Math.Min(480d / preview.Width, 320d / preview.Height));
            using var resized = scale >= 1 ? preview.Clone() : new Mat();
            if (scale < 1)
                Cv2.Resize(preview, resized, new Size(), scale, scale, InterpolationFlags.Area);
            if (!Cv2.ImEncode(
                    ".jpg",
                    resized,
                    out var jpeg,
                    [new ImageEncodingParam(ImwriteFlags.JpegQuality, 82)]))
                throw new ApiUnavailableException("Unable to encode media thumbnail.");
            return (
                Bytes: jpeg,
                Width: image.Width,
                Height: image.Height,
                Channels: image.Channels(),
                BitDepth: BitDepthOf(image.Depth()));
        }, ct);

        var temp = thumbnail + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temp, metadata.Bytes, ct);
            File.Move(temp, thumbnail, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best-effort temp cleanup */ }
        }
        if (updateIndex)
        {
            var item = Describe(physical) with
            {
                Width = metadata.Width,
                Height = metadata.Height,
                Channels = metadata.Channels,
                BitDepth = metadata.BitDepth
            };
            _index?.Upsert(item);
        }
        return thumbnail;
    }

    private MediaLinkedSourceDescriptor ResolveAuthorizedLinkedSource(string name)
    {
        var safeName = NormalizeSegment(name, "linked source name");
        var link = ReadLinkedSources().FirstOrDefault(x => x.Name.Equals(safeName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiNotFoundException($"Linked media source '{safeName}' does not exist.");
        var resolver = _replayInputResolver ?? throw new ApiValidationException(
            "Linked directories require host file-read authorization.");
        var resolved = resolver.Resolve(link.Path) ?? throw new ApiValidationException(
            $"Directory '{link.Path}' is outside the authorized read roots.");
        if (!Directory.Exists(resolved))
            throw new ApiNotFoundException($"Linked directory '{resolved}' does not exist.");
        EnsureNoReparsePoint(resolved);
        return link with { Path = Path.GetFullPath(resolved) };
    }

    public MediaLinkedSourceDescriptor[] ListLinkedSources()
    {
        var links = ReadLinkedSources();
        return links
            .Select(link =>
            {
                if (!Directory.Exists(link.Path)) return link with { ItemCount = 0, TotalBytes = 0 };
                var files = EnumerateSupportedExternalFiles(link.Path);
                return link with
                {
                    ItemCount = files.Length,
                    TotalBytes = files.Sum(x => x.Length),
                    LastModifiedAt = files.Length == 0
                        ? link.LastModifiedAt
                        : files.Max(x => new DateTimeOffset(x.LastWriteTimeUtc))
                };
            })
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public MediaSourceDescriptor[] ListSources()
    {
        var imported = ListCollections().Select(collection =>
            new MediaSourceDescriptor(collection.Name, collection.Source, true, collection.ItemCount, "media"));
        var linked = ListLinkedSources().Select(link =>
            new MediaSourceDescriptor(link.Name, link.Path, true, link.ItemCount, "linked"));
        return imported.Concat(linked).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
