using System.Text.Json;
using JLVisionLib;
using OpenCvSharp;
using VisionStudio.Abstractions;
using VisionStudio.Algorithms;
using VisionStudio.Engine.Camera;

namespace VisionStudio.Engine.Nodes;

public sealed class JLVisionWorldPlaneDirectNode : IVisionNodeExecutor
{
    public string Type => "jlvision.worldPlaneDirect";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionWorldPlaneOperations.Direct(context, node, cancellationToken, Type));
}

public sealed class JLVisionWorldPlaneMapNode : IVisionNodeExecutor
{
    public string Type => "jlvision.worldPlaneMap";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionWorldPlaneOperations.GenerateMap(context, node, cancellationToken, Type));
}

public sealed class JLVisionWorldPlaneApplyNode : IVisionNodeExecutor
{
    public string Type => "jlvision.worldPlaneApply";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionWorldPlaneOperations.Apply(context, node, cancellationToken, Type));
}

public sealed class JLVisionWorldPlaneContourNode : IVisionNodeExecutor
{
    public string Type => "jlvision.worldPlaneContour";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken) =>
        ValueTask.FromResult(JLVisionWorldPlaneOperations.ProjectContours(context, node, cancellationToken, Type));
}

/// <summary>
/// 旧版 jlvision.worldPlane 别名执行器：只服务拆分前保存的流程，按 operator 分发到
/// 直接映射 / 生成映射表 / 应用映射表 / 轮廓投影实现。新文档在编译/加载入口由
/// NodeTypeMigration 改写为四个独立节点（并把旧的三路映射连线收拢为 mapRef）。
/// </summary>
public sealed class JLVisionWorldPlaneNode : IVisionNodeExecutor
{
    public string Type => "jlvision.worldPlane";
    public ValueTask<NodeExecutorResult> ExecuteAsync(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = AdvancedJl.Choice(node, "operator", "image", "image", "map", "contour", "applyMap");
        return ValueTask.FromResult(operation switch
        {
            "map" => JLVisionWorldPlaneOperations.GenerateMap(context, node, cancellationToken, Type),
            "applyMap" => JLVisionWorldPlaneOperations.Apply(context, node, cancellationToken, Type),
            "contour" => JLVisionWorldPlaneOperations.ProjectContours(context, node, cancellationToken, Type),
            _ => JLVisionWorldPlaneOperations.Direct(context, node, cancellationToken, Type)
        });
    }
}

internal static class JLVisionWorldPlaneOperations
{
    private const long MaxOutputPixels = 100_000_000;

