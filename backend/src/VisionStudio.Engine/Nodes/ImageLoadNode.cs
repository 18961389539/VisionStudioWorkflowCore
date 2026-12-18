using System.Globalization;
using System.Security.Cryptography;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 离线读图（image.load，2026-10-26 · 缺口分析 P1-10）。
///
/// 现状：离线验证/教学/样本跑批只能把目录注册成 <c>FileCameraDevice</c>（必须先配相机），
/// 或者依赖宿主注入 <c>__replayInputPath</c>；节点层没有"读一张本地图"的能力。
///
/// **安全边界（这条不能绕）**：读盘一律经过宿主的 <see cref="IReplayInputResolver"/>，
/// 与 image.acquire 的回放路径共用同一套授权根（数据根 / 媒体库根 / VisionStudio:ReplayInputRoots）。
/// 工作流文档里的路径来自可导入的 JSON，引擎不能直接信任——否则一份恶意流程就能读本机任意文件，
/// 再借 output.httpRequest / output.exportResult 带出去。
///
/// 目录模式按**自然排序**（img2 排在 img10 前面）枚举，而不是文件系统的返回顺序：
/// 跑批必须可复现，否则同一条配方两次运行会拿到不同次序的样本。
/// </summary>
public sealed class ImageLoadNode(IReplayInputResolver? replayInput = null) : IVisionNodeExecutor
{
    public string Type => "image.load";

    private static readonly string[] DefaultExtensions = [".png", ".bmp", ".jpg", ".jpeg", ".tif", ".tiff", ".dng"];
    private static readonly HashSet<string> SupportedExtensionSet = new(DefaultExtensions, StringComparer.OrdinalIgnoreCase);
    // 视频只在 file 模式按帧序列加载（2026-12-18）：sequence/index 选帧，目录/清单模式不枚举视频。
    private static readonly string[] VideoExtensions = [".mp4", ".avi", ".mov", ".mkv", ".m4v", ".wmv", ".webm"];
    private static readonly HashSet<string> VideoExtensionSet = new(VideoExtensions, StringComparer.OrdinalIgnoreCase);

    public async ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var requested = context.TryGetValue("path", out var connectedPath)
            ? connectedPath.Require<string>("path")
            : node.GetString("path", string.Empty);
        if (string.IsNullOrWhiteSpace(requested))
            throw new InvalidOperationException("image.load requires a non-empty path (file or directory).");
        requested = requested.Trim();

        var maxMegabytes = ProtocolFraming.RequireRange(node.GetInt("maxMegabytes", 64), 1, 4096, "image.load maxMegabytes");
        var maxPixels = ProtocolFraming.RequireRange(node.GetInt("maxPixels", 64_000_000), 1000, 200_000_000, "image.load maxPixels");
        var recursive = node.GetBool("recursive", false);
        var allowedExtensions = ParseAllowedExtensions(node.GetString("allowedExtensions", ".png,.bmp,.jpg,.jpeg,.tif,.tiff,.dng"));
        var allowedExtensionSet = new HashSet<string>(allowedExtensions, StringComparer.OrdinalIgnoreCase);
        var mode = node.GetString("pathMode", "auto").Trim().ToLowerInvariant();
        if (mode is not ("auto" or "file" or "directory" or "manifest"))
            throw new InvalidOperationException("image.load pathMode must be auto, file, directory or manifest.");
        var pageIndex = ProtocolFraming.RequireRange(node.GetInt("pageIndex", 0), 0, 1000000, "image.load pageIndex");
        var colorModeText = node.GetString("colorMode", "preserve").Trim().ToLowerInvariant();
        var colorMode = colorModeText switch
        {
            "preserve" => ImreadModes.Unchanged,
            "gray" => ImreadModes.Grayscale,
            "color" => ImreadModes.Color,
            _ => throw new InvalidOperationException("image.load colorMode must be preserve, gray or color.")
        };
        var exifOrientationText = node.GetString("exifOrientation", "auto").Trim().ToLowerInvariant();
        if (exifOrientationText is not ("auto" or "apply" or "ignore"))
            throw new InvalidOperationException("image.load exifOrientation must be auto, apply or ignore.");
        var decodeMode = exifOrientationText == "auto"
            ? colorMode
            : colorModeText == "preserve" ? ImreadModes.Unchanged : colorMode | ImreadModes.IgnoreOrientation;
        var applyExifOrientation = exifOrientationText == "apply";
        var indexPolicy = node.GetString("indexPolicy", "fail").Trim().ToLowerInvariant();
        if (indexPolicy is not ("fail" or "wrap")) throw new InvalidOperationException("image.load indexPolicy must be fail or wrap.");
        var verifyManifestHashes = node.GetBool("verifyManifestHashes", true);
        var captureManifest = node.GetBool("captureManifest", false);
        if (captureManifest && mode == "manifest")
            throw new InvalidOperationException("image.load captureManifest requires live directory mode.");

