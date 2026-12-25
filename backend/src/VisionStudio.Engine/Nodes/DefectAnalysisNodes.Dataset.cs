using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 缺陷样本入库（defect.dataset，2026-12-18 契约升级）。
///
/// 保存原图/预处理图/mask/轮廓与 JSON 元数据；良品/缺陷/不确定样本；
/// 配方版本、节点参数、相机曝光增益镜头；设备路径脱敏；样本哈希与去重；
/// 数据集版本；人工标注状态。结构字段：image / mask / annotation / recipe /
/// camera / result / datasetVersion。
/// </summary>
public sealed class DefectDatasetNode : IVisionNodeExecutor
{
    private const int IndexSchemaVersion = 2;
    private static readonly JsonSerializerOptions IndexJson = new() { WriteIndented = true };

    private sealed class DatasetIndex
    {
        public int SchemaVersion { get; set; }
        public string Dataset { get; set; } = string.Empty;
        public string DatasetVersion { get; set; } = "1";
        public List<DatasetIndexSample> Samples { get; set; } = [];
    }

    private sealed class DatasetIndexSample
    {
        public string File { get; set; } = string.Empty;
        public string Sha256 { get; set; } = string.Empty;
        public string? ContentHash { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string SampleKind { get; set; } = "defect";
    }

    public string Type => "defect.dataset";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var detections = DefectAnalysisHelpers.ReadDetections(context, "detections", Type);
        var image = context.RequireImage("image");
        if (image.Mat.Empty() || image.Width < 1 || image.Height < 1)
            throw new InvalidOperationException("defect.dataset requires a non-empty image.");

        // 可选源：预处理图 / mask / 轮廓，一并写入样本包。
        VisionImage? preprocessImage = context.TryGetValue("preprocessImage", out var preVal) && preVal.Value is VisionImage pre ? pre : null;
        VisionImage? maskImage = context.TryGetValue("mask", out var maskVal) && maskVal.Value is VisionImage mask ? mask : null;
        IReadOnlyList<VisionContour>? contours = context.TryGetValue("contours", out var contourVal) && contourVal.Value is IReadOnlyList<VisionContour> cl ? cl : null;

