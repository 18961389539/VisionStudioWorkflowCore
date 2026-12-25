using VisionStudio.Abstractions;

namespace VisionStudio.Engine;

/// <summary>
/// 节点成熟度声明（2026-10-29 审计落地）。
///
/// 为什么集中在一处而不是写进 34 个目录文件：
/// 成熟度是"当前验证状态"的审计结论，不是节点自身的算法语义——它会随补测试/补文档升降级，
/// 每次变动都应该是可 review 的一次改表，而不是散落在各目录文件里的一行属性。
/// 目录条目仍然是节点能力的唯一真相源，本表只做覆盖（Stable 不写进目录，也不进 JSON）。
///
/// 定级依据只有两类可核对的证据，不接受主观判断：
/// 1. 文档里写明的适用边界（docs/*.md 的"已知限制"章节、目录长描述里的 single-target 之类）；
/// 2. 行为测试是否真的跑了算法——只有"缺模型/参数校验"这类错误路径测试的，不能算验证过。
///
/// 防漂移守卫见 NodeMaturityTests：表里的 type 必须存在于目录（改名后不会静默失效）、
/// 每条必须给理由、分级集合是棘轮（升降级必须改测试里的期望表）。
///
/// 分级口径见 <see cref="NodeMaturity"/>：Stable = 有行为基线且文档无保留；
/// Preview = 有行为基线但文档写明适用范围。Experimental = 部署场景缺少所需的行为基线。
///
/// 2026-10-29 更正：首轮审计用"测试源码里是否出现节点类型字符串"统计覆盖，
/// 把大量用执行器类名构造的用例误判为"零测试"（match.feature / contour.fromMask /
/// jlvision.* / measure.fitRectangle / calibration.detectBoard 实际都有数值断言）。
/// 本表已按"执行器是否被实例化 + 断言是否为数值/几何"重核，误判条目全部回到 Stable。
/// </summary>
public static class NodeMaturityCatalog
{
    /// <summary>一条成熟度声明：级别 + 为什么 + 可选的数据驱动基线与推荐范围元数据。</summary>
    public sealed record Declaration(
        NodeMaturity Maturity,
        string Reason,
        NodeMaturityMetadata? Metadata = null);

    /// <summary>非 Stable 节点的声明表（包含 Experimental、Preview 与 ProductionRecommended）；未列出的节点一律 Stable。</summary>
    public static IReadOnlyDictionary<string, Declaration> Declarations { get; } =
        new Dictionary<string, Declaration>(StringComparer.OrdinalIgnoreCase)
        {
            // ---------------------------------------------------------- ProductionRecommended
            // 判据：具备标准数据集（正常/边界/误检样本）、跨平台行为基线、性能与内存预算且无未关闭风险。

            ["measure.caliper"] = new(NodeMaturity.ProductionRecommended,
                "卡尺边缘定位已通过 caliper/v1 标准化数据集全量验收（位置误差 <= 0.35px，重复性 <= 0.05px，零漏检/零误检）。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线一维亚像素边缘与间距测量（金属/PCB/塑胶高对比边界）；不适用于无清晰梯度的透明反光表面。",
                    DatasetId: "caliper/v1",
                    ParameterRanges: [new("contrastThreshold", "5..80", "低对比场景建议 10..25"), new("sigma", "0.8..3.0", "噪声较大时适当增大"), new("polarity", "any|positive|negative")],
                    AccuracyMetric: "positionError <= 0.35px, missRate = 0, falseDetectionRate = 0",
                    StabilityMetric: "repeatability <= 0.05px",
                    MaxRuntimeMs: 15,
                    MaxMemoryDeltaMb: 8,
                    DiagnosticHint: "若未检出边缘，检查 ROI 方向是否垂直于边缘、contrastThreshold 是否过高或 sigma 过小导致噪声干扰。",
                    VersionChangelog: ["v1.0: 初始亚像素高斯一阶导边缘定位", "v1.1: 接入 caliper/v1 数据集固定基准与重复性回归"])),

