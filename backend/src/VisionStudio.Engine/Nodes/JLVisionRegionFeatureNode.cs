using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// 通用 JLVision 区域特征节点：一个区域进，一个主数值 + 具名分量出。
/// 覆盖几何、矩、游程、灰度统计与纹理方向等原本只能写代码调用的特征算子。
/// </summary>
public sealed class JLVisionRegionFeatureNode : IVisionNodeExecutor
{
    public string Type => "jlvision.regionFeature";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public ValueTask<NodeExecutorResult> ExecuteAsync(
        NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = context.Require<VisionRegion>("region");
        var key = node.GetString("feature", "area").Trim();
        var feature = JlRegionFeatures.Resolve(key);
        OperatorParameterForms.Validate(node);

        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "size", 5), "size");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "row", 10), "row");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "column", 10), "column");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "min", 0), "min");
        CoordinateValidation.RequireFinite(OperatorParameterForms.Number(node, "max", 1), "max");

        var imageConnected = context.TryGetValue("image", out var imageValue);
        if (feature.NeedsImage && (!imageConnected || imageValue.Value is not IVisionImage imageForValidation
                                   || imageForValidation.NativeImage is not OpenCvSharp.Mat matForValidation
                                   || matForValidation.Empty()))
            throw new InvalidOperationException(
                $"JLVision region feature '{key}' requires an image input: non-empty image missing (connected={imageConnected}, featureNeedsImage={feature.NeedsImage}).");
        if (imageConnected && imageValue.Value is IVisionImage imageForGeometry
            && (imageForGeometry.Width != source.Width || imageForGeometry.Height != source.Height))
            throw new InvalidOperationException(
                $"JLVision region feature '{key}' requires image size {source.Width}x{source.Height} to match the region canvas; got {imageForGeometry.Width}x{imageForGeometry.Height}. Gray-value features on an unaligned canvas are not meaningful.");

        var count = node.GetInt("count", 1);
        if (count is < 1 or > 100000)
            throw new InvalidOperationException($"JLVision region feature '{key}' count must be 1..100000 (actual={count}).");
        var minValue = OperatorParameterForms.Number(node, "min", 0);
        var maxValue = OperatorParameterForms.Number(node, "max", 1);
        if (key == "grayHistoRange" && (!double.IsFinite(minValue) || !double.IsFinite(maxValue)
                                        || minValue >= maxValue || count is < 2 or > 65536))
            throw new InvalidOperationException(
                $"JLVision region feature '{key}' requires min < max and count in 2..65536 (actual min={minValue}, max={maxValue}, count={count}).");

        var pointRow = OperatorParameterForms.Number(node, "row", 10);
        var pointColumn = OperatorParameterForms.Number(node, "column", 10);
        if (key is "testRegionPoint" or "testRegionPoints" or "shapeHistoPoint")
        {
            if (pointRow != Math.Truncate(pointRow) || pointColumn != Math.Truncate(pointColumn))
                throw new InvalidOperationException(
                    $"JLVision region feature '{key}' requires integer point indices (actual row={pointRow}, column={pointColumn}).");
            if (pointRow < 0 || pointRow >= source.Height || pointColumn < 0 || pointColumn >= source.Width)
                throw new InvalidOperationException(
                    $"JLVision region feature '{key}' point ({pointRow},{pointColumn}) is outside the region canvas {source.Width}x{source.Height}.");
        }

        // 未知分量名过去会被原生层省略却仍返回 found=true：这里显式拒绝。
        // 多分量按规范顺序去重输出，同时在 values 中回显请求列表与实际计算列表。
        var mode = node.GetString("mode", string.Empty).Trim();
        string[] requestedComponents = [];
        string[] computedComponents = [];
        if (key == "regionFeatures")
        {
            string[] knownRegion = ["area", "row", "column", "width", "height", "circularity", "compactness", "convexity",
                "rectangularity", "euler_number", "eccentricity", "elliptic_axis", "roundness", "height_width_ratio",
                "smallest_rectangle1", "smallest_rectangle2", "inner_circle", "inner_rectangle1", "diameter_region",
                "moments_central", "moments_central_invar", "moments_second", "moments_second_invar", "moments_second_relative_invar",
                "moments_third", "moments_third_invar"];
            requestedComponents = (mode.Length == 0 ? "area" : mode)
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in requestedComponents)
                if (!knownRegion.Contains(part, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"JLVision region feature 'regionFeatures' has unknown component name '{part}'.");
            requestedComponents = requestedComponents.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            computedComponents = knownRegion
                .Where(name => requestedComponents.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray();
            mode = string.Join(",", computedComponents);
        }
        else if (key is "grayFeatures" or "shapeHistoAll" or "shapeHistoPoint")
        {
            string[] knownNamed = key == "grayFeatures"
                ? ["mean", "deviation", "entropy", "area", "min", "max", "range", "median", "skewness", "kurtosis"]
                : ["convexity", "circularity", "compactness", "rectangularity", "eccentricity", "orientation"];
            var requested = mode.Length == 0 ? (key == "grayFeatures" ? "mean" : "convexity") : mode;
            var canonical = knownNamed.FirstOrDefault(name => name.Equals(requested, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"JLVision region feature '{key}' has unknown component name '{requested}'.");
            requestedComponents = [canonical];
            computedComponents = [canonical];
            mode = canonical;
        }

        using var native = JLVisionRegions.ToNative(source);
        // 特征算子多数要求单个区域对象；多组件时先并成一个，connectAndHoles 这类保留组件。
        using var single = feature.KeepsComponents ? null : native.Union1();
        JlImage? image = null;
        IVisionImage? imageSource = null;
        try
        {
            if (feature.NeedsImage && imageValue.Value is IVisionImage visionImage)
            {
                var mat = visionImage.NativeImage as OpenCvSharp.Mat;
                if (mat is null || mat.Empty())
                    throw new InvalidOperationException("jlvision.regionFeature received an empty image input.");
                imageSource = visionImage;
                image = JLVisionImages.FromMat(mat);
            }

            var args = new JlRegionFeatureArgs
            {
                Region = single ?? native,
                Image = image,
                Size = OperatorParameterForms.Number(node, "size", 5),
                Count = count,
                Row = pointRow,
                Column = pointColumn,
                Min = minValue,
                Max = maxValue,
                Mode = mode
            };

            var result = feature.Run(args);
            // 原生层可能返回 NaN/Inf（空区域、退化矩等）：在输出前显式失败，避免污染下游 JSON/判定。
            var componentList = new List<(string Name, double Value)>();
            var primaryName = key == "regionFeatures"
                ? (computedComponents.Length > 0 ? computedComponents[0] : "area")
                : key == "grayFeatures" || key is "shapeHistoAll" or "shapeHistoPoint"
                    ? (computedComponents.Length > 0 ? computedComponents[0] : key)
                    : key;
            componentList.Add((primaryName, result.Value));
            componentList.AddRange(result.Extra);
            foreach (var (componentName, componentValue) in componentList)
            {
                if (!double.IsFinite(componentValue))
                    throw new InvalidOperationException(
                        $"JLVision region feature '{key}' returned a non-finite value for component '{componentName}' ({componentValue}). The native result is not usable for measurement.");
            }
            var componentDetails = componentList
                .DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Select(item =>
                {
                    var (unit, kind) = DescribeComponent(item.Name, key);
                    return new { name = item.Name, value = item.Value, unit, kind };
                })
                .ToArray();
            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["value"] = result.Value,
                ["requestedComponents"] = requestedComponents,
                ["computedComponents"] = computedComponents,
                ["components"] = componentDetails,
                ["schemaVersion"] = 2,
                ["regionWidth"] = source.Width,
                ["regionHeight"] = source.Height,
                ["imageWidth"] = imageSource?.Width ?? 0,
                ["imageHeight"] = imageSource?.Height ?? 0
            };
            foreach (var (name, value) in result.Extra) payload[name] = value;

            using var overlaySurface = JLVisionNodeSupport.Canvas(source.Width, source.Height);
            JLVisionNodeSupport.DrawRegionRuns(overlaySurface, source, new OpenCvSharp.Scalar(80, 160, 255));
            var valueUnit = key.Contains("gray", StringComparison.OrdinalIgnoreCase) ? "gray"
                : key.Contains("area", StringComparison.OrdinalIgnoreCase) ? "px²"
                : key.Contains("width", StringComparison.OrdinalIgnoreCase) || key.Contains("height", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("diameter", StringComparison.OrdinalIgnoreCase) || key.Contains("circle", StringComparison.OrdinalIgnoreCase)
                    || key.Contains("rectangle", StringComparison.OrdinalIgnoreCase) ? "px" : "count";
            var outputs = new Dictionary<string, VisionValue>
            {
                ["found"] = VisionValue.Boolean(true), ["reason"] = VisionValue.String("ok"),
                ["value"] = VisionValue.Double(result.Value),
                ["valuesSchemaVersion"] = VisionValue.Integer(2), ["unit"] = VisionValue.String(valueUnit),
                ["componentDetails"] = VisionValue.String(JsonSerializer.Serialize(componentDetails, JsonOptions)),
                ["imageWidth"] = VisionValue.Integer(imageSource?.Width ?? 0),
                ["imageHeight"] = VisionValue.Integer(imageSource?.Height ?? 0),
                ["values"] = VisionValue.String(JsonSerializer.Serialize(payload, JsonOptions)),
                ["region"] = VisionValue.Region(source),
                ["overlay"] = VisionValue.Image(VisionImage.Own(overlaySurface.Clone())),
                ["feature"] = VisionValue.String(key),
                ["requestedComponents"] = VisionValue.String(string.Join(",", requestedComponents)),
                ["computedComponents"] = VisionValue.String(string.Join(",", computedComponents)),
                ["componentCount"] = VisionValue.Integer(computedComponents.Length),
                ["diagnostics"] = VisionValue.String(JLVisionNodeSupport.Diagnostics(
                    node.Type, "standard", 0, ("found", true), ("feature", key), ("components", source.Components.Count),
                    ("requestedComponents", requestedComponents), ("computedComponents", computedComponents),
                    ("value", result.Value), ("valuesSchemaVersion", 2), ("unit", valueUnit),
                    ("componentCount", componentDetails.Length), ("allComponentsFinite", true),
                    ("regionWidth", source.Width), ("regionHeight", source.Height),
                    ("imageWidth", imageSource?.Width ?? 0), ("imageHeight", imageSource?.Height ?? 0)))
            };
            var summary = new Dictionary<string, object?>
            {
                ["algorithmBackend"] = "jlvision",
                ["feature"] = key,
                ["valuesSchemaVersion"] = 2,
                ["unit"] = valueUnit,
                ["featureLabel"] = feature.Label,
                ["parametersUsed"] = feature.Note,
                ["value"] = result.Value,
                ["requestedComponents"] = requestedComponents,
                ["computedComponents"] = computedComponents,
                ["componentDetails"] = componentDetails,
                ["allComponentsFinite"] = true,
                ["components"] = source.Components.Count,
                ["values"] = payload
            };
            return ValueTask.FromResult(new NodeExecutorResult(outputs, summary));
        }
        catch (JlOperatorException ex)
        {
            throw new InvalidOperationException(
                $"JLVision region feature '{key}' failed: {ex.Message} (parameters: {feature.Note}).", ex);
        }
        finally
        {
            image?.Dispose();
        }
    }

    /// <summary>逐分量单位/类型：混合面积、长度、比例、矩时下游必须能机器区分。</summary>
    private static (string Unit, string Kind) DescribeComponent(string name, string featureKey)
    {
        var key = name.ToLowerInvariant();
        if (key is "area" or "areasum" or "smallestrectangle1" or "innerrectangle1") return ("px²", "area");
        if (key is "holes" or "components" or "bins") return ("1", "count");
        if (key is "sides" or "eulernumber") return ("1", "topology");
        if (key is "row" or "column" or "row1" or "row2" or "column1" or "column2") return ("px", "coordinate");
        if (key is "width" or "height" or "radius" or "ra" or "rb" or "diameter" or "length1" or "length2" or "sigma")
            return ("px", "length");
        if (key is "phideg" or "orientation" or "angle") return ("deg", "angle");
        if (key is "circularity" or "compactness" or "convexity" or "rectangularity" or "roundness"
            or "eccentricity" or "bulkiness" or "structurefactor" or "ratio" or "heightwidthratio")
            return ("1", "ratio");
        if (key is "i2" or "i3" or "i4") return ("px²", "moment");
        if (key is "psi2" or "psi3" or "psi4") return ("1", "moment-invariant");
        if (key is "mean" or "deviation" or "min" or "max" or "range" or "median")
            return ("gray", "intensity");
        if (key is "entropy") return ("bit", "statistic");
        if (key is "skewness" or "kurtosis" or "anisotropy") return ("1", "statistic");
        if (featureKey is "shapeHistoAll" or "shapeHistoPoint") return ("1", "histogram-bin-count");
        return ("1", "dimensionless");
    }
}