        var dataset = (node.GetString("dataset", "defect-samples") ?? "defect-samples").Trim();
        if (dataset.Length is 0 or > 64 || dataset.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("defect.dataset dataset name must be 1..64 characters without invalid file name characters.");
        var datasetVersion = (node.GetString("datasetVersion", "1") ?? "1").Trim();
        if (datasetVersion.Length is 0 or > 32)
            throw new InvalidOperationException("defect.dataset datasetVersion must be 1..32 characters.");
        var directory = (node.GetString("directory", "artifacts/defect-samples") ?? "artifacts/defect-samples").Trim();
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidOperationException("defect.dataset directory is required.");

        // 样本类别：defect / good / uncertain
        var sampleKind = (node.GetString("sampleKind", "defect") ?? "defect").Trim().ToLowerInvariant();
        if (sampleKind is not ("defect" or "good" or "uncertain"))
            throw new InvalidOperationException("defect.dataset sampleKind must be defect, good or uncertain.");
        var annotationStatus = (node.GetString("annotationStatus", "unlabeled") ?? "unlabeled").Trim().ToLowerInvariant();
        if (annotationStatus is not ("unlabeled" or "labeled" or "reviewed" or "rejected" or "needs-review"))
            throw new InvalidOperationException("defect.dataset annotationStatus must be unlabeled, labeled, reviewed, rejected or needs-review.");

        // 难例自动收集：置信度处于灰区或被标记复核时自动收集为难例样本
        var autoCollectHardSamples = node.GetBool("autoCollectHardSamples", false);
        var hardSampleConfidenceMin = node.GetDouble("hardSampleConfidenceMin", 0.35);
        var hardSampleConfidenceMax = node.GetDouble("hardSampleConfidenceMax", 0.75);
        if (!double.IsFinite(hardSampleConfidenceMin) || hardSampleConfidenceMin is < 0 or > 1)
            throw new InvalidOperationException("defect.dataset hardSampleConfidenceMin must be within 0..1.");
        if (!double.IsFinite(hardSampleConfidenceMax) || hardSampleConfidenceMax is < 0 or > 1 || hardSampleConfidenceMax < hardSampleConfidenceMin)
            throw new InvalidOperationException("defect.dataset hardSampleConfidenceMax must be within [hardSampleConfidenceMin, 1].");
        var flagForReview = node.GetBool("flagForReview", false)
            || (context.TryGetValue("flaggedForReview", out var flagVal) && flagVal.Value is bool fb && fb);
        var hardSampleKind = (node.GetString("hardSampleKind", "uncertain") ?? "uncertain").Trim().ToLowerInvariant();
        if (hardSampleKind is not ("uncertain" or "defect"))
            throw new InvalidOperationException("defect.dataset hardSampleKind must be uncertain or defect.");

        // 配方 / 相机 / 工艺元数据
        var recipeVersion = node.GetString("recipeVersion", "") ?? "";
        var recipeName = node.GetString("recipeName", "") ?? "";
        var cameraId = node.GetString("cameraId", "") ?? "";
        var cameraModel = node.GetString("cameraModel", "") ?? "";
        var lensModel = node.GetString("lensModel", "") ?? "";
        var exposureUs = node.GetDouble("exposureUs", 0);
        var gainDb = node.GetDouble("gainDb", 0);
        var desensitizePaths = node.GetBool("desensitizePaths", true);
        var skipDuplicateHash = node.GetBool("skipDuplicateHash", true);
        var nodeParametersJson = node.GetString("nodeParametersJson", "") ?? "";

        var maxSamples = node.GetInt("maxSamples", 50);
        if (maxSamples is < 1 or > 10000) throw new InvalidOperationException("defect.dataset maxSamples must be within 1..10000.");
        var maxDatasetSamples = node.GetInt("maxDatasetSamples", 5000);
        if (maxDatasetSamples is < 1 or > 100000)
            throw new InvalidOperationException("defect.dataset maxDatasetSamples must be within 1..100000.");
        var maxDatasetBytes = node.GetDouble("maxDatasetBytes", 1_073_741_824);
        if (!double.IsFinite(maxDatasetBytes) || maxDatasetBytes is < 1_048_576 or > 1_099_511_627_776)
            throw new InvalidOperationException("defect.dataset maxDatasetBytes must be within 1 MiB..1 TiB.");
        var quotaPolicy = (node.GetString("quotaPolicy", "reject") ?? "reject").Trim().ToLowerInvariant();
        if (quotaPolicy is not ("reject" or "stop"))
            throw new InvalidOperationException("defect.dataset quotaPolicy must be reject or stop.");
        var cropPolicy = (node.GetString("cropPolicy", "clamp") ?? "clamp").Trim().ToLowerInvariant();
        if (cropPolicy is not ("clamp" or "skip-clipped"))
            throw new InvalidOperationException("defect.dataset cropPolicy must be clamp or skip-clipped.");
        // 追加写默认不做历史样本全量重哈希（避免随数据集增长线性拖慢检测节拍）；
        // 完整性校验交给后台维护任务（VerifyDatasetIntegrity）或显式开启 verifyExistingChecksums。
        var verifyExistingChecksums = node.GetBool("verifyExistingChecksums", false);
        var diskSpacePolicy = (node.GetString("diskSpacePolicy", "warn") ?? "warn").Trim().ToLowerInvariant();
        if (diskSpacePolicy is not ("warn" or "reject" or "off"))
            throw new InvalidOperationException("defect.dataset diskSpacePolicy must be warn, reject or off.");
        var minFreeDiskBytes = node.GetDouble("minFreeDiskBytes", 536_870_912); // 默认 512 MiB
        if (!double.IsFinite(minFreeDiskBytes) || minFreeDiskBytes < 0)
            throw new InvalidOperationException("defect.dataset minFreeDiskBytes must be finite and non-negative.");
        var includeSourceGeometry = node.GetBool("includeSourceGeometry", true);
        var includeAbsolutePath = node.GetBool("includeAbsolutePath", true);
        var sampling = (node.GetString("samplingStrategy", "detection-order") ?? "detection-order").Trim().ToLowerInvariant();
        if (sampling is not ("detection-order" or "class-stratified" or "severity"))
            throw new InvalidOperationException("defect.dataset samplingStrategy must be detection-order, class-stratified or severity.");
        var margin = node.GetInt("cropMarginPx", 4);
        if (margin is < 0 or > 512) throw new InvalidOperationException("defect.dataset cropMarginPx must be within 0..512.");
        var format = (node.GetString("format", "png") ?? "png").Trim().ToLowerInvariant();
        if (format is not ("png" or "jpg")) throw new InvalidOperationException("defect.dataset format must be png or jpg.");
        var quality = node.GetInt("jpegQuality", 92);
        if (quality is < 1 or > 100) throw new InvalidOperationException("defect.dataset jpegQuality must be within 1..100.");
        var conflict = (node.GetString("conflictPolicy", "suffix") ?? "suffix").Trim().ToLowerInvariant();
        if (conflict is not ("suffix" or "overwrite" or "skip"))
            throw new InvalidOperationException("defect.dataset conflictPolicy must be suffix, overwrite or skip.");

        var workingDirectory = Path.GetFullPath(Directory.GetCurrentDirectory());
        var root = WorkspacePathSecurity.ResolveRoot(directory, workingDirectory);
        Directory.CreateDirectory(root);

        // 磁盘容量预警/保护：写入前检查可用空间，避免把磁盘写满。
        long diskFreeBytes = -1;
        try
        {
            var pathRoot = Path.GetPathRoot(root);
            if (!string.IsNullOrEmpty(pathRoot)) diskFreeBytes = new DriveInfo(pathRoot).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 无法读取容量时按未知处理，不阻断写入。
        }
        var diskSpaceWarning = false;
        if (diskSpacePolicy != "off" && diskFreeBytes >= 0 && diskFreeBytes < (long)minFreeDiskBytes)
        {
            if (diskSpacePolicy == "reject")
                throw new InvalidOperationException($"defect.dataset stage=disk-space-low: freeBytes={diskFreeBytes}, minFreeDiskBytes={(long)minFreeDiskBytes}; free disk space before writing samples.");
            diskSpaceWarning = true;
        }

        var lockPath = Path.Combine(root, ".defect-dataset.lock");
        using var directoryLock = AcquireDirectoryLock(lockPath);
        var indexPath = Path.Combine(root, "index.json");
        var existing = LoadIndex(root, indexPath, dataset, conflict == "overwrite", verifyExistingChecksums, out var existingBytes);
        // 去重：已有样本的 contentHash / sha256 集合，防止同一图像重复保存。
        var existingHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sample in existing.Samples)
        {
            if (!string.IsNullOrWhiteSpace(sample.Sha256)) existingHashes.Add(sample.Sha256);
            if (!string.IsNullOrWhiteSpace(sample.ContentHash)) existingHashes.Add(sample.ContentHash!);
        }
        var existingSampleCount = conflict == "overwrite" ? 0 : existing.Samples.Count;
        if (conflict != "overwrite" && existingSampleCount >= maxDatasetSamples && quotaPolicy == "reject")
            throw new InvalidOperationException($"defect.dataset stage=dataset-sample-quota: existingSamples={existingSampleCount}, maxDatasetSamples={maxDatasetSamples}; prune the dataset or raise the quota.");
        var datasetBytes = conflict == "overwrite" ? 0L : existingBytes;