        var authorization = replayInput ?? throw new InvalidOperationException(
            "image.load requires host file-read authorization (IReplayInputResolver). " +
            "Offline image reads are a host capability: add the folder to 'VisionStudio:ReplayInputRoots' (or keep it under the data/media root) instead of relying on arbitrary paths.");

        var resolvedRoot = authorization.Resolve(requested) ?? throw new InvalidOperationException(
            $"image.load path '{requested}' is outside the authorized read roots. Add the folder to 'VisionStudio:ReplayInputRoots' to allow it.");
        if (!File.Exists(resolvedRoot) && !Directory.Exists(resolvedRoot))
            throw new FileNotFoundException($"image.load path was not found: '{requested}'.", resolvedRoot);
        RejectReparsePoint(resolvedRoot);

        var treatAsDirectory = mode switch
        {
            "directory" or "manifest" => true,
            "file" => false,
            _ => Directory.Exists(resolvedRoot)
        };

        long requestedIndex = 0;
        if (context.TryGetValue("sequence", out var connectedSequence))
        {
            requestedIndex = connectedSequence.Require<long>("sequence");
            if (requestedIndex < 0)
                throw new InvalidOperationException($"image.load sequence must be >= 0; got {requestedIndex}.");
        }
        else
        {
            requestedIndex = node.GetInt("index", 0);
            if (requestedIndex < 0)
                throw new InvalidOperationException("image.load index must be >= 0.");
        }

        string fullPath;
        int frameCount;
        long effectiveIndex;
        ReplayImageManifest? manifest = null;
        ReplayImageEntry? manifestEntry = null;
        List<string>? files = null;
        if (treatAsDirectory)
        {
            if (!Directory.Exists(resolvedRoot))
                throw new DirectoryNotFoundException($"image.load pathMode=directory but the path is not a directory: '{requested}'.");
            if (mode == "manifest")
            {
                manifest = ReplayImageManifest.Parse(node.GetString("manifestJson", ""));
                await ReplayImageManifest.ValidateAsync(resolvedRoot, manifest, authorization, maxMegabytes, cancellationToken, verifyManifestHashes);
            }
            else
            {
                files = EnumerateFrames(resolvedRoot, recursive, skipLinks: true, allowedExtensionSet);
                if (files.Count == 0)
                    throw new InvalidOperationException($"image.load found no images ({string.Join(", ", allowedExtensions)}) in '{resolvedRoot}'.");
                if (captureManifest)
                    manifest = await ReplayImageManifest.CaptureAsync(resolvedRoot, files, authorization, maxMegabytes, cancellationToken);
            }
            frameCount = manifest?.Files.Length ?? files!.Count;
            effectiveIndex = indexPolicy switch
            {
                "fail" => requestedIndex < frameCount
                    ? requestedIndex
                    : throw new InvalidOperationException($"image.load index {requestedIndex} is out of range: '{resolvedRoot}' has {frameCount} frames."),
                "wrap" => requestedIndex % frameCount,
                _ => throw new InvalidOperationException("image.load indexPolicy must be fail or wrap.")
            };
            manifestEntry = manifest?.Files[(int)effectiveIndex];
            fullPath = manifestEntry is null ? files![(int)effectiveIndex]
                : ReplayImageManifest.ResolveFile(resolvedRoot, manifestEntry.Path, authorization);
        }
        else
        {
            if (!File.Exists(resolvedRoot))
                throw new FileNotFoundException($"image.load file was not found: '{requested}'.", resolvedRoot);
            if (captureManifest)
                throw new InvalidOperationException("image.load requires a directory to capture a replay manifest.");
            if (!IsImageFile(resolvedRoot) && !IsVideoFile(resolvedRoot))
                throw new InvalidOperationException(
                    $"image.load only reads {string.Join(", ", DefaultExtensions)} and video ({string.Join(", ", VideoExtensions)}); got '{Path.GetFileName(resolvedRoot)}'.");
            if (requestedIndex != 0 && !IsVideoFile(resolvedRoot))
                throw new InvalidOperationException($"image.load file mode reads a single image; sequence/index must be 0 but was {requestedIndex}.");
            frameCount = 1;
            effectiveIndex = 0;
            fullPath = resolvedRoot;
        }
        string firstFile;
        string lastFile;
        if (treatAsDirectory)
        {
            if (manifest is not null)
            {
                firstFile = manifest.Files[0].Path;
                lastFile = manifest.Files[^1].Path;
            }
            else
            {
                firstFile = RelativeEntryPath(resolvedRoot, files![0]);
                lastFile = RelativeEntryPath(resolvedRoot, files[^1]);
            }
        }
        else
        {
            firstFile = Path.GetFileName(fullPath);
            lastFile = firstFile;
        }

