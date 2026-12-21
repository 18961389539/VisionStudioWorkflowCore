using System.Diagnostics;
using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

internal sealed record SegmentationRequest(
    string NodeType, string Mode, bool Advanced,
    int ThresholdMin, int ThresholdMax,
    double GrowTolerance, string GrowSeedsJson, int SeedRow, int SeedColumn,
    int EdgeLow, int EdgeHigh, double EdgeAlpha, int EdgeCloseSize,
    int WatershedThreshold, string MserPolarity, int MserMinArea, int MserMaxArea, int MserDelta,
    int MaxPixels, int MinRegionArea, int MaxRegions, double TimeBudgetMs,
    int MaxMarkerObjects, int MaxMarkerRuns);

/// <summary>
/// 高级/标准区域分割节点的共享实现：显式模式、独立参数、ROI/domain、区域过滤、
/// 最大区域数/时间预算、前景比例与 Otsu eta² 质量评分、参数组合前置拒绝。
/// </summary>
internal static class JLVisionSegmentationCore
{
    private static readonly Dictionary<string, string[]> ModeParameters = new(StringComparer.Ordinal)
    {
        ["threshold"] = ["thresholdMin", "thresholdMax"],
        ["regionGrowing"] = ["growTolerance", "growSeedsJson"],
        ["edgeSegmentation"] = ["edgeLow", "edgeHigh", "edgeAlpha", "edgeCloseSize"],
        ["watersheds"] = [],
        ["watershedsMarker"] = ["maxMarkerObjects", "maxMarkerRuns"],
        ["watershedsThreshold"] = ["threshold"],
        ["mser"] = ["minArea", "maxArea", "delta", "polarity"]
    };

    private static readonly (string Name, string Kind, object Default)[] OwnedParameters =
    [
        ("thresholdMin", "int", 128), ("thresholdMax", "int", 255),
        ("growTolerance", "double", 5d), ("growSeedsJson", "string", ""),
        ("edgeLow", "int", 20), ("edgeHigh", "int", 60), ("edgeAlpha", "double", 1d), ("edgeCloseSize", "int", 3),
        ("threshold", "int", 10), ("minArea", "int", 10), ("maxArea", "int", 10000), ("delta", "int", 5), ("polarity", "string", "both"),
        ("maxMarkerObjects", "int", 5000), ("maxMarkerRuns", "int", 200000)
    ];

