using System.Text.Json;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 逐像素融合图像端口或同步帧组。支持均值、加权、中值、最大、最小、差分，以及可选有效区域 mask、位深/颜色空间自适应和帧组时间戳检查。
/// </summary>
public sealed class ImageFuseNode : IVisionNodeExecutor
{
    public string Type => "image.fuse";

    private const int MaxInputs = 8;

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));

        var mode = node.GetString("mode", "mean").Trim().ToLowerInvariant();
        if (mode is not ("mean" or "weighted" or "median" or "min" or "max" or "diff" or "specularsuppression" or "focusstack"))
            throw new InvalidOperationException("image.fuse mode must be mean, weighted, median, min, max, diff, specularSuppression, or focusStack.");

        var saturationThreshold = node.GetDouble("saturationThreshold", 250.0);
        var underexposureThreshold = node.GetDouble("underexposureThreshold", 5.0);
        var partIdsJson = node.GetString("partIdsJson", "");
        var focusNoiseThreshold = node.GetDouble("focusNoiseThreshold", 5.0);
        var alignFocusScaleShift = node.GetBool("alignFocusScaleShift", true);

        var sourceMode = node.GetString("sourceMode", "images").Trim().ToLowerInvariant();
        if (sourceMode is not ("images" or "frameset"))
            throw new InvalidOperationException("image.fuse sourceMode must be images or frameSet.");

        var (alignmentPolicy, alignmentStatus) = node.GetString("alignmentPolicy", "legacy").Trim().ToLowerInvariant() switch
        {
            "sameframe" => ("sameFrame", "frameVerified"),
            "prealigned" => ("prealigned", "operatorConfirmed"),
            "legacy" => ("legacy", "unchecked"),
            _ => throw new InvalidOperationException("image.fuse alignmentPolicy must be sameFrame, prealigned or legacy.")
        };
        var referenceGrid = node.GetString("referenceGrid", "").Trim();
        if (alignmentPolicy == "prealigned" && referenceGrid.Length == 0)
            throw new InvalidOperationException("image.fuse alignmentPolicy=prealigned requires referenceGrid to name the shared reference grid.");

        var depthColorPolicy = node.GetString("depthColorPolicy", "strict").Trim().ToLowerInvariant();
        if (depthColorPolicy is not ("strict" or "autoconvert"))
            throw new InvalidOperationException("image.fuse depthColorPolicy must be strict or autoConvert.");

        var diffMode = node.GetString("diffMode", "abs").Trim().ToLowerInvariant();
        if (diffMode is not ("abs" or "signed"))
            throw new InvalidOperationException("image.fuse diffMode must be abs or signed.");

        var normalizeWeights = node.GetBool("normalizeWeights", true);
        var weights = ParseWeights(node.GetString("weightsJson", ""));

        var timestampPolicy = node.GetString("timestampPolicy", "ignore").Trim().ToLowerInvariant();
        if (timestampPolicy is not ("ignore" or "warn" or "fail"))
            throw new InvalidOperationException("image.fuse timestampPolicy must be ignore, warn or fail.");
        var maxTimestampSkewUs = node.GetDouble("maxTimestampSkewUs", 0);
        if (!double.IsFinite(maxTimestampSkewUs) || maxTimestampSkewUs < 0)
            throw new InvalidOperationException("image.fuse maxTimestampSkewUs must be >= 0.");

        var images = new List<VisionImage>(MaxInputs);
        var inputSources = new List<string>(MaxInputs);
        IVisionFrameSet? frameSet = null;
        if (sourceMode == "frameset")
        {
            for (var index = 1; index <= MaxInputs; index++)
            {
                if (context.TryGetValue($"image{index}", out _))
                    throw new InvalidOperationException(
                        $"image.fuse sourceMode=frameSet ignores image1..image{MaxInputs}; disconnect them or switch sourceMode=images.");
            }
            frameSet = context.TryGetValue("frameSet", out var frameSetValue)
                ? frameSetValue.Require<IVisionFrameSet>("frameSet")
                : throw new InvalidOperationException("image.fuse sourceMode=frameSet requires a frameSet input.");
            // 按相机 id 排序：跨运行顺序必须稳定，诊断也要可复现。
            foreach (var pair in frameSet.Images.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (pair.Value is not VisionImage frame)
                    throw new InvalidOperationException($"image.fuse frameSet image '{pair.Key}' is not a VisionImage.");
                inputSources.Add(pair.Key);
                images.Add(frame);
            }
        }
        else
        {
            if (context.TryGetValue("frameSet", out _))
                throw new InvalidOperationException("image.fuse sourceMode=images cannot also receive frameSet; choose one source mode.");
            var seen = new HashSet<VisionImage>(ReferenceEqualityComparer.Instance);
            var emptyBefore = false;
            for (var index = 1; index <= MaxInputs; index++)
            {
                var port = $"image{index}";
                if (!context.TryGetValue(port, out _))
                {
                    emptyBefore = true;
                    continue;
                }
                if (emptyBefore)
                    throw new InvalidOperationException($"image.fuse image ports must be contiguous from image1; '{port}' leaves an empty slot.");
                var input = context.RequireImage(port);
                if (!seen.Add(input))
                    throw new InvalidOperationException($"image.fuse port '{port}' duplicates an earlier image reference; connect distinct frames.");
                inputSources.Add(port);
                images.Add(input);
            }
        }
        if (images.Count < 2)
            throw new InvalidOperationException(
                sourceMode == "frameset"
                    ? $"image.fuse sourceMode=frameSet needs at least two camera images in the FrameSet; got {images.Count}."
                    : $"image.fuse needs at least two images (image1..image{MaxInputs}); got {images.Count}.");

        var maxPixels = node.GetInt("maxPixels", 16_000_000);
        if (maxPixels is < 1000 or > 200_000_000)
            throw new InvalidOperationException("image.fuse maxPixels must be within 1000..200000000.");
        var maxFrameSetMembers = ProtocolFraming.RequireRange(node.GetInt("maxFrameSetMembers", MaxInputs), 2, 64, "image.fuse maxFrameSetMembers");
        var maxTotalPixels = ProtocolFraming.RequireRange(node.GetInt("maxTotalPixels", 64_000_000), 1000, 1_000_000_000, "image.fuse maxTotalPixels");
        if (sourceMode == "frameset" && images.Count > maxFrameSetMembers)
            throw new InvalidOperationException(
                $"image.fuse.frameSetMembersExceeded: FrameSet has {images.Count} camera images but maxFrameSetMembers={maxFrameSetMembers}; reduce the synchronized camera group or raise the limit explicitly.");

        var reference = images[0].Mat;
        var referenceSource = inputSources[0];
        if (reference.Empty())
            throw new InvalidOperationException($"image.fuse input '{referenceSource}' is empty.");
        var pixels = (long)reference.Rows * reference.Cols;
        if (pixels > maxPixels)
            throw new InvalidOperationException(
                $"image.fuse input '{referenceSource}' is {reference.Cols}x{reference.Rows} ({pixels} px) above maxPixels={maxPixels}.");

        for (var index = 1; index < images.Count; index++)
        {
            var candidate = images[index].Mat;
            var candidateSource = inputSources[index];
            if (candidate.Empty())
                throw new InvalidOperationException($"image.fuse input '{candidateSource}' is empty.");
            if (candidate.Rows != reference.Rows || candidate.Cols != reference.Cols)
                throw new InvalidOperationException(
                    $"image.fuse inputs must share the same size: '{referenceSource}' is {reference.Cols}x{reference.Rows}, " +
                    $"'{candidateSource}' is {candidate.Cols}x{candidate.Rows}.");
            if (depthColorPolicy == "strict")
            {
                if (candidate.Channels() != reference.Channels())
                    throw new InvalidOperationException(
                        $"image.fuse inputs must share the same channel count: '{referenceSource}' has {reference.Channels()}, " +
                        $"'{candidateSource}' has {candidate.Channels()}.");
                if (candidate.Depth() != reference.Depth())
                    throw new InvalidOperationException(
                        $"image.fuse inputs must share the same depth: '{referenceSource}' is {reference.Depth()}, " +
                        $"'{candidateSource}' is {candidate.Depth()}.");
            }
        }

        var totalPixels = pixels * images.Count;
        if (totalPixels > maxTotalPixels)
            throw new InvalidOperationException(
                $"image.fuse.pixelBudgetExceeded: {images.Count} inputs at {reference.Cols}x{reference.Rows} need {totalPixels} input pixels, above maxTotalPixels={maxTotalPixels}. " +
                "Reduce the number of fused frames or lower their resolution before fusion.");

        var coordinateFrames = images.Select(image => image.CoordinateFrame).ToArray();
        if (alignmentPolicy == "sameFrame" && (!IsKnownFrame(coordinateFrames[0]) ||
            coordinateFrames.Any(frame => !string.Equals(frame, coordinateFrames[0], StringComparison.OrdinalIgnoreCase))))
        {
            var details = string.Join(", ", inputSources.Zip(coordinateFrames, (source, frame) => $"'{source}'={frame}"));
            throw new InvalidOperationException(
                $"image.fuse alignmentPolicy=sameFrame requires a shared known coordinate frame. Inputs: {details}. " +
                "Register and warp the inputs onto one reference image, or select prealigned after verifying their alignment.");
        }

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
                var msg = $"image.fuse.timestampSkewExceeded: FrameSet '{frameSet.GroupId}' skew={timestampSkewUs.Value:F2}us (withinTolerance={frameSet.WithinTolerance}, maxTimestampSkewUs={maxTimestampSkewUs:F2}us).";
                if (timestampPolicy == "fail")
                    throw new InvalidOperationException(msg);
                if (timestampPolicy == "warn")
                    warnings.Add(msg);
            }
        }

        Mat? maskMat = null;
        VisionImage? validMaskImage = null;
        if (context.TryGetValue("mask", out var maskVal))
        {
            var maskImg = maskVal.Require<VisionImage>("mask");
            if (maskImg.Mat.Empty())
                throw new InvalidOperationException("image.fuse mask is empty.");
            if (maskImg.Mat.Rows != reference.Rows || maskImg.Mat.Cols != reference.Cols)
                throw new InvalidOperationException(
                    $"image.fuse mask size ({maskImg.Mat.Cols}x{maskImg.Mat.Rows}) must match input size ({reference.Cols}x{reference.Rows}).");
            maskMat = ImageFuseNodeAlgorithms.PrepareBinaryMask(maskImg.Mat);
            validMaskImage = VisionImage.Own(maskMat.Clone());
        }

        var adaptedImages = new List<VisionImage>(images.Count);
        var tempOwned = new List<VisionImage>();
        try
        {
            var (commonDepth, commonChannels, commonColorSpace) = ResolveCommonFormat(images, depthColorPolicy);
            foreach (var img in images)
            {
                var imgCs = GetColorSpace(img);
                if (depthColorPolicy == "autoconvert" &&
                    (img.Mat.Depth() != commonDepth || img.Mat.Channels() != commonChannels ||
                     (!string.IsNullOrEmpty(commonColorSpace) && !string.IsNullOrEmpty(imgCs) &&
                      !string.Equals(imgCs, commonColorSpace, StringComparison.OrdinalIgnoreCase))))
                {
                    var converted = ConvertToCommonFormat(img, commonDepth, commonChannels, commonColorSpace);
                    tempOwned.Add(converted);
                    adaptedImages.Add(converted);
                }
                else
                {
                    adaptedImages.Add(img);
                }
            }

            var sourceNames = inputSources.ToArray();
            var cameraIds = frameSet is null ? Array.Empty<string>() : sourceNames;
            var inputContracts = images.Select((input, index) => new
            {
                source = sourceNames[index],
                cameraId = frameSet is null ? null : sourceNames[index],
                width = input.Width,
                height = input.Height,
                depth = input.Mat.Depth().ToString(),
                channels = input.Mat.Channels(),
                colorSpace = GetColorSpace(input),
                coordinateFrame = input.CoordinateFrame
            }).ToArray();

            cancellationToken.ThrowIfCancellationRequested();
            using var ctx = PreprocessContract.PrepareFromImage(context, node, Type, adaptedImages[0],
                new PreprocessOptions(
                    AllowedDepths: [MatType.CV_8U, MatType.CV_16U, MatType.CV_32S, MatType.CV_32F, MatType.CV_64F],
                    AllowRoi: false, DefaultBackend: "opencv"),
                cancellationToken: cancellationToken);

            if (mode == "specularsuppression")
            {
                string[]? partIds = null;
                if (!string.IsNullOrWhiteSpace(partIdsJson))
                {
                    using var pDoc = JsonDocument.Parse(partIdsJson);
                    if (pDoc.RootElement.ValueKind == JsonValueKind.Array)
                        partIds = pDoc.RootElement.EnumerateArray().Select(e => e.GetString() ?? "").ToArray();
                }

                var mats = adaptedImages.Select(i => i.Mat).ToArray();
                using var specRes = VisionStudio.Algorithms.OpenCv.Fusion.SpecularFusion.Fuse(
                    mats, maskMat, saturationThreshold, underexposureThreshold, partIds, cancellationToken);

                var specImg = VisionImage.Own(specRes.Fused.Clone());
                if (!string.IsNullOrEmpty(commonColorSpace))
                    specImg.SetMetadata([new KeyValuePair<string, string>("colorSpace", commonColorSpace)]);

                var specDiag = CoordinateValidation.Diagnostics(
                    Type, ("mode", "specularSuppression"), ("inputCount", images.Count),
                    ("saturatedRatioBefore", specRes.SaturatedRatioBefore),
                    ("saturatedRatioAfter", specRes.SaturatedRatioAfter),
                    ("unrecoverableArea", specRes.UnrecoverableArea));

                var specOutputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
                {
                    ["image"] = VisionValue.Image(specImg),
                    ["width"] = VisionValue.Integer(specImg.Width),
                    ["height"] = VisionValue.Integer(specImg.Height),
                    ["channels"] = VisionValue.Integer(specImg.Mat.Channels()),
                    ["inputCount"] = VisionValue.Integer(images.Count),
                    ["weightsJson"] = VisionValue.String("[]"),
                    ["overflowPixelCount"] = VisionValue.Integer(specRes.UnrecoverableArea),
                    ["clippedRatio"] = VisionValue.Double(specRes.SaturatedRatioAfter),
                    ["sourceIndexMap"] = VisionValue.Image(VisionImage.Own(specRes.SourceIndexMap.Clone())),
                    ["validMask"] = VisionValue.Image(VisionImage.Own(specRes.ValidMask.Clone())),
                    ["saturatedRatioBefore"] = VisionValue.Double(specRes.SaturatedRatioBefore),
                    ["saturatedRatioAfter"] = VisionValue.Double(specRes.SaturatedRatioAfter),
                    ["unrecoverableArea"] = VisionValue.Integer(specRes.UnrecoverableArea),
                    ["diagnostics"] = VisionValue.String(specDiag)
                };
                return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(
                    specOutputs,
                    new Dictionary<string, object?>
                    {
                        ["mode"] = "specularSuppression",
                        ["inputCount"] = images.Count,
                        ["saturatedRatioBefore"] = specRes.SaturatedRatioBefore,
                        ["saturatedRatioAfter"] = specRes.SaturatedRatioAfter,
                        ["unrecoverableArea"] = specRes.UnrecoverableArea,
                        ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = specDiag
                    }), outputImage: specImg, validMaskImage: VisionImage.Own(specRes.ValidMask.Clone()),
                    outputColorSpace: commonColorSpace, algorithmBackend: "opencv"));
            }

            if (mode == "focusstack")
            {
                var mats = adaptedImages.Select(i => i.Mat).ToArray();
                using var focusRes = VisionStudio.Algorithms.OpenCv.Fusion.FocusStackFusion.Fuse(
                    mats, maskMat, focusNoiseThreshold, alignFocusScaleShift, cancellationToken);

                var focusImg = VisionImage.Own(focusRes.Fused.Clone());
                if (!string.IsNullOrEmpty(commonColorSpace))
                    focusImg.SetMetadata([new KeyValuePair<string, string>("colorSpace", commonColorSpace)]);

                var focusDiag = CoordinateValidation.Diagnostics(
                    Type, ("mode", "focusStack"), ("inputCount", images.Count),
                    ("noiseThreshold", focusNoiseThreshold), ("alignScaleShift", alignFocusScaleShift));

                var focusOutputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
                {
                    ["image"] = VisionValue.Image(focusImg),
                    ["width"] = VisionValue.Integer(focusImg.Width),
                    ["height"] = VisionValue.Integer(focusImg.Height),
                    ["channels"] = VisionValue.Integer(focusImg.Mat.Channels()),
                    ["inputCount"] = VisionValue.Integer(images.Count),
                    ["weightsJson"] = VisionValue.String("[]"),
                    ["overflowPixelCount"] = VisionValue.Integer(0),
                    ["clippedRatio"] = VisionValue.Double(0),
                    ["focusIndexMap"] = VisionValue.Image(VisionImage.Own(focusRes.FocusIndexMap.Clone())),
                    ["confidenceMap"] = VisionValue.Image(VisionImage.Own(focusRes.ConfidenceMap.Clone())),
                    ["invalidMask"] = VisionValue.Image(VisionImage.Own(focusRes.InvalidMask.Clone())),
                    ["diagnostics"] = VisionValue.String(focusDiag)
                };
                return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(
                    focusOutputs,
                    new Dictionary<string, object?>
                    {
                        ["mode"] = "focusStack",
                        ["inputCount"] = images.Count,
                        ["algorithmBackend"] = "opencv",
                        ["diagnostics"] = focusDiag
                    }), outputImage: focusImg, validMaskImage: validMaskImage,
                    outputColorSpace: commonColorSpace, algorithmBackend: "opencv"));
            }

            var targetDepth = ctx.OutputBitDepthSetting switch
            {
                "8" => MatType.CV_8U,
                "16" => MatType.CV_16U,
                "32f" => MatType.CV_32F,
                _ => commonDepth
            };
            using var fuseResult = ImageFusionAlgorithms.FuseEx(
                adaptedImages, mode, weights, normalizeWeights, diffMode, maskMat, targetDepth, cancellationToken);

            var weightsJson = JsonSerializer.Serialize(fuseResult.EffectiveWeights);
            var diagnostics = CoordinateValidation.Diagnostics(
                Type, ("mode", mode), ("sourceMode", sourceMode), ("inputCount", images.Count),
                ("width", reference.Cols), ("height", reference.Rows), ("channels", commonChannels),
                ("commonDepth", commonDepth.ToString()), ("targetDepth", targetDepth.ToString()),
                ("depthColorPolicy", depthColorPolicy), ("weights", fuseResult.EffectiveWeights),
                ("overflowPixelCount", fuseResult.OverflowPixelCount), ("clippedRatio", fuseResult.ClippedRatio),
                ("hasMask", maskMat is not null),
                ("alignmentPolicy", alignmentPolicy), ("alignmentStatus", alignmentStatus),
                ("referenceGrid", referenceGrid.Length == 0 ? null : referenceGrid),
                ("maxFrameSetMembers", maxFrameSetMembers), ("totalPixels", totalPixels), ("maxTotalPixels", maxTotalPixels),
                ("inputSources", sourceNames), ("inputContracts", inputContracts), ("inputCoordinateFrames", coordinateFrames),
                ("cameraIds", cameraIds), ("frameSetGroupId", frameSet?.GroupId),
                ("timestampBasis", frameSet?.TimestampBasis), ("triggerSkewUs", timestampSkewUs),
                ("withinTolerance", frameSet?.WithinTolerance), ("timestampStatus", timestampStatus));

            cancellationToken.ThrowIfCancellationRequested();
            var image = VisionImage.Own(fuseResult.Output.Clone());
            if (!string.IsNullOrEmpty(commonColorSpace))
                image.SetMetadata([new KeyValuePair<string, string>("colorSpace", commonColorSpace)]);

            var outputs = new Dictionary<string, VisionValue>(StringComparer.OrdinalIgnoreCase)
            {
                ["image"] = VisionValue.Image(image),
                ["width"] = VisionValue.Integer(image.Width),
                ["height"] = VisionValue.Integer(image.Height),
                ["channels"] = VisionValue.Integer(image.Mat.Channels()),
                ["inputCount"] = VisionValue.Integer(images.Count),
                ["weightsJson"] = VisionValue.String(weightsJson),
                ["overflowPixelCount"] = VisionValue.Integer(fuseResult.OverflowPixelCount),
                ["clippedRatio"] = VisionValue.Double(fuseResult.ClippedRatio),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            if (timestampSkewUs.HasValue)
                outputs["timestampSkewUs"] = VisionValue.Double(timestampSkewUs.Value);

            return ValueTask.FromResult(PreprocessContract.Finish(ctx, new NodeExecutorResult(
                outputs,
                new Dictionary<string, object?>
                {
                    ["mode"] = mode, ["inputCount"] = images.Count,
                    ["width"] = reference.Cols, ["height"] = reference.Rows,
                    ["sourceMode"] = sourceMode, ["alignmentPolicy"] = alignmentPolicy, ["alignmentStatus"] = alignmentStatus,
                    ["depthColorPolicy"] = depthColorPolicy, ["overflowPixelCount"] = fuseResult.OverflowPixelCount,
                    ["clippedRatio"] = fuseResult.ClippedRatio, ["timestampStatus"] = timestampStatus,
                    ["inputSources"] = sourceNames, ["inputCoordinateFrames"] = coordinateFrames, ["cameraIds"] = cameraIds,
                    ["algorithmBackend"] = "opencv", ["diagnostics"] = diagnostics
                }), outputImage: image, validMaskImage: validMaskImage, outputColorSpace: commonColorSpace, algorithmBackend: "opencv",
                warnings: warnings.Count > 0 ? warnings : null));
        }
        finally
        {
            maskMat?.Dispose();
            foreach (var temp in tempOwned) temp.Dispose();
        }
    }

    private static double[]? ParseWeights(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            try { return JsonSerializer.Deserialize<double[]>(trimmed); }
            catch (JsonException ex) { throw new InvalidOperationException($"image.fuse invalid weightsJson: {ex.Message}"); }
        }
        var parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out list[i]))
                throw new InvalidOperationException($"image.fuse invalid weight '{parts[i]}'.");
        }
        return list;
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

    private static string GetColorSpace(VisionImage img)
        => img.Metadata.TryGetValue("colorSpace", out var cs) ? cs : "";

    private static (int Depth, int Channels, string ColorSpace) ResolveCommonFormat(List<VisionImage> images, string depthColorPolicy)
    {
        var first = images[0];
        if (depthColorPolicy == "strict")
            return (first.Mat.Depth(), first.Mat.Channels(), GetColorSpace(first));

        var maxDepthRank = 0;
        var maxDepth = MatType.CV_8U;
        var maxChannels = 1;
        string? colorSpace = null;
        foreach (var img in images)
        {
            var d = img.Mat.Depth();
            var rank = d == MatType.CV_64F ? 5 : d == MatType.CV_32F ? 4 : d == MatType.CV_32S ? 3 : d == MatType.CV_16U || d == MatType.CV_16S ? 2 : 1;
            if (rank > maxDepthRank) { maxDepthRank = rank; maxDepth = d; }
            if (img.Mat.Channels() > maxChannels) maxChannels = img.Mat.Channels();
            var cs = GetColorSpace(img);
            if (!string.IsNullOrEmpty(cs) && colorSpace is null) colorSpace = cs;
        }
        if (maxChannels == 3 && string.Equals(colorSpace, "gray", StringComparison.OrdinalIgnoreCase))
            colorSpace = "bgr";
        if (maxChannels == 4 && (string.Equals(colorSpace, "gray", StringComparison.OrdinalIgnoreCase) || string.Equals(colorSpace, "bgr", StringComparison.OrdinalIgnoreCase)))
            colorSpace = "bgra";
        return (maxDepth, maxChannels, colorSpace ?? (maxChannels == 1 ? "gray" : maxChannels == 3 ? "bgr" : "bgra"));
    }

    private static VisionImage ConvertToCommonFormat(VisionImage src, int targetDepth, int targetChannels, string targetColorSpace)
    {
        var outMat = ImageFuseNodeAlgorithms.ConvertToCommonFormat(src.Mat, targetDepth, targetChannels, GetColorSpace(src), targetColorSpace);

        var result = VisionImage.Own(outMat);
        result.InheritMetadataFrom(src);
        result.SetMetadata([new KeyValuePair<string, string>("colorSpace", targetColorSpace)]);
        return result;
    }

    private static bool IsKnownFrame(string frame)
    {
        var name = frame.Trim();
        return name.Length > 0 && !name.Equals("CurrentImage", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("ReferenceImage", StringComparison.OrdinalIgnoreCase);
    }

}
