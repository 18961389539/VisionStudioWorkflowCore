using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 多图拼接（image.stitch）。
/// 支持特征匹配（OpenCV Stitcher）和已知外参单应矩阵（extrinsics）两种模式，
/// 输出拼接矩阵、重叠区域、拼接缝、拼接误差、亮度和颜色补偿、大图分块与多相机时间同步检查。
/// </summary>
public sealed class ImageStitchNode : IVisionNodeExecutor
{
    public string Type => "image.stitch";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = node.GetString("mode", "panorama").Trim().ToLowerInvariant();
        if (mode is not ("panorama" or "scans"))
            throw new InvalidOperationException("image.stitch mode must be panorama or scans.");
        var sourceMode = node.GetString("sourceMode", "images").Trim().ToLowerInvariant();
        if (sourceMode is not ("images" or "frameset"))
            throw new InvalidOperationException("image.stitch sourceMode must be images or frameSet.");
        var registrationMode = node.GetString("registrationMode", "feature").Trim().ToLowerInvariant();
        if (registrationMode is not ("feature" or "extrinsics"))
            throw new InvalidOperationException("image.stitch registrationMode must be feature or extrinsics.");
        var exposureCompensation = node.GetString("exposureCompensation", "gain").Trim().ToLowerInvariant();
        if (exposureCompensation is not ("none" or "gain" or "channels"))
            throw new InvalidOperationException("image.stitch exposureCompensation must be none, gain or channels.");
        var enableTiling = node.GetBool("enableTiling", false);
        var tileSize = ProtocolFraming.RequireRange(node.GetInt("tileSize", 2048), 256, 8192, "image.stitch tileSize");

        var timestampPolicy = node.GetString("timestampPolicy", "ignore").Trim().ToLowerInvariant();
        if (timestampPolicy is not ("ignore" or "warn" or "fail"))
            throw new InvalidOperationException("image.stitch timestampPolicy must be ignore, warn or fail.");
        var maxTimestampSkewUs = node.GetDouble("maxTimestampSkewUs", 0);
        if (!double.IsFinite(maxTimestampSkewUs) || maxTimestampSkewUs < 0)
            throw new InvalidOperationException("image.stitch maxTimestampSkewUs must be >= 0.");
        var minOverlapRatio = node.GetDouble("minOverlapRatio", 0.05);
        if (!double.IsFinite(minOverlapRatio) || minOverlapRatio is < 0 or > 1)
            throw new InvalidOperationException("image.stitch minOverlapRatio must be within 0..1.");
        var maxStitchError = node.GetDouble("maxStitchError", 50.0);
        if (!double.IsFinite(maxStitchError) || maxStitchError < 0)
            throw new InvalidOperationException("image.stitch maxStitchError must be >= 0.");