            ["measure.caliperWidth"] = new(NodeMaturity.ProductionRecommended,
                "双边卡尺宽度测量已通过 caliper/v1 数据集验证，适合产线关键尺寸在线测量。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线槽宽、线宽、引脚间距等成对平行边缘测量；要求左右边缘均落在同一 ROI 扫描带内。",
                    DatasetId: "caliper/v1",
                    ParameterRanges: [new("contrastThreshold", "5..80"), new("sigma", "0.8..3.0")],
                    AccuracyMetric: "positionError <= 0.35px, missRate = 0, falseDetectionRate = 0",
                    StabilityMetric: "repeatability <= 0.05px",
                    MaxRuntimeMs: 18,
                    MaxMemoryDeltaMb: 8,
                    DiagnosticHint: "若宽度波动偏大，核查边缘极性配对（polarity）及 ROI 投影长度（projectionLength）。",
                    VersionChangelog: ["v1.0: 初始双边卡尺", "v1.1: 接入 caliper/v1 宽度精度与重复性回归"])),

            ["feature.circle"] = new(NodeMaturity.ProductionRecommended,
                "圆拟合已在 fitting/v1 数据集验证几何误差与离群点鲁棒性。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线孔径、圆盘、定位销圆心与半径精密拟合；建议配合 ROI 过滤背景杂点。",
                    DatasetId: "fitting/v1",
                    ParameterRanges: [new("ransacIterations", "50..1000"), new("inlierThreshold", "0.5..5.0")],
                    AccuracyMetric: "geometryError <= 0.5px, fitFailureRate = 0",
                    StabilityMetric: "outlierRatio <= 0.15",
                    MaxRuntimeMs: 25,
                    MaxMemoryDeltaMb: 12,
                    DiagnosticHint: "拟合失败或半径偏差大时，检查输入轮廓是否包含非圆弧段或适当收紧 inlierThreshold。",
                    VersionChangelog: ["v1.0: 最小二乘/RANSAC 圆拟合", "v1.1: 接入 fitting/v1 几何回归基线"])),

            ["feature.line"] = new(NodeMaturity.ProductionRecommended,
                "直线拟合已在 fitting/v1 数据集验证角度与截距精度，满足产线基准边提取。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线直边定位、基准线建立与角度测量；支持抗离群点稳健拟合。",
                    DatasetId: "fitting/v1",
                    ParameterRanges: [new("inlierThreshold", "0.5..5.0")],
                    AccuracyMetric: "geometryError <= 0.5px, fitFailureRate = 0",
                    StabilityMetric: "outlierRatio <= 0.15",
                    MaxRuntimeMs: 20,
                    MaxMemoryDeltaMb: 10,
                    DiagnosticHint: "直线角度异常时，排查输入点集是否跨角点或存在多条平行干扰边。",
                    VersionChangelog: ["v1.0: 稳健直线拟合", "v1.1: 接入 fitting/v1 回归基线"])),

            ["match.shape"] = new(NodeMaturity.ProductionRecommended,
                "形状模板匹配已通过产线主路径验证，支持旋转、缩放及遮挡鲁棒定位。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线工件精定位、引导抓取与多目标匹配；适合边缘轮廓清晰的目标。",
                    DatasetId: "fitting/v1",
                    ParameterRanges: [new("minScore", "0.4..0.95", "常规产线建议 0.65..0.8"), new("angleRange", "-180..180")],
                    AccuracyMetric: "positionError <= 0.5px",
                    StabilityMetric: "repeatability <= 0.1px",
                    MaxRuntimeMs: 45,
                    MaxMemoryDeltaMb: 24,
                    DiagnosticHint: "匹配分数偏低时，检查模板对比度、金字塔层级及光照变化下的边缘极性。",
                    VersionChangelog: ["v1.0: 多尺度金字塔形状匹配", "v1.1: 增加多目标与遮挡鲁棒性校验"])),

            ["measure.blobs"] = new(NodeMaturity.ProductionRecommended,
                "连通域分析为产线 P0 核心算子，具备完备的面积、周长、圆度等几何度量与行为基线。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线异物、颗粒、孔洞与区域面积/数量筛选；需配合二值化或区域分割使用。",
                    DatasetId: "defect/v1",
                    ParameterRanges: [new("minArea", "1..1000000"), new("maxArea", "1..10000000")],
                    AccuracyMetric: "precision >= 0.95, recall >= 0.95",
                    StabilityMetric: "deterministic = true",
                    MaxRuntimeMs: 20,
                    MaxMemoryDeltaMb: 16,
                    DiagnosticHint: "结果数量过多或遗漏时，优先检查上游阈值分割掩码的连通性与 minArea/maxArea 过滤范围。",
                    VersionChangelog: ["v1.0: 连通域几何统计", "v1.1: 统一像素预算与溢出保护"])),

            ["image.threshold"] = new(NodeMaturity.ProductionRecommended,
                "图像二值化为产线 P0 基础算子，覆盖固定/Otsu/自适应阈值且具备确定性行为基线。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线前景/背景分离预处理；光照不均场景建议选用自适应阈值模式。",
                    DatasetId: "defect/v1",
                    ParameterRanges: [new("threshold", "0..255"), new("blockSize", "3..101 (odd)")],
                    AccuracyMetric: "deterministic pixel-exact",
                    StabilityMetric: "deterministic = true",
                    MaxRuntimeMs: 8,
                    MaxMemoryDeltaMb: 8,
                    DiagnosticHint: "分割过曝或欠分割时，确认输入图像位深（8-bit/16-bit）与极性方向。",
                    VersionChangelog: ["v1.0: 多模式二值化", "v1.1: 统一 8-bit/16-bit 边界契约"])),

            ["image.filter"] = new(NodeMaturity.ProductionRecommended,
                "图像滤波为产线 P0 基础算子，支持高斯、中值与双边滤波，具备完整跨平台数值基线。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线图像降噪与边缘平滑预处理；脉冲噪声优先中值滤波，保边降噪优先双边滤波。",
                    DatasetId: "defect/v1",
                    ParameterRanges: [new("kernelSize", "3..31 (odd)")],
                    AccuracyMetric: "deterministic pixel-exact",
                    StabilityMetric: "deterministic = true",
                    MaxRuntimeMs: 15,
                    MaxMemoryDeltaMb: 12,
                    DiagnosticHint: "若边缘模糊过度导致下游卡尺漏检，请减小 kernelSize 或改用双边滤波。",
                    VersionChangelog: ["v1.0: 标准图像滤波算子"])),

            ["image.morphology"] = new(NodeMaturity.ProductionRecommended,
                "形态学处理为产线 P0 基础算子，支持腐蚀/膨胀/开/闭/顶帽/黑帽运算及确定性验证。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线掩码去噪、孔洞修补与缺陷增强（顶帽/黑帽）；核尺寸应小于目标最小特征。",
                    DatasetId: "defect/v1",
                    ParameterRanges: [new("kernelSize", "3..51 (odd)"), new("iterations", "1..20")],
                    AccuracyMetric: "deterministic pixel-exact",
                    StabilityMetric: "deterministic = true",
                    MaxRuntimeMs: 15,
                    MaxMemoryDeltaMb: 12,
                    DiagnosticHint: "小缺陷被误消除时，检查开运算 kernelSize 是否大于缺陷最小宽度。",
                    VersionChangelog: ["v1.0: 标准形态学运算"])),

            ["calibration.detectBoard"] = new(NodeMaturity.ProductionRecommended,
                "标定板角点/圆点检测已通过 calibration/v1 数据集验证重投影误差与尺度误差基线。",
                new NodeMaturityMetadata(
                    RecommendedScope: "产线九点标定、棋盘格/圆点阵畸变校正前序角点提取；要求标定板完整入镜且无严重运动模糊。",
                    DatasetId: "calibration/v1",
                    ParameterRanges: [new("rows", "3..30"), new("cols", "3..30"), new("squareSizeMm", "0.1..500")],
                    AccuracyMetric: "reprojectionError <= 0.35px, scaleErrorRatio <= 0.01",
                    StabilityMetric: "holdoutError <= 0.4px",
                    MaxRuntimeMs: 60,
                    MaxMemoryDeltaMb: 20,
                    DiagnosticHint: "角点检测失败时，核对棋盘格内角点行列数（rows/cols）与实际标定板是否一致，并检查反光过曝区域。",
                    VersionChangelog: ["v1.0: 棋盘格与圆点标定板检测", "v1.1: 接入 calibration/v1 跨平台重投影回归"])),

            ["feature.centerline"] = new(NodeMaturity.Experimental, "需要用现场样本验证原生及跨平台算法的精度和参数范围。"),
            ["contour.merge"] = new(NodeMaturity.Experimental, "需要用现场样本验证原生及跨平台算法的精度和参数范围。"),
            ["image.inpaint"] = new(NodeMaturity.Experimental, "需要用现场样本验证原生及跨平台算法的精度和参数范围。"),
            ["defect.localTexture"] = new(NodeMaturity.Experimental, "需要用现场样本验证原生及跨平台算法的精度和参数范围。"),
            ["measure.textureEntropy"] = new(NodeMaturity.Experimental, "需要用现场样本验证原生及跨平台算法的精度和参数范围。"),
            ["region.markerSplit"] = new(NodeMaturity.Experimental, "需要用现场样本验证原生及跨平台算法的精度和参数范围。"),
            ["defect.unevenLight"] = new(NodeMaturity.Experimental, "需要用现场样本验证原生及跨平台算法的精度和参数范围。"),
            ["measure.fuzzyCaliper"] = new(NodeMaturity.Experimental, "跨平台实现的现场精度和 Windows 原生路径待验证。"),
            ["measure.fuzzyEdge"] = new(NodeMaturity.Experimental, "跨平台实现的现场精度和 Windows 原生路径待验证。"),
            ["measure.grayProjection"] = new(NodeMaturity.Experimental, "跨平台实现的现场精度和 Windows 原生路径待验证。"),
            ["calibration.gridRectification"] = new(NodeMaturity.Experimental, "跨平台实现的现场精度和 Windows 原生路径待验证。"),
            ["match.modelQuality"] = new(NodeMaturity.Experimental, "跨平台实现的现场精度和 Windows 原生路径待验证。"),
            ["match.contourDistance"] = new(NodeMaturity.Experimental, "跨平台实现的现场精度和 Windows 原生路径待验证。"),
            ["defect.glueBead"] = new(NodeMaturity.Experimental, "跨平台实现的现场精度和 Windows 原生路径待验证。"),
            ["defect.scratch"] = new(NodeMaturity.Experimental, "跨平台实现的现场精度和 Windows 原生路径待验证。"),
            // ---------------------------------------------------------- Experimental
            // 合成 ONNX 夹具覆盖节点级后处理。真实训练模型包的兼容性和现场精度仍待验证。

            ["inference.instanceSegmentation"] = new(NodeMaturity.Experimental,
                "合成 ONNX 已串联验证 NMS、原型掩码合成和坐标回映射。真实训练模型包的兼容性和精度仍待验证。"),

            ["inference.obb"] = new(NodeMaturity.Experimental,
                "合成 ONNX 已串联验证旋转角度回映射和分类去重。真实训练模型包的兼容性和精度仍待验证。"),

            ["inference.pose"] = new(NodeMaturity.Experimental,
                "合成 ONNX 已串联验证关键点配对和可见骨架。真实训练模型包的兼容性和精度仍待验证。"),

            // ---------------------------------------------------------- Preview
            // 判据：有行为基线，但文档（docs/*.md 或目录长描述）写明了适用范围/近似口径。

            ["contour.fromMask"] = new(NodeMaturity.Preview,
                "支持 8 位掩码和浮点概率图。maxContours/maxPoints/maxTotalPoints 可配，overflowPolicy 支持原子失败/按面积截断/点数抽稀；抽稀与截断显式计数，不静默丢数据。"),

            ["device.serialPort"] = new(NodeMaturity.Preview,
                "CI 无真实串口硬件：已用可注入传输与内存环回验证帧/波特率/流控参数传播，真实串口电气特性与抖动仍需现场验证。"),

            ["device.tcpRequest"] = new(NodeMaturity.Preview,
                "已支持连接池/自动重连/连接阶段重试与 TLS；真实设备长连接行为与证书链部署仍需现场验证，发送后仍不自动重试。"),

            ["device.udpMessage"] = new(NodeMaturity.Preview,
                "已支持显式按序号重传与忽略应答统计；不做应用层分片重组，重传去重依赖对端按序号幂等，可靠传输需现场验证。"),

            ["image.load"] = new(NodeMaturity.Preview,
                "支持回放清单、TIFF 页选择、视频帧序列（sequence 选帧）与基础 DNG（未压缩/PackBits TIFF-CFA 双线性去马赛克）。厂商私有裸流、压缩/平铺 DNG 不支持（docs/image-load-node.md）。"),

            ["match.feature"] = new(NodeMaturity.Preview,
                "maxTargets>1 提供多假设 RANSAC 多目标（逐目标剔除内点），主输出仍取最佳目标；密集重复纹理/几十实例仍应改用 match.shape。"),

            ["measure.metrologyModel"] = new(NodeMaturity.Preview,
                "平面投影口径：输出诊断显式声明 2D 投影假设（cmmEquivalent=false），圆柱度/平面度/全跳动按二维截面计算；require3D=true 直接拒绝，三坐标三维计量仍需接入点云/3D 标定链路，本节点不替代 CMM 报告。"),

            ["measure.gear"] = new(NodeMaturity.Preview,
                "纯算量节点（无图像输入）：支持直齿与 ISO 21771 外啮合斜齿（螺旋角 0..45°），变位系数限 ±2；仍不提取图像齿廓、不支持内齿轮，跨棒距为理论计算值。"),

            ["measure.profileFilter"] = new(NodeMaturity.Preview,
                "ISO 16610-21 高斯滤波保留名义直线默认；可拟合扣除直线/圆弧/三次样条名义基准，但圆弧按局部单值分支近似、闭合轮廓尚不支持。"),

            ["measure.roughness"] = new(NodeMaturity.Preview,
                "影像法 Ra/Rq/Rz 仍只作趋势，不替代触针；已增加输入直线度前置校验/告警，直线度残差超限可拒绝，但无法修正已混入的形状误差。"),

            ["measure.thread"] = new(NodeMaturity.Preview,
                "轮廓法（silhouette）看不到中径牙根：中径按实测牙型角/齿距做基本牙型几何推算并标出误差界，条件不满足时回退算术平均；仍不是认证中径测量，certifiedUseAllowed 恒为 false（docs/measurement-gap-nodes.md）。"),

            ["output.database"] = new(NodeMaturity.Preview,
                "已支持批量事务写入（Sqlite 单事务整批提交/回滚），仍只追加、无查询/更新/删除。"),

            ["recognition.barcodeQuality"] = new(NodeMaturity.Preview,
                "SC/MOD/AN 为近似测量，GN 由扫描线拟合估计，FPD 按 QR/DataMatrix 固定图形核对（generic 不适用）；逐参数等级 + gradeReportJson，但缺 UEC 与校准反射率，仍是指示性等级而非认证合规报告（docs/barcode-quality-node.md）。"),

            ["region.fromMask"] = new(NodeMaturity.Preview,
                "支持 8 位掩码和浮点概率图。minArea 滤噪，maxComponents/maxRuns 可在 VisionRegion 硬上限内收紧，overflowPolicy 支持原子失败/按面积保留，丢弃显式计数。"),

            ["script.csharp"] = new(NodeMaturity.Preview,
                "trusted-code 运行时：宿主可配置进程内或 WorkerProcess，生产配置默认 WorkerProcess；两者均不是 OS 沙箱，语法树 denylist 不会阻止所有 BCL/OpenCV API。发布含脚本的流程必须显式确认，导入的第三方流程按代码审批。"),

            ["tolerance.stackup"] = new(NodeMaturity.Preview,
                "支持相关环（相关系数矩阵校验半正定）与确定性蒙特卡洛分位区间；RSS/MC 仍假设各环完整公差带为 ±3σ（六西格玛），仅适用于一维尺寸链（docs/measurement-gap-nodes.md）。"),

            ["value.counter"] = new(NodeMaturity.Preview,
                "新增写前日志 durability=wal 把掉电丢计数窗口缩到单次事件；WAL 依赖宿主磁盘刷盘与启动重放，周期快照仍为单文件写入。")
        };

    /// <summary>按类型取声明；未声明即 Stable。</summary>
    public static Declaration? Find(string type)
        => Declarations.TryGetValue(type, out var declaration) ? declaration : null;

    /// <summary>把声明覆盖到目录条目上（Stable 保持默认值，不写入 JSON）。</summary>
    public static NodeCatalogItem Apply(NodeCatalogItem item)
    {
        if (Find(item.Type) is not { } declaration)
            return item;

        var metadata = declaration.Metadata ?? new NodeMaturityMetadata(RecommendedScope: declaration.Reason);
        return item with
        {
            Maturity = declaration.Maturity,
            MaturityMetadata = metadata
        };
    }
}
