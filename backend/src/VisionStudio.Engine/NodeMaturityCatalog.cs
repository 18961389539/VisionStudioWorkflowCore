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
    /// <summary>一条成熟度声明：级别 + 为什么（写给下一个维护者看，不进 API）。</summary>
    public sealed record Declaration(NodeMaturity Maturity, string Reason);

    /// <summary>非 Stable 节点的声明表；未列出的节点一律 Stable。</summary>
    public static IReadOnlyDictionary<string, Declaration> Declarations { get; } =
        new Dictionary<string, Declaration>(StringComparer.OrdinalIgnoreCase)
        {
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
        => Find(item.Type) is { } declaration ? item with { Maturity = declaration.Maturity } : item;
}
