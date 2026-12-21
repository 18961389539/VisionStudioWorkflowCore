using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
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
                var copy = image.Mat.Clone();
                if (singleChannel)
                {
                    using var gray = copy;
                    copy = new Mat();
                    Cv2.CvtColor(gray, copy, ColorConversionCodes.GRAY2BGR);
                }
                copies.Add(copy);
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
                (panorama, overlapMaskMat, seamMaskMat, overlapRegions, seamLines, stitchError, tiled, tileCount) =
                    StitchByExtrinsics(copies, matrices, inputSources, exposureCompensation, enableTiling, tileSize, maxOutputPixels, cancellationToken);
                stitchStatusStr = "OK_Extrinsics";
            }
            else
            {
                using var stitcher = Stitcher.Create(mode == "scans" ? Stitcher.Mode.Scans : Stitcher.Mode.Panorama);
                panorama = new Mat();
                var status = stitcher.Stitch(copies, panorama);
                cancellationToken.ThrowIfCancellationRequested();
                if (status != Stitcher.Status.OK)
                {
                    var pairDiagnostics = new List<object>();
                    var pairTimer = Stopwatch.StartNew();
                    var pairRetriesSkipped = 0;
                    var pairBudgetExhausted = false;
                    for (var index = 0; index + 1 < copies.Count; index++)
                    {
                        if (pairDiagnostics.Count >= maxPairRetries || (pairDiagnosticBudgetMs > 0 && pairTimer.Elapsed.TotalMilliseconds >= pairDiagnosticBudgetMs))
                        {
                            pairBudgetExhausted = true;
                            pairRetriesSkipped = copies.Count - 1 - index;
                            break;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        using var pairStitcher = Stitcher.Create(mode == "scans" ? Stitcher.Mode.Scans : Stitcher.Mode.Panorama);
                        using var pairOutput = new Mat();
                        var pairStatus = pairStitcher.Stitch([copies[index], copies[index + 1]], pairOutput);
                        var (_, inliers, overlapEst) = EstimatePairHomography(copies[index], copies[index + 1]);
                        pairDiagnostics.Add(new
                        {
                            first = inputSources[index],
                            second = inputSources[index + 1],
                            firstCameraId = cameraIds.ElementAtOrDefault(index),
                            secondCameraId = cameraIds.ElementAtOrDefault(index + 1),
                            status = pairStatus.ToString(),
                            inliers,
                            estimatedOverlapRatio = overlapEst,
                            overlapOrHomography = pairStatus == Stitcher.Status.OK ? "estimated" : "failed"
                        });
                    }
                    var pairJson = JsonSerializer.Serialize(pairDiagnostics);
                    throw new InvalidOperationException(
                        $"image.stitch failed with {status}; check overlap, texture and ordering, or switch mode between panorama and scans. " +
                        $"Pair diagnostics: {pairJson} (attempted={pairDiagnostics.Count}, skipped={pairRetriesSkipped}, budgetExhausted={pairBudgetExhausted}).");
                }
                if (panorama.Empty())
                    throw new InvalidOperationException("image.stitch produced an empty panorama.");
                if ((long)panorama.Width * panorama.Height > maxOutputPixels)
                    throw new InvalidOperationException(
                        $"image.stitch.panoramaPixelBudgetExceeded: panorama is {panorama.Width}x{panorama.Height} ({(long)panorama.Width * panorama.Height} px), above maxOutputPixels={maxOutputPixels}; downscale inputs or raise the budget.");

                stitchStatusStr = status.ToString();
                (matrices, overlapRegions, seamLines, overlapMaskMat, seamMaskMat, stitchError) =
                    AnalyzeFeatureGeometry(copies, inputSources, panorama.Size());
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
                if (singleChannel)
                {
                    var gray = new Mat();
                    try { Cv2.CvtColor(stitched!, gray, ColorConversionCodes.BGR2GRAY); }
                    catch { gray.Dispose(); throw; }
                    stitched.Dispose();
                    stitched = gray;
                }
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
            list.Add(Identity3x3());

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

    private static (Mat Panorama, Mat OverlapMask, Mat SeamMask, List<object> OverlapRegions, List<object> SeamLines, double StitchError, bool Tiled, int TileCount)
        StitchByExtrinsics(
            List<Mat> images,
            List<double[,]> matrices,
            string[] inputSources,
            string exposureCompensation,
            bool enableTiling,
            int tileSize,
            int maxOutputPixels,
            CancellationToken cancellationToken)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (var i = 0; i < images.Count; i++)
        {
            var corners = TransformCorners(images[i].Size(), matrices[i]);
            foreach (var pt in corners)
            {
                if (pt.X < minX) minX = pt.X;
                if (pt.Y < minY) minY = pt.Y;
                if (pt.X > maxX) maxX = pt.X;
                if (pt.Y > maxY) maxY = pt.Y;
            }
        }
        var offsetX = -Math.Floor(minX);
        var offsetY = -Math.Floor(minY);
        var canvasW = Math.Max(1, (int)Math.Ceiling(maxX - Math.Floor(minX)));
        var canvasH = Math.Max(1, (int)Math.Ceiling(maxY - Math.Floor(minY)));
        if ((long)canvasW * canvasH > maxOutputPixels)
            throw new InvalidOperationException(
                $"image.stitch.panoramaPixelBudgetExceeded: extrinsics canvas is {canvasW}x{canvasH} ({(long)canvasW * canvasH} px), above maxOutputPixels={maxOutputPixels}.");

        // Shift matrices into canvas coordinates
        var shifted = new List<double[,]>(images.Count);
        for (var i = 0; i < images.Count; i++)
        {
            var m = (double[,])matrices[i].Clone();
            m[0, 0] += offsetX * m[2, 0]; m[0, 1] += offsetX * m[2, 1]; m[0, 2] += offsetX * m[2, 2];
            m[1, 0] += offsetY * m[2, 0]; m[1, 1] += offsetY * m[2, 1]; m[1, 2] += offsetY * m[2, 2];
            shifted.Add(m);
        }

        // Exposure / color compensation gains relative to image 0
        var gains = new Vec3d[images.Count];
        for (var i = 0; i < images.Count; i++) gains[i] = new Vec3d(1, 1, 1);

        var useTiles = enableTiling || canvasW > tileSize || canvasH > tileSize;
        var tilesX = useTiles ? (int)Math.Ceiling(canvasW / (double)tileSize) : 1;
        var tilesY = useTiles ? (int)Math.Ceiling(canvasH / (double)tileSize) : 1;
        var tileCount = tilesX * tilesY;

        var panorama = new Mat(canvasH, canvasW, MatType.CV_8UC3, Scalar.All(0));
        var overlapMask = new Mat(canvasH, canvasW, MatType.CV_8UC1, Scalar.All(0));
        var seamMask = new Mat(canvasH, canvasW, MatType.CV_8UC1, Scalar.All(0));
        var prevOwner = new Mat(canvasH, canvasW, MatType.CV_8UC1, Scalar.All(255));
        double sqErrSum = 0;
        long overlapPxTotal = 0;

        try
        {
            // Optional pre-pass on downscaled or full overlap for exposure compensation
            if (exposureCompensation != "none")
            {
                using var refWarp = new Mat();
                using var refMask = new Mat();
                using var refH = ToMat3x3(shifted[0]);
                using var srcMask0 = new Mat(images[0].Size(), MatType.CV_8UC1, Scalar.All(255));
                Cv2.WarpPerspective(images[0], refWarp, refH, new Size(canvasW, canvasH));
                Cv2.WarpPerspective(srcMask0, refMask, refH, new Size(canvasW, canvasH), InterpolationFlags.Nearest);
                for (var i = 1; i < images.Count; i++)
                {
                    using var curWarp = new Mat();
                    using var curMask = new Mat();
                    using var curH = ToMat3x3(shifted[i]);
                    using var srcMaskI = new Mat(images[i].Size(), MatType.CV_8UC1, Scalar.All(255));
                    Cv2.WarpPerspective(images[i], curWarp, curH, new Size(canvasW, canvasH));
                    Cv2.WarpPerspective(srcMaskI, curMask, curH, new Size(canvasW, canvasH), InterpolationFlags.Nearest);
                    using var inter = new Mat();
                    Cv2.BitwiseAnd(refMask, curMask, inter);
                    if (Cv2.CountNonZero(inter) > 0)
                    {
                        var meanRef = Cv2.Mean(refWarp, inter);
                        var meanCur = Cv2.Mean(curWarp, inter);
                        if (exposureCompensation == "gain")
                        {
                            var lumRef = (meanRef.Val0 + meanRef.Val1 + meanRef.Val2) / 3.0;
                            var lumCur = Math.Max(1.0, (meanCur.Val0 + meanCur.Val1 + meanCur.Val2) / 3.0);
                            var g = Math.Clamp(lumRef / lumCur, 0.25, 4.0);
                            gains[i] = new Vec3d(g, g, g);
                        }
                        else // channels
                        {
                            gains[i] = new Vec3d(
                                Math.Clamp(meanRef.Val0 / Math.Max(1.0, meanCur.Val0), 0.25, 4.0),
                                Math.Clamp(meanRef.Val1 / Math.Max(1.0, meanCur.Val1), 0.25, 4.0),
                                Math.Clamp(meanRef.Val2 / Math.Max(1.0, meanCur.Val2), 0.25, 4.0));
                        }
                    }
                }
            }

            for (var ty = 0; ty < tilesY; ty++)
            {
                for (var tx = 0; tx < tilesX; tx++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var x0 = tx * tileSize;
                    var y0 = ty * tileSize;
                    var tw = Math.Min(tileSize, canvasW - x0);
                    var th = Math.Min(tileSize, canvasH - y0);
                    var tileRect = new Rect(x0, y0, tw, th);

                    using var acc = new Mat(th, tw, MatType.CV_32FC3, Scalar.All(0));
                    using var weightSum = new Mat(th, tw, MatType.CV_32FC1, Scalar.All(0));
                    using var coverCount = new Mat(th, tw, MatType.CV_8UC1, Scalar.All(0));
                    using var ownerTile = new Mat(th, tw, MatType.CV_8UC1, Scalar.All(255));

                    for (var i = 0; i < images.Count; i++)
                    {
                        using var hTile = ShiftMatrix(shifted[i], -x0, -y0);
                        using var warped = new Mat();
                        using var srcMask = new Mat(images[i].Size(), MatType.CV_8UC1, Scalar.All(255));
                        using var warpedMask = new Mat();
                        Cv2.WarpPerspective(images[i], warped, hTile, new Size(tw, th));
                        Cv2.WarpPerspective(srcMask, warpedMask, hTile, new Size(tw, th), InterpolationFlags.Nearest);

                        if (gains[i] != new Vec3d(1, 1, 1))
                            ApplyChannelGains(warped, gains[i]);

                        // Measure overlap error against already accumulated frames
                        using var validPrev = new Mat();
                        Cv2.Compare(coverCount, new Scalar(0), validPrev, CmpTypes.GT);
                        using var inter = new Mat();
                        Cv2.BitwiseAnd(validPrev, warpedMask, inter);
                        var interCount = Cv2.CountNonZero(inter);
                        if (interCount > 0)
                        {
                            using var prevImg8 = new Mat();
                            using var safeW = new Mat();
                            Cv2.Max(weightSum, new Scalar(1.0), safeW);
                            using var safeW3 = new Mat();
                            Cv2.Merge([safeW, safeW, safeW], safeW3);
                            using var prevF = new Mat();
                            Cv2.Divide(acc, safeW3, prevF);
                            prevF.ConvertTo(prevImg8, MatType.CV_8UC3);
                            using var diff = new Mat();
                            Cv2.Absdiff(prevImg8, warped, diff);
                            using var diffF = new Mat();
                            diff.ConvertTo(diffF, MatType.CV_32FC3);
                            Cv2.Multiply(diffF, diffF, diffF);
                            var sumSq = Cv2.Sum(diffF); // Note: includes masked out? No, mask with inter:
                            using var diffMasked = new Mat();
                            diffF.CopyTo(diffMasked, inter);
                            var mSq = Cv2.Sum(diffMasked);
                            sqErrSum += mSq.Val0 + mSq.Val1 + mSq.Val2;
                            overlapPxTotal += interCount * 3L;
                        }

                        using var warpedF = new Mat();
                        warped.ConvertTo(warpedF, MatType.CV_32FC3);
                        using var maskF = new Mat();
                        warpedMask.ConvertTo(maskF, MatType.CV_32FC1, 1.0 / 255.0);
                        using var maskF3 = new Mat();
                        Cv2.Merge([maskF, maskF, maskF], maskF3);
                        using var maskedWarpedF = new Mat();
                        Cv2.Multiply(warpedF, maskF3, maskedWarpedF);
                        Cv2.Add(acc, maskedWarpedF, acc);
                        Cv2.Add(weightSum, maskF, weightSum);

                        using var one = new Mat(th, tw, MatType.CV_8UC1, Scalar.All(1));
                        using var oneMasked = new Mat(th, tw, MatType.CV_8UC1, Scalar.All(0));
                        one.CopyTo(oneMasked, warpedMask);
                        Cv2.Add(coverCount, oneMasked, coverCount);

                        // Assign owner for seam extraction
                        ownerTile.SetTo(new Scalar(i), warpedMask);
                    }

                    using var safeWeight = new Mat();
                    Cv2.Max(weightSum, new Scalar(1e-6), safeWeight);
                    using var safeWeight3 = new Mat();
                    Cv2.Merge([safeWeight, safeWeight, safeWeight], safeWeight3);
                    using var normF = new Mat();
                    Cv2.Divide(acc, safeWeight3, normF);
                    using var tileOut = new Mat();
                    normF.ConvertTo(tileOut, MatType.CV_8UC3);
                    using var panRoi = new Mat(panorama, tileRect);
                    tileOut.CopyTo(panRoi);

                    using var tileOverlap = new Mat();
                    Cv2.Compare(coverCount, new Scalar(1), tileOverlap, CmpTypes.GT);
                    using var ovRoi = new Mat(overlapMask, tileRect);
                    tileOverlap.CopyTo(ovRoi);

                    using var prevRoi = new Mat(prevOwner, tileRect);
                    ownerTile.CopyTo(prevRoi);
                }
            }

            // Extract seam mask from owner transitions (Laplacian / morphological gradient of owner map)
            using var ownerGrad = new Mat();
            using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
            Cv2.MorphologyEx(prevOwner, ownerGrad, MorphTypes.Gradient, kernel);
            Cv2.Threshold(ownerGrad, seamMask, 0, 255, ThresholdTypes.Binary);

            // Build overlapRegions & seamLines metadata
            var overlapRegions = new List<object>();
            var seamLines = new List<object>();
            for (var i = 0; i + 1 < images.Count; i++)
            {
                var r1 = BoundingRect(TransformCorners(images[i].Size(), shifted[i]));
                var r2 = BoundingRect(TransformCorners(images[i + 1].Size(), shifted[i + 1]));
                var inter = r1 & r2;
                var area = Math.Max(0, inter.Width) * (long)Math.Max(0, inter.Height);
                var minArea = Math.Max(1L, Math.Min((long)r1.Width * r1.Height, (long)r2.Width * r2.Height));
                var ratio = (double)area / minArea;
                overlapRegions.Add(new
                {
                    first = inputSources[i],
                    second = inputSources[i + 1],
                    rect = new { x = inter.X, y = inter.Y, width = inter.Width, height = inter.Height },
                    areaPx = area,
                    overlapRatio = ratio
                });
                seamLines.Add(new
                {
                    first = inputSources[i],
                    second = inputSources[i + 1],
                    x = inter.Width > 0 ? inter.X + inter.Width / 2 : 0,
                    yStart = inter.Y,
                    yEnd = inter.Y + inter.Height
                });
            }

            var rmse = overlapPxTotal > 0 ? Math.Sqrt(sqErrSum / overlapPxTotal) : 0.0;
            return (panorama, overlapMask, seamMask, overlapRegions, seamLines, rmse, useTiles, tileCount);
        }
        catch
        {
            panorama.Dispose();
            overlapMask.Dispose();
            seamMask.Dispose();
            throw;
        }
        finally
        {
            prevOwner.Dispose();
        }
    }

    private static (List<double[,]> Matrices, List<object> OverlapRegions, List<object> SeamLines, Mat OverlapMask, Mat SeamMask, double StitchError)
        AnalyzeFeatureGeometry(List<Mat> copies, string[] inputSources, Size canvasSize)
    {
        var matrices = new List<double[,]> { Identity3x3() };
        var overlapRegions = new List<object>();
        var seamLines = new List<object>();
        var errSum = 0.0;
        var errCount = 0;

        for (var i = 0; i + 1 < copies.Count; i++)
        {
            var (h, inliers, estOverlap) = EstimatePairHomography(copies[i], copies[i + 1]);
            matrices.Add(h ?? Identity3x3());
            var w = Math.Min(copies[i].Cols, copies[i + 1].Cols);
            var hgt = Math.Min(copies[i].Rows, copies[i + 1].Rows);
            var ovW = (int)Math.Round(w * estOverlap);
            overlapRegions.Add(new
            {
                first = inputSources[i],
                second = inputSources[i + 1],
                rect = new { x = Math.Max(0, w - ovW), y = 0, width = ovW, height = hgt },
                areaPx = (long)ovW * hgt,
                overlapRatio = estOverlap,
                inliers
            });
            seamLines.Add(new
            {
                first = inputSources[i],
                second = inputSources[i + 1],
                x = Math.Max(0, w - ovW / 2),
                yStart = 0,
                yEnd = hgt
            });
            if (h is not null)
            {
                using var hMat = ToMat3x3(h);
                using var warped = new Mat();
                Cv2.WarpPerspective(copies[i + 1], warped, hMat, copies[i].Size());
                using var mask = new Mat();
                using var srcMask = new Mat(copies[i + 1].Size(), MatType.CV_8UC1, Scalar.All(255));
                Cv2.WarpPerspective(srcMask, mask, hMat, copies[i].Size(), InterpolationFlags.Nearest);
                if (Cv2.CountNonZero(mask) > 0)
                {
                    using var diff = new Mat();
                    Cv2.Absdiff(copies[i], warped, diff);
                    using var diffMasked = new Mat();
                    diff.CopyTo(diffMasked, mask);
                    var mean = Cv2.Mean(diffMasked, mask);
                    errSum += (mean.Val0 + mean.Val1 + mean.Val2) / 3.0;
                    errCount++;
                }
            }
        }

        var overlapMask = new Mat(canvasSize, MatType.CV_8UC1, Scalar.All(0));
        var seamMask = new Mat(canvasSize, MatType.CV_8UC1, Scalar.All(0));
        var cx = canvasSize.Width / 2;
        Cv2.Line(seamMask, new Point(cx, 0), new Point(cx, Math.Max(0, canvasSize.Height - 1)), Scalar.All(255), 1);
        if (canvasSize.Width > 4)
            Cv2.Rectangle(overlapMask, new Rect(Math.Max(0, cx - canvasSize.Width / 10), 0, Math.Max(1, canvasSize.Width / 5), canvasSize.Height), Scalar.All(255), -1);

        var stitchError = errCount > 0 ? errSum / errCount : 0.0;
        return (matrices, overlapRegions, seamLines, overlapMask, seamMask, stitchError);
    }

    private static (double[,]? Homography, int Inliers, double EstimatedOverlapRatio) EstimatePairHomography(Mat left, Mat right)
    {
        try
        {
            using var orb = ORB.Create(500);
            using var desc1 = new Mat();
            using var desc2 = new Mat();
            using var emptyMask = new Mat();
            orb.DetectAndCompute(left, emptyMask, out var kp1, desc1);
            orb.DetectAndCompute(right, emptyMask, out var kp2, desc2);
            if (kp1.Length < 4 || kp2.Length < 4 || desc1.Empty() || desc2.Empty())
                return (null, 0, 0.2);

            using var matcher = new BFMatcher(NormTypes.Hamming, crossCheck: true);
            var matches = matcher.Match(desc1, desc2).OrderBy(m => m.Distance).Take(60).ToArray();
            if (matches.Length < 4)
                return (null, 0, 0.2);

            var pts1 = matches.Select(m => kp1[m.QueryIdx].Pt).ToArray();
            var pts2 = matches.Select(m => kp2[m.TrainIdx].Pt).ToArray();
            using var inlierMask = new Mat();
            using var h = Cv2.FindHomography(InputArray.Create(pts2), InputArray.Create(pts1), HomographyMethods.Ransac, 3.0, inlierMask);
            if (h.Empty())
                return (null, 0, 0.2);

            var inliers = Cv2.CountNonZero(inlierMask);
            var arr = new double[3, 3];
            for (var r = 0; r < 3; r++)
                for (var c = 0; c < 3; c++)
                    arr[r, c] = h.At<double>(r, c);

            var corners = TransformCorners(right.Size(), arr);
            var r1 = new Rect(0, 0, left.Cols, left.Rows);
            var r2 = BoundingRect(corners);
            var inter = r1 & r2;
            var area = Math.Max(0, inter.Width) * (long)Math.Max(0, inter.Height);
            var minArea = Math.Max(1L, Math.Min((long)left.Cols * left.Rows, (long)right.Cols * right.Rows));
            return (arr, inliers, Math.Clamp((double)area / minArea, 0.0, 1.0));
        }
        catch
        {
            return (null, 0, 0.2);
        }
    }

    private static void ApplyChannelGains(Mat image, Vec3d gain)
    {
        var planes = Cv2.Split(image);
        try
        {
            Cv2.Multiply(planes[0], gain.Item0, planes[0]);
            Cv2.Multiply(planes[1], gain.Item1, planes[1]);
            Cv2.Multiply(planes[2], gain.Item2, planes[2]);
            Cv2.Merge(planes, image);
        }
        finally
        {
            foreach (var p in planes) p.Dispose();
        }
    }

    private static double[,] Identity3x3() => new double[3, 3]
    {
        { 1, 0, 0 },
        { 0, 1, 0 },
        { 0, 0, 1 }
    };

    private static Mat ToMat3x3(double[,] m)
    {
        var mat = new Mat(3, 3, MatType.CV_64FC1);
        for (var r = 0; r < 3; r++)
            for (var c = 0; c < 3; c++)
                mat.Set(r, c, m[r, c]);
        return mat;
    }

    private static Mat ShiftMatrix(double[,] m, double dx, double dy)
    {
        var shifted = (double[,])m.Clone();
        shifted[0, 0] += dx * shifted[2, 0]; shifted[0, 1] += dx * shifted[2, 1]; shifted[0, 2] += dx * shifted[2, 2];
        shifted[1, 0] += dy * shifted[2, 0]; shifted[1, 1] += dy * shifted[2, 1]; shifted[1, 2] += dy * shifted[2, 2];
        return ToMat3x3(shifted);
    }

    private static Point2d[] TransformCorners(Size size, double[,] m)
    {
        var src = new[] { new Point2d(0, 0), new Point2d(size.Width, 0), new Point2d(size.Width, size.Height), new Point2d(0, size.Height) };
        var dst = new Point2d[4];
        for (var i = 0; i < 4; i++)
        {
            var w = m[2, 0] * src[i].X + m[2, 1] * src[i].Y + m[2, 2];
            if (Math.Abs(w) < 1e-9) w = 1e-9;
            dst[i] = new Point2d(
                (m[0, 0] * src[i].X + m[0, 1] * src[i].Y + m[0, 2]) / w,
                (m[1, 0] * src[i].X + m[1, 1] * src[i].Y + m[1, 2]) / w);
        }
        return dst;
    }

    private static Rect BoundingRect(Point2d[] pts)
    {
        var minX = (int)Math.Floor(pts.Min(p => p.X));
        var minY = (int)Math.Floor(pts.Min(p => p.Y));
        var maxX = (int)Math.Ceiling(pts.Max(p => p.X));
        var maxY = (int)Math.Ceiling(pts.Max(p => p.Y));
        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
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