        // 枚举/清单解析结果必须重新走授权边界；链接/junction 不能成为绕过读取根目录的通道。
        RejectReparsePoint(fullPath);
        fullPath = authorization.Resolve(fullPath) ?? throw new InvalidOperationException(
            $"image.load resolved '{fullPath}' outside the authorized read roots; symlinks and reparse points are not allowed to escape the read boundary.");

        var extension = Path.GetExtension(fullPath).ToLowerInvariant();
        if (pageIndex > 0 && extension is not (".tiff" or ".tif"))
            throw new InvalidOperationException($"image.load pageIndex > 0 requires a TIFF file. Got '{Path.GetFileName(fullPath)}'.");
        var isVideo = IsVideoFile(fullPath);
        if (isVideo && manifestEntry is not null)
            throw new InvalidOperationException("image.load video files are not supported in manifest mode; load the video in file mode and select frames with sequence/index.");

        Mat mat;
        int? exifOrientationTag = null;
        double? videoFps = null;
        if (isVideo)
        {
            // 视频帧序列（2026-12-18）：Cv2.VideoCapture 流式解码，sequence/index 选帧，indexPolicy 适用。
            // 容器不解出整文件，故不套 maxMegabytes（像素预算在解码帧上执行）。
            using var capture = new VideoCapture(fullPath);
            if (!capture.IsOpened())
                throw new InvalidDataException($"image.load could not open video '{Path.GetFileName(fullPath)}'; the container or codec may be unsupported.");
            var totalFrames = (int)capture.Get(VideoCaptureProperties.FrameCount);
            if (totalFrames <= 0)
                throw new InvalidOperationException($"image.load video '{Path.GetFileName(fullPath)}' does not report a frame count; indexed frame access is unavailable.");
            videoFps = capture.Get(VideoCaptureProperties.Fps);
            frameCount = totalFrames;
            effectiveIndex = indexPolicy switch
            {
                "fail" => requestedIndex < totalFrames
                    ? requestedIndex
                    : throw new InvalidOperationException($"image.load index {requestedIndex} is out of range: '{Path.GetFileName(fullPath)}' has {totalFrames} frames."),
                "wrap" => requestedIndex % totalFrames,
                _ => throw new InvalidOperationException("image.load indexPolicy must be fail or wrap.")
            };
            capture.Set(VideoCaptureProperties.PosFrames, effectiveIndex);
            using var frame = new Mat();
            if (!capture.Read(frame) || frame.Empty())
                throw new InvalidDataException($"image.load could not decode frame {effectiveIndex} of '{Path.GetFileName(fullPath)}'.");
            EnsurePixelBudget(frame.Cols, frame.Rows, maxPixels, fullPath);
            if (colorModeText == "gray")
            {
                mat = new Mat();
                Cv2.CvtColor(frame, mat, ColorConversionCodes.BGR2GRAY);
            }
            else
            {
                mat = frame.Clone();
            }
        }
        else if (manifestEntry is not null || pageIndex > 0 || extension == ".dng")
        {
            await using var input = OpenBounded(fullPath, maxMegabytes);
            var length = input.Length;
            if (length > Array.MaxLength)
                throw new InvalidOperationException($"image.load file '{Path.GetFileName(fullPath)}' exceeds the memory buffer limit for verified or paged decoding.");
            var bytes = new byte[(int)length];
            await input.ReadExactlyAsync(bytes, cancellationToken);
            if (input.ReadByte() >= 0)
                throw new InvalidDataException($"image.load file '{Path.GetFileName(fullPath)}' changed while being read.");
            if (manifestEntry is not null && verifyManifestHashes)
            {
                var actualSha256 = Convert.ToHexString(SHA256.HashData(bytes));
                if (!actualSha256.Equals(manifestEntry.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"image.load manifest image content changed: '{manifestEntry.Path}' (SHA-256 mismatch: expected {manifestEntry.Sha256}, actual {actualSha256}).");
            }
            if (pageIndex > 0) TiffPageSelection.Select(bytes, pageIndex, Path.GetFileName(fullPath), cancellationToken);
            // Probe stored dimensions before OpenCV allocates the decoded image. A malformed/unknown
            // header falls through to the decoder, whose own error is more actionable; the decoded
            // size is still re-checked below.
            using (var probe = new MemoryStream(bytes, writable: false))
            {
                if (ImageHeaderProbe.TryRead(probe, extension, out var headerWidth, out var headerHeight))
                    EnsurePixelBudget(headerWidth, headerHeight, maxPixels, fullPath);
            }
            exifOrientationTag = ImageExifOrientation.Read(bytes, extension);
            // DNG（2026-12-18）：OpenCV 解不了 CFA 马赛克，走基础 TIFF-CFA 解码 + 双线性去马赛克。
            mat = extension == ".dng"
                ? DngRawDecoder.DecodeBgr(bytes, maxPixels: maxPixels)
                : Cv2.ImDecode(bytes, decodeMode);
            if (extension == ".dng" && !mat.Empty() && colorModeText == "gray")
            {
                var gray = new Mat();
                Cv2.CvtColor(mat, gray, ColorConversionCodes.BGR2GRAY);
                mat.Dispose();
                mat = gray;
            }
            if (applyExifOrientation && !mat.Empty() && exifOrientationTag is > 1)
                mat = ImageExifOrientation.ApplyOrientation(mat, exifOrientationTag.Value);
        }
        else
        {
            var file = new FileInfo(fullPath);
            CheckSize(fullPath, file.Length, maxMegabytes);
            var decoded = LoadDecoded(fullPath, extension, file, decodeMode, exifOrientationText, applyExifOrientation, maxMegabytes, maxPixels);
            mat = decoded.Image;
            exifOrientationTag = decoded.ExifOrientation;
        }
        if (mat.Empty())
        {
            mat.Dispose();
            throw new InvalidDataException($"image.load could not decode '{Path.GetFileName(fullPath)}'; the file may be truncated or not an image.");
        }
        EnsurePixelBudget(mat.Cols, mat.Rows, maxPixels, fullPath);

        var image = VisionImage.Own(mat);
        return NodeOutputContracts.CreateOwnedResult(image, () =>
        {
            var sourceMode = mode == "manifest" ? "manifest" : treatAsDirectory ? "directory" : "file";
            var diagnostics = CoordinateValidation.Diagnostics(
                Type,
                ("source", Path.GetFileName(fullPath)),
                ("mode", sourceMode),
                ("sequence", effectiveIndex),
                ("requestedIndex", requestedIndex),
                ("indexPolicy", indexPolicy),
                ("frameCount", frameCount),
                ("firstFile", firstFile),
                ("lastFile", lastFile),
                ("allowedExtensions", string.Join(",", allowedExtensions)),
                ("manifestVersion", manifest?.Version),
                ("manifestEntryCount", manifest?.Files.Length),
                ("verifyManifestHashes", verifyManifestHashes),
                ("manifestHashesVerified", manifestEntry is not null && verifyManifestHashes),
                ("colorMode", colorModeText),
                ("exifOrientation", exifOrientationText),
                ("exifOrientationTag", exifOrientationTag),
                ("pageIndex", pageIndex),
                ("maxPixels", maxPixels),
                ("width", image.Width),
                ("height", image.Height),
                ("channels", image.Mat.Channels()),
                ("bitDepth", BitDepth(image.Mat.Depth())),
                ("decoder", isVideo ? "video-frame" : extension == ".dng" ? "dng-demosaic" : "imdecode"),
                ("videoFps", videoFps));
            var outputs = new Dictionary<string, VisionValue>
            {
                    ["image"] = VisionValue.Image(image),
                    ["width"] = VisionValue.Integer(image.Width),
                    ["height"] = VisionValue.Integer(image.Height),
                    ["channels"] = VisionValue.Integer(image.Mat.Channels()),
                    ["bitDepth"] = VisionValue.Integer(BitDepth(image.Mat.Depth())),
                    ["fileName"] = VisionValue.String(Path.GetFileName(fullPath)),
                    ["resolvedPath"] = VisionValue.String(fullPath),
                    ["sequence"] = VisionValue.Integer(effectiveIndex),
                    ["frameCount"] = VisionValue.Integer(frameCount),
                    ["firstFile"] = VisionValue.String(firstFile),
                    ["lastFile"] = VisionValue.String(lastFile),
                    ["pageIndex"] = VisionValue.Integer(pageIndex),
                    ["diagnostics"] = VisionValue.String(diagnostics)
            };
            if (captureManifest && manifest is not null) outputs["manifestJson"] = VisionValue.String(manifest.ToJson());
            return new NodeExecutorResult(outputs,
                new Dictionary<string, object?>
                {
                    ["source"] = Path.GetFileName(fullPath),
                    ["mode"] = sourceMode,
                    ["sequence"] = effectiveIndex,
                    ["requestedIndex"] = requestedIndex,
                    ["indexPolicy"] = indexPolicy,
                    ["frameCount"] = frameCount,
                    ["firstFile"] = firstFile,
                    ["lastFile"] = lastFile,
                    ["allowedExtensions"] = string.Join(",", allowedExtensions),
                    ["manifestVersion"] = manifest?.Version,
                    ["verifyManifestHashes"] = verifyManifestHashes,
                    ["manifestHashesVerified"] = manifestEntry is not null && verifyManifestHashes,
                    ["colorMode"] = colorModeText,
                    ["exifOrientation"] = exifOrientationText,
                    ["exifOrientationTag"] = exifOrientationTag,
                    ["pageIndex"] = pageIndex,
                    ["size"] = $"{image.Width}x{image.Height}",
                    ["channels"] = image.Mat.Channels(),
                    ["videoFps"] = videoFps,
                    ["diagnostics"] = diagnostics
                });
        }, cancellationToken);
    }

