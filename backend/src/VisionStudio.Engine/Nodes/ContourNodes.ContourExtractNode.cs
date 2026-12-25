using System.Text.Json;
using VisionStudio.Algorithms;
using OpenCvSharp;
using VisionStudio.Abstractions;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 5A-1 · contour.extract：从图像提取轮廓（外轮廓 / 含孔洞全部 / 仅孔洞）。
/// 输出 contours（带 ParentIndex 层级）、count、found；无轮廓时 found=false。
/// </summary>
public sealed class ContourExtractNode : IVisionNodeExecutor
{
    public string Type => "contour.extract";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var sourceImage = context.RequireImage("image");
        if (sourceImage.Mat.Empty())
            throw new InvalidOperationException("Contour extraction requires a non-empty image.");

        var mode = node.GetString("mode", "external").Trim().ToLowerInvariant();
        if (mode is not ("external" or "all" or "ccomp" or "tree" or "holes" or "hole"))
            throw new InvalidOperationException("contour.extract retrieval must be external, all, tree or holes.");
        var connectivity = node.GetString("connectivity", "8").Trim();
        if (connectivity is not ("8" or "4"))
            throw new InvalidOperationException("contour.extract connectivity must be 4 or 8.");
        var approximation = node.GetString("approximation", "simple").Trim();
        var approxMode = approximation switch
        {
            "simple" => ContourApproximationModes.ApproxSimple,
            "none" => ContourApproximationModes.ApproxNone,
            "tc89L1" => ContourApproximationModes.ApproxTC89L1,
            "tc89Kcos" => ContourApproximationModes.ApproxTC89KCOS,
            _ => throw new InvalidOperationException("contour.extract approximation must be simple, none, tc89L1 or tc89Kcos.")
        };
        var binarize = node.GetString("binarize", "auto").Trim().ToLowerInvariant();
        var threshold = binarize == "fixed" ? node.GetDouble("threshold", 128) : 0;
        var adaptiveBlockSize = binarize == "adaptive" ? node.GetInt("adaptiveBlockSize", 15) : 15;
        var adaptiveC = binarize == "adaptive" ? node.GetDouble("adaptiveC", 5) : 5;
        var invert = node.GetBool("invert", false);
        var subpixel = node.GetBool("subpixel", false);
        var minArea = node.GetDouble("minArea", 0);
        if (!double.IsFinite(minArea) || minArea < 0)
            throw new InvalidOperationException("contour.extract minArea must be finite and nonnegative.");
        var maxCount = node.GetInt("maxCount", 200);
        var maxPoints = node.GetInt("maxPoints", 2000);
        if (maxCount is < 1 or > 2000 || maxPoints is < 16 or > 20000)
            throw new InvalidOperationException("contour.extract maxCount must be 1..2000 and maxPoints must be 16..20000.");
        var roi = ContourNodesHelper.ResolveRoi(context, node);
        var roiSource = context.TryGetValue("roi", out _) ? "port" : "parameter";
        var failOnTruncate = node.GetBool("failOnTruncate", false);

        VisionImage? inputMask = null;
        if (context.TryGetValue("mask", out _))
        {
            inputMask = context.RequireImage("mask");
            if (inputMask.Mat.Empty())
                throw new InvalidOperationException("contour.extract mask image must be non-empty.");
            if (inputMask.Mat.Rows != sourceImage.Mat.Rows || inputMask.Mat.Cols != sourceImage.Mat.Cols)
                throw new InvalidOperationException("contour.extract mask dimensions must match image dimensions.");
        }

