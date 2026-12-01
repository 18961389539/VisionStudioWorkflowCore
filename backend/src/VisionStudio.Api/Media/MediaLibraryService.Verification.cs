using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Media;

public sealed partial class MediaLibraryService
{
    // 校验与文件度量工具（2026-12-01 从 MediaLibraryService.cs 拆出）：
    // 纯函数，不碰实例状态，可独立阅读与验证。
    private static void ValidateImageSignature(string path, string extension)
    {
        Span<byte> header = stackalloc byte[8];
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var read = stream.Read(header);
        var ext = extension.ToLowerInvariant();
        var valid = ext switch
        {
            ".png" => read >= 8 && header.SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
            ".jpg" or ".jpeg" => read >= 2 && header[0] == 0xFF && header[1] == 0xD8,
            ".bmp" => read >= 2 && header[0] == (byte)'B' && header[1] == (byte)'M',
            ".tif" or ".tiff" => read >= 4 &&
                ((header[0] == (byte)'I' && header[1] == (byte)'I' && (header[2] == 42 || header[2] == 43) && header[3] == 0) ||
                 (header[0] == (byte)'M' && header[1] == (byte)'M' && header[2] == 0 && (header[3] == 42 || header[3] == 43))),
            _ => false
        };
        if (!valid) throw new ApiValidationException($"Uploaded file content does not match the declared image extension '{extension}'.");
    }

    private static void ValidateImageDecodable(string path, string fileName)
    {
        using var image = Cv2.ImRead(path, ImreadModes.Unchanged);
        if (image.Empty())
            throw new ApiValidationException($"Uploaded image '{fileName}' cannot be decoded by the imaging engine.");
    }

