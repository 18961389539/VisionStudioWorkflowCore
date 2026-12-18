using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 通用 JLVision 区域算子节点：形态学、几何变换、选择排序、生成器等
/// <see cref="JlRegion"/> 算子，输入/输出都是平台区域类型。
/// <para>
/// 结构元不再要求用户预先画一个区域：节点按 Size 生成 size×size 的居中矩形结构元，
/// 需要参考点的算子（Erosion2/Dilation2）用 Row/Column 指定。
/// </para>
/// </summary>
public sealed class JLVisionRegionOpNode : IVisionNodeExecutor
{
    public string Type => "jlvision.regionOp";

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = node.GetString("operator", "complement").Trim();
        var op = JlRegionOperations.Resolve(key);
        // 生成器算子不强制 region 输入（IgnoresInput）：未连接时取 canvasWidth/canvasHeight 参数
        // （生成器专属，见目录 Contract 分组）；但连接时仍以输入区域的画布为准，保证与下游区域可组合。
        VisionRegion? source = op.IgnoresInput
            ? context.TryGetValue("region", out var optionalInput) && optionalInput.Value is VisionRegion connected
                ? connected
                : null
            : context.Require<VisionRegion>("region");
        OperatorParameterForms.Validate(node);

        var canvasWidth = source?.Width ?? (int)Math.Round(OperatorParameterForms.Number(node, "canvasWidth", 1024));
        var canvasHeight = source?.Height ?? (int)Math.Round(OperatorParameterForms.Number(node, "canvasHeight", 1024));
        if (op.IgnoresInput && source is null && (canvasWidth is < 1 or > 16384 || canvasHeight is < 1 or > 16384))
            throw new InvalidOperationException(
                $"jlvision.regionOp canvasWidth/canvasHeight must be within 1..16384; got {canvasWidth}x{canvasHeight}.");

