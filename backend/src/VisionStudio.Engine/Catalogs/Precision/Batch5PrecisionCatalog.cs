using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 第五批（2026-10-14 精密定位与测量）：轮廓（5A）→ 亚像素测量（5B）→ 形状定位与动态 ROI（5C）。
/// 命名实施前已核对无重复：既有 measure.caliper 为整数像素单点卡尺、measure.blobs 为
/// 外轮廓一步筛选、feature.circle 为霍夫整圆、match.template 为灰度模板匹配；
/// 本批分别为轮廓层级化、亚像素边缘/卡尺线/卡尺圆/椭圆拟合、签名式形状匹配与 ROI 刚体修正。
/// </summary>
public static partial class Batch5PrecisionCatalog
{
    /// <summary>
    /// match.shape 的宿主协议字段：训练请求（调优工作区临时注入、不落盘）与训练结果元数据（随节点保存）。
    ///
    /// 为什么声明在目录里：这些键的读取发生在 <c>Algorithms/JLVisionMatching*.cs</c>，不在 <c>Nodes/</c> 下，
    /// 而"执行器读取的键必须在目录中声明"的自动闸门（scripts/static-audit.py）按 Nodes/ 的类块扫描，
    /// 过去完全漏掉了它们——一个 16 MB 的隐藏参数没有任何契约约束。声明为 Internal 后：不进配置面板、
    /// 不写新节点默认值、但进入目录契约与生成快照。
    ///
    /// 模型以 base64 存在 <c>trainedModelData</c>（上限 16 MB），<c>trainedModelConfig</c> 是训练参数指纹；
    /// 指纹变化时执行器拒绝使用旧模型并要求重训。
    /// </summary>
    private static readonly ParameterDescriptor[] ShapeMatchHostProtocolParameters =
    [
        HostKey("trainingMode", "boolean", "Workspace request to run one training pass; the result goes to the run summary and is never stored as a workflow parameter."),
        HostKey("trainingPreviewOnly", "boolean", "Return only the training preview image, without producing model data."),
        HostKey("searchPreviewOnly", "boolean", "Return only the search scene image for tuning previews."),
        HostKey("trainingImageData", "text", "Base64 training image supplied by the workspace; takes precedence over the template port."),
        HostKey("trainingCombineModelData", "text", "Multi-view training: JSON array of already trained model blobs (base64)."),
        HostKey("trainingCombineSourceImages", "text", "Multi-view training: JSON array of source images (base64)."),
        HostKey("trainingReferenceModelData", "text", "Reference model blob (base64) used when combining multi-view training samples."),
        HostKey("trainingReferenceOriginImageX", "number", "Reference model origin X in the source image, in pixels."),
        HostKey("trainingReferenceOriginImageY", "number", "Reference model origin Y in the source image, in pixels."),
        HostKey("trainingOriginOverrideX", "number", "Forced origin X for this training pass; NaN follows trainingOriginMode."),
        HostKey("trainingOriginOverrideY", "number", "Forced origin Y for this training pass; NaN follows trainingOriginMode."),
        HostKey("trainedModelData", "text", "Trained shape model blob (base64, 16 MB limit) stored with the node together with trainedModelConfig."),
        HostKey("trainedModelHash", "text", "SHA-256 of the decoded trainedModelData bytes. When present, the executor rejects a model blob whose bytes no longer match the training-time hash."),
        HostKey("trainedModelConfig", "text", "Fingerprint of the training parameters; the executor refuses to reuse a model trained with different settings."),
        HostKey("trainedSourceImage", "text", "Base64 training source image used to echo the model contour in the dialog."),
        HostKey("trainedWidth", "number", "Training source image width in pixels."),
        HostKey("trainedHeight", "number", "Training source image height in pixels."),
        HostKey("trainedOriginX", "number", "Model origin X in image coordinates at training time."),
        HostKey("trainedOriginY", "number", "Model origin Y in image coordinates at training time."),
        HostKey("trainedOriginImageX", "number", "Model origin X inside the training source image (display only)."),
        HostKey("trainedOriginImageY", "number", "Model origin Y inside the training source image (display only)."),
        HostKey("trainedPoseOffsetX", "number", "Pose offset X recorded during multi-view training."),
        HostKey("trainedPoseOffsetY", "number", "Pose offset Y recorded during multi-view training."),
    ];

    private static ParameterDescriptor HostKey(string name, string type, string description)
        => new(name, name, type, Group: "Host Protocol", Internal: true, Description: description);

    public static IReadOnlyList<NodeCatalogItem> Items { get; } =
    [
        .. PartA(),
        .. PartB(),
        .. PartC()
    ];
}