    public static NodeExecutorResult Execute(
        NodeExecutionContext context, NodeDefinition node, string nodeType, string mode, bool advanced, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(nodeType + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var stopwatch = Stopwatch.StartNew();
        var request = Parse(node, nodeType, mode, advanced);

        var (sourceImage, domain) = RegionNodeHelpers.Source(context);
        var sourceMat = sourceImage.Mat;
        if (sourceMat.Empty()) throw new InvalidOperationException(nodeType + " requires a non-empty image.");
        var width = sourceMat.Width; var height = sourceMat.Height;
        var canvasPixels = (long)width * height;
        if (canvasPixels > request.MaxPixels)
            throw new InvalidOperationException(
                $"{nodeType} stage=pixel-budget: image is {width}x{height} ({canvasPixels} px), above maxPixels={request.MaxPixels}; native segmentation would exceed the canvas budget.");
        if (domain is not null)
        {
            if (domain.Width != width || domain.Height != height)
                throw new InvalidOperationException($"{nodeType} domainImage domain size mismatch: image={width}x{height}, domain={domain.Width}x{domain.Height}.");
            if (!string.Equals(domain.CoordinateSystem, VisionRegion.ImagePixelCenterContract, StringComparison.Ordinal))
                throw new InvalidOperationException($"{nodeType} domainImage domain requires coordinate contract '{VisionRegion.ImagePixelCenterContract}'; actual '{domain.CoordinateSystem}'.");
        }
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);
        int[]? growRows = null, growColumns = null;
        if (mode == "regionGrowing") (growRows, growColumns) = ResolveSeeds(request, width, height);

        Mat? analysisMask = null;
        VisionRegion? primary = null, secondary = null;
        var markerObjectCount = 0; var markerRunCount = 0L;
        long effectiveThreshold = request.WatershedThreshold;
        double thresholdScale = 1;
        try
        {
            if (domain is not null) analysisMask = JLVisionRegions.Mask(domain);
            if (roi is not null)
            {
                using var roiMask = roi.BuildMask(new Size(width, height), token);
                if (analysisMask is null) analysisMask = roiMask.Clone();
                else { var combined = SegmentationOps.BitwiseAnd(analysisMask, roiMask); analysisMask.Dispose(); analysisMask = combined; }
            }
            var analysisAreaPixels = analysisMask is null ? canvasPixels : SegmentationOps.CountNonZero(analysisMask);
            var coversCanvas = analysisAreaPixels == canvasPixels;
            if (analysisAreaPixels == 0)
            {
                primary = new VisionRegion(width, height, []);
                if (mode == "mser") secondary = new VisionRegion(width, height, []);
            }
            else
            {
                VisionRegion rawPrimary; VisionRegion? rawSecondary;
                using (var image = NativeGray(sourceMat))
                {
                    switch (mode)
                    {
                        case "threshold":
                        {
                            var depth = sourceMat.Depth();
                            if (depth is not (MatType.CV_8U or MatType.CV_16U))
                                throw new InvalidOperationException($"{nodeType} threshold mode supports byte or uint2 single-channel images; actual depth={depth}.");
                            thresholdScale = depth == MatType.CV_16U ? 65535d / 255d : 1d;
                            var low = Math.Round(request.ThresholdMin * thresholdScale);
                            var high = Math.Round(request.ThresholdMax * thresholdScale);
                            using var raw = image.Threshold(low, high);
                            using var split = raw.Connection();
                            rawPrimary = JLVisionRegions.FromNative(split, width, height, token);
                            rawSecondary = null;
                            break;
                        }
                        case "regionGrowing":
                        {
                            using var rows = new JlTuple(growRows!.Select(value => (double)value).ToArray());
                            using var columns = new JlTuple(growColumns!.Select(value => (double)value).ToArray());
                            using var raw = image.RegiongrowingMean(rows, columns, request.GrowTolerance, 1);
                            rawPrimary = JLVisionRegions.FromNative(raw, width, height, token);
                            rawSecondary = null;
                            break;
                        }
                        case "edgeSegmentation":
                        {
                            if (sourceMat.Depth() != MatType.CV_8U)
                                throw new InvalidOperationException($"{nodeType} edgeSegmentation supports 8-bit images only; actual depth={sourceMat.Depth()}.");
                            using var edges = image.EdgesImage(out var direction, "canny", request.EdgeAlpha, "nms", request.EdgeLow, request.EdgeHigh);
                            direction.Dispose();
                            using var amplitude = JLVisionImages.ToMat(edges);
                            using var enclosed = SegmentationOps.ExtractEnclosedRegions(amplitude, request.EdgeCloseSize, token);
                            rawPrimary = MaskToComponents(enclosed, width, height, token);
                            rawSecondary = null;
                            break;
                        }
                        case "watersheds":
                        {
                            JlRegion? boundary = null;
                            try
                            {
                                using var raw = image.Watersheds(out boundary);
                                rawPrimary = JLVisionRegions.FromNative(raw, width, height, token);
                                rawSecondary = JLVisionRegions.FromNative(boundary!, width, height, token);
                            }
                            finally { boundary?.Dispose(); }
                            break;
                        }
                        case "watershedsMarker":
                        {
                            var markers = context.Require<VisionRegion>("markers");
                            if (markers.Width != width || markers.Height != height || markers.Components.Count == 0)
                                throw new InvalidOperationException($"markers region must be non-empty and match image size: image={width}x{height}, markers={markers.Width}x{markers.Height}, markerObjects={markers.Components.Count}.");
                            if (!string.Equals(markers.CoordinateSystem, VisionRegion.ImagePixelCenterContract, StringComparison.Ordinal))
                                throw new InvalidOperationException($"watershedsMarker requires markers in coordinate contract '{VisionRegion.ImagePixelCenterContract}'; actual '{markers.CoordinateSystem}'.");
                            if (markers.Components.Count > request.MaxMarkerObjects)
                                throw new InvalidOperationException($"stage=marker-budget: markerObjects={markers.Components.Count}, maxMarkerObjects={request.MaxMarkerObjects}; native marker segmentation would allocate a matching label image.");
                            markerObjectCount = markers.Components.Count;
                            markerRunCount = markers.Components.Sum(component => (long)component.Runs.Count);
                            if (markerRunCount > request.MaxMarkerRuns)
                                throw new InvalidOperationException($"stage=marker-run-budget: markerRunCount={markerRunCount}, maxMarkerRuns={request.MaxMarkerRuns}.");
                            using var nativeMarkers = JLVisionRegions.ToNative(markers);
                            using var raw = image.WatershedsMarker(nativeMarkers);
                            rawPrimary = JLVisionRegions.FromNative(raw, width, height, token);
                            rawSecondary = null;
                            break;
                        }
                        case "watershedsThreshold":
                        {
                            var depth = sourceMat.Depth();
                            if (depth is not (MatType.CV_8U or MatType.CV_16U))
                                throw new InvalidOperationException($"{nodeType} watershedsThreshold supports byte or uint2 images; actual depth={depth}.");
                            thresholdScale = depth == MatType.CV_16U ? 65535d / 255d : 1d;
                            effectiveThreshold = (int)Math.Round(request.WatershedThreshold * thresholdScale);
                            using var raw = image.WatershedsThreshold((int)effectiveThreshold);
                            rawPrimary = JLVisionRegions.FromNative(raw, width, height, token);
                            rawSecondary = null;
                            break;
                        }
                        case "mser":
                        {
                            JlRegion? light = null;
                            try
                            {
                                using var names = new JlTuple();
                                using var values = new JlTuple();
                                using var raw = image.SegmentImageMser(out light, request.MserPolarity, request.MserMinArea, request.MserMaxArea, request.MserDelta, names, values);
                                rawPrimary = JLVisionRegions.FromNative(raw, width, height, token);
                                rawSecondary = JLVisionRegions.FromNative(light!, width, height, token);
                            }
                            finally { light?.Dispose(); }
                            break;
                        }
                        default: throw new InvalidOperationException($"Unsupported segmentation operator '{mode}'.");
                    }
                }

                if (analysisMask is null || coversCanvas)
                {
                    primary = rawPrimary; secondary = rawSecondary;
                }
                else if (mode is "threshold" or "edgeSegmentation")
                {
                    primary = RestrictPixelSet(rawPrimary, analysisMask, width, height, token);
                    secondary = rawSecondary;
                }
                else
                {
                    primary = RestrictComponents(rawPrimary, analysisMask, width, height, token);
                    secondary = rawSecondary is null ? null : RestrictComponents(rawSecondary, analysisMask, width, height, token);
                }
            }

            var includeSecondary = mode == "mser";
            var filtered = ApplyFilters(primary, secondary, width, height, includeSecondary, request.MinRegionArea, request.MaxRegions);
            primary = filtered.Primary;
            secondary = includeSecondary ? filtered.Secondary : secondary;

            var primaryArea = RegionPixelArea(primary);
            var secondaryArea = secondary is null ? 0L : RegionPixelArea(secondary);
            var countedPixels = primaryArea + (includeSecondary ? secondaryArea : 0);
            var foregroundRatio = canvasPixels > 0 ? (double)countedPixels / canvasPixels : 0;
            var domainRatio = analysisAreaPixels > 0 ? (double)countedPixels / analysisAreaPixels : 0;

            var countedComponents = primary.Components.Count + (includeSecondary ? secondary?.Components.Count ?? 0 : 0);
            var emptyReason = countedComponents > 0
                ? null
                : analysisAreaPixels == 0
                    ? "analysis-domain-empty"
                    : filtered.CandidateCount > 0
                        ? "all-regions-filtered"
                        : mode switch
                    {
                        "threshold" => "no-pixels-in-threshold-range",
                        "regionGrowing" => "no-regions-grown",
                        "edgeSegmentation" => "no-enclosed-regions",
                        "watershedsMarker" => "markers-produced-no-basins",
                        "watershedsThreshold" => "no-basins-above-threshold",
                        "mser" => "no-regions-within-area-and-delta",
                        _ => "no-watershed-basins"
                    };

            using var qualityMask = BuildForegroundMask(primary, includeSecondary ? secondary : null);
            using var gray8 = RecognitionImageHelpers.ToGray8(sourceMat);
            var quality = SegmentationOps.EvaluateQuality(gray8, qualityMask, analysisMask, token);

            var backend = mode == "edgeSegmentation" ? "jlvision+opencv" : "jlvision";
            var effectiveParameters = EffectiveParameters(request, thresholdScale, effectiveThreshold, growRows, growColumns, markerObjectCount, markerRunCount);
            var outputContract = mode switch
            {
                "mser" => "region=darkRegion; secondaryRegion=lightRegion; count=darkCount+lightCount; candidateCount=dark+light candidates before minRegionArea/maxRegions",
                "watersheds" => "region=basins; secondaryRegion=watershed-boundary; count=primary basins; candidateCount=basins before minRegionArea/maxRegions",
                "watershedsThreshold" => "region=basins; secondaryRegion/darkRegion/lightRegion are not emitted; count=retained basins",
                "watershedsMarker" => "region=basins; secondaryRegion/darkRegion/lightRegion are not emitted; count=retained basins",
                _ => $"region=regions from {mode}; secondaryRegion/darkRegion/lightRegion are not emitted; count=retained components"
            };

            stopwatch.Stop();
            var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
            if (request.TimeBudgetMs > 0 && elapsedMs > request.TimeBudgetMs)
                throw new InvalidOperationException(
                    $"{nodeType} stage=time-budget: elapsedMs={elapsedMs:0.###} exceeds timeBudgetMs={request.TimeBudgetMs:0.###}; native segmentation cannot be interrupted mid-call.");

            var primaryCount = primary.Components.Count;
            var secondaryCount = secondary?.Components.Count ?? 0;
            var count = mode == "mser" ? primaryCount + secondaryCount : primaryCount;
            var diagnostics = JsonSerializer.Serialize(new
            {
                node = nodeType, operation = mode, method = mode, backend, effectiveParameters, outputContract,
                width, height, canvasPixels, maxPixels = request.MaxPixels,
                primaryObjectCount = primaryCount, primaryArea, secondaryObjectCount = secondaryCount, secondaryArea,
                candidateCount = filtered.CandidateCount,
                filteredOutByArea = filtered.FilteredOutByArea,
                omittedByMaxRegions = filtered.OmittedByMaxRegions,
                truncated = filtered.Truncated,
                minRegionArea = request.MinRegionArea, maxRegions = request.MaxRegions,
                foregroundPixels = countedPixels, foregroundRatio, foregroundRatioBasis = "canvas", foregroundRatioOfAnalysisArea = domainRatio,
                analysisAreaPixels, roiApplied = roi is not null, domainApplied = domain is not null,
                quality = quality.Score,
                qualityDetails = new
                {
                    model = "otsu-eta-squared", version = 1,
                    foregroundPixels = quality.ForegroundPixels, backgroundPixels = quality.BackgroundPixels,
                    foregroundMean = quality.ForegroundMean, backgroundMean = quality.BackgroundMean,
                    foregroundStdDev = quality.ForegroundStdDev, backgroundStdDev = quality.BackgroundStdDev,
                    totalVariance = quality.TotalVariance, betweenClassVariance = quality.BetweenClassVariance,
                    reason = quality.Reason
                },
                emptyReason, markerObjectCount, markerRunCount, elapsedMs = Math.Round(elapsedMs, 3), timeBudgetMs = request.TimeBudgetMs,
                edgeClosureBackend = mode == "edgeSegmentation" ? "opencv" : null
            });

            var outputs = new Dictionary<string, VisionValue>
            {
                ["region"] = VisionValue.Region(primary),
                ["count"] = VisionValue.Integer(count),
                ["found"] = VisionValue.Boolean(count > 0),
                ["method"] = VisionValue.String(mode),
                ["backend"] = VisionValue.String(backend),
                ["candidateCount"] = VisionValue.Integer(filtered.CandidateCount),
                ["foregroundRatio"] = VisionValue.Double(foregroundRatio),
                ["quality"] = VisionValue.Double(quality.Score),
                ["truncated"] = VisionValue.Boolean(filtered.Truncated),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            if (advanced)
            {
                outputs["primaryCount"] = VisionValue.Integer(primaryCount);
                if (mode == "mser")
                {
                    var light = secondary ?? new VisionRegion(width, height, []);
                    outputs["secondaryRegion"] = VisionValue.Region(light);
                    outputs["darkRegion"] = VisionValue.Region(primary);
                    outputs["lightRegion"] = VisionValue.Region(light);
                    outputs["secondaryCount"] = VisionValue.Integer(light.Components.Count);
                    outputs["darkCount"] = VisionValue.Integer(primaryCount);
                    outputs["lightCount"] = VisionValue.Integer(light.Components.Count);
                }
                else if (mode == "watersheds")
                {
                    var boundary = secondary ?? new VisionRegion(width, height, []);
                    outputs["secondaryRegion"] = VisionValue.Region(boundary);
                    outputs["secondaryCount"] = VisionValue.Integer(boundary.Components.Count);
                }
            }

            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = "jlvision", ["operator"] = mode, ["method"] = mode, ["backend"] = backend,
                ["effectiveParameters"] = effectiveParameters, ["primaryArea"] = primaryArea, ["secondaryArea"] = secondaryArea,
                ["candidateCount"] = filtered.CandidateCount, ["foregroundRatio"] = foregroundRatio, ["quality"] = quality.Score,
                ["truncated"] = filtered.Truncated, ["emptyReason"] = emptyReason, ["outputContract"] = outputContract,
                ["diagnostics"] = diagnostics
            };
            return new NodeExecutorResult(outputs, summary);
        }
        finally
        {
            analysisMask?.Dispose();
        }
    }