        var regionSize = CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "size", 5), "size");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "row", 10), "row");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "column", 10), "column");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "phi", 0), "phi");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "length1", 10), "length1");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "length2", 10), "length2");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "min", 0), "min");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "max", 1e9), "max");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "percent", 50), "percent");
        var requestedSize = OperatorParameterForms.Number(node, "size", 5);
        var minValue = OperatorParameterForms.Number(node, "min", 0);
        var maxValue = OperatorParameterForms.Number(node, "max", 1e9);
        var percentValue = OperatorParameterForms.Number(node, "percent", 50);
        var countValue = node.GetInt("count", 1);
        // 结构元尺寸以前被 Math.Clamp 静默夹到 1..511，0 和 512 会得到“看起来成功”的结果。
        if (op.NeedsStructuringElement && (requestedSize < 1 || requestedSize > 511))
            throw new InvalidOperationException(
                $"jlvision.regionOp size must be within 1..511 for structuring-element operators; got {requestedSize}. Clamping is disabled because it hides a configuration error.");
        if (minValue > maxValue)
            throw new InvalidOperationException($"jlvision.regionOp requires min <= max; got min={minValue}, max={maxValue}.");
        if (percentValue is < 0 or > 100)
            throw new InvalidOperationException($"jlvision.regionOp percent must be within 0..100; got {percentValue}.");
        if (countValue is < 0 or > 1_000_000)
            throw new InvalidOperationException($"jlvision.regionOp count must be within 0..1000000; got {countValue}.");
        var effectiveSize = (int)Math.Round(requestedSize, MidpointRounding.AwayFromZero);

        if (op.NeedsSecondRegion && !context.TryGetValue("region2", out _))
            throw new InvalidOperationException($"JLVision region operator '{key}' requires a region2 input.");
        if (op.NeedsImage && !context.TryGetValue("image", out _))
            throw new InvalidOperationException($"JLVision region operator '{key}' requires an image input.");

        // 生成器算子的 lambda 不读 Region/Second：用空句柄占位，避免为无输入路径伪造区域。
        using var native = source is not null ? JLVisionRegions.ToNative(source) : new JlRegion();
        var inputArea = source is not null ? JLVisionRegions.PixelArea(source) : 0L;
        JlRegion? second = null;
        JlRegion? structuringElement = null;
        JlImage? image = null;
        JlRegion? result = null;
        try
        {
            second = context.TryGetValue("region2", out var secondValue) && secondValue.Value is VisionRegion secondRegion
                ? JLVisionRegions.ToNative(secondRegion)
                : native;
            if (source is not null && context.TryGetValue("region2", out var secondCheck) && secondCheck.Value is VisionRegion checkedSecond)
                RegionNodeHelpers.ValidateCompatible(source, checkedSecond, $"jlvision.regionOp/{key}");

            if (op.NeedsStructuringElement)
            {
                var size = effectiveSize;
                structuringElement = new JlRegion();
                structuringElement.GenRectangle2(size / 2d, size / 2d, 0, size / 2d, size / 2d);
            }

            if (op.NeedsImage && context.TryGetValue("image", out var imageValue) && imageValue.Value is IVisionImage visionImage)
            {
                var mat = visionImage.NativeImage as OpenCvSharp.Mat;
                if (mat is null || mat.Empty())
                    throw new InvalidOperationException("jlvision.regionOp received an empty image input.");
                image = JLVisionImages.FromMat(mat);
            }

            var args = new JlRegionOperatorArgs
            {
                Region = native,
                Second = second,
                StructuringElement = structuringElement,
                Image = image,
                Size = (int)Math.Round(OperatorParameterForms.Number(node, "size", 5)),
                Count = node.GetInt("count", 1),
                Row = OperatorParameterForms.Number(node, "row", 10),
                Column = OperatorParameterForms.Number(node, "column", 10),
                Phi = OperatorParameterForms.Number(node, "phi", 0),
                Length1 = OperatorParameterForms.Number(node, "length1", 10),
                Length2 = OperatorParameterForms.Number(node, "length2", 10),
                Min = OperatorParameterForms.Number(node, "min", 0),
                Max = OperatorParameterForms.Number(node, "max", 1e9),
                Percent = OperatorParameterForms.Number(node, "percent", 50),
                Mode = node.GetString("mode", string.Empty).Trim()
            };

            result = op.Run(args);
            // 补集/平移/缩放等算子会把结果推出图像范围；平台区域要求 run 落在图像内，这里统一裁到画幅。
            using var domain = new JlRegion();
            domain.GenRectangle1(new JlTuple(0d), new JlTuple(0d), new JlTuple((double)(canvasHeight - 1)), new JlTuple((double)(canvasWidth - 1)));
            using var clipped = result.Intersection(domain);
            var output = JLVisionRegions.FromNative(clipped, canvasWidth, canvasHeight, cancellationToken);
            var area = 0L;
            foreach (var component in output.Components)
                foreach (var run in component.Runs)
                    area += run.EndColumn - run.StartColumn + 1;
            using var overlaySurface = JLVisionNodeSupport.Canvas(canvasWidth, canvasHeight);
            JLVisionNodeSupport.DrawRegionRuns(overlaySurface, output, new OpenCvSharp.Scalar(0, 200, 0));
            var actualParameters = new
            {
                size = effectiveSize, effectiveSize, requestedSize, sizeClamped = effectiveSize != requestedSize,
                count = countValue,
                row = OperatorParameterForms.Number(node, "row", 10), column = OperatorParameterForms.Number(node, "column", 10),
                phi = OperatorParameterForms.Number(node, "phi", 0), length1 = OperatorParameterForms.Number(node, "length1", 10),
                length2 = OperatorParameterForms.Number(node, "length2", 10), min = minValue,
                max = maxValue, percent = percentValue,
                mode = node.GetString("mode", string.Empty).Trim()
            };
            var parametersJson = System.Text.Json.JsonSerializer.Serialize(actualParameters);
            var warnings = new List<object>();
            if (output.Components.Count == 0) warnings.Add(new { code = "empty-output", message = "Operator produced an empty region." });
            // abnormal-growth 需要输入基线；生成器（无 region 输入）没有可比较的输入，跳过。
            if (source is not null && (output.Components.Count > source.Components.Count || area > Math.Max(1000, inputArea * 4)))
                warnings.Add(new { code = "abnormal-growth", inputArea, outputArea = area, inputObjects = source.Components.Count, outputObjects = output.Components.Count });
            var diagnostics = JLVisionNodeSupport.Diagnostics(
                node.Type, warnings.Count > 0 ? "warning" : "standard", warnings.Count, ("operator", key), ("inputComponents", source?.Components.Count ?? 0),
                ("outputComponents", output.Components.Count), ("inputArea", inputArea), ("outputArea", area),
                ("secondRegionParticipated", op.NeedsSecondRegion), ("imageParticipated", op.NeedsImage),
                ("nativeReturnCode", 0), ("parameters", actualParameters), ("warnings", warnings));
            var outputs = new Dictionary<string, VisionValue>
            {
                ["region"] = VisionValue.Region(output),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlaySurface.Clone())),
                ["operator"] = VisionValue.String(key),
                ["components"] = VisionValue.Integer(output.Components.Count),
                ["area"] = VisionValue.Integer(area),
                ["parametersJson"] = VisionValue.String(parametersJson),
                ["warningCount"] = VisionValue.Integer(warnings.Count),
                ["diagnostics"] = VisionValue.String(diagnostics)
            };
            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = "jlvision",
                ["operator"] = key,
                ["operatorLabel"] = op.Label,
                ["parametersUsed"] = op.Note,
                ["inputComponents"] = source?.Components.Count ?? 0,
                ["outputComponents"] = output.Components.Count,
                ["inputArea"] = inputArea, ["outputArea"] = area,
                ["secondRegionParticipated"] = op.NeedsSecondRegion, ["imageParticipated"] = op.NeedsImage,
                ["nativeReturnCode"] = 0, ["parameters"] = actualParameters, ["warningCount"] = warnings.Count,
                ["structuringElement"] = op.NeedsStructuringElement
                    ? $"{Math.Clamp((int)Math.Round(OperatorParameterForms.Number(node, "size", 5)), 1, 511)}x{Math.Clamp((int)Math.Round(OperatorParameterForms.Number(node, "size", 5)), 1, 511)}"
                    : null
            };
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        catch (JlOperatorException ex)
        {
            throw new InvalidOperationException(
                $"JLVision region operator '{key}' failed: {ex.Message} (parameters: {op.Note}).", ex);
        }
        finally
        {
            result?.Dispose();
            if (!ReferenceEquals(second, native)) second?.Dispose();
            structuringElement?.Dispose();
            image?.Dispose();
        }
    }
}