        var maxInputPixels = node.GetInt("maxInputPixels", 64_000_000);
        if (maxInputPixels is < 1 or > 500_000_000)
            throw new InvalidOperationException("image.stitch maxInputPixels must be within 1..500000000.");
        var maxOutputPixels = node.GetInt("maxOutputPixels", 64_000_000);
        if (maxOutputPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("image.stitch maxOutputPixels must be within 1000..500000000.");
        var maxPairRetries = node.GetInt("maxPairRetries", 8);
        if (maxPairRetries is < 0 or > 64)
            throw new InvalidOperationException("image.stitch maxPairRetries must be within 0..64.");
        var pairDiagnosticBudgetMs = node.GetDouble("pairDiagnosticBudgetMs", 2000);
        if (!double.IsFinite(pairDiagnosticBudgetMs) || pairDiagnosticBudgetMs is < 0 or > 60_000)
            throw new InvalidOperationException("image.stitch pairDiagnosticBudgetMs must be 0 (off) or within 1..60000.");
        var portPolicy = node.GetString("portPolicy", "reject").Trim().ToLowerInvariant();
        if (portPolicy is not ("reject" or "compact"))
            throw new InvalidOperationException("image.stitch portPolicy must be reject or compact.");
        var cameraOrderMode = node.GetString("cameraOrderMode", "all").Trim().ToLowerInvariant();
        if (cameraOrderMode is not ("all" or "subset"))
            throw new InvalidOperationException("image.stitch cameraOrderMode must be all or subset.");

        var images = CollectImages(context, node, sourceMode, portPolicy, cameraOrderMode,
            out var inputSources, out var cameraIds, out var cameraOrder, out var frameSet);
        if (images.Count < 2)
            throw new InvalidOperationException(sourceMode == "frameset"
                ? "image.stitch requires at least two camera images in the FrameSet."
                : "image.stitch requires at least two connected images (image1 and image2).");

        var channels = images[0].Mat.Channels();
        if (channels is not (1 or 3))
            throw new InvalidOperationException($"image.stitch supports 1 or 3 channel images; received {channels}.");
        long totalPixels = 0;
        foreach (var image in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (image.Mat.Empty())
                throw new InvalidOperationException("image.stitch does not accept empty input images.");
            if (image.Mat.Depth() != MatType.CV_8U)
                throw new InvalidOperationException("image.stitch requires 8-bit images; convert 16-bit or float sources first.");
            if (image.Mat.Channels() != channels)
                throw new InvalidOperationException("image.stitch inputs must all use the same channel count.");
            totalPixels += (long)image.Width * image.Height;
        }
        if (totalPixels > maxInputPixels)
            throw new InvalidOperationException(
                $"image.stitch inputs total {totalPixels} pixels above maxInputPixels={maxInputPixels}; downscale upstream or raise the budget.");

        var warnings = new List<string>();
        double? timestampSkewUs = null;
        string timestampStatus = "notApplicable";
        if (frameSet is not null)
        {
            timestampSkewUs = ComputeEffectiveTimestampSkewUs(frameSet);
            var withinTol = frameSet.WithinTolerance && (maxTimestampSkewUs <= 0 || timestampSkewUs.Value <= maxTimestampSkewUs);
            timestampStatus = withinTol ? "withinTolerance" : "skewExceeded";
            if (!withinTol)
            {
                var msg = $"image.stitch.timestampSkewExceeded: FrameSet '{frameSet.GroupId}' skew={timestampSkewUs.Value:F2}us (withinTolerance={frameSet.WithinTolerance}, maxTimestampSkewUs={maxTimestampSkewUs:F2}us).";
                if (timestampPolicy == "fail")
                    throw new InvalidOperationException(msg);
                if (timestampPolicy == "warn")
                    warnings.Add(msg);
            }
        }

        var inputContracts = images.Select((image, index) => new
        {
            source = inputSources[index],
            cameraId = cameraIds.ElementAtOrDefault(index),
            order = index,
            width = image.Width,
            height = image.Height,
            channels = image.Mat.Channels(),
            depth = image.Mat.Depth().ToString(),
            pixels = (long)image.Width * image.Height
        }).ToArray();

        var copies = new List<Mat>(images.Count);
        Mat? panorama = null;
        Mat? overlapMaskMat = null;
        Mat? seamMaskMat = null;
        try
        {
            var singleChannel = channels == 1;
            foreach (var image in images)
            {
                cancellationToken.ThrowIfCancellationRequested();
                copies.Add(ImageStitchNodeAlgorithms.CloneForStitch(image.Mat, singleChannel));
            }

            List<double[,]> matrices;
            string stitchStatusStr;
            bool tiled = false;
            int tileCount = 1;
            double stitchError;
            List<object> overlapRegions;
            List<object> seamLines;

            if (registrationMode == "extrinsics")
            {
                matrices = ParseExtrinsics(node.GetString("extrinsicsJson", ""), images.Count);
                var extrinsic = ImageStitchNodeAlgorithms.StitchByExtrinsics(
                    copies, matrices, inputSources, exposureCompensation, enableTiling, tileSize, maxOutputPixels, cancellationToken);
                panorama = extrinsic.Panorama;
                overlapMaskMat = extrinsic.OverlapMask;
                seamMaskMat = extrinsic.SeamMask;
                overlapRegions = extrinsic.OverlapRegions;
                seamLines = extrinsic.SeamLines;
                stitchError = extrinsic.StitchError;
                tiled = extrinsic.Tiled;
                tileCount = extrinsic.TileCount;
                stitchStatusStr = "OK_Extrinsics";
            }
            else
            {
                var feature = ImageStitchNodeAlgorithms.StitchByFeatures(
                    copies, mode, inputSources, cameraIds, maxPairRetries, pairDiagnosticBudgetMs, cancellationToken);
                panorama = feature.Panorama;
                if (panorama is null)
                {
                    throw new InvalidOperationException(
                        $"image.stitch failed with {feature.Status}; check overlap, texture and ordering, or switch mode between panorama and scans. " +
                        $"Pair diagnostics: {feature.PairDiagnosticsJson} (attempted={feature.Attempted}, skipped={feature.Skipped}, budgetExhausted={feature.BudgetExhausted}).");
                }
                if (panorama.Empty())
                    throw new InvalidOperationException("image.stitch produced an empty panorama.");
                if ((long)panorama.Width * panorama.Height > maxOutputPixels)
                    throw new InvalidOperationException(
                        $"image.stitch.panoramaPixelBudgetExceeded: panorama is {panorama.Width}x{panorama.Height} ({(long)panorama.Width * panorama.Height} px), above maxOutputPixels={maxOutputPixels}; downscale inputs or raise the budget.");

                stitchStatusStr = feature.Status;
                var analysis = ImageStitchNodeAlgorithms.AnalyzeFeatureGeometry(copies, inputSources, panorama.Size());
                matrices = analysis.Matrices;
                overlapRegions = analysis.OverlapRegions;
                seamLines = analysis.SeamLines;
                overlapMaskMat = analysis.OverlapMask;
                seamMaskMat = analysis.SeamMask;
                stitchError = analysis.StitchError;
            }

            // Low-overlap & mismatch diagnostics
            foreach (var regionObj in overlapRegions)
            {
                var jsonElem = JsonSerializer.SerializeToElement(regionObj);
                if (jsonElem.TryGetProperty("overlapRatio", out var ratioProp))
                {
                    var ratio = ratioProp.GetDouble();
                    if (ratio < minOverlapRatio)
                        warnings.Add($"image.stitch.lowOverlap: pair overlapRatio={ratio:F4} is below minOverlapRatio={minOverlapRatio:F4}.");
                }
            }
            if (stitchError > maxStitchError)
                warnings.Add($"image.stitch.highStitchError: overlap RMSE={stitchError:F2} exceeds maxStitchError={maxStitchError:F2}; possible mismatch or exposure drift.");

            Mat? stitched = panorama;
            panorama = null;
            try
            {
                stitched = ImageStitchNodeAlgorithms.ConvertStitchOutput(stitched!, singleChannel);
                var result = VisionImage.Own(stitched!);
                stitched = null;
                var overlapImage = overlapMaskMat is not null ? VisionImage.Own(overlapMaskMat.Clone()) : null;
                var seamImage = seamMaskMat is not null ? VisionImage.Own(seamMaskMat.Clone()) : null;

                var inputContractsJson = JsonSerializer.Serialize(inputContracts);
                var cameraOrderJson = JsonSerializer.Serialize(cameraOrder);
                var pairDiagnosticsJson = JsonSerializer.Serialize(Enumerable.Range(0, Math.Max(0, images.Count - 1)).Select(index => new
                {
                    first = inputSources[index],
                    second = inputSources[index + 1],
                    firstCameraId = cameraIds.ElementAtOrDefault(index),
                    secondCameraId = cameraIds.ElementAtOrDefault(index + 1),
                    overlapOrHomography = registrationMode == "extrinsics" ? "known-extrinsics" : "estimated-by-opencv-stitcher"
                }).ToArray());
                var stitchMatricesJson = JsonSerializer.Serialize(matrices.Select((m, idx) => new
                {
                    index = idx,
                    source = inputSources[idx],
                    matrix = new[]
                    {
                        new[] { m[0, 0], m[0, 1], m[0, 2] },
                        new[] { m[1, 0], m[1, 1], m[1, 2] },
                        new[] { m[2, 0], m[2, 1], m[2, 2] }
                    }
                }).ToArray());
                var overlapRegionsJson = JsonSerializer.Serialize(overlapRegions);
                var seamLinesJson = JsonSerializer.Serialize(seamLines);

                timer.Stop();
                using var ctx = PreprocessContract.PrepareFromImage(context, node, Type, images[0],
                    new PreprocessOptions(AllowRoi: false, SpatialTransform: true, DefaultBackend: "opencv"),
                    cancellationToken: cancellationToken);
                return ValueTask.FromResult(NodeOutputContracts.CreateOwnedResult(result, () =>
                {
                    var diagnostics = CoordinateValidation.Diagnostics(
                        Type,
                        ("mode", mode),
                        ("registrationMode", registrationMode),
                        ("exposureCompensation", exposureCompensation),
                        ("tiled", tiled), ("tileCount", tileCount), ("tileSize", tileSize),
                        ("sourceMode", sourceMode),
                        ("inputCount", images.Count),
                        ("inputPixels", totalPixels),
                        ("inputSources", inputSources), ("cameraIds", cameraIds), ("cameraOrder", cameraOrder),
                        ("inputContracts", inputContracts),
                        ("portPolicy", portPolicy), ("cameraOrderMode", cameraOrderMode),
                        ("maxInputPixels", maxInputPixels), ("maxOutputPixels", maxOutputPixels),
                        ("maxPairRetries", maxPairRetries), ("pairDiagnosticBudgetMs", pairDiagnosticBudgetMs),
                        ("stitchError", stitchError),
                        ("timestampSkewUs", timestampSkewUs), ("timestampStatus", timestampStatus),
                        ("outputPixels", (long)result.Width * result.Height),
                        ("width", result.Width),
                        ("height", result.Height),
                        ("channels", result.Mat.Channels()),
                        ("elapsedMs", timer.Elapsed.TotalMilliseconds));
                    var outputs = new Dictionary<string, VisionValue>
                    {
                        ["image"] = VisionValue.Image(result),
                        ["width"] = VisionValue.Integer(result.Width),
                        ["height"] = VisionValue.Integer(result.Height),
                        ["inputCount"] = VisionValue.Integer(images.Count),
                        ["found"] = VisionValue.Boolean(true),
                        ["inputContractsJson"] = VisionValue.String(inputContractsJson),
                        ["cameraOrderJson"] = VisionValue.String(cameraOrderJson),
                        ["pairDiagnosticsJson"] = VisionValue.String(pairDiagnosticsJson),
                        ["stitchMatricesJson"] = VisionValue.String(stitchMatricesJson),
                        ["overlapRegionsJson"] = VisionValue.String(overlapRegionsJson),
                        ["seamLinesJson"] = VisionValue.String(seamLinesJson),
                        ["stitchError"] = VisionValue.Double(stitchError),
                        ["diagnostics"] = VisionValue.String(diagnostics)
                    };
                    if (overlapImage is not null) outputs["overlapMask"] = VisionValue.Image(overlapImage);
                    if (seamImage is not null) outputs["seamMask"] = VisionValue.Image(seamImage);
                    if (timestampSkewUs.HasValue) outputs["timestampSkewUs"] = VisionValue.Double(timestampSkewUs.Value);

                    return PreprocessContract.Finish(ctx, new NodeExecutorResult(
                        outputs,
                        new Dictionary<string, object?>
                        {
                            ["mode"] = mode,
                            ["registrationMode"] = registrationMode,
                            ["inputCount"] = images.Count,
                            ["inputPixels"] = totalPixels,
                            ["inputSources"] = inputSources, ["cameraIds"] = cameraIds, ["cameraOrder"] = cameraOrder,
                            ["inputContractsJson"] = inputContractsJson, ["pairDiagnosticsJson"] = pairDiagnosticsJson,
                            ["stitchError"] = stitchError, ["tiled"] = tiled, ["tileCount"] = tileCount,
                            ["timestampStatus"] = timestampStatus,
                            ["width"] = result.Width,
                            ["height"] = result.Height,
                            ["channels"] = result.Mat.Channels(),
                            ["stitchStatus"] = stitchStatusStr,
                            ["elapsedMs"] = timer.Elapsed.TotalMilliseconds,
                            ["algorithmBackend"] = "opencv",
                            ["diagnostics"] = diagnostics
                        }), outputImage: result, algorithmBackend: "opencv",
                        warnings: warnings.Count > 0 ? warnings : null);
                }, cancellationToken));
            }
            finally
            {
                stitched?.Dispose();
            }
        }
        finally
        {
            panorama?.Dispose();
            overlapMaskMat?.Dispose();
            seamMaskMat?.Dispose();
            foreach (var copy in copies) copy.Dispose();
        }
    }