        var extension = format == "png" ? ".png" : ".jpg";
        var hardSampleReasonsByIndex = new Dictionary<int, string>();
        var candidateDetections = detections;
        if (autoCollectHardSamples)
        {
            var hardList = new List<VisionDetection>();
            foreach (var d in detections)
            {
                var reasons = new List<string>(3);
                if (flagForReview) reasons.Add("flagged-for-review");
                if (d.Confidence is { } conf && conf >= hardSampleConfidenceMin && conf <= hardSampleConfidenceMax)
                    reasons.Add("uncertain-confidence");
                if (d.ClassId is null or 0)
                    reasons.Add("unknown-class");
                if (reasons.Count > 0)
                {
                    hardList.Add(d);
                    hardSampleReasonsByIndex[d.Index] = string.Join(",", reasons);
                }
            }
            candidateDetections = hardList.ToArray();
        }
        var effectiveSampleKind = autoCollectHardSamples ? hardSampleKind : sampleKind;
        var effectiveAnnotationStatus = autoCollectHardSamples && annotationStatus == "unlabeled" ? "needs-review" : annotationStatus;

        var selected = sampling switch
        {
            "severity" => candidateDetections.OrderByDescending(d => d.Area).ThenBy(d => d.Index),
            "class-stratified" => Stratify(candidateDetections),
            _ => candidateDetections
        };
        var selectedDetections = selected.Take(maxSamples).ToArray();
        var unexportedCount = candidateDetections.Length - selectedDetections.Length;
        Cv2.ImEncode(".png", image.Mat, out var sourceBytes);
        var sourceHash = Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant();
        var samples = new List<object>();
        var indexSamples = new List<DatasetIndexSample>();
        var saved = 0;
        var skipped = 0;
        var clippedSkipped = 0;
        var duplicateSkipped = 0;
        var quotaStopped = false;
        string? stagingDirectory = null;
        string? generationDirectory = null;
        try
        {
            if (conflict == "overwrite")
            {
                var generation = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
                stagingDirectory = Path.Combine(root, $".staging-{Guid.NewGuid():N}");
                generationDirectory = Path.Combine(root, "generations", generation);
                Directory.CreateDirectory(stagingDirectory);
            }

            foreach (var detection in selectedDetections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (existingSampleCount + saved >= maxDatasetSamples)
                {
                    if (quotaPolicy == "reject")
                        throw new InvalidOperationException($"defect.dataset stage=dataset-sample-quota: existingSamples={existingSampleCount}, newSamples={saved}, maxDatasetSamples={maxDatasetSamples}; no index was modified.");
                    quotaStopped = true;
                    break;
                }
                if (datasetBytes >= (long)maxDatasetBytes)
                {
                    if (quotaPolicy == "reject")
                        throw new InvalidOperationException($"defect.dataset stage=dataset-byte-quota: existingBytes={existingBytes}, newBytes={datasetBytes - (conflict == "overwrite" ? 0 : existingBytes)}, maxDatasetBytes={(long)maxDatasetBytes}; no index was modified.");
                    quotaStopped = true;
                    break;
                }
                var requestedX = (int)Math.Floor(detection.BoundingBox.X) - margin;
                var requestedY = (int)Math.Floor(detection.BoundingBox.Y) - margin;
                var requestedWidth = (int)Math.Ceiling(detection.BoundingBox.Width) + margin * 2;
                var requestedHeight = (int)Math.Ceiling(detection.BoundingBox.Height) + margin * 2;
                var x = Math.Clamp(requestedX, 0, Math.Max(0, image.Width - 1));
                var y = Math.Clamp(requestedY, 0, Math.Max(0, image.Height - 1));
                var width = Math.Clamp(requestedWidth, 1, image.Width - x);
                var height = Math.Clamp(requestedHeight, 1, image.Height - y);
                var overflow = new { left = Math.Max(0, -requestedX), top = Math.Max(0, -requestedY), right = Math.Max(0, requestedX + requestedWidth - image.Width), bottom = Math.Max(0, requestedY + requestedHeight - image.Height) };
                if (cropPolicy == "skip-clipped" && (overflow.left > 0 || overflow.top > 0 || overflow.right > 0 || overflow.bottom > 0))
                {
                    clippedSkipped++;
                    continue;
                }
                using var crop = new Mat(image.Mat, new Rect(x, y, width, height));
                using var owned = crop.Clone();

                var baseName = $"{dataset}_{detection.Index:D4}";
                var fileName = baseName + extension;
                var relativeFile = fileName;
                var targetPath = Path.Combine(root, fileName);
                if (conflict == "overwrite")
                {
                    targetPath = Path.Combine(stagingDirectory!, fileName);
                    relativeFile = Path.GetRelativePath(root, Path.Combine(generationDirectory!, fileName)).Replace('\\', '/');
                }
                else if (File.Exists(targetPath))
                {
                    if (conflict == "skip") { skipped++; continue; }
                    var counter = 1;
                    do
                    {
                        fileName = $"{baseName}_{counter:D2}{extension}";
                        targetPath = Path.Combine(root, fileName);
                        counter++;
                    } while (File.Exists(targetPath) && counter < 1000);
                    relativeFile = fileName;
                }

                ImageEncodingParam[] parameters = format == "jpg"
                    ? [new ImageEncodingParam(ImwriteFlags.JpegQuality, quality)]
                    : [new ImageEncodingParam(ImwriteFlags.PngCompression, 3)];
                Cv2.ImEncode(extension, owned, out var bytes, parameters);
                var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

                // 同一图像重复保存：内容哈希命中索引时跳过（默认开启）。
                if (skipDuplicateHash && conflict != "overwrite" && existingHashes.Contains(hash))
                {
                    duplicateSkipped++;
                    continue;
                }
                if (datasetBytes + bytes.Length > (long)maxDatasetBytes)
                {
                    if (quotaPolicy == "reject")
                        throw new InvalidOperationException($"defect.dataset stage=dataset-byte-quota: existingBytes={existingBytes}, newBytes={datasetBytes - (conflict == "overwrite" ? 0 : existingBytes) + bytes.Length}, maxDatasetBytes={(long)maxDatasetBytes}; no index was modified.");
                    quotaStopped = true;
                    break;
                }
                WriteFileAtomically(targetPath, bytes, overwrite: false);
                saved++;
                datasetBytes += bytes.Length;
                existingHashes.Add(hash);
                indexSamples.Add(new DatasetIndexSample
                {
                    File = relativeFile.Replace('\\', '/'), Sha256 = hash, ContentHash = hash,
                    Width = width, Height = height, SampleKind = effectiveSampleKind
                });

                hardSampleReasonsByIndex.TryGetValue(detection.Index, out var hardReason);

                // 附属文件：预处理图 / mask / 轮廓 JSON / 元数据 JSON
                var sidecarMeta = new Dictionary<string, object?>
                {
                    ["image"] = new { file = Path.GetFileName(targetPath), sha256 = hash, width, height, format },
                    ["mask"] = (object?)null,
                    ["annotation"] = new
                    {
                        status = effectiveAnnotationStatus,
                        sampleKind = effectiveSampleKind,
                        classId = detection.ClassId,
                        isHardSample = hardReason is not null,
                        hardSampleReason = hardReason
                    },
                    ["recipe"] = new { name = recipeName, version = recipeVersion, nodeParametersJson = desensitizePaths ? Desensitize(nodeParametersJson) : nodeParametersJson },
                    ["camera"] = new
                    {
                        id = cameraId, model = cameraModel, lens = lensModel,
                        exposureUs, gainDb,
                        // 从图像元数据兜底
                        exposureFromMeta = image.Metadata.TryGetValue("exposureUs", out var e) ? e : null,
                        gainFromMeta = image.Metadata.TryGetValue("gainDb", out var g) ? g : null
                    },
                    ["result"] = new
                    {
                        detectionIndex = detection.Index,
                        area = detection.Area,
                        confidence = detection.Confidence,
                        classId = detection.ClassId
                    },
                    ["datasetVersion"] = datasetVersion
                };

                // 附属写盘：preprocess / mask / contours
                var sidecarFiles = new Dictionary<string, string>();
                if (preprocessImage is not null && !preprocessImage.Mat.Empty())
                {
                    using var pCrop = new Mat(preprocessImage.Mat, new Rect(x, y, width, height));
                    Cv2.ImEncode(".png", pCrop, out var pBytes);
                    var pName = $"{baseName}_pre.png";
                    var pPath = conflict == "overwrite" ? Path.Combine(stagingDirectory!, pName) : Path.Combine(root, pName);
                    WriteFileAtomically(pPath, pBytes, overwrite: false);
                    sidecarFiles["preprocess"] = pName;
                }
                if (maskImage is not null && !maskImage.Mat.Empty())
                {
                    using var mCrop = new Mat(maskImage.Mat, new Rect(x, y, width, height));
                    Cv2.ImEncode(".png", mCrop, out var mBytes);
                    var mName = $"{baseName}_mask.png";
                    var mPath = conflict == "overwrite" ? Path.Combine(stagingDirectory!, mName) : Path.Combine(root, mName);
                    WriteFileAtomically(mPath, mBytes, overwrite: false);
                    sidecarFiles["mask"] = mName;
                    sidecarMeta["mask"] = new { file = mName, sha256 = Convert.ToHexString(SHA256.HashData(mBytes)).ToLowerInvariant() };
                }
                if (contours is not null)
                {
                    var cName = $"{baseName}_contours.json";
                    var contourPayload = contours
                        .Take(200)
                        .Select(c => new { c.Index, c.Area, c.Perimeter, points = c.Points.Take(512).Select(p => new { x = p.X, y = p.Y }).ToArray() })
                        .ToArray();
                    var cBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(contourPayload));
                    var cPath = conflict == "overwrite" ? Path.Combine(stagingDirectory!, cName) : Path.Combine(root, cName);
                    WriteFileAtomically(cPath, cBytes, overwrite: true);
                    sidecarFiles["contours"] = cName;
                }

                var sampleRecord = new Dictionary<string, object?>
                {
                    ["id"] = $"{dataset}#{detection.Index}",
                    ["file"] = Path.GetFileName(targetPath),
                    ["sha256"] = hash,
                    ["sourceSha256"] = sourceHash,
                    ["sourceWidth"] = image.Width,
                    ["sourceHeight"] = image.Height,
                    ["sampleKind"] = effectiveSampleKind,
                    ["annotationStatus"] = effectiveAnnotationStatus,
                    ["isHardSample"] = hardSampleReasonsByIndex.ContainsKey(detection.Index),
                    ["hardSampleReason"] = hardSampleReasonsByIndex.TryGetValue(detection.Index, out var hr) ? hr : null,
                    ["datasetVersion"] = datasetVersion,
                    ["recipeVersion"] = recipeVersion,
                    ["sidecar"] = sidecarFiles,
                    ["requestedCrop"] = new { x = requestedX, y = requestedY, width = requestedWidth, height = requestedHeight },
                    ["crop"] = new { x, y, width, height },
                    ["clippedOverflow"] = overflow,
                    ["cropContract"] = "intersect-with-image; no padding",
                    ["cropWidth"] = width,
                    ["cropHeight"] = height,
                    ["classId"] = detection.ClassId,
                    ["metadataPolicy"] = includeSourceGeometry ? "full" : "desensitized"
                };
                var rawPath = conflict == "overwrite" ? Path.Combine(root, relativeFile) : targetPath;
                if (includeAbsolutePath)
                    sampleRecord["path"] = desensitizePaths ? DesensitizePath(rawPath) : rawPath.Replace('\\', '/');
                if (includeSourceGeometry)
                {
                    sampleRecord["area"] = Math.Round(detection.Area, 2);
                    sampleRecord["x"] = Math.Round(detection.X, 2);
                    sampleRecord["y"] = Math.Round(detection.Y, 2);
                    sampleRecord["width"] = Math.Round(detection.Width, 2);
                    sampleRecord["height"] = Math.Round(detection.Height, 2);
                }
                // 结构化包（image/mask/annotation/recipe/camera/result/datasetVersion）
                sampleRecord["bundle"] = sidecarMeta;
                samples.Add(sampleRecord);
            }