    internal static bool IsImageFile(string path) => SupportedExtensionSet.Contains(Path.GetExtension(path));

    internal static bool IsVideoFile(string path) => VideoExtensionSet.Contains(Path.GetExtension(path));

    private static string[] ParseAllowedExtensions(string value)
    {
        var result = new List<string>();
        foreach (var token in value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var extension = token.StartsWith('.') ? token.ToLowerInvariant() : "." + token.ToLowerInvariant();
            if (!SupportedExtensionSet.Contains(extension))
                throw new InvalidOperationException(
                    $"image.load allowedExtensions contains unsupported extension '{token}'. Supported extensions: {string.Join(", ", DefaultExtensions)}.");
            if (!result.Contains(extension, StringComparer.Ordinal)) result.Add(extension);
        }
        if (result.Count == 0)
            throw new InvalidOperationException(
                $"image.load allowedExtensions must contain at least one extension. Supported extensions: {string.Join(", ", DefaultExtensions)}.");
        return result.ToArray();
    }

    private static string RelativeEntryPath(string root, string path)
        => Path.GetRelativePath(root, path).Replace('\\', '/');

    /// <summary>拒绝文件本身或其任意父目录是符号链接/junction，防止授权根内的链接指向外部。</summary>
    private static void RejectReparsePoint(string path)
    {
        FileSystemInfo? current = File.Exists(path) ? new FileInfo(path) : new DirectoryInfo(path);
        while (current is not null)
        {
            FileAttributes attributes;
            try { attributes = current.Attributes; }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { return; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"image.load.reparsePointDenied: '{path}' resolves through a symlink or junction ('{current.FullName}'). Use a real directory inside the authorized read roots.");
            current = current switch
            {
                FileInfo file => file.Directory,
                DirectoryInfo directory => directory.Parent,
                _ => null
            };
        }
    }

