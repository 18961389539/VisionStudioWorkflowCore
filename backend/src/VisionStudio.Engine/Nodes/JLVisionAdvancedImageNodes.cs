using System.Text.Json;
using JLVisionLib;
using VisionStudio.Abstractions;
using VisionStudio.Engine.Camera;
using VisionStudio.Algorithms;
using OpenCvSharp;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionDxfImportNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxfImport";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionDxfOperations.Import(node, cancellationToken, Type));
}

public sealed class JLVisionDxfExportNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxfExport";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionDxfOperations.Export(context, node, cancellationToken, Type));
}

/// <summary>
/// 旧版 jlvision.dxf 别名执行器：只服务拆分前保存的流程，按 operator 分发到导入/导出实现。
/// 新文档在编译/加载入口由 NodeTypeMigration 改写为 jlvision.dxfImport / jlvision.dxfExport。
/// </summary>
public sealed class JLVisionDxfNode : IVisionNodeExecutor
{
    public string Type => "jlvision.dxf";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "read", "read", "write");
        return ValueTask.FromResult(operation == "write"
            ? JLVisionDxfOperations.Export(context, node, cancellationToken, Type)
            : JLVisionDxfOperations.Import(node, cancellationToken, Type));
    }
}

internal static class JLVisionDxfOperations
{
    internal static NodeExecutorResult Import(NodeDefinition node, CancellationToken cancellationToken, string nodeType)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = RequirePath(node);
        if (!File.Exists(path)) throw new FileNotFoundException("DXF 文件不存在。", path);
        if (new FileInfo(path).Length > 100 * 1024 * 1024) throw new InvalidOperationException("DXF 文件超过 100 MB。");
        var unit = AdvancedJl.Choice(node, "unit", "unspecified", "unspecified", "px", "mm", "cm", "m", "um");
        var scale = AdvancedJl.Number(node, "scale", 1, 1e-9, 1e9);
        var signY = node.GetBool("flipY", false) ? -1 : 1;
        var offsetX = AdvancedJl.Number(node, "offsetX", 0); var offsetY = AdvancedJl.Number(node, "offsetY", 0);
        IReadOnlyList<VisionContour> contours; string status;
        // A zero-byte/whitespace file is a valid empty import, not a native parser failure.
        // Malformed tag pairs or a missing EOF are rejected before entering native code.
        var empty = true;
        using (var reader = new StreamReader(path))
        {
            string? line; var lineNumber = 0; var groupSeen = false; var commentSeen = false; var eofSeen = false;
            while ((line = reader.ReadLine()) is not null)
            {
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                empty = false;
                if (commentSeen) { commentSeen = false; continue; }
                if (!groupSeen)
                {
                    if (!int.TryParse(line.Trim(), out var group) || group is < 0 or > 1071)
                        throw DxfCorrupt($"invalid group code at line {lineNumber}");
                    // DXF comments are group 999 followed by free-form text.
                    if (group == 999) { commentSeen = true; continue; }
                    groupSeen = true;
                    if (group == 0 && eofSeen) throw DxfCorrupt("content follows EOF");
                }
                else { groupSeen = false; if (line.Trim() == "EOF") eofSeen = true; }
            }
            if (groupSeen || commentSeen) throw DxfCorrupt("dangling group code");
            if (!empty && !eofSeen) throw DxfCorrupt("missing EOF record");
        }
        if (empty)
        {
            contours = [];
            status = "empty-file";
        }
        else
        {
            try
            {
                using var native = new JlXLDCont(); using var names = new JlTuple(); using var values = new JlTuple();
                using var readStatus = native.ReadContourXldDxf(path, names, values);
                contours = JlContourCodec.FromNative(native, cancellationToken, 1000000);
                status = string.Join("; ", Enumerable.Range(0, readStatus.Length).Select(i => readStatus[i].ToString()));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidDataException("jlvision.dxf.corruptFile: the native DXF reader rejected the file.", ex);
            }
            if (contours.Count > 0)
            {
                var adjusted = contours.Select(c => c with { Points = c.Points.Select(p => new VisionPoint2D(p.X * scale + offsetX, p.Y * scale * signY + offsetY)).ToArray() }).ToArray();
                using var transformed = JlContourCodec.ToNative(adjusted);
                contours = JlContourCodec.FromNative(transformed, cancellationToken, 1000000)
                    .Select(c => c with { Unit = unit, CoordinateFrame = $"cad:{node.Id}:{unit}" }).ToArray();
            }
        }
        var importSummary = new
        {
            schemaVersion = 1, result = empty ? "empty" : "imported", nativeStatus = empty ? null : status,
            contourCount = contours.Count, unit, coordinateFrame = $"cad:{node.Id}:{unit}",
            transform = new { x = $"x*{scale}+{offsetX}", y = $"y*{scale}*{signY}+{offsetY}" },
            nativeUnitHeaderUsed = false
        };
        var diagnostics = CoordinateValidation.Diagnostics(nodeType, ("path", path), ("unit", unit), ("count", contours.Count),
            ("importChain", $"x'=(x*{scale})+{offsetX}; y'=(y*{scale}*{signY})+{offsetY}"), ("coordinateFrame", $"cad:{node.Id}:{unit}"));
        var outputs = new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours(contours), ["count"] = VisionValue.Integer(contours.Count),
            ["found"] = VisionValue.Boolean(contours.Count > 0), ["path"] = VisionValue.String(path), ["status"] = VisionValue.String(status), ["unit"] = VisionValue.String(unit),
            ["importSummary"] = VisionValue.String(JsonSerializer.Serialize(importSummary)), ["diagnostics"] = VisionValue.String(diagnostics) };
        return new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["algorithmBackend"] = "jlvision", ["diagnostics"] = diagnostics, ["importSummary"] = JsonSerializer.Serialize(importSummary)
        });
    }

    internal static NodeExecutorResult Export(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken, string nodeType)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = RequirePath(node);
        var contours = context.Require<IReadOnlyList<VisionContour>>("contours");
        if (contours.Count == 0) throw new InvalidOperationException("不能导出空轮廓集合。");
        var unit = contours[0].Unit;
        string[] knownUnits = ["px", "mm", "cm", "m", "um"];
        for (var i = 0; i < contours.Count; i++)
            if (!knownUnits.Contains(contours[i].Unit, StringComparer.Ordinal) || string.IsNullOrWhiteSpace(contours[i].CoordinateFrame))
                throw new InvalidOperationException($"jlvision.dxf.unknownUnit: contour[{i}] unit='{contours[i].Unit}' frame='{contours[i].CoordinateFrame}'; export requires px, mm, cm, m or um and a coordinate frame on every contour.");
        if (contours.Any(c => c.Unit != unit || c.CoordinateFrame != contours[0].CoordinateFrame))
            throw new InvalidOperationException("jlvision.dxf.mixedUnits: export requires identical units and coordinate frames on every contour; convert coordinates before export.");
        var overwrite = node.GetBool("overwrite", false);
        if (!overwrite && File.Exists(path)) throw new IOException("DXF 文件已存在；启用覆盖或更改路径。");
        SaveImageNode.EnsureDirectory(path); var temporary = SaveImageNode.CreateTempPath(path);
        try
        {
            using var native = JlContourCodec.ToNative(contours); native.WriteContourXldDxf(temporary);
            cancellationToken.ThrowIfCancellationRequested(); SaveImageNode.Commit(temporary, path, overwrite);
        }
        finally { SaveImageNode.TryDelete(temporary); }
        var diagnostics = CoordinateValidation.Diagnostics(nodeType, ("path", path), ("unit", unit), ("count", contours.Count),
            ("writePolicy", "temporary file + atomic replace; preserve original on failure"), ("coordinateFrame", contours[0].CoordinateFrame));
        var outputs = new Dictionary<string, VisionValue> { ["contours"] = VisionValue.Contours(contours), ["count"] = VisionValue.Integer(contours.Count),
            ["found"] = VisionValue.Boolean(contours.Count > 0), ["path"] = VisionValue.String(path), ["status"] = VisionValue.String("written"),
            ["unit"] = VisionValue.String(unit), ["diagnostics"] = VisionValue.String(diagnostics) };
        return new NodeExecutorResult(outputs, new Dictionary<string, object?>
        {
            ["algorithmBackend"] = "jlvision", ["diagnostics"] = diagnostics
        });
    }

    private static string RequirePath(NodeDefinition node)
    {
        var path = SaveImageNode.RequirePath(node, "");
        if (!string.Equals(Path.GetExtension(path), ".dxf", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("轮廓文件必须使用 .dxf 扩展名。");
        if (Directory.Exists(path)) throw new InvalidOperationException("DXF path must name a file, not a directory.");
        return path;
    }

    internal static InvalidDataException DxfCorrupt(string reason) =>
        new($"jlvision.dxf.corruptFile: {reason}. The file was not passed to the native DXF reader.");
}

public sealed class JLVisionRestorationNode : IVisionNodeExecutor
{
    public string Type => "jlvision.restoration";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var operation = AdvancedJl.Choice(node, "operator", "harmonic", "harmonic", "inpaintingCt", "inpaintingMcf", "inpaintingCed", "inpaintingAniso", "wiener", "wienerNi", "psfMotion", "psfDefocus");
        // 迭代修复是单次原生调用，循环在里面，外部取消只能在调用前后生效；
        // 预算负责把“能跑但跑太久”的参数在启动前拒绝，并在返回后给出实际耗时。
        var maxIterationsBudget = node.GetInt("maxIterations", 0);
        if (maxIterationsBudget is < 0 or > 100000)
            throw new InvalidOperationException("jlvision.restoration maxIterations must be 0 (operator value) or within 1..100000.");
        var requestedIterations = node.GetInt("iterations", 10);
        if (maxIterationsBudget > 0 && requestedIterations > maxIterationsBudget)
            throw new InvalidOperationException(
                $"jlvision.restoration.iterationBudgetExceeded: iterations={requestedIterations} exceeds maxIterations={maxIterationsBudget}.");
        var timeBudgetMs = node.GetDouble("timeBudgetMs", 0);
        if (!double.IsFinite(timeBudgetMs) || timeBudgetMs is < 0 or > 3_600_000)
            throw new InvalidOperationException("jlvision.restoration timeBudgetMs must be 0 (off) or within 1..3600000.");
        JlImage? image = null; JlImage? second = null; JlImage? third = null; JlRegion? region = null; JlImage? result = null;
        try
        {
            if (operation is "psfMotion" or "psfDefocus")
            {
                result = new JlImage();
                var reference = context.TryGetValue("image", out _) ? context.RequireImage("image") : null;
                var width = reference?.Width ?? AdvancedJl.Integer(node, "width", 31, 1, 4095);
                var height = reference?.Height ?? AdvancedJl.Integer(node, "height", 31, 1, 4095);
                if ((long)width * height > 100000000) throw new InvalidOperationException("模糊核最多支持 100 MP，请降低参考图尺寸。");
                var blur = AdvancedJl.Number(node, "blur", 3, .01, 1000);
                if (operation == "psfMotion") result.GenPsfMotion(width, height, blur, AdvancedJl.Integer(node, "angle", 0, -180, 180), AdvancedJl.Integer(node, "psfType", 3, 1, 5));
                else result.GenPsfDefocus(width, height, blur);
                using var domain = result.GetDomain();
                var energy = domain.Intensity(result, out double _) * width * height;
                if (!double.IsFinite(energy) || energy <= 0) throw new InvalidOperationException("原生模糊核能量无效。");
                var normalized = result.ScaleImage(1 / energy, 0); result.Dispose(); result = normalized;
            }
            else
            {
                var source = context.RequireImage("image"); image = JLVisionImages.FromMat(source.Mat);
                if (operation != "wiener")
                {
                    var mask = context.Require<VisionRegion>("region");
                    if (mask.Width != source.Width || mask.Height != source.Height || mask.Components.Count == 0) throw new InvalidOperationException("修复或噪声区域必须非空并与图像尺寸一致。");
                    using var components = JLVisionRegions.ToNative(mask); region = components.Union1();
                }
                if (operation is "wiener" or "wienerNi")
                {
                    var psf = context.RequireImage("psf");
                    if (psf.Width != source.Width || psf.Height != source.Height || psf.Mat.Type() != OpenCvSharp.MatType.CV_32FC1)
                        throw new InvalidOperationException("维纳复原需要与原图尺寸相同的单通道实数 PSF；请将原图接到模糊核生成节点的 image 输入以自动匹配尺寸。");
                    if (!AdvancedImageValidation.FiniteFloatImage(psf.Mat)) throw new InvalidOperationException("模糊核包含 NaN 或无穷值，请重新生成有效的实数 PSF。");
                    second = JLVisionImages.FromMat(psf.Mat);
                }
                switch (operation)
                {
                    case "harmonic": result = image.HarmonicInterpolation(region!, AdvancedJl.Number(node, "precision", .01, 1e-9, 100)); break;
                    case "inpaintingCt": result = image.InpaintingCt(region!, AdvancedJl.Number(node, "epsilon", 5, 1, 20), AdvancedJl.Number(node, "kappa", 25, 0, 100), AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "rho", 2, .01), AdvancedJl.Number(node, "channelCoefficient", 1, 1e-9)); break;
                    case "inpaintingMcf": result = image.InpaintingMcf(region!, AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000)); break;
                    case "inpaintingCed": result = image.InpaintingCed(region!, AdvancedJl.Number(node, "sigma", 1, 0), AdvancedJl.Number(node, "rho", 2, .01), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000)); break;
                    case "inpaintingAniso": result = image.InpaintingAniso(region!, node.GetString("mode", "perona-malik"), AdvancedJl.Number(node, "contrast", 5, .01), AdvancedJl.Number(node, "theta", .5, .001, 1), AdvancedJl.Integer(node, "iterations", 10, 1, 10000), AdvancedJl.Number(node, "rho", 2, .01)); break;
                    case "wienerNi": result = image.WienerFilterNi(second!, region!, AdvancedJl.Integer(node, "maskWidth", 5, 1, 511), AdvancedJl.Integer(node, "maskHeight", 5, 1, 511)); break;
                    case "wiener":
                        var filtered = context.RequireImage("filteredImage");
                        if (filtered.Width != source.Width || filtered.Height != source.Height || filtered.Mat.Type() != source.Mat.Type()) throw new InvalidOperationException("平滑参考图必须与原图尺寸、通道数和像素类型一致。");
                        third = JLVisionImages.FromMat(filtered.Mat); result = image.WienerFilter(second!, third); break;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (timeBudgetMs > 0 && timer.Elapsed.TotalMilliseconds > timeBudgetMs)
                throw new InvalidOperationException(
                    $"jlvision.restoration.timeBudgetExceeded: operator '{operation}' took {timer.Elapsed.TotalMilliseconds:0} ms, above timeBudgetMs={timeBudgetMs:0}. Reduce iterations or the ROI.");
            using (var resultMat = JLVisionImages.ToMat(result!))
                if (!AdvancedImageValidation.FiniteFloatImage(resultMat))
                    throw new InvalidOperationException(
                        $"jlvision.restoration.invalidRestorationResult: operator '{operation}' produced NaN or infinite pixels; the input may not satisfy this model's assumptions.");
            using var outputs = new AdvancedJl.OwnedOutputs { ["image"] = AdvancedJl.Image(result!) };
            var outputImage = outputs["image"].Require<IVisionImage>("image");
            outputs["width"] = VisionValue.Integer(outputImage.Width);
            outputs["height"] = VisionValue.Integer(outputImage.Height);
            outputs["elapsedMs"] = VisionValue.Double(timer.Elapsed.TotalMilliseconds);
            outputs["iterationBudget"] = VisionValue.Integer(maxIterationsBudget);
            return ValueTask.FromResult(AdvancedJl.Result(node, operation, outputs));
        }
        finally { result?.Dispose(); region?.Dispose(); third?.Dispose(); second?.Dispose(); image?.Dispose(); }
    }
}

