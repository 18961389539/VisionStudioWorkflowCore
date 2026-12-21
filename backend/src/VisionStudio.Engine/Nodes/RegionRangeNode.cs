using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class RegionFromRangeNode : IVisionNodeExecutor
{
    public string Type => "region.fromRange";

    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (node is null) throw new InvalidOperationException(Type + " requires a node definition.");
        if (context is null) throw new ArgumentNullException(nameof(context));
        var mode = CoordinateValidation.RequireNonEmpty(node.GetString("mode", "gray"), "mode").ToLowerInvariant();
        if (mode is not ("gray" or "color"))
            throw new InvalidOperationException($"Unsupported region range mode '{mode}'.");
        var emptyPolicy = CoordinateValidation.RequireNonEmpty(node.GetString("emptyPolicy", "empty"), "emptyPolicy").ToLowerInvariant();
        if (emptyPolicy is not ("empty" or "fail"))
            throw new InvalidOperationException("region.fromRange emptyPolicy must be empty or fail.");
        var lowerInclusive = node.GetBool("lowerInclusive", true);
        var upperInclusive = node.GetBool("upperInclusive", true);
        var narrowRangeRatio = node.GetDouble("narrowRangeRatio", 0.01);
        if (!double.IsFinite(narrowRangeRatio) || narrowRangeRatio is < 0 or > 1)
            throw new InvalidOperationException("region.fromRange narrowRangeRatio must be finite within 0..1.");
        var wideRangeRatio = node.GetDouble("wideRangeRatio", 0.95);
        if (!double.IsFinite(wideRangeRatio) || wideRangeRatio is < 0 or > 1)
            throw new InvalidOperationException("region.fromRange wideRangeRatio must be finite within 0..1.");
        if (narrowRangeRatio > wideRangeRatio)
            throw new InvalidOperationException("region.fromRange narrowRangeRatio must be <= wideRangeRatio.");
        var invert = node.GetBool("invert", false);

        var (source, domain) = RegionNodeHelpers.Source(context);
        if (source.Mat is null) throw new InvalidOperationException("region.fromRange image mat must be non-null.");
        if (source.Width < 1 || source.Height < 1)
            throw new InvalidOperationException("region.fromRange requires a non-empty image.");
        if (source.Width > 16384 || source.Height > 16384)
            throw new InvalidOperationException("region.fromRange image must be at most 16384 per axis.");
        var maxPixels = node.GetInt("maxPixels", 64_000_000);
        if (maxPixels is < 1000 or > 500_000_000)
            throw new InvalidOperationException("region.fromRange maxPixels must be within 1000..500000000.");
        if ((long)source.Width * source.Height > maxPixels)
            throw new InvalidOperationException(
                $"region.fromRange.pixelBudgetExceeded: image is {source.Width}x{source.Height} ({(long)source.Width * source.Height} px), above maxPixels={maxPixels}.");

        VisionRegion? regionLimit = null;
        if (context.TryGetValue("region", out var regionValue))
        {
            regionLimit = regionValue.Require<VisionRegion>("region");
            if (regionLimit.Width != source.Width || regionLimit.Height != source.Height)
                throw new InvalidOperationException($"region.fromRange region size mismatch: source={source.Width}x{source.Height}, region={regionLimit.Width}x{regionLimit.Height}.");
            if (regionLimit.CoordinateSystem != VisionRegion.ImagePixelCenterContract)
                throw new InvalidOperationException($"region.fromRange region coordinate contract '{regionLimit.CoordinateSystem}' does not match image-pixel-center-v1.");
        }
        if (domain is not null && (domain.Width != source.Width || domain.Height != source.Height))
            throw new InvalidOperationException($"region.fromRange domain size mismatch: source={source.Width}x{source.Height}, domain={domain.Width}x{domain.Height}.");

        VisionImage? maskInput = null;
        if (context.TryGetValue("mask", out var maskValue))
        {
            maskInput = maskValue.Require<VisionImage>("mask");
            if (maskInput.Mat.Empty() || maskInput.Mat.Type() != MatType.CV_8UC1 || maskInput.Mat.Size() != source.Mat.Size())
                throw new InvalidOperationException("region.fromRange mask must be a matching single-channel 8-bit image.");
        }
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);

        var ownedMasks = new List<Mat>();
        Mat? allowedMask = null;
        RangeSegmentResult? classified = null;
        try
        {
            if (roi is not null)
            {
                var roiMask = roi.BuildMask(new Size(source.Width, source.Height), cancellationToken);
                ownedMasks.Add(roiMask);
                if (RangeSegmentOps.CountNonZero(roiMask) == 0)
                    throw new InvalidOperationException(
                        $"ROI {roi.Type} covers no pixels in the {source.Width}×{source.Height} image; the range selection would be empty.");
            }
            if (regionLimit is not null) ownedMasks.Add(JLVisionRegions.Mask(regionLimit));
            if (domain is not null) ownedMasks.Add(JLVisionRegions.Mask(domain));
            if (maskInput is not null) ownedMasks.Add(maskInput.Mat.Clone());
            allowedMask = RangeSegmentOps.CombineAllowedMasks(source.Width, source.Height, ownedMasks, cancellationToken);

            var pixelType = string.Empty;
            double lowerLimit = 0, upperLimit = 0;
            double minimumGray = 0, maximumGray = 0;
            double[]? colorMin = null, colorMax = null;
            var thresholdSource = "parameters";
            var space = "hsv";
            var sourceChannels = source.Mat.Channels();
            var boundary = new RangeBoundary(lowerInclusive, upperInclusive);

            if (mode == "gray")
            {
                var minFromPort = context.TryGetValue("minGray", out _);
                var maxFromPort = context.TryGetValue("maxGray", out _);
                minimumGray = minFromPort ? context.RequireNumber("minGray") : node.GetDouble("minGray", 128);
                maximumGray = maxFromPort ? context.RequireNumber("maxGray") : node.GetDouble("maxGray", 255);
                if (!double.IsFinite(minimumGray) || !double.IsFinite(maximumGray) || minimumGray > maximumGray)
                    throw new InvalidOperationException("region.fromRange minGray/maxGray must be finite with minGray <= maxGray.");
                var depth = source.Mat.Depth();
                (pixelType, lowerLimit, upperLimit) = depth == MatType.CV_8U ? ("byte", 0d, 255d)
                    : depth == MatType.CV_16U ? ("uint2", 0d, 65535d)
                    : depth == MatType.CV_16S ? ("int2", -32768d, 32767d)
                    : depth == MatType.CV_32S ? ("int4", (double)int.MinValue, (double)int.MaxValue)
                    : depth == MatType.CV_32F ? ("real", -(double)float.MaxValue, (double)float.MaxValue)
                    : throw new InvalidOperationException("灰度范围分割支持 byte、uint2、int2、int4 和 real 图像；请先转换像素类型。");
                if (minimumGray < lowerLimit || maximumGray > upperLimit)
                    throw new InvalidOperationException($"输入像素类型为 {pixelType}，灰度上下限必须在 {lowerLimit}..{upperLimit} 内；不会隐式缩放为 8 位。");
                if (depth == MatType.CV_32F && !AdvancedImageValidation.FiniteFloatImage(source.Mat))
                    throw new InvalidOperationException("实数灰度图包含 NaN 或无穷值。");
                thresholdSource = minFromPort && maxFromPort ? "ports"
                    : !minFromPort && !maxFromPort ? "parameters"
                    : $"mixed(min={(minFromPort ? "port" : "parameter")},max={(maxFromPort ? "port" : "parameter")})";
                using var native = JLVisionImages.FromMat(source.Mat);
                using var channels = native.CountChannels();
                sourceChannels = channels.I;
                using var grayJl = channels.I == 1 ? native.CopyImage() : native.Rgb1ToGray();
                using var grayMat = JLVisionImages.ToMat(grayJl);
                classified = RangeSegmentOps.ClassifyGray(grayMat, minimumGray, maximumGray, boundary, allowedMask, invert, cancellationToken);
            }
            else
            {
                space = node.GetString("space", "hsv").Trim().ToLowerInvariant();
                if (space is not ("rgb" or "hsv" or "lab"))
                    throw new InvalidOperationException("Color space must be rgb, hsv or lab.");
                colorMin = [node.GetDouble("min1", 0), node.GetDouble("min2", 0), node.GetDouble("min3", .5)];
                colorMax = [node.GetDouble("max1", 360), node.GetDouble("max2", 1), node.GetDouble("max3", 1)];
                var lower = space == "lab" ? new[] { 0d, -200, -200 } : new[] { 0d, 0, 0 };
                var upper = space switch { "lab" => new[] { 100d, 200, 200 }, "rgb" => new[] { 1d, 1, 1 }, _ => new[] { 360d, 1, 1 } };
                for (var i = 0; i < 3; i++)
                {
                    if (!double.IsFinite(colorMin[i]) || !double.IsFinite(colorMax[i]) || colorMin[i] < lower[i] || colorMax[i] < lower[i] ||
                        colorMin[i] > upper[i] || colorMax[i] > upper[i] || colorMin[i] > colorMax[i] && (space != "hsv" || i != 0))
                        throw new InvalidOperationException("Color bounds must fit the selected color space and be ordered (HSV hue may wrap).");
                }
                pixelType = source.Mat.Depth() switch
                {
                    MatType.CV_8U => "byte",
                    MatType.CV_16U => "uint2",
                    MatType.CV_32F => "real",
                    _ => throw new InvalidOperationException("彩色范围分割支持 8U、16U 和 32F 图像；16S/32S 请先转换像素类型。")
                };
                thresholdSource = "parameters";
                classified = RangeSegmentOps.ClassifyColor(source.Mat, space, colorMin, colorMax, boundary, allowedMask, invert, cancellationToken);
            }

            var result = classified;
            if (result.SelectedPixels == 0 && emptyPolicy == "fail")
                throw new InvalidOperationException("region.fromRange produced an empty region and emptyPolicy=fail.");
            var finalRegion = RegionNodeHelpers.MaskRegion(result.Mask, cancellationToken);
            var baseResult = RegionNodeHelpers.Result(finalRegion, cancellationToken);
            try
            {
                var count = baseResult.Outputs["count"].Require<long>("count");
                var area = baseResult.Outputs["area"].Require<double>("area");
                var found = baseResult.Outputs["found"].Require<bool>("found");
                var blobCount = found ? RegionNodeHelpers.CountBlobs(finalRegion, cancellationToken) : 0;
                var largestComponentArea = found ? RegionNodeHelpers.LargestComponentArea(finalRegion, cancellationToken) : 0d;
                var analysisPixels = result.AnalysisPixels;
                var selectedPixels = result.SelectedPixels;
                var foregroundRatio = result.ForegroundRatio;
                var areaRatio = (double)source.Width * source.Height <= 0 ? 0 : area / ((double)source.Width * source.Height);
                var hsvWrap = mode == "color" && space == "hsv" && colorMin![0] > colorMax![0];

                var warnings = new List<object>();
                if (analysisPixels == 0)
                {
                    warnings.Add(new
                    {
                        code = "empty-analysis-domain",
                        message = "Analysis domain is empty after ROI/region/domain/mask constraints.",
                        ratio = 0d, narrowRangeRatio, wideRangeRatio
                    });
                }
                else
                {
                    if (foregroundRatio < narrowRangeRatio)
                    {
                        warnings.Add(new
                        {
                            code = "range-too-narrow",
                            message = $"Selected {selectedPixels}/{analysisPixels} pixels ({foregroundRatio:P2}) is below narrowRangeRatio={narrowRangeRatio}.",
                            ratio = Math.Round(foregroundRatio, 6), threshold = narrowRangeRatio
                        });
                    }
                    if (foregroundRatio > wideRangeRatio)
                    {
                        warnings.Add(new
                        {
                            code = "range-too-wide",
                            message = $"Selected {selectedPixels}/{analysisPixels} pixels ({foregroundRatio:P2}) is above wideRangeRatio={wideRangeRatio}.",
                            ratio = Math.Round(foregroundRatio, 6), threshold = wideRangeRatio
                        });
                    }
                }
                var warningsJson = JsonSerializer.Serialize(new { schemaVersion = 1, warningCount = warnings.Count, warnings });

                string grayRangeSummary;
                if (mode == "gray")
                {
                    grayRangeSummary = JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1, mode, pixelType, channels = sourceChannels,
                        observedMin = Math.Round(result.ObservedMin[0], 6),
                        observedMax = Math.Round(result.ObservedMax[0], 6),
                        observedMean = Math.Round(result.ObservedMean[0], 6),
                        bounds = new { minGray = minimumGray, maxGray = maximumGray, lowerInclusive, upperInclusive },
                        selectedPixels, analysisPixels, foregroundRatio = Math.Round(foregroundRatio, 6),
                        inverted = invert, thresholdSource
                    });
                }
                else
                {
                    var channelNames = space switch
                    {
                        "rgb" => new[] { "R", "G", "B" },
                        "hsv" => new[] { "H", "S", "V" },
                        _ => new[] { "L*", "a*", "b*" }
                    };
                    var channelRows = Enumerable.Range(0, 3).Select(i => new
                    {
                        index = i + 1,
                        name = channelNames[i],
                        min = colorMin![i],
                        max = colorMax![i],
                        lowerInclusive,
                        upperInclusive,
                        hueWrap = space == "hsv" && i == 0 && colorMin![0] > colorMax![0],
                        observedMin = Math.Round(result.ObservedMin[i], 6),
                        observedMax = Math.Round(result.ObservedMax[i], 6),
                        observedMean = Math.Round(result.ObservedMean[i], 6)
                    }).ToArray();
                    grayRangeSummary = JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1, mode, space, pixelType, channels = channelRows,
                        selectedPixels, analysisPixels, foregroundRatio = Math.Round(foregroundRatio, 6),
                        inverted = invert, thresholdSource
                    });
                }

                var diag = CoordinateValidation.Diagnostics(Type,
                    ("mode", mode), ("emptyPolicy", emptyPolicy), ("found", found),
                    ("width", source.Width), ("height", source.Height),
                    ("pixelType", pixelType),
                    ("grayLowerLimit", mode == "gray" ? lowerLimit : null),
                    ("grayUpperLimit", mode == "gray" ? upperLimit : null),
                    ("effectiveGrayMin", mode == "gray" ? minimumGray : null),
                    ("effectiveGrayMax", mode == "gray" ? maximumGray : null),
                    ("thresholdSource", thresholdSource), ("lowerInclusive", lowerInclusive), ("upperInclusive", upperInclusive),
                    ("colorSpace", mode == "color" ? space : null),
                    ("effectiveColorMin", mode == "color" ? colorMin : null),
                    ("effectiveColorMax", mode == "color" ? colorMax : null),
                    ("hsvHueWrap", hsvWrap), ("invert", invert),
                    ("hasDomain", domain is not null), ("hasRegionLimit", regionLimit is not null),
                    ("hasMask", maskInput is not null), ("hasRoi", roi is not null),
                    ("roiSource", roi is null ? "none" : context.TryGetValue("roi", out _) ? "port" : "parameter"),
                    ("analysisPixels", analysisPixels), ("selectedPixels", selectedPixels),
                    ("preInvertHitPixels", result.PreInvertSelectedPixels), ("postInvertHitPixels", selectedPixels),
                    ("foregroundRatio", Math.Round(foregroundRatio, 6)), ("areaRatio", Math.Round(areaRatio, 6)),
                    ("count", count), ("regionObjectCount", count),
                    ("blobCount", blobCount), ("connectedComponentCount", blobCount),
                    ("area", area), ("largestComponentArea", largestComponentArea),
                    ("warningCount", warnings.Count), ("narrowRangeRatio", narrowRangeRatio),
                    ("wideRangeRatio", wideRangeRatio), ("maxPixels", maxPixels));

                var outputs = new Dictionary<string, VisionValue>(baseResult.Outputs)
                {
                    ["diagnostics"] = VisionValue.String(diag),
                    ["blobCount"] = VisionValue.Integer(blobCount),
                    ["regionObjectCount"] = VisionValue.Integer(count),
                    ["connectedComponentCount"] = VisionValue.Integer(blobCount),
                    ["foregroundRatio"] = VisionValue.Double(foregroundRatio),
                    ["thresholdSource"] = VisionValue.String(thresholdSource),
                    ["grayRangeSummary"] = VisionValue.String(grayRangeSummary),
                    ["warningsJson"] = VisionValue.String(warningsJson),
                    ["warningCount"] = VisionValue.Integer(warnings.Count)
                };
                var summary = new Dictionary<string, object?>(baseResult.Summary)
                {
                    ["mode"] = mode, ["emptyPolicy"] = emptyPolicy, ["pixelType"] = pixelType,
                    ["grayLowerLimit"] = mode == "gray" ? lowerLimit : null,
                    ["grayUpperLimit"] = mode == "gray" ? upperLimit : null,
                    ["minGray"] = mode == "gray" ? minimumGray : null,
                    ["maxGray"] = mode == "gray" ? maximumGray : null,
                    ["space"] = mode == "color" ? space : null,
                    ["effectiveColorMin"] = mode == "color" ? colorMin : null,
                    ["effectiveColorMax"] = mode == "color" ? colorMax : null,
                    ["hsvHueWrap"] = hsvWrap,
                    ["effectiveGrayMin"] = mode == "gray" ? minimumGray : null,
                    ["effectiveGrayMax"] = mode == "gray" ? maximumGray : null,
                    ["thresholdSource"] = thresholdSource,
                    ["lowerInclusive"] = lowerInclusive, ["upperInclusive"] = upperInclusive,
                    ["foregroundRatio"] = Math.Round(foregroundRatio, 6),
                    ["analysisPixels"] = analysisPixels, ["selectedPixels"] = selectedPixels,
                    ["preInvertHitPixels"] = result.PreInvertSelectedPixels,
                    ["postInvertHitPixels"] = selectedPixels,
                    ["regionObjectCount"] = count, ["connectedComponentCount"] = blobCount, ["blobCount"] = blobCount,
                    ["warningCount"] = warnings.Count, ["warnings"] = warnings,
                    ["grayRangeSummary"] = grayRangeSummary,
                    ["hasRoi"] = roi is not null, ["hasMask"] = maskInput is not null,
                    ["hasRegionLimit"] = regionLimit is not null, ["hasDomain"] = domain is not null,
                    ["invert"] = invert, ["areaRatio"] = Math.Round(areaRatio, 6),
                    ["largestComponentArea"] = largestComponentArea, ["maxPixels"] = maxPixels,
                    ["diagnostics"] = diag
                };
                return ValueTask.FromResult(baseResult with { Outputs = outputs, Summary = summary });
            }
            catch
            {
                if (baseResult.Outputs.TryGetValue("image", out var imageValue) && imageValue.Value is IDisposable disposable)
                    disposable.Dispose();
                throw;
            }
        }
        finally
        {
            classified?.Dispose();
            allowedMask?.Dispose();
            foreach (var mask in ownedMasks) mask.Dispose();
        }
    }
}