    private static void CheckSize(string path, long length, int maxMegabytes)
    {
        if (length > maxMegabytes * 1024L * 1024L)
            throw new InvalidOperationException($"image.load file '{Path.GetFileName(path)}' is {length / (1024d * 1024d):0.#} MB which exceeds maxMegabytes={maxMegabytes}.");
    }

    private static void EnsurePixelBudget(int width, int height, int maxPixels, string path)
    {
        var pixels = (long)width * height;
        if (pixels > maxPixels)
            throw new InvalidOperationException(
                $"image.load.pixelBudgetExceeded: '{Path.GetFileName(path)}' is {width}x{height} ({pixels} px) above maxPixels={maxPixels}. " +
                "Downsample the file or raise maxPixels for a deliberate high-resolution batch.");
    }

    private const int DecodeCacheMaxEntries = 8;
    private const long DecodeCacheMaxBytes = 64L * 1024 * 1024;
    private sealed record CachedDecode(string Key, Mat Image, int? ExifOrientation, long Bytes);
    private sealed record DecodedFile(Mat Image, int? ExifOrientation);
    private static readonly object DecodeCacheGate = new();
    private static readonly Dictionary<string, LinkedListNode<CachedDecode>> DecodeCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<CachedDecode> DecodeCacheOrder = new();
    private static long DecodeCacheBytes;

