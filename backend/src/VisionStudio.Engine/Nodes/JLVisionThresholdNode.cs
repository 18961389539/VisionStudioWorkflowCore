using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Algorithms;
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

        using var primary = JLVisionImages.FromMat(source.Mat);
        JlImage? secondary = null;
        JlRegion? region = null;
        try
        {
            var secondConnected = false;
            if (context.TryGetValue("image2", out var secondValue) && secondValue.Value is IVisionImage secondImage
                && secondImage.NativeImage is OpenCvSharp.Mat secondMat && !secondMat.Empty())
            {
                secondary = JLVisionImages.FromMat(secondMat);
                secondConnected = true;
                if (secondMat.Size() != source.Mat.Size() || secondMat.Type() != source.Mat.Type())
                    throw new InvalidOperationException(
                        $"jlvision.threshold operator '{key}' requires image2 to have the same size and pixel type as image; got {secondMat.Width}x{secondMat.Height} {secondMat.Type()} vs {source.Width}x{source.Height} {source.Mat.Type()}.");
            }
            if (op.NeedsSecond && !secondConnected)
                throw new InvalidOperationException($"JLVision threshold operator '{key}' requires a non-empty image2 input (the threshold image).");

            var args = new JlThresholdArgs
            {
                Image = primary,
                Secondary = secondary ?? primary,
                Size = OperatorParameterForms.Number(node, "size", 3),
                Size2 = OperatorParameterForms.Number(node, "size2", 3),
                Mult = OperatorParameterForms.Number(node, "mult", 0),
                Offset = OperatorParameterForms.Number(node, "offset", 0),
                Threshold = OperatorParameterForms.Number(node, "threshold", 128),
                Count = node.GetInt("count", 5),
                Min = OperatorParameterForms.Number(node, "min", 0),
                Max = OperatorParameterForms.Number(node, "max", 128),
                Mode = node.GetString("mode", string.Empty).Trim(),
                Mode2 = node.GetString("mode2", string.Empty).Trim()
            };

            region = op.Run(args);
            var output = JLVisionRegions.FromNative(region, source.Width, source.Height, cancellationToken);
            var area = 0L;
            foreach (var component in output.Components)
                foreach (var run in component.Runs)
                    area += run.EndColumn - run.StartColumn + 1;

            using var overlaySurface = JLVisionNodeSupport.Canvas(source.Width, source.Height);
            JLVisionNodeSupport.DrawRegionRuns(overlaySurface, output, new OpenCvSharp.Scalar(0, 220, 0));
            var outputs = new Dictionary<string, VisionValue>
            {
                ["region"] = VisionValue.Region(output),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlaySurface.Clone())),
                ["operator"] = VisionValue.String(key),
                ["area"] = VisionValue.Integer(area),
                ["components"] = VisionValue.Integer(output.Components.Count),
                ["diagnostics"] = VisionValue.String(JLVisionNodeSupport.Diagnostics(
                    node.Type, "standard", 0, ("operator", key), ("components", output.Components.Count),
                    ("area", area), ("secondInput", secondConnected)))
            };
            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = "jlvision",
                ["operator"] = key,
                ["operatorLabel"] = op.Label,
                ["parametersUsed"] = op.Note,
                ["components"] = output.Components.Count,
                ["area"] = area,
                ["secondInputConnected"] = secondConnected
            };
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
        }
    }
}