        Mat? masked = null;
        Mat? binary = null;
        Mat? domainMask = null;
        Mat? gray8 = null;
        Mat? grayOwned = null;
        Mat? gradX = null;
        Mat? gradY = null;
        Mat? gradMag = null;
        try
        {
            binary = ContourNodesHelper.Binarize(
                sourceImage.Mat,
                binarize,
                threshold,
                invert,
                out var autoGray,
                out var effectiveBinarize,
                cancellationToken,
                adaptiveBlockSize,
                adaptiveC);

            if (roi is not null || inputMask is not null)
            {
                if (roi is not null && inputMask is not null)
                {
                    using var roiMask = roi.BuildMask(binary.Size(), cancellationToken);
                    using var maskGray = PreprocessImageHelpers.ToGray8(inputMask.Mat, out _, out var maskOwned);
                    try
                    {
                        using var maskBin = new Mat();
                        ContourNodeAlgorithms.ThresholdBinary(maskGray, maskBin);
                        domainMask = new Mat();
                        ContourNodeAlgorithms.BitwiseAnd(roiMask, maskBin, domainMask);
                    }
                    finally
                    {
                        maskOwned?.Dispose();
                    }
                }
                else if (roi is not null)
                {
                    domainMask = roi.BuildMask(binary.Size(), cancellationToken);
                }
                else
                {
                    using var maskGray = PreprocessImageHelpers.ToGray8(inputMask!.Mat, out _, out var maskOwned);
                    try
                    {
                        domainMask = new Mat();
                        ContourNodeAlgorithms.ThresholdBinary(maskGray, domainMask);
                    }
                    finally
                    {
                        maskOwned?.Dispose();
                    }
                }

                masked = new Mat(binary.Rows, binary.Cols, binary.Type(), Scalar.All(0));
                binary.CopyTo(masked, domainMask);
            }

            var analysis = masked ?? binary;
            var sourceRegion = ContourNodesHelper.BuildDomainRegion(
                domainMask,
                sourceImage.Mat.Cols,
                sourceImage.Mat.Rows,
                $"{node.Id}:sourceRegion",
                cancellationToken);

            // Compute grayscale gradient magnitude for per-contour quality and optional subpixel refinement.
            gray8 = PreprocessImageHelpers.ToGray8(sourceImage.Mat, out _, out grayOwned);
            gradX = new Mat();
            gradY = new Mat();
            gradMag = new Mat();
            ContourNodeAlgorithms.ComputeGradient(gray8, gradX, gradY, gradMag);

            var retrieval = mode switch
            {
                "tree" => RetrievalModes.Tree,
                "all" or "ccomp" => RetrievalModes.CComp,
                "holes" or "hole" => RetrievalModes.CComp,
                _ => RetrievalModes.External
            };
            cancellationToken.ThrowIfCancellationRequested();
            ContourNodesHelper.FindContoursWithConnectivity(
                analysis,
                retrieval,
                approxMode,
                connectivity,
                out var contours,
                out var hierarchy,
                cancellationToken);

            var candidates = new List<(int SourceIndex, int SourceParent, bool IsHole, Point[] Points)>();
            for (var i = 0; i < contours.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = retrieval == RetrievalModes.External ? -1 : hierarchy?[i].Parent ?? -1;
                var isHole = false;
                if (parent >= 0 && hierarchy is not null)
                {
                    var depth = 0;
                    var cursor = parent;
                    var guard = 0;
                    while (cursor >= 0 && guard++ < contours.Length)
                    {
                        depth++;
                        cursor = hierarchy[cursor].Parent;
                    }
                    isHole = (depth & 1) == 1;
                }
                if (mode is "holes" or "hole" && !isHole) continue;
                if (ContourNodeAlgorithms.ContourArea(contours[i], false) < minArea) continue;
                candidates.Add((i, parent, isHole, contours[i]));
            }

            // ParentIndex always addresses the emitted list. If its parent was filtered/truncated
            // (or holes-only omitted the external ring), retain IsHole and use -1 for no emitted parent.
            var selected = candidates.Take(maxCount).ToArray();
            // 截断必须可见：maxCount 默认 200，超过 200 条候选时下游只能看到前 200 条。
            var candidateCount = candidates.Count;
            var emittedCount = selected.Length;
            var truncated = candidateCount > emittedCount;
            if (truncated && failOnTruncate)
                throw new InvalidOperationException($"contour.extract stage=maxCount: candidateCount={candidateCount}, retainedCount={emittedCount}, maxCount={maxCount}; strict truncation policy rejected the result without emitting partial contours.");
            var outputIndexBySource = selected.Select((candidate, index) => (candidate.SourceIndex, index))
                .ToDictionary(x => x.SourceIndex, x => x.index);
            var results = new List<VisionContour>(emittedCount);
            var sampling = new List<object>(emittedCount);
            var sampledCount = 0;
            var topologyChangeCount = 0;
            var precision = subpixel ? ContourPrecision.Subpixel : ContourPrecision.Pixel;
            for (var index = 0; index < selected.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidate = selected[index];
                var parent = outputIndexBySource.TryGetValue(candidate.SourceParent, out var mappedParent) ? mappedParent : -1;
                var quality = ContourNodesHelper.ComputeContourQuality(candidate.Points, gradMag);
                var refined = subpixel
                    ? ContourNodesHelper.RefineSubpixel(candidate.Points, maxPoints, gradX, gradY, gradMag)
                    : null;
                var contour = ContourNodesHelper.ToContour(
                    candidate.Points,
                    index,
                    parent,
                    candidate.IsHole,
                    maxPoints,
                    sourceId: node.Id,
                    sourceImageSize: new VisionImageSize(sourceImage.Mat.Cols, sourceImage.Mat.Rows),
                    pixelOrSubpixel: precision,
                    quality: quality,
                    refinedPoints: refined,
                    cancellationToken: cancellationToken);
                var sampled = candidate.Points.Length > maxPoints;
                var selfIntersection = sampled ? RegionGapMath.FindSelfIntersection(contour.Points, cancellationToken) : null;
                if (sampled)
                {
                    sampledCount++;
                    if (selfIntersection is not null) topologyChangeCount++;
                }
                results.Add(contour);
                // 抽稀只影响 Points；Area/Perimeter/Circularity 仍由原始点计算，来源必须显式标注。
                sampling.Add(new
                {
                    sourceIndex = candidate.SourceIndex,
                    outputIndex = index,
                    sourcePointCount = candidate.Points.Length,
                    outputPointCount = contour.Points.Count,
                    sampled,
                    metricsSource = "original-points",
                    sampledSelfIntersection = selfIntersection is { } pair ? new { firstEdge = pair.First, secondEdge = pair.Second } : null
                });
            }
            var samplingJson = JsonSerializer.Serialize(sampling);
            var meanQuality = results.Count > 0 ? results.Average(x => x.Quality) : 0d;

            var diag = CoordinateValidation.Diagnostics(Type,
                ("found", results.Count > 0), ("count", emittedCount), ("emittedCount", emittedCount),
                ("inputCount", candidateCount), ("candidateCount", candidateCount), ("truncated", truncated),
                ("holes", results.Count(x => x.IsHole)),
                ("mode", mode), ("connectivity", connectivity), ("approximation", approximation),
                ("subpixel", subpixel), ("pixelOrSubpixel", precision), ("meanQuality", meanQuality),
                ("binarize", effectiveBinarize), ("minArea", minArea),
                ("hasMask", inputMask is not null),
                ("maxCount", maxCount), ("pointBudget", maxPoints), ("roi", roi?.Type.ToString() ?? "FullImage"),
                ("roiSource", roiSource), ("roiContract", "port overrides parameter; ROI and output points stay in original-image coordinates"),
                ("truncationStage", truncated ? "maxCount" : "none"), ("retainedCount", emittedCount), ("failOnTruncate", failOnTruncate),
                ("metricsSource", "original-points"), ("sampledCount", sampledCount), ("topologyChangeCount", topologyChangeCount));
            var overlays = new List<VisionOverlay>();
            for (var i = 0; i < results.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var contour = results[i];
                overlays.Add(new VisionOverlay(
                    $"contour-{i}",
                    VisionOverlayType.Contour,
                    Label: contour.IsHole ? $"hole #{i} A={contour.Area:0}" : $"#{i} A={contour.Area:0}",
                    Points: contour.Points.Select(p => new VisionOverlayPoint(p.X, p.Y)).ToArray(),
                    Stroke: contour.IsHole ? "#ff4d4f" : "#52c41a",
                    StrokeWidth: 1.5));
            }

            cancellationToken.ThrowIfCancellationRequested();
            var outputs = new Dictionary<string, VisionValue>
            {
                ["image"] = VisionValue.Image(sourceImage.CloneOwned()),
                ["contours"] = VisionValue.Contours(results),
                ["sourceRegion"] = VisionValue.Region(sourceRegion),
                ["count"] = VisionValue.Integer(emittedCount),
                ["emittedCount"] = VisionValue.Integer(emittedCount),
                ["inputCount"] = VisionValue.Integer(candidateCount),
                ["candidateCount"] = VisionValue.Integer(candidateCount),
                ["truncated"] = VisionValue.Boolean(truncated),
                ["found"] = VisionValue.Boolean(results.Count > 0),
                ["sampledCount"] = VisionValue.Integer(sampledCount),
                ["topologyChangeCount"] = VisionValue.Integer(topologyChangeCount),
                ["samplingJson"] = VisionValue.String(samplingJson),
                ["diagnostics"] = VisionValue.String(diag)
            };
            return ValueTask.FromResult(new NodeExecutorResult(
                outputs,
                new Dictionary<string, object?>
                {
                    ["found"] = results.Count > 0,
                    ["count"] = emittedCount,
                    ["emittedCount"] = emittedCount,
                    ["candidateCount"] = candidateCount,
                    ["truncated"] = truncated,
                    ["holes"] = results.Count(x => x.IsHole),
                    ["mode"] = mode,
                    ["connectivity"] = connectivity,
                    ["approximation"] = approximation,
                    ["subpixel"] = subpixel,
                    ["meanQuality"] = meanQuality,
                    ["binarize"] = effectiveBinarize,
                    ["threshold"] = binarize == "fixed" ? threshold : null,
                    ["invert"] = invert,
                    ["minArea"] = minArea,
                    ["autoGray"] = autoGray,
                    ["roi"] = roi?.Type.ToString() ?? "FullImage",
                    ["hasMask"] = inputMask is not null,
                    ["pointBudget"] = maxPoints,
                    ["sampledCount"] = sampledCount,
                    ["topologyChangeCount"] = topologyChangeCount,
                    ["samplingJson"] = samplingJson,
                    ["diagnostics"] = diag
                },
                overlays));
        }
        finally
        {
            gradMag?.Dispose();
            gradY?.Dispose();
            gradX?.Dispose();
            grayOwned?.Dispose();
            domainMask?.Dispose();
            binary?.Dispose();
            masked?.Dispose();
        }
    }
}