    private static SegmentationRequest Parse(NodeDefinition node, string nodeType, string mode, bool advanced)
    {
        if (advanced) EnsureRelevant(node, nodeType, mode);
        var request = new SegmentationRequest(
            nodeType, mode, advanced,
            128, 255, 5, "", -1, -1, 20, 60, 1, 3, 10, "both", 10, 10000, 5,
            AdvancedJl.Integer(node, "maxPixels", 64_000_000, 1000, 500_000_000),
            AdvancedJl.Integer(node, "minRegionArea", 0, 0, 1_000_000_000),
            AdvancedJl.Integer(node, "maxRegions", 1000, 1, 10_000),
            AdvancedJl.Number(node, "timeBudgetMs", 0, 0, 3_600_000),
            5000, 200000);
        return mode switch
        {
            "threshold" => ParseThreshold(node, nodeType, request),
            "regionGrowing" => ParseGrow(node, request),
            "edgeSegmentation" => ParseEdge(node, nodeType, request),
            "watershedsThreshold" => request with { WatershedThreshold = AdvancedJl.Integer(node, "threshold", 10, 0, 65535) },
            "watershedsMarker" => request with
            {
                MaxMarkerObjects = AdvancedJl.Integer(node, "maxMarkerObjects", 5000, 1, VisionRegion.MaxComponents),
                MaxMarkerRuns = AdvancedJl.Integer(node, "maxMarkerRuns", 200000, 1, VisionRegion.MaxRuns)
            },
            "mser" => ParseMser(node, nodeType, request),
            _ => request
        };
    }