    private static double ComputeEffectiveTimestampSkewUs(IVisionFrameSet frameSet)
    {
        if (frameSet.TriggerSkewUs > 0 || frameSet.Frames.Count < 2)
            return frameSet.TriggerSkewUs;
        var deviceNs = frameSet.Frames.Values.Where(f => f.DeviceTimestampNs.HasValue).Select(f => f.DeviceTimestampNs!.Value).ToArray();
        if (deviceNs.Length >= 2)
            return (deviceNs.Max() - deviceNs.Min()) / 1000.0;
        var hostTicks = frameSet.Frames.Values.Select(f => f.HostTimestamp.UtcTicks).ToArray();
        if (hostTicks.Length >= 2)
            return (hostTicks.Max() - hostTicks.Min()) / 10.0;
        return frameSet.TriggerSkewUs;
    }

    private static List<double[,]> ParseExtrinsics(string rawJson, int imageCount)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            throw new InvalidOperationException("image.stitch registrationMode=extrinsics requires extrinsicsJson.");
        double[][][]? parsed;
        try { parsed = JsonSerializer.Deserialize<double[][][]>(rawJson); }
        catch (JsonException ex) { throw new InvalidOperationException($"image.stitch invalid extrinsicsJson: {ex.Message}"); }

        if (parsed is null || (parsed.Length != imageCount && parsed.Length != imageCount - 1))
            throw new InvalidOperationException(
                $"image.stitch extrinsicsJson must contain {imageCount} matrices (or {imageCount - 1} for image2..N); got {parsed?.Length ?? 0}.");