            if (conflict == "overwrite" && saved > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(generationDirectory!)!);
                Directory.Move(stagingDirectory!, generationDirectory!);
                stagingDirectory = null;
            }

            if (saved > 0)
            {
                var nextSamples = conflict == "overwrite" ? indexSamples : existing.Samples.Concat(indexSamples).ToList();
                var nextIndex = new DatasetIndex
                {
                    SchemaVersion = IndexSchemaVersion, Dataset = dataset, DatasetVersion = datasetVersion, Samples = nextSamples
                };
                WriteIndexAtomically(indexPath, nextIndex);
            }
        }
        catch
        {
            if (stagingDirectory is not null) TryDeleteDirectory(stagingDirectory);
            throw;
        }

        skipped = detections.Length - saved;
        var hardSampleCount = autoCollectHardSamples ? saved : 0;
        timer.Stop();
        var diagnostics = CoordinateValidation.Diagnostics(
            Type, ("savedCount", saved), ("skippedCount", skipped), ("inputCount", detections.Length),
            ("unexportedCount", unexportedCount), ("samplingStrategy", sampling),
            ("selectedDetectionIndices", selectedDetections.Select(d => d.Index).ToArray()),
            ("cropContract", "intersect-with-image; no padding"),
            ("dataset", dataset), ("datasetVersion", datasetVersion), ("directory", root), ("format", format), ("maxSamples", maxSamples),
            ("cropMarginPx", margin), ("conflictPolicy", conflict), ("exclusiveDirectory", true),
            ("indexValidated", existing.Samples.Count > 0 || !File.Exists(indexPath)),
            ("maxDatasetSamples", maxDatasetSamples), ("maxDatasetBytes", (long)maxDatasetBytes),
            ("existingSampleCount", existingSampleCount), ("datasetSampleCount", existingSampleCount + saved),
            ("existingBytes", existingBytes), ("datasetBytes", datasetBytes),
            ("verifyExistingChecksums", verifyExistingChecksums),
            ("diskSpacePolicy", diskSpacePolicy), ("diskFreeBytes", diskFreeBytes), ("diskSpaceWarning", diskSpaceWarning),
            ("quotaPolicy", quotaPolicy), ("quotaStopped", quotaStopped),
            ("cropPolicy", cropPolicy), ("clippedSkippedCount", clippedSkipped),
            ("duplicateSkippedCount", duplicateSkipped), ("skipDuplicateHash", skipDuplicateHash),
            ("sampleKind", effectiveSampleKind), ("annotationStatus", effectiveAnnotationStatus),
            ("autoCollectHardSamples", autoCollectHardSamples), ("hardSampleCount", hardSampleCount),
            ("hardSampleConfidenceMin", hardSampleConfidenceMin), ("hardSampleConfidenceMax", hardSampleConfidenceMax),
            ("flagForReview", flagForReview),
            ("recipeVersion", recipeVersion), ("cameraId", cameraId), ("exposureUs", exposureUs), ("gainDb", gainDb),
            ("desensitizePaths", desensitizePaths),
            ("includeSourceGeometry", includeSourceGeometry), ("includeAbsolutePath", includeAbsolutePath),
            ("hashValidation", verifyExistingChecksums ? "full-streaming-recheck" : "deferred; run VerifyDatasetIntegrity in maintenance"),
            ("elapsedMs", timer.Elapsed.TotalMilliseconds));

        return ValueTask.FromResult(new NodeExecutorResult(
            new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["directory"] = VisionValue.String(root.Replace('\\', '/')),
                ["savedCount"] = VisionValue.Integer(saved),
                ["skippedCount"] = VisionValue.Integer(skipped),
                ["unexportedCount"] = VisionValue.Integer(unexportedCount),
                ["samplesJson"] = VisionValue.String(JsonSerializer.Serialize(samples)),
                ["datasetVersion"] = VisionValue.String(datasetVersion),
                ["recipeVersion"] = VisionValue.String(recipeVersion),
                ["sampleKind"] = VisionValue.String(effectiveSampleKind),
                ["annotationStatus"] = VisionValue.String(effectiveAnnotationStatus),
                ["hardSampleCount"] = VisionValue.Integer(hardSampleCount),
                ["autoCollectHardSamples"] = VisionValue.Boolean(autoCollectHardSamples),
                ["duplicateSkippedCount"] = VisionValue.Integer(duplicateSkipped),
                ["existingChecksumsVerified"] = VisionValue.Boolean(verifyExistingChecksums),
                ["diskFreeBytes"] = VisionValue.Double(diskFreeBytes),
                ["diskSpaceWarning"] = VisionValue.Boolean(diskSpaceWarning),
                ["found"] = VisionValue.Boolean(saved > 0),
                ["quotaStopped"] = VisionValue.Boolean(quotaStopped),
                ["clippedSkippedCount"] = VisionValue.Integer(clippedSkipped),
                ["diagnostics"] = VisionValue.String(diagnostics)
            },
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["savedCount"] = saved, ["skippedCount"] = skipped, ["inputCount"] = detections.Length,
                ["unexportedCount"] = unexportedCount, ["samplingStrategy"] = sampling,
                ["selectedDetectionIndices"] = selectedDetections.Select(d => d.Index).ToArray(),
                ["dataset"] = dataset, ["datasetVersion"] = datasetVersion,
                ["directory"] = root.Replace('\\', '/'),
                ["format"] = format, ["conflictPolicy"] = conflict, ["exclusiveDirectory"] = true,
                ["datasetSampleCount"] = existingSampleCount + saved, ["datasetBytes"] = datasetBytes,
                ["verifyExistingChecksums"] = verifyExistingChecksums,
                ["existingChecksumsVerified"] = verifyExistingChecksums,
                ["diskFreeBytes"] = diskFreeBytes, ["diskSpaceWarning"] = diskSpaceWarning,
                ["quotaStopped"] = quotaStopped, ["clippedSkippedCount"] = clippedSkipped,
                ["duplicateSkippedCount"] = duplicateSkipped,
                ["sampleKind"] = effectiveSampleKind, ["annotationStatus"] = effectiveAnnotationStatus,
                ["autoCollectHardSamples"] = autoCollectHardSamples, ["hardSampleCount"] = hardSampleCount,
                ["recipeVersion"] = recipeVersion,
                ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
            }));
    }

    private static IEnumerable<VisionDetection> Stratify(IReadOnlyList<VisionDetection> detections)
    {
        var groups = detections.GroupBy(d => d.ClassId ?? 0).OrderBy(g => g.Key).ToArray();
        for (var position = 0; groups.Any(g => g.Count() > position); position++)
        foreach (var group in groups)
        {
            if (position >= group.Count()) continue;
            yield return group.ElementAt(position);
        }
    }

    /// <summary>设备/用户路径脱敏：盘符用户名段替换为 <user>，隐藏主机专属前缀。</summary>
    private static string DesensitizePath(string path)
    {
        var normalized = path.Replace('\\', '/');
        // Windows: C:/Users/<name>/... → C:/Users/<user>/...
        normalized = System.Text.RegularExpressions.Regex.Replace(
            normalized, @"(?i)(/Users/|/home/)[^/]+", "$1<user>");
        // UNC / 设备序列号段
        normalized = System.Text.RegularExpressions.Regex.Replace(
            normalized, @"(?i)(/dev/)[^/]+", "$1<device>");
        return normalized;
    }

    private static string DesensitizePaths(string path, bool enabled)
        => enabled ? DesensitizePath(path) : path;

    private static string Desensitize(string text)
        => string.IsNullOrEmpty(text) ? text : DesensitizePath(text);

    private static FileStream AcquireDirectoryLock(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("defect.dataset could not acquire exclusive access to the output directory.", ex);
        }
    }

    private static DatasetIndex LoadIndex(string root, string indexPath, string dataset, bool requireIndexForOverwrite,
        bool verifyHashes, out long existingBytes)
    {
        existingBytes = 0;
        if (!File.Exists(indexPath))
        {
            if (requireIndexForOverwrite && Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
                    .Any(path => !Path.GetFileName(path).Equals(".defect-dataset.lock", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("defect.dataset overwrite requires a valid index.json before replacing an existing dataset directory.");
            return new DatasetIndex { SchemaVersion = IndexSchemaVersion, Dataset = dataset, Samples = [] };
        }

        DatasetIndex index;
        try
        {
            index = JsonSerializer.Deserialize<DatasetIndex>(File.ReadAllText(indexPath), IndexJson)
                ?? throw new JsonException("empty payload");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("defect.dataset index.json is invalid; overwrite/append refused.", ex);
        }
        // schema 1（旧）与 2（本版：datasetVersion/sampleKind/ContentHash）都可读；写出统一升到 2。
        if (index.SchemaVersion is < 1 or > IndexSchemaVersion || !string.Equals(index.Dataset, dataset, StringComparison.Ordinal))
            throw new InvalidOperationException("defect.dataset index.json schema or dataset name does not match; retrain/re-export the dataset explicitly.");
        if (string.IsNullOrWhiteSpace(index.DatasetVersion)) index.DatasetVersion = "1";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sample in index.Samples)
        {
            if (string.IsNullOrWhiteSpace(sample.File) || !seen.Add(sample.File) ||
                sample.Sha256.Length != 64 || sample.Width <= 0 || sample.Height <= 0)
                throw new InvalidOperationException("defect.dataset index.json contains an invalid or duplicate sample record.");
            var path = WorkspacePathSecurity.ResolveRelative(root, sample.File, "dataset index sample");
            if (!File.Exists(path))
                throw new InvalidOperationException($"defect.dataset index references missing sample '{sample.File}'.");
            var info = new FileInfo(path);
            // 追加路径默认只做存在性检查 + 大小统计（stat，不读取文件内容），避免随数据集增长线性拖慢写入；
            // 全量重哈希仅在 verifyExistingChecksums=true 或后台维护任务（VerifyDatasetIntegrity）中执行。
            if (verifyHashes)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), sample.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"defect.dataset index hash mismatch for sample '{sample.File}'.");
            }
            existingBytes += info.Length;
        }
        return index;
    }

    /// <summary>
    /// 后台维护：对数据集执行一次全量完整性校验（重新计算每个样本 SHA256）。
    /// 与检测写入解耦，供维护任务/离线工具在低峰期调用，避免全量校验拖慢检测节拍。
    /// </summary>
    public static DatasetIntegrityReport VerifyDatasetIntegrity(string rootDirectory, string dataset)
    {
        var root = Path.GetFullPath(rootDirectory);
        var indexPath = Path.Combine(root, "index.json");
        if (!File.Exists(indexPath))
            return new DatasetIntegrityReport(dataset, 0, 0, 0, ["index.json not found"]);
        var index = JsonSerializer.Deserialize<DatasetIndex>(File.ReadAllText(indexPath), IndexJson)
            ?? throw new InvalidOperationException("defect.dataset index.json is empty.");
        if (!string.Equals(index.Dataset, dataset, StringComparison.Ordinal))
            throw new InvalidOperationException($"defect.dataset index.json dataset '{index.Dataset}' does not match '{dataset}'.");
        var verified = 0; long bytes = 0;
        var failures = new List<string>();
        foreach (var sample in index.Samples)
        {
            try
            {
                var path = WorkspacePathSecurity.ResolveRelative(root, sample.File, "dataset index sample");
                if (!File.Exists(path)) { failures.Add($"{sample.File}: missing"); continue; }
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
                var actual = Convert.ToHexString(SHA256.HashData(stream));
                if (string.Equals(actual, sample.Sha256, StringComparison.OrdinalIgnoreCase)) verified++;
                else failures.Add($"{sample.File}: hash mismatch");
                bytes += new FileInfo(path).Length;
            }
            catch (IOException ex) { failures.Add($"{sample.File}: {ex.Message}"); }
        }
        return new DatasetIntegrityReport(dataset, index.Samples.Count, verified, bytes, failures);
    }

    public sealed record DatasetIntegrityReport(string Dataset, int SampleCount, int VerifiedCount, long TotalBytes, IReadOnlyList<string> Failures);

    private static void WriteFileAtomically(string path, byte[] bytes, bool overwrite)
    {
        var temp = SaveImageNode.CreateTempPath(path);
        try
        {
            File.WriteAllBytes(temp, bytes);
            SaveImageNode.Commit(temp, path, overwrite);
        }
        finally
        {
            SaveImageNode.TryDelete(temp);
        }
    }

    private static void WriteIndexAtomically(string path, DatasetIndex index)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(index, IndexJson));
        WriteFileAtomically(path, bytes, overwrite: true);
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { /* preserve the original failure */ }
    }
}
