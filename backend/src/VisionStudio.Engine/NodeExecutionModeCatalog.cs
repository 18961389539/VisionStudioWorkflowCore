using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 内置节点的执行模式归类（2026-11-10 · 设计审计 P0-1 第一步）。
/// 把"类型 → Pipeline/WorkflowCore"从 VisionExecutionPolicy 的 if 链收敛到目录能力位：
/// 每个内置节点在发布目录时都会得到显式 ExecutionMode，策略层只读能力，不再猜类型。
/// 新内置节点若不在下表中，会显式落到 WorkflowCore（保守默认），并触发
/// NodeExecutionModeTests 的显式声明闸门，提醒作者做出选择。
/// 目录条目里显式声明的 ExecutionMode 优先于本表（如 match.feature、script.csharp、
/// flow.*、region.fromMask 等显式 WorkflowCore 的例外）。
/// 2026-12-18：纯计算节点批次迁移——Preprocess/Contour/Recognition 缺口与 JLVision 算子节点
/// 补入 Pipeline，判据是无设备动作、无文件写入（jlvision.dxfImport/dxfExport 文件 I/O 除外）。
/// 随机算子（imageOp.addNoiseWhite / regionOp.genRandomRegion* / contourOp.addNoiseWhiteContourXld）
/// 与文件读取算子（geometry.fileExists/listFiles/getCurrentDir）按 image.synthetic / match.template
/// 先例在条目标 Deterministic=false，仅影响 flow.try 自动重试资格，不影响 Pipeline 融合。
/// </summary>
internal static class NodeExecutionModeCatalog
{
    private static readonly HashSet<string> PipelineTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image.synthetic", "image.reduceDomain", "image.flatFieldCorrect", "image.dynamicThreshold", "image.difference",
        "image.threshold", "image.grayscale", "image.channel", "image.filter", "image.morphology", "image.crop",
        "image.resize", "image.rotate", "image.perspective", "image.register", "image.warpAffine", "image.colorConvert",
        "image.contrastNormalize", "image.illuminationNormalize", "image.sharpen", "image.clahe", "image.polarUnwrap",
        "image.whiteBalance", "image.qualityMetrics", "image.depthScale", "image.channelMix",
        "image.undistort",
        // 2026-12-18 Preprocess 缺口（纯像素运算；image.stitch 的 Deterministic=false 保持不进自动重试）
        "image.flip", "image.convolve", "image.denoise", "image.distanceTransform", "image.fftFilter",
        "image.fuse", "image.gradient", "image.stitch",
        "contour.fromPoints", "contour.toPoints", "contour.convexity", "contour.matchXld",
        // 2026-12-18 Contour 缺口（与 fromPoints/toPoints/convexity/matchXld 对齐）
        "contour.extract", "contour.filter", "contour.properties",
        "contour.smooth", "contour.close", "contour.segment", "contour.parallel", "contour.clip", "contour.boolean",
        // 2026-12-18 Recognition 纯计算（zxing/opencv/tesseract 只读模型数据；inference.* 的 ONNX 会话另审）
        "color.classify", "recognition.aruco", "recognition.barcode", "recognition.ocr",
        // 2026-12-18 JLVision 算子节点（dxfImport/dxfExport 文件 I/O 除外；worldPlane* 四节点待复核后另批）
        "jlvision.imageOp", "jlvision.threshold", "jlvision.regionOp", "jlvision.contourOp",
        "jlvision.geometry", "jlvision.homMat", "jlvision.matrixOp", "jlvision.regionFeature",
        "jlvision.contourFeature", "jlvision.measure1d",
        "jlvision.featureExtract", "jlvision.segmentation", "jlvision.regionAnalysis",
        "jlvision.restoration", "jlvision.surface",
        // 2026-12-18 生成器拆分：imageGen/regionGen/contourGen 纯计算（regionGen 的随机算子
        // 按 Deterministic=false 只影响自动重试资格），随各自万能节点进 Pipeline。
        "jlvision.imageGen", "jlvision.regionGen", "jlvision.contourGen",
        "robot.guidance2d", "robot.j4TcpCompensation"
    };

    private static readonly string[] PipelinePrefixes =
    [
        "region.", "roi.", "defect.", "image.blur.", "image.threshold.", "text.", "match.", "value.",
        "logic.", "collection.", "feature.", "measure.", "tolerance.", "geometry.", "calibration.", "coordinate."
    ];

    public static bool IsPipeline(string type) =>
        PipelineTypes.Contains(type) || PipelinePrefixes.Any(prefix => type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    public static NodeCatalogItem Apply(NodeCatalogItem item)
    {
        if (item.Capabilities?.ExecutionMode is { } declared && declared != VisionExecutionMode.Auto)
            return item;

        var mode = string.Equals(item.PluginId, "builtin", StringComparison.OrdinalIgnoreCase) && IsPipeline(item.Type)
            ? VisionExecutionMode.Pipeline
            : VisionExecutionMode.WorkflowCore;
        var capabilities = item.Capabilities ?? new VisionToolCapabilities();
        return item with { Capabilities = capabilities with { ExecutionMode = mode } };
    }
}