    private static SegmentationRequest ParseThreshold(NodeDefinition node, string nodeType, SegmentationRequest request)
    {
        var min = AdvancedJl.Integer(node, "thresholdMin", 128, 0, 255);
        var max = AdvancedJl.Integer(node, "thresholdMax", 255, 0, 255);
        if (min > max) throw new InvalidOperationException($"{nodeType} threshold mode requires thresholdMin <= thresholdMax; got {min} > {max}.");
        return request with { ThresholdMin = min, ThresholdMax = max };
    }

    private static SegmentationRequest ParseGrow(NodeDefinition node, SegmentationRequest request)
    {
        var tolerance = AdvancedJl.Number(node, "growTolerance", 5, 0, 1_000_000);
        if (request.Advanced)
            return request with { GrowTolerance = tolerance, GrowSeedsJson = node.GetString("growSeedsJson", "").Trim() };
        return request with
        {
            GrowTolerance = tolerance,
            SeedRow = AdvancedJl.Integer(node, "seedRow", -1, -1, 1_000_000),
            SeedColumn = AdvancedJl.Integer(node, "seedColumn", -1, -1, 1_000_000)
        };
    }

    private static SegmentationRequest ParseEdge(NodeDefinition node, string nodeType, SegmentationRequest request)
    {
        var low = AdvancedJl.Integer(node, "edgeLow", 20, 0, 255);
        var high = AdvancedJl.Integer(node, "edgeHigh", 60, 0, 255);
        if (low > high) throw new InvalidOperationException($"{nodeType} edgeSegmentation requires edgeLow <= edgeHigh; got {low} > {high}.");
        return request with
        {
            EdgeLow = low, EdgeHigh = high,
            EdgeAlpha = AdvancedJl.Number(node, "edgeAlpha", 1, 0.1, 100),
            EdgeCloseSize = AdvancedJl.OddInteger(node, "edgeCloseSize", 3, 1, 31)
        };
    }