        var list = new List<double[,]>(imageCount);
        if (parsed.Length == imageCount - 1)
            list.Add(ImageStitchNodeAlgorithms.Identity3x3());

        foreach (var m in parsed)
        {
            if (m is null || m.Length != 3 || m.Any(r => r is null || r.Length != 3))
                throw new InvalidOperationException("image.stitch each extrinsics matrix must be 3x3.");
            var arr = new double[3, 3];
            for (var r = 0; r < 3; r++)
                for (var c = 0; c < 3; c++)
                {
                    if (!double.IsFinite(m[r][c]))
                        throw new InvalidOperationException("image.stitch extrinsics matrix contains non-finite value.");
                    arr[r, c] = m[r][c];
                }
            var det = arr[0, 0] * (arr[1, 1] * arr[2, 2] - arr[1, 2] * arr[2, 1])
                    - arr[0, 1] * (arr[1, 0] * arr[2, 2] - arr[1, 2] * arr[2, 0])
                    + arr[0, 2] * (arr[1, 0] * arr[2, 1] - arr[1, 1] * arr[2, 0]);
            if (Math.Abs(det) < 1e-9)
                throw new InvalidOperationException("image.stitch extrinsics matrix is singular (det ~ 0).");
            list.Add(arr);
        }
        return list;
    }

    private static List<VisionImage> CollectImages(NodeExecutionContext context, NodeDefinition node, string sourceMode,
        string portPolicy, string cameraOrderMode, out string[] inputSources, out string[] cameraIds, out string[] cameraOrder, out IVisionFrameSet? frameSet)
    {
        if (sourceMode == "images")
        {
            if (context.TryGetValue("frameSet", out _))
                throw new InvalidOperationException("image.stitch sourceMode=images cannot also receive frameSet; choose one source mode.");
            frameSet = null;
            var wired = new List<VisionImage>(8);
            var sources = new List<string>(8);
            var emptyBefore = false;
            for (var index = 1; index <= 8; index++)
            {
                var port = $"image{index}";
                if (!context.TryGetValue(port, out var value))
                {
                    emptyBefore = true;
                    continue;
                }
                if (emptyBefore && portPolicy == "reject")
                    throw new InvalidOperationException($"image.stitch port '{port}' leaves an empty image slot; connect ports contiguously or select compact.");
                var image = value.Require<IVisionImage>(port);
                if (image is not VisionImage engineImage)
                    throw new InvalidOperationException($"Input '{port}' must be an engine VisionImage; got '{image.GetType().FullName}'.");
                wired.Add(engineImage);
                sources.Add(port);
            }
            inputSources = sources.ToArray();
            cameraIds = [];
            cameraOrder = inputSources;
            return wired;
        }

        for (var index = 1; index <= 8; index++)
        {
            if (context.TryGetValue($"image{index}", out _))
                throw new InvalidOperationException(
                    "image.stitch sourceMode=frameSet ignores image1..image8; disconnect them or switch sourceMode=images.");
        }
        frameSet = context.TryGetValue("frameSet", out var frameSetValue)
            ? frameSetValue.Require<IVisionFrameSet>("frameSet")
            : throw new InvalidOperationException("image.stitch sourceMode=frameSet requires a frameSet input.");

        var available = frameSet.Images.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(key => key, StringComparer.Ordinal).ToArray();
        var requested = (node.GetString("cameraOrder", "") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
        if (requested.Distinct(StringComparer.OrdinalIgnoreCase).Count() != requested.Length)
            throw new InvalidOperationException("image.stitch cameraOrder contains duplicate camera ids.");
        foreach (var cameraId in requested)
        {
            if (!frameSet.Images.ContainsKey(cameraId))
                throw new InvalidOperationException(
                    $"image.stitch cameraOrder id '{cameraId}' is not in the FrameSet. Available: {string.Join(", ", available)}.");
        }
        if (requested.Length > 0 && cameraOrderMode == "all")
        {
            var missing = available.Except(requested, StringComparer.OrdinalIgnoreCase).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException(
                    $"image.stitch cameraOrder omits FrameSet cameras [{string.Join(", ", missing)}]; include every id or select subset mode.");
        }
        var order = requested.Length > 0 ? requested : available;

        var images = new List<VisionImage>(order.Length);
        foreach (var cameraId in order)
        {
            if (frameSet.Images[cameraId] is not VisionImage frame)
                throw new InvalidOperationException($"image.stitch frameSet image '{cameraId}' is not a VisionImage.");
            images.Add(frame);
        }
        inputSources = order.ToArray();
        cameraIds = order.ToArray();
        cameraOrder = order.ToArray();
        return images;
    }
}