    internal static NodeExecutorResult Direct(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken, string nodeType)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var outputs = new AdvancedJl.OwnedOutputs();
        var source = context.RequireImage("image");
        var (calibrationJson, poseJson) = ResolveCalibration(context, node);
        using var camera = CameraParameters(calibrationJson);
        using var pose = PlanePose(poseJson);
        var unit = PlaneUnit(node);
        var (width, height, pixelSize) = OutputGrid(node);
        using var pixelScale = PixelScale(pixelSize, unit);
        using var widthIn = new JlTuple(source.Width); using var heightIn = new JlTuple(source.Height);
        using var w = new JlTuple(width); using var h = new JlTuple(height);
        using var mapType = new JlTuple("coord_map_sub_pix");
        using var native = JLVisionImages.FromMat(source.Mat);
        JlOperatorSet.GenImageToWorldPlaneMap(out var map, camera, pose, widthIn, heightIn, w, h, pixelScale, mapType);
        double validRatio;
        using (map)
        using (var typed = new JlImage(map))
        using (var mapRows = typed.VectorFieldToReal(out var mapColumns))
        using (mapColumns)
        {
            using var vectorField = mapRows.RealToVectorField(mapColumns, "vector_field_absolute");
            using var mapped = native.MapImage(vectorField);
            using (var mappedTyped = new JlImage(mapped)) outputs["image"] = AdvancedJl.Image(mappedTyped);
            using var rowsMat = JLVisionImages.ToMat(mapRows);
            using var columnsMat = JLVisionImages.ToMat(mapColumns);
            validRatio = AppendValidMask(outputs, rowsMat, columnsMat, source.Width, source.Height, cancellationToken);
            outputs["validRatio"] = VisionValue.Double(validRatio);
        }
        outputs["unit"] = VisionValue.String(unit);
        return WithValidRatio(AdvancedJl.Result(node, "direct", outputs), validRatio);
    }

    internal static NodeExecutorResult GenerateMap(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken, string nodeType)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var outputs = new AdvancedJl.OwnedOutputs();
        var source = context.RequireImage("image");
        var (calibrationJson, poseJson) = ResolveCalibration(context, node);
        using var camera = CameraParameters(calibrationJson);
        using var pose = PlanePose(poseJson);
        var unit = PlaneUnit(node);
        var (width, height, pixelSize) = OutputGrid(node);
        using var pixelScale = PixelScale(pixelSize, unit);
        using var widthIn = new JlTuple(source.Width); using var heightIn = new JlTuple(source.Height);
        using var w = new JlTuple(width); using var h = new JlTuple(height);
        using var mapType = new JlTuple("coord_map_sub_pix");
        JlOperatorSet.GenImageToWorldPlaneMap(out var map, camera, pose, widthIn, heightIn, w, h, pixelScale, mapType);
        using (map)
        using (var typed = new JlImage(map))
        using (var mapRows = typed.VectorFieldToReal(out var mapColumns))
        using (mapColumns)
        {
            using var rowsMat = JLVisionImages.ToMat(mapRows);
            using var columnsMat = JLVisionImages.ToMat(mapColumns);
            var contract = JlPlaneMapContract.Create(node.Id, source.Width, source.Height, unit, pixelSize,
                calibrationJson, poseJson, rowsMat, columnsMat, node.GetString("calibrationVersion", ""), source.CoordinateFrame);
            // mapRef owns the same images exposed on the optional inspection ports; disposal is idempotent
            // and the run ownership table deduplicates aliases by reference.
            var rowsImage = VisionImage.Own(rowsMat.Clone());
            var columnsImage = VisionImage.Own(columnsMat.Clone());
            outputs["mapRef"] = VisionValue.PlaneMap(new VisionPlaneMap(rowsImage, columnsImage, contract));
            outputs["mapRows"] = VisionValue.Image(rowsImage);
            outputs["mapColumns"] = VisionValue.Image(columnsImage);
            outputs["mapInfo"] = VisionValue.String(contract);
        }
        outputs["unit"] = VisionValue.String(unit);
        return AdvancedJl.Result(node, "map", outputs);
    }

    internal static NodeExecutorResult Apply(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken, string nodeType)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var outputs = new AdvancedJl.OwnedOutputs();
        var source = context.RequireImage("image");
        var currentCalibration = context.TryGetValue("calibration", out var calibrationValue)
            ? calibrationValue.Require<string>("calibration")
            : node.GetString("cameraParameters", "");
        var currentCalibrationVersion = node.GetString("calibrationVersion", "");
        VisionPlaneMap? mapReference = null;
        string mapInfoJson;
        Mat rowsMat;
        Mat columnsMat;
        if (context.TryGetValue("mapRef", out var mapValue))
        {
            mapReference = mapValue.Require<VisionPlaneMap>("mapRef");
            mapInfoJson = mapReference.Contract;
            rowsMat = mapReference.Rows.NativeImage as Mat ?? throw new InvalidOperationException("mapRef 行坐标图无效；请重新生成映射。");
            columnsMat = mapReference.Columns.NativeImage as Mat ?? throw new InvalidOperationException("mapRef 列坐标图无效；请重新生成映射。");
        }
        else
        {
            // 旧版 jlvision.worldPlane operator=applyMap 的三路输入兼容路径；新节点只声明 mapRef。
            rowsMat = context.RequireImage("mapRows").Mat;
            columnsMat = context.RequireImage("mapColumns").Mat;
            mapInfoJson = context.Require<string>("mapInfo");
        }
        var info = JlPlaneMapContract.Validate(mapInfoJson, source.Mat, rowsMat, columnsMat,
            source.CoordinateFrame,
            string.IsNullOrWhiteSpace(currentCalibration) ? null : JlPlaneMapContract.ComputeCalibrationFingerprint(currentCalibration),
            string.IsNullOrWhiteSpace(currentCalibrationVersion) ? null : currentCalibrationVersion);
        using var sourceNative = JLVisionImages.FromMat(source.Mat);
        using var mapRowsNative = JLVisionImages.FromMat(rowsMat);
        using var mapColumnsNative = JLVisionImages.FromMat(columnsMat);
        using var map = mapRowsNative.RealToVectorField(mapColumnsNative, "vector_field_absolute");
        using var mapped = sourceNative.MapImage(map);
        outputs["image"] = AdvancedJl.Image(mapped);
        var mask = BuildValidMask(rowsMat, columnsMat, source.Width, source.Height, cancellationToken);
        outputs["validMask"] = VisionValue.Image(mask);
        var validPixels = (long)OpenCvSharp.Cv2.CountNonZero(mask.Mat);
        var totalPixels = (long)mask.Width * mask.Height;
        var validRatio = totalPixels == 0 ? 0d : validPixels / (double)totalPixels;
        outputs["validPixelCount"] = VisionValue.Integer(validPixels);
        outputs["invalidPixelCount"] = VisionValue.Integer(totalPixels - validPixels);
        outputs["validRatio"] = VisionValue.Double(validRatio);
        outputs["unit"] = VisionValue.String(info.Unit);
        outputs["mapInfo"] = VisionValue.String(mapInfoJson);
        return WithValidRatio(AdvancedJl.Result(node, "apply", outputs), validRatio);
    }

    internal static NodeExecutorResult ProjectContours(NodeExecutionContext context, NodeDefinition node, CancellationToken cancellationToken, string nodeType)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var outputs = new AdvancedJl.OwnedOutputs();
        var (calibrationJson, poseJson) = ResolveCalibration(context, node);
        using var camera = CameraParameters(calibrationJson);
        using var pose = PlanePose(poseJson);
        var unit = PlaneUnit(node);
        using var scale = new JlTuple(unit);
        using var contours = JlContourCodec.ToNative(context.Require<IReadOnlyList<VisionContour>>("contours"));
        JlOperatorSet.ContourToWorldPlaneXld(contours, out var transformed, camera, pose, scale);
        using (transformed)
        using (var typed = new JlXLDCont(transformed))
            outputs["contours"] = VisionValue.Contours(JlContourCodec.FromNative(typed, cancellationToken)
                .Select(c => c with { Unit = unit, CoordinateFrame = $"world:{node.Id}:plane:{unit}" }).ToArray());
        outputs["unit"] = VisionValue.String(unit);
        return AdvancedJl.Result(node, "contour", outputs);
    }

    private static (string Calibration, string Pose) ResolveCalibration(NodeExecutionContext context, NodeDefinition node)
    {
        var calibrationJson = context.TryGetValue("calibration", out var calibrationValue)
            ? calibrationValue.Require<string>("calibration")
            : node.GetString("cameraParameters", "");
        var poseJson = context.TryGetValue("worldPose", out var poseValue)
            ? poseValue.Require<string>("worldPose")
            : node.GetString("worldPoseJson", "");
        return (calibrationJson, poseJson);
    }

    private static string PlaneUnit(NodeDefinition node) =>
        AdvancedJl.Choice(node, "unit", "mm", "m", "cm", "mm", "um");

    private static (int Width, int Height, double PixelSize) OutputGrid(NodeDefinition node)
    {
        var width = AdvancedJl.Integer(node, "width", 512, 1, 16384);
        var height = AdvancedJl.Integer(node, "height", 512, 1, 16384);
        if ((long)width * height > MaxOutputPixels) throw new InvalidOperationException("映射图像最多 100 MP。");
        // Image scale is metres per output pixel; contour scale is a physical unit name.
        var pixelSize = AdvancedJl.Number(node, "pixelSize", .1, 1e-9, 1e6);
        return (width, height, pixelSize);
    }

    private static JlTuple PixelScale(double pixelSize, string unit) =>
        new(pixelSize * (unit switch { "m" => 1, "cm" => .01, "mm" => .001, _ => .000001 }));

    private static JlTuple PlanePose(string poseJson)
    {
        var pose = AdvancedJl.Tuple(poseJson, "平面位姿");
        if (pose.Length != 7)
        {
            pose.Dispose();
            throw new InvalidOperationException("平面位姿必须包含 7 个 JLVision 位姿值，平移使用米、角度使用度。");
        }
        return pose;
    }

    private static double AppendValidMask(Dictionary<string, VisionValue> outputs, Mat rows, Mat columns, int sourceWidth, int sourceHeight, CancellationToken cancellationToken)
    {
        var mask = BuildValidMask(rows, columns, sourceWidth, sourceHeight, cancellationToken);
        outputs["validMask"] = VisionValue.Image(mask);
        var validPixels = (long)OpenCvSharp.Cv2.CountNonZero(mask.Mat);
        var totalPixels = (long)mask.Width * mask.Height;
        var validRatio = totalPixels == 0 ? 0d : validPixels / (double)totalPixels;
        outputs["validPixelCount"] = VisionValue.Integer(validPixels);
        outputs["invalidPixelCount"] = VisionValue.Integer(totalPixels - validPixels);
        return validRatio;
    }

    private static NodeExecutorResult WithValidRatio(NodeExecutorResult result, double validRatio) =>
        result with { Summary = new Dictionary<string, object?>(result.Summary) { ["validRatio"] = validRatio } };

    private static VisionImage BuildValidMask(Mat rows, Mat columns, int sourceWidth, int sourceHeight, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // InRange is a vectorized pass and rejects NaN (all comparisons false) and +/-Inf
        // (outside the bounds), so a 100 MP map does not need per-pixel managed loops.
        using var validRows = new Mat();
        using var validColumns = new Mat();
        OpenCvSharp.Cv2.InRange(rows, Scalar.All(0), Scalar.All(sourceHeight - 1), validRows);
        cancellationToken.ThrowIfCancellationRequested();
        OpenCvSharp.Cv2.InRange(columns, Scalar.All(0), Scalar.All(sourceWidth - 1), validColumns);
        cancellationToken.ThrowIfCancellationRequested();
        var mask = new Mat(rows.Rows, rows.Cols, MatType.CV_8UC1);
        OpenCvSharp.Cv2.BitwiseAnd(validRows, validColumns, mask);
        cancellationToken.ThrowIfCancellationRequested();
        return VisionImage.Own(mask);
    }

    private static JlTuple CameraParameters(string json)
    {
        if (json.TrimStart().StartsWith('[')) return AdvancedJl.Tuple(json, "相机参数", mixed: true);
        try
        {
            var model = JsonSerializer.Deserialize<CameraCalibrationModel>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (model?.NativeCameraType is null || model.NativeCameraParameters is not { Length: > 0 } parameters || parameters.Any(v => !double.IsFinite(v)))
                throw new InvalidOperationException("请连接包含 JLVision 原生相机参数的内参标定结果。");
            return new JlTuple(new object[] { model.NativeCameraType }.Concat(parameters.Cast<object>()).ToArray());
        }
        catch (JsonException ex) { throw new InvalidOperationException("相机标定结果不是有效 JSON。", ex); }
    }
}
