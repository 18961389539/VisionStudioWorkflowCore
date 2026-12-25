using System.Security.Cryptography;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Imaging;

namespace VisionStudio.Engine.Nodes;

public sealed record ReplayFrameSetFrameEntry(
    string CameraId,
    long Sequence,
    DateTimeOffset HostTimestamp,
    long? DeviceTimestampNs,
    long? TriggerId,
    string PixelFormat,
    int Width,
    int Height,
    string Path,
    string Sha256);

public sealed record ReplayFrameSetEnvironmentInfo(
    string OsDescription,
    string RuntimeVersion,
    string MachineName,
    string? HostVersion = null);

public sealed record ReplayFrameSetMetadata(
    string? VisionStudioVersion = null,
    string? JobId = null,
    int? JobVersion = null,
    string? StationId = null,
    string? ProductCode = null,
    string? WorkflowId = null,
    string? WorkflowHash = null,
    string? DependencyManifestHash = null,
    IReadOnlyDictionary<string, string>? NodeParameters = null,
    ReplayFrameSetEnvironmentInfo? Environment = null,
    DateTimeOffset? CapturedAt = null);

/// <summary>
/// Host-persisted manifest for one synchronized FrameSet replay input. Every member is stored as a
/// lossless image file plus its camera metadata; loading verifies authorization, order, presence,
/// SHA-256 integrity and decoded dimensions before the workflow sees any frame.
/// </summary>
public sealed record ReplayFrameSetManifest(
    int Version,
    string GroupId,
    string TimestampBasis,
    double TriggerSkewUs,
    bool WithinTolerance,
    string[] CameraOrder,
    ReplayFrameSetFrameEntry[] Frames,
    ReplayFrameSetMetadata? Metadata = null)
{
    public const int CurrentVersion = 2;
    public const int MaxFrames = 64;
    public const long MaxFrameBytes = 256L * 1024 * 1024;
    public const int MaxPixels = 64_000_000;
    public const int MaxAxis = 32768;
    private const long MaxManifestBytes = 4L * 1024 * 1024;
    private const int MaxCharacters = 1_000_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static ReplayFrameSetManifest Parse(string value)
    {
        if (value.Length > MaxCharacters)
            throw new InvalidOperationException("camera.syncCapture.framesetManifest[invalid]: manifest exceeds 1,000,000 characters.");
        ReplayFrameSetManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<ReplayFrameSetManifest>(value, Json); }
        catch (JsonException ex) { throw new InvalidOperationException("camera.syncCapture.framesetManifest[invalid]: manifest is not valid JSON.", ex); }
        if (manifest is null)
            throw new InvalidOperationException("camera.syncCapture.framesetManifest[invalid]: manifest is empty.");
        if (manifest.Version is < 1 or > CurrentVersion)
            throw new InvalidOperationException($"camera.syncCapture.framesetManifest[invalid]: unsupported version {manifest.Version}; expected 1..{CurrentVersion}.");
        if (string.IsNullOrWhiteSpace(manifest.GroupId) || manifest.GroupId.Length > 128)
            throw new InvalidOperationException("camera.syncCapture.framesetManifest[invalid]: groupId must be 1..128 characters.");
        if (string.IsNullOrWhiteSpace(manifest.TimestampBasis) || manifest.TimestampBasis.Length > 64)
            throw new InvalidOperationException("camera.syncCapture.framesetManifest[invalid]: timestampBasis must be 1..64 characters.");
        if (!double.IsFinite(manifest.TriggerSkewUs) || manifest.TriggerSkewUs < 0)
            throw new InvalidOperationException($"camera.syncCapture.framesetManifest[motion-skew]: triggerSkewUs '{manifest.TriggerSkewUs}' is invalid.");
        if (manifest.CameraOrder is null || manifest.CameraOrder.Length is < 1 or > MaxFrames)
            throw new InvalidOperationException($"camera.syncCapture.framesetManifest[missing-frame]: cameraOrder must contain 1..{MaxFrames} cameras.");
        if (manifest.Frames is null || manifest.Frames.Length != manifest.CameraOrder.Length)
            throw new InvalidOperationException(
                $"camera.syncCapture.framesetManifest[missing-frame]: expected {manifest.CameraOrder.Length} frame(s) for cameraOrder but found {manifest.Frames?.Length ?? 0}.");

        var cameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var cameraId in manifest.CameraOrder)
        {
            if (string.IsNullOrWhiteSpace(cameraId))
                throw new InvalidOperationException("camera.syncCapture.framesetManifest[missing-frame]: cameraOrder contains a blank camera id.");
            if (!cameras.Add(cameraId))
                throw new InvalidOperationException($"camera.syncCapture.framesetManifest[duplicate-key]: duplicate camera '{cameraId}' in cameraOrder.");
        }

        for (var i = 0; i < manifest.Frames.Length; i++)
        {
            var frame = manifest.Frames[i];
            if (frame is null)
                throw new InvalidOperationException($"camera.syncCapture.framesetManifest[missing-frame]: frame entry {i} is null.");
            var expectedCamera = manifest.CameraOrder[i];
            if (!string.Equals(frame.CameraId, expectedCamera, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"camera.syncCapture.framesetManifest[order]: frame {i} is camera '{frame.CameraId}' but cameraOrder expects '{expectedCamera}'.");
            if (!cameras.Contains(frame.CameraId))
                throw new InvalidOperationException($"camera.syncCapture.framesetManifest[duplicate-key]: frame camera '{frame.CameraId}' is not unique.");
            if (frame.Sequence <= 0)
                throw new InvalidOperationException($"camera.syncCapture.framesetManifest[mixed-part]: camera '{frame.CameraId}' sequence must be positive.");
            if (frame.HostTimestamp == default)
                throw new InvalidOperationException($"camera.syncCapture.framesetManifest[mixed-part]: camera '{frame.CameraId}' host timestamp is missing.");
            if (string.IsNullOrWhiteSpace(frame.PixelFormat))
                throw new InvalidOperationException($"camera.syncCapture.framesetManifest[mixed-part]: camera '{frame.CameraId}' pixel format is missing.");
            if (frame.Width < 1 || frame.Height < 1 || frame.Width > MaxAxis || frame.Height > MaxAxis ||
                (long)frame.Width * frame.Height > MaxPixels)
                throw new InvalidOperationException(
                    $"camera.syncCapture.framesetManifest[invalid]: camera '{frame.CameraId}' dimensions {frame.Width}x{frame.Height} are outside limits.");
            if (string.IsNullOrWhiteSpace(frame.Path) || !IsImagePath(frame.Path) ||
                frame.Path.Split(['/', '\\']).Any(segment => !IsRelativeSegment(segment)) ||
                !paths.Add(frame.Path.Replace('\\', '/')))
                throw new InvalidOperationException(
                    $"camera.syncCapture.framesetManifest[invalid]: camera '{frame.CameraId}' has an unsafe or duplicate frame path.");
            if (frame.Sha256 is not { Length: 64 } || !frame.Sha256.All(Uri.IsHexDigit))
                throw new InvalidOperationException(
                    $"camera.syncCapture.framesetManifest[integrity]: camera '{frame.CameraId}' SHA-256 hash is invalid.");
        }
        return manifest;
    }

    public static async Task<(string ResolvedPath, ReplayFrameSetManifest Manifest)> ReadAsync(
        string manifestPath,
        IReplayInputResolver authorization,
        CancellationToken ct)
    {
        var resolved = authorization.Resolve(manifestPath);
        if (resolved is null || !File.Exists(resolved))
            throw new InvalidOperationException(
                "camera.syncCapture.framesetManifest[unauthorized]: replay manifest is not an authorized existing file.");
        if (File.GetAttributes(resolved).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("camera.syncCapture.framesetManifest[unauthorized]: replay manifest must not be a linked path.");
        var length = new FileInfo(resolved).Length;
        if (length > MaxManifestBytes)
            throw new InvalidDataException(
                $"camera.syncCapture.framesetManifest[invalid]: replay manifest is {length} bytes, above the {MaxManifestBytes} byte limit.");
        return (resolved, Parse(await File.ReadAllTextAsync(resolved, ct)));
    }

    public static async Task<VisionFrameSet> LoadFrameSetAsync(
        string root,
        ReplayFrameSetManifest manifest,
        IReplayInputResolver authorization,
        CancellationToken ct)
    {
        var images = new Dictionary<string, IVisionImage>(StringComparer.OrdinalIgnoreCase);
        var frames = new Dictionary<string, VisionFrameSetFrameInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var entry in manifest.Frames)
            {
                ct.ThrowIfCancellationRequested();
                var path = ResolveFile(root, entry.Path, authorization, entry.CameraId);
                var mat = await ReadVerifiedFrameAsync(path, entry, ct);
                var image = VisionImage.Own(mat);
                images[entry.CameraId] = image;
                frames[entry.CameraId] = new VisionFrameSetFrameInfo(
                    entry.CameraId, entry.Sequence, entry.HostTimestamp, entry.DeviceTimestampNs, entry.TriggerId, entry.PixelFormat);
            }
            return new VisionFrameSet(
                manifest.GroupId,
                manifest.TimestampBasis,
                manifest.TriggerSkewUs,
                manifest.WithinTolerance,
                images,
                frames);
        }
        catch
        {
            foreach (var image in images.Values.Distinct(ReferenceEqualityComparer.Instance))
                if (image is IDisposable disposable) disposable.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Verifies a host-persisted FrameSet bundle (manifest + every frame) without needing an
    /// <see cref="IReplayInputResolver"/>. Used by backup restore and storage recovery so a
    /// manifest that exists but points at missing, linked or tampered frames cannot pass as evidence.
    /// </summary>
    public static async Task<ReplayFrameSetManifest> ValidateStoredAsync(string manifestPath, string allowedRoot, CancellationToken ct)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedRoot));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootPrefix = root + Path.DirectorySeparatorChar;
        var fullManifest = Path.GetFullPath(manifestPath);
        if (!fullManifest.StartsWith(rootPrefix, comparison))
            throw new InvalidOperationException(
                "camera.syncCapture.framesetManifest[unauthorized]: persisted manifest path escapes the artifact root.");
        if (!File.Exists(fullManifest))
            throw new FileNotFoundException(
                "camera.syncCapture.framesetManifest[missing-frame]: persisted manifest file is missing.", fullManifest);
        if (File.GetAttributes(fullManifest).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException(
                "camera.syncCapture.framesetManifest[unauthorized]: persisted manifest must not be a linked path.");
        var length = new FileInfo(fullManifest).Length;
        if (length > MaxManifestBytes)
            throw new InvalidDataException(
                $"camera.syncCapture.framesetManifest[invalid]: persisted manifest is {length} bytes, above the {MaxManifestBytes} byte limit.");
        var manifest = Parse(await File.ReadAllTextAsync(fullManifest, ct));
        var manifestRoot = Path.GetDirectoryName(fullManifest);
        if (string.IsNullOrWhiteSpace(manifestRoot))
            throw new InvalidOperationException(
                "camera.syncCapture.framesetManifest[invalid]: persisted manifest root could not be resolved.");

        foreach (var entry in manifest.Frames)
        {
            ct.ThrowIfCancellationRequested();
            var path = manifestRoot;
            foreach (var segment in entry.Path.Split(['/', '\\']))
            {
                if (!IsRelativeSegment(segment))
                    throw new InvalidOperationException(
                        $"camera.syncCapture.framesetManifest[invalid]: camera '{entry.CameraId}' frame path '{entry.Path}' is not a safe relative path.");
                path = Path.Combine(path, segment);
                if (!Path.Exists(path))
                    throw new FileNotFoundException(
                        $"camera.syncCapture.framesetManifest[missing-frame]: frame file for camera '{entry.CameraId}' is missing: '{entry.Path}'.",
                        path);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidOperationException(
                        $"camera.syncCapture.framesetManifest[unauthorized]: camera '{entry.CameraId}' frame path does not follow linked files: '{entry.Path}'.");
            }
            var fullFrame = Path.GetFullPath(path);
            if (!fullFrame.StartsWith(rootPrefix, comparison))
                throw new InvalidOperationException(
                    $"camera.syncCapture.framesetManifest[unauthorized]: camera '{entry.CameraId}' frame path escapes the artifact root.");
            using var mat = await ReadVerifiedFrameAsync(fullFrame, entry, ct);
        }
        return manifest;
    }

    private static async Task<Mat> ReadVerifiedFrameAsync(string path, ReplayFrameSetFrameEntry entry, CancellationToken ct)
    {
        var length = new FileInfo(path).Length;
        if (length > MaxFrameBytes)
            throw new InvalidDataException(
                $"camera.syncCapture.framesetManifest[invalid]: frame for camera '{entry.CameraId}' is {length} bytes, above the {MaxFrameBytes} byte limit.");
        string actualHash;
        await using (var stream = File.OpenRead(path))
            actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        if (!actualHash.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"camera.syncCapture.framesetManifest[integrity]: frame for camera '{entry.CameraId}' content changed (expected {entry.Sha256}, actual {actualHash}).");

        Mat mat;
        try { mat = Cv2.ImRead(path, ImreadModes.Unchanged); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidDataException(
                $"camera.syncCapture.framesetManifest[invalid]: frame for camera '{entry.CameraId}' could not be decoded: {ex.Message}", ex);
        }
        if (mat.Empty())
        {
            mat.Dispose();
            throw new InvalidDataException(
                $"camera.syncCapture.framesetManifest[invalid]: frame for camera '{entry.CameraId}' is empty or truncated.");
        }
        if (mat.Width != entry.Width || mat.Height != entry.Height)
        {
            var actual = $"{mat.Width}x{mat.Height}";
            mat.Dispose();
            throw new InvalidDataException(
                $"camera.syncCapture.framesetManifest[integrity]: frame for camera '{entry.CameraId}' decoded to {actual}, expected {entry.Width}x{entry.Height}.");
        }
        return mat;
    }

    public static string ResolveFile(string root, string relative, IReplayInputResolver authorization, string cameraId)
    {
        var segments = relative.Split(['/', '\\']);
        var path = root;
        foreach (var segment in segments)
        {
            if (!IsRelativeSegment(segment))
                throw new InvalidOperationException(
                    $"camera.syncCapture.framesetManifest[invalid]: camera '{cameraId}' frame path '{relative}' is not a safe relative path.");
            path = Path.Combine(path, segment);
            if (!Path.Exists(path))
                throw new FileNotFoundException(
                    $"camera.syncCapture.framesetManifest[missing-frame]: frame file for camera '{cameraId}' is missing: '{relative}'.",
                    path);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException(
                    $"camera.syncCapture.framesetManifest[unauthorized]: camera '{cameraId}' frame path does not follow linked files: '{relative}'.");
        }
        var resolved = authorization.Resolve(path);
        if (resolved is null || !File.Exists(resolved))
            throw new InvalidOperationException(
                $"camera.syncCapture.framesetManifest[unauthorized]: camera '{cameraId}' frame path is not authorized: '{relative}'.");
        return resolved;
    }

    public static bool IsImagePath(string path)
    {
        var extension = System.IO.Path.GetExtension(path);
        return extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".tif", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".tiff", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRelativeSegment(string segment)
        => !string.IsNullOrWhiteSpace(segment) && !segment.EndsWith('.') && !segment.EndsWith(' ')
            && !segment.Contains(':') && !segment.Any(char.IsControl);

    public string ToJson()
    {
        var value = JsonSerializer.Serialize(this, Json);
        if (value.Length > MaxCharacters)
            throw new InvalidOperationException("camera.syncCapture.framesetManifest[invalid]: generated manifest exceeds 1,000,000 characters.");
        return value;
    }
}