public sealed class JLVisionSurfaceNode : IVisionNodeExecutor
{
    public string Type => "jlvision.surface";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "sfsPentland", "sfsPentland", "sfsOrigLr", "sfsModLr", "shadeHeightField", "reconstructGradient");
        var source = context.RequireImage("image");
        if (operation.StartsWith("sfs", StringComparison.Ordinal) && source.Mat.Type() != OpenCvSharp.MatType.CV_8UC1)
            throw new InvalidOperationException("明暗重建需要单通道 8 位灰度图；请先进行灰度与像素类型转换。");
        if (!operation.StartsWith("sfs", StringComparison.Ordinal) && source.Mat.Type() != OpenCvSharp.MatType.CV_32FC1)
            throw new InvalidOperationException("高度场渲染和梯度重建需要单通道实数图，请先转换为 real 像素类型。");
        if (!AdvancedImageValidation.FiniteFloatImage(source.Mat)) throw new InvalidOperationException("高度场或梯度图包含 NaN 或无穷值。");
        if (operation == "reconstructGradient")
        {
            var columns = context.RequireImage("gradientColumns");
            if (columns.Width != source.Width || columns.Height != source.Height || columns.Mat.Type() != OpenCvSharp.MatType.CV_32FC1)
                throw new InvalidOperationException("行、列梯度必须为同尺寸的单通道实数图；不接受彩色图或隐式灰度转换。");
            if (!AdvancedImageValidation.FiniteFloatImage(columns.Mat)) throw new InvalidOperationException("列梯度图包含 NaN 或无穷值。");
        }
        using var image = JLVisionImages.FromMat(source.Mat);
        var slant = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "slant", .5, 0, Math.PI / 2);
        var tilt = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "tilt", 0, -Math.PI * 2, Math.PI * 2);
        var albedo = operation == "reconstructGradient" ? 1 : AdvancedJl.Number(node, "albedo", 1, .000001);
        var ambient = operation == "reconstructGradient" ? 0 : AdvancedJl.Number(node, "ambient", 0, 0);
        JlImage? result = null;
        try
        {
            switch (operation)
            {
                case "sfsPentland": result = image.SfsPentland(slant, tilt, albedo, ambient); break;
                case "sfsOrigLr": result = image.SfsOrigLr(slant, tilt, albedo, ambient); break;
                case "sfsModLr": result = image.SfsModLr(slant, tilt, albedo, ambient); break;
                case "shadeHeightField":
                    using (var s = new JlTuple(slant)) using (var t = new JlTuple(tilt)) using (var a = new JlTuple(albedo)) using (var b = new JlTuple(ambient))
                        result = image.ShadeHeightField(s, t, a, b, node.GetBool("shadows", false) ? "true" : "false"); break;
                case "reconstructGradient":
                    using (var second = JLVisionImages.FromMat(context.RequireImage("gradientColumns").Mat))
                    using (var vector = image.RealToVectorField(second, "vector_field_relative"))
                    using (var names = new JlTuple()) using (var values = new JlTuple())
                        result = vector.ReconstructHeightFieldFromGradient(node.GetString("method", "poisson"), names, values);
                    break;
            }
            var isShading = operation == "shadeHeightField";
            using var resultMat = JLVisionImages.ToMat(result!);
            if (!AdvancedImageValidation.FiniteFloatImage(resultMat))
                throw new InvalidOperationException(
                    $"jlvision.surface.invalidSurfaceResult: operator '{operation}' produced NaN or infinite values; the gradient field or lighting model may be inconsistent.");
            var zeroHeightRatio = 0d;
            var heightMin = 0d;
            var heightMax = 0d;
            if (!isShading)
            {
                OpenCvSharp.Cv2.MinMaxLoc(resultMat, out heightMin, out heightMax);
                if (resultMat.Depth() == MatType.CV_32F)
                {
                    resultMat.GetArray(out float[] heights);
                    zeroHeightRatio = heights.Length == 0 ? 0 : heights.LongCount(value => Math.Abs(value) <= 1e-9) / (double)heights.Length;
                }
            }
            using var outputs = new AdvancedJl.OwnedOutputs { ["image"] = AdvancedJl.Image(result!),
                ["resultKind"] = VisionValue.String(isShading ? "shading" : "relativeHeight"),
                ["unit"] = VisionValue.String(isShading ? "intensity" : "relative") };
            // The workflow ownership table deduplicates aliases by reference.
            outputs[isShading ? "shadingImage" : "heightField"] = outputs["image"];
            if (!isShading)
            {
                outputs["heightMin"] = VisionValue.Double(heightMin);
                outputs["heightMax"] = VisionValue.Double(heightMax);
                outputs["heightRange"] = VisionValue.Double(heightMax - heightMin);
                outputs["zeroHeightRatio"] = VisionValue.Double(zeroHeightRatio);
            }
            return ValueTask.FromResult(AdvancedJl.Result(node, operation, outputs));
        }
        finally { result?.Dispose(); }
    }
}

internal static class AdvancedImageValidation
{
    public static bool FiniteFloatImage(Mat mat)
    {
        if (mat.Empty()) return false;
        if (mat.Depth() == MatType.CV_32F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            source.GetArray(out float[] values);
            foreach (var value in values)
                if (!float.IsFinite(value)) return false;
        }
        else if (mat.Depth() == MatType.CV_64F)
        {
            using var copy = mat.IsContinuous() ? null : mat.Clone();
            var source = copy ?? mat;
            source.GetArray(out double[] values);
            foreach (var value in values)
                if (!double.IsFinite(value)) return false;
        }
        return true;
    }
}