    private void EnsureImportCapacity(long incomingBytes)
    {
        var currentBytes = DirectoryBytes(_root);
        if (MaxLibraryBytes > 0 && currentBytes + incomingBytes > MaxLibraryBytes)
            throw new ApiConflictException($"Media Library quota would be exceeded. Current {currentBytes} bytes, incoming {incomingBytes} bytes, quota {MaxLibraryBytes} bytes.");
        try
        {
            var root = Path.GetPathRoot(_root);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                if (drive.AvailableFreeSpace - incomingBytes <= _criticalFreeBytes)
                    throw new ApiUnavailableException("Not enough free disk space to import media while preserving the critical free-space reserve.");
            }
        }
        catch (IOException ex)
        {
            throw new ApiUnavailableException($"Unable to verify media storage capacity: {ex.Message}", ex);
        }
    }

    private static long DirectoryBytes(string root)
    {
        if (!Directory.Exists(root)) return 0;
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            try { total += new FileInfo(file).Length; }
            catch (IOException) { /* 单个文件被占用/消失：跳过，不影响总量统计 */ }
            catch (UnauthorizedAccessException) { /* 单个文件无权限：跳过，不影响总量统计 */ }
        }
        return total;
    }

    private IEnumerable<MediaItemDescriptor> EnumerateItems(string? collection, string? label)
    {
        var root = _root;
        if (!string.IsNullOrWhiteSpace(collection))
            root = ResolveRelativePath(NormalizeSegment(collection, "collection"), allowMissingLeaf: true);
        if (!Directory.Exists(root)) yield break;
        EnsureNoReparseTraversal(root);

        var normalizedLabel = string.IsNullOrWhiteSpace(label) ? null : NormalizeLabel(label);
        foreach (var path in EnumerateSupportedFiles(root))
        {
            var item = Describe(path);
            if (normalizedLabel is not null && !item.Label.Equals(normalizedLabel, StringComparison.OrdinalIgnoreCase)) continue;
            yield return item;
        }
    }

    private void EnsureIndex()
    {
        if (_index is null) return;
        _index.EnsureInitialized(() => EnumerateItems(null, null).ToArray());
    }

    private MediaItemDescriptor Describe(string fullPath)
    {
        var relative = Path.GetRelativePath(_root, fullPath).Replace('\\', '/');
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var collection = segments.Length > 0 ? segments[0] : "Unsorted";
        var label = segments.Length > 1 && Labels.Contains(segments[1]) ? NormalizeLabel(segments[1]) : "Unlabeled";
        var info = new FileInfo(fullPath);
        return new MediaItemDescriptor(relative, ToMediaUri(relative), collection, label, info.Name, info.Extension.ToLowerInvariant(), info.Length, info.LastWriteTimeUtc);
    }

    private IEnumerable<string> EnumerateSupportedFiles(string root)
    {
        if (File.Exists(root))
        {
            if (Supported.Contains(Path.GetExtension(root))) yield return root;
            yield break;
        }
        if (!Directory.Exists(root)) yield break;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!Supported.Contains(Path.GetExtension(path))) continue;
            EnsureNoReparseTraversal(path);
            yield return path;
        }
    }

    private static FileInfo[] EnumerateSupportedExternalFiles(string root) =>
            Directory.EnumerateFiles(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            })
            .Where(path => Supported.Contains(Path.GetExtension(path)))
            .Select(path => new FileInfo(path))
            .ToArray();

    private static int BitDepthOf(MatType depth) => (int)depth switch
    {
        0 or 1 => 8,
        2 or 3 => 16,
        4 or 5 => 32,
        _ => 64
    };

    private static string ThumbnailKey(string relativePath, FileInfo file) =>
        Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{relativePath}|{file.LastWriteTimeUtc.Ticks}|{file.Length}"))).ToLowerInvariant();

    private string MovedDestination(string relativePath, string? targetCollection, string? targetLabel)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
            throw new ApiValidationException($"Media item '{relativePath}' does not have collection/label segments.");
        var collection = string.IsNullOrWhiteSpace(targetCollection)
            ? NormalizeSegment(segments[0], "collection")
            : NormalizeSegment(targetCollection, "collection");
        var label = string.IsNullOrWhiteSpace(targetLabel)
            ? NormalizeLabel(segments[1])
            : NormalizeLabel(targetLabel);
        var tail = string.Join('/', segments.Skip(2));
        return ResolveRelativePath($"{collection}/{label}/{tail}", allowMissingLeaf: true);
    }

    private string RenamedDestination(string source, string? targetName)
    {
        if (string.IsNullOrWhiteSpace(targetName))
            throw new ApiValidationException("Target name is required.");
        var safeName = NormalizeSegment(targetName, "file name");
        if (!Supported.Contains(Path.GetExtension(safeName)))
            throw new ApiValidationException("Renamed media item must keep a supported image extension.");
        return Path.Combine(Path.GetDirectoryName(source)!, safeName);
    }

    private static MediaItemDescriptor DescribeDeleted(string relativePath)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var name = segments.LastOrDefault() ?? relativePath;
        return new MediaItemDescriptor(
            relativePath,
            "media://" + relativePath,
            segments.FirstOrDefault() ?? "Unsorted",
            segments.Length > 1 ? segments[1] : "Unlabeled",
            name,
            Path.GetExtension(name),
            0,
            DateTimeOffset.UtcNow);
    }

    private MediaLinkedSourceDescriptor[] ReadLinkedSources()
    {
        if (!File.Exists(_linkedSourcesPath)) return [];
        try
        {
            var value = JsonSerializer.Deserialize<MediaLinkedSourceDescriptor[]>(
                File.ReadAllText(_linkedSourcesPath));
            return value ?? [];
        }
        catch (JsonException ex)
        {
            throw new ApiUnavailableException("Linked media source registry is invalid.", ex);
        }
        catch (IOException ex)
        {
            throw new ApiUnavailableException("Unable to read linked media sources.", ex);
        }
    }

    private async Task WriteLinkedSourcesAsync(
        IReadOnlyCollection<MediaLinkedSourceDescriptor> links,
        CancellationToken ct)
    {
        var temp = _linkedSourcesPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(
                temp,
                JsonSerializer.Serialize(links, new JsonSerializerOptions { WriteIndented = true }),
                ct);
            File.Move(temp, _linkedSourcesPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best-effort temp cleanup */ }
            throw;
        }
    }

    private static async Task<bool> FilesEqualAsync(string left, string right, CancellationToken ct)
    {
        var leftInfo = new FileInfo(left);
        var rightInfo = new FileInfo(right);
        if (leftInfo.Length != rightInfo.Length) return false;
        await using var leftStream = new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await using var rightStream = new FileStream(right, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        var leftBuffer = new byte[64 * 1024];
        var rightBuffer = new byte[64 * 1024];
        while (true)
        {
            var leftCount = await leftStream.ReadAsync(leftBuffer, ct);
            var rightCount = await rightStream.ReadAsync(rightBuffer, ct);
            if (leftCount != rightCount || !leftBuffer.AsSpan(0, leftCount).SequenceEqual(rightBuffer.AsSpan(0, rightCount)))
                return false;
            if (leftCount == 0) return true;
        }
    }

    private static async Task<string> FileSha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private sealed class NaturalPathComparer : IComparer<string>
    {
        public static NaturalPathComparer Instance { get; } = new();

        public int Compare(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            var indexLeft = 0;
            var indexRight = 0;
            while (indexLeft < left.Length && indexRight < right.Length)
            {
                if (char.IsDigit(left[indexLeft]) && char.IsDigit(right[indexRight]))
                {
                    var startLeft = indexLeft;
                    var startRight = indexRight;
                    while (indexLeft < left.Length && char.IsDigit(left[indexLeft])) indexLeft++;
                    while (indexRight < right.Length && char.IsDigit(right[indexRight])) indexRight++;
                    var digitsLeft = left[startLeft..indexLeft].TrimStart('0');
                    var digitsRight = right[startRight..indexRight].TrimStart('0');
                    var lengthComparison = digitsLeft.Length.CompareTo(digitsRight.Length);
                    if (lengthComparison != 0) return lengthComparison;
                    var digitComparison = digitsLeft.CompareTo(digitsRight, StringComparison.Ordinal);
                    if (digitComparison != 0) return digitComparison;
                    continue;
                }
                var comparison = char.ToUpperInvariant(left[indexLeft]).CompareTo(char.ToUpperInvariant(right[indexRight]));
                if (comparison != 0) return comparison;
                indexLeft++;
                indexRight++;
            }
            var remaining = (left.Length - indexLeft).CompareTo(right.Length - indexRight);
            return remaining != 0 ? remaining : StringComparer.Ordinal.Compare(left, right);
        }
    }
}