    /// <summary>
    /// 普通文件解码缓存（2026-12-01）：交互调试与批量重跑会对同一文件反复调用 image.load，
    /// 此前每次都完整读盘 + 解码。按 (完整路径, 最后写入时间, 长度, 解码标志, EXIF 方向模式) 记忆解码结果，
    /// 命中时返回克隆（调用方拥有并负责释放），文件被改写会因 mtime/长度变化自动失效。
    /// 缓存有界（8 条 / 64 MB），超出后按 LRU 淘汰并释放。
    /// </summary>
    private static DecodedFile LoadDecoded(string fullPath, string extension, FileInfo file, ImreadModes decodeMode,
        string exifOrientationMode, bool applyExifOrientation, int maxMegabytes, int maxPixels)
    {
        var key = FormattableString.Invariant(
            $"{fullPath}|{file.LastWriteTimeUtc.Ticks}|{file.Length}|{(int)decodeMode}|{exifOrientationMode}");
        lock (DecodeCacheGate)
        {
            if (DecodeCache.TryGetValue(key, out var cached))
            {
                TouchDecodeCache(cached);
                // 命中也要按当前节点的上限复核文件大小；像素预算仍由解码后的统一检查兜底。
                CheckSize(fullPath, file.Length, maxMegabytes);
                return new DecodedFile(cached.Value.Image.Clone(), cached.Value.ExifOrientation);
            }
        }

        int? exifOrientation;
        using (var probe = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (ImageHeaderProbe.TryRead(probe, extension, out var headerWidth, out var headerHeight))
                EnsurePixelBudget(headerWidth, headerHeight, maxPixels, fullPath);
            exifOrientation = ImageExifOrientation.Read(probe, extension);
        }
        var decoded = Cv2.ImRead(fullPath, decodeMode);
        if (decoded.Empty()) return new DecodedFile(decoded, exifOrientation);
        if (applyExifOrientation && exifOrientation is > 1)
            decoded = ImageExifOrientation.ApplyOrientation(decoded, exifOrientation.Value);

        var cachedCopy = decoded.Clone();
        if (!TryCacheDecoded(key, cachedCopy, exifOrientation)) cachedCopy.Dispose();
        return new DecodedFile(decoded, exifOrientation);
    }

