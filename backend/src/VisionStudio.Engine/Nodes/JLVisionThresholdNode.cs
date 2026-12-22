using System.Runtime.InteropServices;
using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// JLVision 阈值/分割节点：图像进，区域出。覆盖全局/自动/双阈值/快速/滞后/局部/方差/动态阈值与区域生长。
/// </summary>
public sealed class JLVisionThresholdNode : IVisionNodeExecutor
{
    public string Type => "jlvision.threshold";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.RequireImage("image");
        if (source.Mat.Empty())
            throw new InvalidOperationException("jlvision.threshold requires a non-empty image.");

        var key = node.GetString("operator", "threshold").Trim();
        var op = JlThresholdOperations.Resolve(key);
        if (key == "regionGrowing")
        {
            // regionGrowing 把 count 同时用作宽和高；目录上限 100000 会放大成 1e10 个栅格单元。
            const long maxRasterPixels = 16_777_216;
            var rasterSize = node.GetInt("count", 5);
            var rasterPixels = (long)rasterSize * rasterSize;
            if (rasterSize < 1 || rasterPixels > maxRasterPixels)
                throw new InvalidOperationException(
                    $"jlvision.threshold.regionGrowingRasterBudget: count={rasterSize} allocates {rasterPixels} raster cells, above the {maxRasterPixels} budget. Use a smaller count.");
        }
        OperatorParameterForms.Validate(node);
        var sizeValue = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "size", 3), "size");
        var size2Value = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "size2", 3), "size2");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "mult", 0), "mult");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "offset", 0), "offset");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "threshold", 128), "threshold");
        var minValue = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "min", 0), "min");
        var maxValue = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "max", 128), "max");

        var invert = node.GetBool("invert", false);
        var colorMode = node.GetString("colorMode", "gray").Trim().ToLowerInvariant();
        if (colorMode is not ("gray" or "colorrange"))
            throw new InvalidOperationException("jlvision.threshold colorMode must be gray or colorRange.");
        var compareWithOpenCv = node.GetBool("compareWithOpenCv", false);

        // 每个算子对 min/max 与窗口尺寸的关系不同；在原生调用前拒绝，避免"参数看似生效"。
        switch (key)
        {
            case "threshold":
            case "fastThreshold":
                if (minValue > maxValue)
                    throw new InvalidOperationException($"jlvision.threshold operator '{key}' requires min <= max; got min={minValue}, max={maxValue}.");
                break;
            case "dualThreshold":
                if (minValue == maxValue)
                    throw new InvalidOperationException("jlvision.threshold dualThreshold requires min != max; the native dual threshold swaps them by size otherwise.");
                break;
            case "hysteresisThreshold":
                if (minValue < 0 || maxValue < 0 || minValue != Math.Truncate(minValue) || maxValue != Math.Truncate(maxValue))
                    throw new InvalidOperationException("jlvision.threshold hysteresisThreshold requires non-negative integer min (low) and max (high).");
                if (minValue > maxValue)
                    throw new InvalidOperationException($"jlvision.threshold hysteresisThreshold requires min <= max; got low={minValue}, high={maxValue}.");
                break;
            case "localThreshold":
                if (sizeValue < 1 || sizeValue != Math.Truncate(sizeValue) || ((int)sizeValue) % 2 == 0)
                    throw new InvalidOperationException($"jlvision.threshold localThreshold size must be a positive odd integer mask size; got {sizeValue}.");
                break;
            case "varThreshold":
                if (sizeValue < 1 || size2Value < 1 || sizeValue != Math.Truncate(sizeValue) || size2Value != Math.Truncate(size2Value)
                    || ((int)sizeValue) % 2 == 0 || ((int)size2Value) % 2 == 0)
                    throw new InvalidOperationException($"jlvision.threshold varThreshold size/size2 must be positive odd integers; got {sizeValue}/{size2Value}.");
                break;
            case "autoThreshold":
                if (sizeValue <= 0)
                    throw new InvalidOperationException("jlvision.threshold autoThreshold size (sigma) must be positive.");
                break;
            case "regionGrowing":
                if (sizeValue < 1)
                    throw new InvalidOperationException("jlvision.threshold regionGrowing size (min region size) must be positive.");
                break;
        }
        if (op.NeedsSecond && !context.TryGetValue("image2", out _))
            throw new InvalidOperationException($"JLVision threshold operator '{key}' requires an image2 input (the threshold image).");

        // Resolve ROI and domain region
        var roi = PreprocessP1Diagnostics.ResolveRoi(context, node);
        var hasDomain = context.TryGetValue("domain", out var domainVal);
        var domainRegion = hasDomain ? domainVal.Require<VisionRegion>("domain") : null;
        using var domainMask = JlVisionThresholdNodeAlgorithms.BuildCombinedDomainMask(source.Mat.Size(), roi, domainRegion, cancellationToken);
        var domainPixels = domainMask is null ? (long)source.Width * source.Height : (long)JlVisionThresholdNodeAlgorithms.CountNonZero(domainMask);
        if (domainMask is not null && domainPixels <= 0)
            throw new InvalidOperationException("jlvision.threshold.emptyDomain: ROI/domain selects no pixels.");

        using var primaryFull = JLVisionImages.FromMat(source.Mat);
        JlImage? reducedPrimary = null;
        JlRegion? nativeDomain = null;
        JlImage? secondary = null;
        JlRegion? region = null;
        try
        {
            if (domainMask is not null)
            {
                var domainVis = JlVisionThresholdNodeAlgorithms.MaskToRegion(domainMask, cancellationToken);
                nativeDomain = JLVisionRegions.ToNative(domainVis);
                reducedPrimary = primaryFull.ReduceDomain(nativeDomain);
            }
            var primary = reducedPrimary ?? primaryFull;

            var secondConnected = false;
            if (context.TryGetValue("image2", out var secondValue) && secondValue.Value is IVisionImage secondImage
                && secondImage.NativeImage is Mat secondMat && !secondMat.Empty())
            {
                secondary = JLVisionImages.FromMat(secondMat);
                secondConnected = true;
                if (secondMat.Size() != source.Mat.Size() || secondMat.Type() != source.Mat.Type())
                    throw new InvalidOperationException(
                        $"jlvision.threshold operator '{key}' requires image2 to have the same size and pixel type as image; got {secondMat.Width}x{secondMat.Height} {secondMat.Type()} vs {source.Width}x{source.Height} {source.Mat.Type()}.");
            }
            if (op.NeedsSecond && !secondConnected)
                throw new InvalidOperationException($"JLVision threshold operator '{key}' requires a non-empty image2 input (the threshold image).");

            VisionRegion output;
            if (colorMode == "colorrange" && source.Mat.Channels() >= 3)
            {
                var min1 = CoordinateValidation.RequireFinite(node.GetDouble("min1", minValue), "min1");
                var max1 = CoordinateValidation.RequireFinite(node.GetDouble("max1", maxValue), "max1");
                var min2 = CoordinateValidation.RequireFinite(node.GetDouble("min2", minValue), "min2");
                var max2 = CoordinateValidation.RequireFinite(node.GetDouble("max2", maxValue), "max2");
                var min3 = CoordinateValidation.RequireFinite(node.GetDouble("min3", minValue), "min3");
                var max3 = CoordinateValidation.RequireFinite(node.GetDouble("max3", maxValue), "max3");
                using var rangeMask = JlVisionThresholdNodeAlgorithms.BuildColorRangeMask(
                    source.Mat, min1, max1, min2, max2, min3, max3, domainMask, invert);
                output = JlVisionThresholdNodeAlgorithms.MaskToRegion(rangeMask, cancellationToken);
            }
            else
            {
                var args = new JlThresholdArgs
                {
                    Image = primary,
                    Secondary = secondary ?? primary,
                    Size = sizeValue,
                    Size2 = size2Value,
                    Mult = OperatorParameterForms.Number(node, "mult", 0),
                    Offset = OperatorParameterForms.Number(node, "offset", 0),
                    Threshold = OperatorParameterForms.Number(node, "threshold", 128),
                    Count = node.GetInt("count", 5),
                    Min = minValue,
                    Max = maxValue,
                    Mode = node.GetString("mode", string.Empty).Trim(),
                    Mode2 = node.GetString("mode2", string.Empty).Trim()
                };

                region = op.Run(args);
                output = JLVisionRegions.FromNative(region, source.Width, source.Height, cancellationToken);
                if (invert || domainMask is not null)
                {
                    using var maskMat = JlVisionThresholdNodeAlgorithms.RasterizeRegion(output, source.Width, source.Height);
                    JlVisionThresholdNodeAlgorithms.ApplyDomainAndInvertInPlace(maskMat, domainMask, invert);
                    output = JlVisionThresholdNodeAlgorithms.MaskToRegion(maskMat, cancellationToken);
                }
            }

            var area = 0L;
            foreach (var component in output.Components)
                foreach (var run in component.Runs)
                    area += run.EndColumn - run.StartColumn + 1;

            var regionCount = output.Components.Count;
            using var finalMask = JlVisionThresholdNodeAlgorithms.RasterizeRegion(output, source.Width, source.Height);
            var ccTotal = area == 0 ? 1 : JlVisionThresholdNodeAlgorithms.CountConnectedComponents8(finalMask);
            var connectedComponentCount = Math.Max(0, ccTotal - 1);
            var foregroundRatio = domainPixels > 0 ? (double)area / domainPixels : 0d;

            var platform = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows" : "linux";
            var thresholdDiffNote = "JLVision threshold uses inclusive [min, max] gray band returning a run-length VisionRegion; OpenCV image.threshold uses strict (val > threshold) returning a CV_8U binary mask.";

            double? crossPlatformIou = null;
            string? crossPlatformDiffJson = null;
            if (compareWithOpenCv)
            {
                using var ocvMask = JlVisionThresholdNodeAlgorithms.BuildOpenCvReferenceMask(source.Mat, domainMask, key, minValue, maxValue, invert);
                var comparison = JlVisionThresholdNodeAlgorithms.CompareMasks(finalMask, ocvMask);
                var interCount = comparison.IntersectionPixels;
                var unionCount = comparison.UnionPixels;
                var ocvArea = comparison.OpenCvArea;
                var iou = comparison.Iou;
                crossPlatformIou = iou;
                crossPlatformDiffJson = JsonSerializer.Serialize(new
                {
                    platform,
                    jlvisionOperator = key,
                    jlvisionArea = area,
                    opencvArea = ocvArea,
                    areaDelta = area - ocvArea,
                    intersectionPixels = interCount,
                    unionPixels = unionCount,
                    iou = Math.Round(iou, 6),
                    thresholdDiffNote
                });
            }

            using var overlaySurface = JLVisionNodeSupport.Canvas(source.Width, source.Height);
            JLVisionNodeSupport.DrawRegionRuns(overlaySurface, output, new Scalar(0, 220, 0));
            var diag = JLVisionNodeSupport.Diagnostics(
                node.Type, "standard", 0,
                ("operator", key),
                ("colorMode", colorMode),
                ("invert", invert),
                ("roiApplied", roi is not null),
                ("domainApplied", domainRegion is not null),
                ("domainPixels", domainPixels),
                ("components", regionCount),
                ("regionCount", regionCount),
                ("connectedComponentCount", connectedComponentCount),
                ("area", area),
                ("foregroundRatio", foregroundRatio),
                ("secondInput", secondConnected),
                ("algorithmBackend", "jlvision"),
                ("platform", platform),
                ("thresholdDifferenceNote", thresholdDiffNote),
                ("crossPlatformIou", crossPlatformIou));

            var outputs = new Dictionary<string, VisionValue>
            {
                ["region"] = VisionValue.Region(output),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlaySurface.Clone())),
                ["operator"] = VisionValue.String(key),
                ["area"] = VisionValue.Integer(area),
                ["components"] = VisionValue.Integer(regionCount),
                ["regionCount"] = VisionValue.Integer(regionCount),
                ["connectedComponentCount"] = VisionValue.Integer(connectedComponentCount),
                ["foregroundRatio"] = VisionValue.Double(foregroundRatio),
                ["algorithmBackend"] = VisionValue.String("jlvision"),
                ["diagnostics"] = VisionValue.String(diag)
            };
            if (crossPlatformIou is { } iouVal) outputs["crossPlatformIou"] = VisionValue.Double(iouVal);
            if (crossPlatformDiffJson is not null) outputs["crossPlatformDiffJson"] = VisionValue.String(crossPlatformDiffJson);

            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = "jlvision",
                ["platform"] = platform,
                ["operator"] = key,
                ["operatorLabel"] = op.Label,
                ["parametersUsed"] = op.Note,
                ["colorMode"] = colorMode,
                ["invert"] = invert,
                ["roiApplied"] = roi is not null,
                ["domainApplied"] = domainRegion is not null,
                ["components"] = regionCount,
                ["regionCount"] = regionCount,
                ["connectedComponentCount"] = connectedComponentCount,
                ["area"] = area,
                ["foregroundRatio"] = foregroundRatio,
                ["secondInputConnected"] = secondConnected,
                ["diagnostics"] = diag
            };
            if (crossPlatformIou is { } iouS) summary["crossPlatformIou"] = iouS;
            if (crossPlatformDiffJson is not null) summary["crossPlatformDiffJson"] = crossPlatformDiffJson;

            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        catch (JlOperatorException ex)
        {
            throw new InvalidOperationException(
                $"JLVision threshold operator '{key}' failed: {ex.Message} (parameters: {op.Note}).", ex);
        }
        finally
        {
            region?.Dispose();
            secondary?.Dispose();
            reducedPrimary?.Dispose();
            nativeDomain?.Dispose();
        }
    }

}