    private static SegmentationRequest ParseMser(NodeDefinition node, string nodeType, SegmentationRequest request)
    {
        var min = AdvancedJl.Integer(node, "minArea", 10, 1, 100_000_000);
        var max = AdvancedJl.Integer(node, "maxArea", 10000, 1, 100_000_000);
        if (max < min) throw new InvalidOperationException($"{nodeType} mser requires maxArea >= minArea; got maxArea={max}, minArea={min}.");
        return request with
        {
            MserMinArea = min, MserMaxArea = max,
            MserDelta = AdvancedJl.Integer(node, "delta", 5, 1, 255),
            MserPolarity = AdvancedJl.Choice(node, "polarity", "both", "both", "dark", "light")
        };
    }

    private static void EnsureRelevant(NodeDefinition node, string nodeType, string mode)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "maxPixels", "minRegionArea", "maxRegions", "timeBudgetMs" };
        foreach (var name in ModeParameters[mode]) allowed.Add(name);
        var irrelevant = new List<string>();
        foreach (var (name, kind, fallback) in OwnedParameters)
        {
            if (allowed.Contains(name)) continue;
            if (node.Parameters is null || !node.Parameters.ContainsKey(name)) continue;
            var nonDefault = kind switch
            {
                "int" => node.GetInt(name, (int)fallback) != (int)fallback,
                "double" => !node.GetDouble(name, (double)fallback).Equals((double)fallback),
                _ => !string.Equals(node.GetString(name, (string)fallback), (string)fallback, StringComparison.Ordinal)
            };
            if (nonDefault) irrelevant.Add(name);
        }
        if (irrelevant.Count > 0)
            throw new InvalidOperationException(
                $"{nodeType} operator='{mode}' rejects irrelevant non-default parameters: {string.Join(",", irrelevant)}; effective parameters: {string.Join(",", allowed.Order(StringComparer.Ordinal))}.");
    }

    private static (int[] Rows, int[] Columns) ResolveSeeds(SegmentationRequest request, int width, int height)
    {
        var rows = new List<int>(); var columns = new List<int>();
        if (!request.Advanced)
        {
            rows.Add(request.SeedRow < 0 ? height / 2 : request.SeedRow);
            columns.Add(request.SeedColumn < 0 ? width / 2 : request.SeedColumn);
        }
        else if (string.IsNullOrWhiteSpace(request.GrowSeedsJson))
        {
            rows.Add(height / 2); columns.Add(width / 2);
        }
        else
        {
            JsonDocument document;
            try { document = JsonDocument.Parse(request.GrowSeedsJson); }
            catch (JsonException exception) { throw new InvalidOperationException($"{request.NodeType} growSeedsJson must be a JSON array of [row, column] integer pairs.", exception); }
            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException($"{request.NodeType} growSeedsJson must be a JSON array of [row, column] integer pairs.");
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 2
                        || !item[0].TryGetInt32(out var row) || !item[1].TryGetInt32(out var column))
                        throw new InvalidOperationException($"{request.NodeType} growSeedsJson entries must be [row, column] integer pairs.");
                    rows.Add(row); columns.Add(column);
                }
            }
            if (rows.Count == 0) { rows.Add(height / 2); columns.Add(width / 2); }
            if (rows.Count > 256) throw new InvalidOperationException($"{request.NodeType} growSeedsJson supports at most 256 seeds; got {rows.Count}.");
        }
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i] < 0 || rows[i] >= height || columns[i] < 0 || columns[i] >= width)
                throw new InvalidOperationException($"{request.NodeType} regionGrowing seed ({rows[i]}, {columns[i]}) lies outside the image {width}x{height}.");
        }
        if (rows.Count > 1)
        {
            var seen = new HashSet<(int, int)>(); var keepRows = new List<int>(); var keepColumns = new List<int>();
            for (var i = 0; i < rows.Count; i++)
                if (seen.Add((rows[i], columns[i]))) { keepRows.Add(rows[i]); keepColumns.Add(columns[i]); }
            rows = keepRows; columns = keepColumns;
        }
        return (rows.ToArray(), columns.ToArray());
    }

    private static JlImage NativeGray(Mat source)
    {
        var image = JLVisionImages.FromMat(source);
        try
        {
            using var channels = image.CountChannels();
            if (channels.I == 3) { var gray = image.Rgb1ToGray(); image.Dispose(); return gray; }
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static VisionRegion MaskToComponents(Mat mask, int width, int height, CancellationToken token)
    {
        if (SegmentationOps.CountNonZero(mask) == 0) return new VisionRegion(width, height, []);
        token.ThrowIfCancellationRequested();
        using var jlMask = JLVisionImages.FromMat(mask);
        using var thresholded = jlMask.Threshold(1.0, 255.0);
        using var connected = thresholded.Connection();
        return JLVisionRegions.FromNative(connected, width, height, token);
    }

    private static VisionRegion RestrictPixelSet(VisionRegion source, Mat mask, int width, int height, CancellationToken token)
    {
        if (source.Components.Count == 0) return new VisionRegion(width, height, []);
        using var sourceMask = JLVisionRegions.Mask(source);
        using var clipped = SegmentationOps.BitwiseAnd(sourceMask, mask);
        var result = MaskToComponents(clipped, width, height, token);
        return result.WithMetadata(source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
    }

    private static VisionRegion RestrictComponents(VisionRegion source, Mat mask, int width, int height, CancellationToken token)
    {
        if (source.Components.Count == 0) return new VisionRegion(width, height, []);
        var kept = new List<VisionRegionComponent>(source.Components.Count);
        foreach (var component in source.Components)
        {
            token.ThrowIfCancellationRequested();
            var single = new VisionRegion(width, height, [component], source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
            using var componentMask = JLVisionRegions.Mask(single);
            using var clipped = SegmentationOps.BitwiseAnd(componentMask, mask);
            if (SegmentationOps.CountNonZero(clipped) == 0) continue;
            var pieces = MaskToComponents(clipped, width, height, token);
            kept.AddRange(pieces.Components);
        }
        return new VisionRegion(width, height, kept, source.CoordinateSystem, source.SchemaVersion, source.SourceRegionId);
    }

    private sealed record FilteredRegions(
        VisionRegion Primary, VisionRegion? Secondary, int CandidateCount, int FilteredOutByArea, int OmittedByMaxRegions, bool Truncated);

    private static FilteredRegions ApplyFilters(
        VisionRegion primary, VisionRegion? secondary, int width, int height, bool includeSecondary, int minRegionArea, int maxRegions)
    {
        var items = new List<(int Group, int Index, long Area, int Row, int Column, VisionRegionComponent Component)>();
        for (var i = 0; i < primary.Components.Count; i++) items.Add(Item(0, i, primary.Components[i]));
        if (includeSecondary && secondary is not null)
            for (var i = 0; i < secondary.Components.Count; i++) items.Add(Item(1, i, secondary.Components[i]));
        var candidateCount = items.Count;
        var eligible = items.Where(item => item.Area >= minRegionArea).ToList();
        var filteredOutByArea = candidateCount - eligible.Count;
        HashSet<(int Group, int Index)> keep;
        var omitted = 0;
        if (eligible.Count > maxRegions)
        {
            omitted = eligible.Count - maxRegions;
            keep = eligible.OrderByDescending(item => item.Area)
                .ThenBy(item => item.Row).ThenBy(item => item.Column)
                .ThenBy(item => item.Group).ThenBy(item => item.Index)
                .Take(maxRegions).Select(item => (item.Group, item.Index)).ToHashSet();
        }
        else
        {
            keep = eligible.Select(item => (item.Group, item.Index)).ToHashSet();
        }
        var primaryKept = primary.Components.Where((_, index) => keep.Contains((0, index))).ToArray();
        var rebuiltPrimary = new VisionRegion(width, height, primaryKept, primary.CoordinateSystem, primary.SchemaVersion, primary.SourceRegionId);
        VisionRegion? rebuiltSecondary = secondary;
        if (includeSecondary)
        {
            var secondaryKept = secondary?.Components.Where((_, index) => keep.Contains((1, index))).ToArray() ?? [];
            rebuiltSecondary = new VisionRegion(width, height, secondaryKept, secondary?.CoordinateSystem ?? VisionRegion.ImagePixelCenterContract,
                secondary?.SchemaVersion ?? 1, secondary?.SourceRegionId);
        }
        return new FilteredRegions(rebuiltPrimary, rebuiltSecondary, candidateCount, filteredOutByArea, omitted, omitted > 0);

        static (int, int, long, int, int, VisionRegionComponent) Item(int group, int index, VisionRegionComponent component)
        {
            long area = 0; foreach (var run in component.Runs) area += run.EndColumn - run.StartColumn + 1L;
            var first = component.Runs[0];
            return (group, index, area, first.Row, first.StartColumn, component);
        }
    }

    private static long RegionPixelArea(VisionRegion region)
    {
        long area = 0;
        foreach (var component in region.Components)
            foreach (var run in component.Runs) area += run.EndColumn - run.StartColumn + 1L;
        return area;
    }

    private static Mat? BuildForegroundMask(VisionRegion primary, VisionRegion? secondary)
    {
        if (primary.Components.Count == 0 && (secondary is null || secondary.Components.Count == 0)) return null;
        using var primaryMask = JLVisionRegions.Mask(primary);
        if (secondary is null || secondary.Components.Count == 0) return primaryMask.Clone();
        using var secondaryMask = JLVisionRegions.Mask(secondary);
        return SegmentationOps.BitwiseOr(primaryMask, secondaryMask);
    }

    private static object EffectiveParameters(
        SegmentationRequest request, double thresholdScale, long effectiveThreshold, int[]? growRows, int[]? growColumns,
        int markerObjectCount, long markerRunCount) => request.Mode switch
    {
        "threshold" => new
        {
            thresholdMin = request.ThresholdMin, thresholdMax = request.ThresholdMax,
            effectiveThresholdMin = Math.Round(request.ThresholdMin * thresholdScale), effectiveThresholdMax = Math.Round(request.ThresholdMax * thresholdScale),
            scale = thresholdScale, pixelType = thresholdScale > 1 ? "uint2" : "byte"
        },
        "regionGrowing" => new
        {
            tolerance = request.GrowTolerance, seedRows = growRows, seedColumns = growColumns,
            seedSource = request.Advanced ? (string.IsNullOrWhiteSpace(request.GrowSeedsJson) ? "center-default" : "growSeedsJson") : (request.SeedRow < 0 || request.SeedColumn < 0 ? "center-or-parameter" : "seedRow/seedColumn"),
            minSize = 1
        },
        "edgeSegmentation" => new
        {
            edgeLow = request.EdgeLow, edgeHigh = request.EdgeHigh, edgeAlpha = request.EdgeAlpha, edgeCloseSize = request.EdgeCloseSize,
            edgeDetector = "jlvision.edgesImage.canny-nms", edgeClosureBackend = "opencv"
        },
        "watersheds" => new { threshold = (int?)null },
        "watershedsMarker" => new { maxMarkerObjects = request.MaxMarkerObjects, maxMarkerRuns = request.MaxMarkerRuns, markerObjectCount, markerRunCount },
        "watershedsThreshold" => new
        {
            inputThreshold = request.WatershedThreshold, effectiveThreshold, scale = thresholdScale,
            pixelType = thresholdScale > 1 ? "uint2" : "byte"
        },
        "mser" => new { minArea = request.MserMinArea, maxArea = request.MserMaxArea, delta = request.MserDelta, polarity = request.MserPolarity },
        _ => new { }
    };
}