    private static bool TryCacheDecoded(string key, Mat image, int? exifOrientation)
    {
        var bytes = image.Total() * image.ElemSize();
        if (bytes <= 0 || bytes > DecodeCacheMaxBytes) return false;
        lock (DecodeCacheGate)
        {
            if (DecodeCache.ContainsKey(key)) return false;
            var node = DecodeCacheOrder.AddLast(new CachedDecode(key, image, exifOrientation, bytes));
            DecodeCache[key] = node;
            DecodeCacheBytes += bytes;
            while (DecodeCache.Count > DecodeCacheMaxEntries || DecodeCacheBytes > DecodeCacheMaxBytes)
            {
                var oldest = DecodeCacheOrder.First;
                if (oldest is null) break;
                DecodeCacheOrder.RemoveFirst();
                DecodeCache.Remove(oldest.Value.Key);
                DecodeCacheBytes -= oldest.Value.Bytes;
                oldest.Value.Image.Dispose();
            }
            return true;
        }
    }

    private static void TouchDecodeCache(LinkedListNode<CachedDecode> node)
    {
        DecodeCacheOrder.Remove(node);
        DecodeCacheOrder.AddLast(node);
    }

    internal static FileStream OpenBounded(string path, int maxMegabytes)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try { CheckSize(path, file.Length, maxMegabytes); return file; }
        catch { file.Dispose(); throw; }
    }

    /// <summary>按自然排序枚举图像：img2 排在 img10 之前，保证跑批可复现；只接受扩展名白名单内的文件。</summary>
    internal static List<string> EnumerateFrames(string directory, bool recursive, bool skipLinks = false, IReadOnlySet<string>? allowedExtensions = null)
    {
        var allowed = allowedExtensions ?? SupportedExtensionSet;
        var candidates = skipLinks
            ? Directory.EnumerateFiles(directory, "*", new EnumerationOptions
                { RecurseSubdirectories = recursive, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
            : Directory.EnumerateFiles(directory, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly);
        var files = candidates.Where(path => allowed.Contains(Path.GetExtension(path))).ToList();
        files.Sort(NaturalComparer.Instance);
        return files;
    }

    /// <summary>OpenCV 深度码 → 位深。</summary>
    internal static int BitDepth(MatType depth) => (int)depth switch
    {
        0 or 1 => 8,
        2 or 3 => 16,
        4 or 5 => 32,
        _ => 64
    };

    /// <summary>自然排序比较器：把名字切成"数字段/非数字段"逐段比较。</summary>
    private sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();

        public int Compare(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;

            var leftSpan = left.AsSpan();
            var rightSpan = right.AsSpan();
            int i = 0, j = 0;
            while (i < leftSpan.Length && j < rightSpan.Length)
            {
                if (char.IsDigit(leftSpan[i]) && char.IsDigit(rightSpan[j]))
                {
                    var leftStart = i; var rightStart = j;
                    while (i < leftSpan.Length && char.IsDigit(leftSpan[i])) i++;
                    while (j < rightSpan.Length && char.IsDigit(rightSpan[j])) j++;
                    var leftDigits = leftSpan[leftStart..i].TrimStart('0');
                    var rightDigits = rightSpan[rightStart..j].TrimStart('0');
                    if (leftDigits.Length != rightDigits.Length) return leftDigits.Length.CompareTo(rightDigits.Length);
                    var digits = leftDigits.SequenceCompareTo(rightDigits);
                    if (digits != 0) return digits;
                    continue;
                }
                var comparison = char.ToUpperInvariant(leftSpan[i]).CompareTo(char.ToUpperInvariant(rightSpan[j]));
                if (comparison != 0) return comparison;
                i++; j++;
            }
            var remaining = (leftSpan.Length - i).CompareTo(rightSpan.Length - j);
            return remaining != 0 ? remaining : StringComparer.Ordinal.Compare(left, right);
        }
    }
}
