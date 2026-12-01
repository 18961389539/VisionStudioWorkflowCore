# 02 坐标变换、特征检测、定位匹配、识别与几何计算节点改进建议

覆盖 48 个节点。优先级：P0 正确性/安全/数据损坏，P1 可靠性/性能/可诊断性，P2 体验/维护。路径相对于仓库根目录。
> **P1 收口状态（2026-11-30 复核）**：
> P1 40 条 → ✅ 已复核 39 · 🟡 未闭环 1。
> 逐条状态与证据见 [07-p1-status-matrix.md](07-p1-status-matrix.md)。
> **P2 收口状态（2026-11-30）**：P2 2 条 → ✅ 已闭环 2；证据见 [08-p2-status-matrix.md](08-p2-status-matrix.md)。














## 坐标变换

### `coordinate.transformAffine` — 仿射变换
- **P1｜建议**：增加条件数诊断和尺度感知门限；修正目录“平移沿源坐标轴”的描述，实现实际把平移放在目标坐标系。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Geometry.cs:157,177`；`backend/src/VisionStudio.Engine/Catalogs/Geometry/MeasurementGapCatalog.cs:477`；`backend/src/VisionStudio.Abstractions/CoordinateValidation.cs:84`。
- **验收**：手算旋转、非均匀缩放和剪切；不同尺度及 px→mm 平移的矩阵和单位断言与目录一致。

### `coordinate.transformCompose` — 变换合成
- **P1｜建议**：修正 innerOuter 模式摘要仍写 `a.TargetFrame` 的问题，并记录两个输入矩阵、实际中间帧和条件数。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:89-104`。
- **验收**：覆盖两种顺序，核对 viaFrame、输出端点和往返误差；单位不匹配时同时列出 A/B 端点。

### `coordinate.transformConstant` — 常量刚体变换
- **P1｜建议**：为平移和原始角度增加有限幅值上限，而不只检查 double.IsFinite。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:12-21`。
- **验收**：超大有限平移、NaN、无穷角和越界单位在构造矩阵前拒绝；正常角度归一化不变。

### `coordinate.distance` — 坐标点距离
- **P1｜建议**：将 coincident 的固定 `1e-12` 改为带单位语义的可配置容差，或严格按距离为零判定。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CoordinateNodes.cs:371,384`；`backend/tests/VisionStudio.Engine.Tests/Vision/GeometryNumericStabilityTests.cs:28`。
- **验收**：覆盖 `1e-200/1e-13/0` 和不同单位；距离与 coincident 不再矛盾。

### `coordinate.point` — 坐标点
- **P1｜建议**：将 frameValidation 从诊断提升为可选输出，并明确未接帧树时允许 unverified 点的发布策略。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CoordinateNodes.cs:337-343,416-430`。
- **验收**：固定端口覆盖常量、未知帧拒绝、无树未验证、有树已验证四种状态。

### `coordinate.point3D` — 三维坐标点
- **P1｜建议**：增加与二维点一致的可选帧树输入和 frameValidation 输出，区分名称合法与已注册。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/SpatialCoordinateNodes.cs:15-31`；`backend/src/VisionStudio.Engine/NodeCatalog.Coordinate.cs:64`。
- **验收**：无树/有树行为与二维点一致；XY 投影为零时 azimuthDefined=false；原点和大坐标有回归测试。

### `coordinate.pose` — 坐标位姿
- **P1｜建议**：补独立端口覆盖、角度周期边界和帧验证状态测试，尤其 thetaDeg 优先但 X/Y 仍可来自参数的情况。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:239-241`；`backend/src/VisionStudio.Engine/Nodes/CoordinateNodes.cs:398`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchGCoordinateGeometryTests.cs:16`。
- **验收**：180/-180/360/370°、仅 theta、仅 X、未知帧和超大平移；输出始终在 `(-180,180]`。

### `coordinate.frameTree` — 坐标系树
- **P0｜建议**：构建时检测反向边冲突；当前允许 A→B 与不互逆的 B→A，解析结果会依赖路径选择。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:150-164`；`backend/src/VisionStudio.Abstractions/CoordinateFrames.cs:130-135`。
- **验收**：互逆边和相差 360° 的重复边接受；平移/旋转不一致的反向边给出边索引和冲突值。

### `coordinate.transformInverse` — 逆变换
- **P1｜建议**：在行列式/条件数门限外增加往返闭合残差，并报告输入和输出矩阵。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:34-46`；`backend/tests/VisionStudio.Engine.Tests/Calibration/CalibrationAndCoordinateTests.cs:42`。
- **验收**：刚体、非均匀缩放、剪切和投影均测试；近门限时输出可解释残差。

### `coordinate.poseToTransform` — 位姿转变换
- **P1｜建议**：增加帧树校验和位姿平移幅值限制，确保父子帧属于同一坐标系统。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:261-264`。
- **验收**：同名帧拒绝、未知父帧可识别、单位沿用不转换、超大平移拒绝。

### `coordinate.frameResolve` — 解析坐标变换
- **P1｜建议**：约束同帧单位一致性；当前恒等变换单位可能取第一条相关边，混合单位图会依赖输入顺序。
- **依据**：`backend/src/VisionStudio.Abstractions/CoordinateFrames.cs:120-124`；`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:215-226`。
- **验收**：同帧单位唯一；混合单位路径给冲突帧和边；等长路径仍按字典序稳定选择。

### `coordinate.transformPoint3D` — 变换三维点
- **P1｜建议**：补刚体校验残差、变换 ID 和来源图像诊断，提升机器人链路追溯能力。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/SpatialCoordinateNodes.cs:88-126`。
- **验收**：正交性、行列式、齐次行和帧/单位错误分别有稳定码；成功诊断包含矩阵指纹或变换 ID。

### `coordinate.transformCoordinatePoint` — 坐标系间点变换
- **P1｜建议**：将固定 `|det|<1e-12` 改为尺度感知阈值并增加条件数门限。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:278-283`；`backend/src/VisionStudio.Abstractions/CoordinateValidation.cs:84-91`。
- **验收**：不同数量级下测试相同相对条件数；帧/单位严格匹配，近退化明确拒绝。

### `coordinate.transformCoordinatePose` — 变换坐标位姿
- **P1｜建议**：增加输出坐标幅值和条件数检查，并给出局部雅可比两列，量化剪切/反射下的方向失真。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:326-332`。
- **验收**：刚体、剪切、非均匀缩放和反射；超大坐标或近退化雅可比拒绝，角度仍归一化。

### `coordinate.transformLine` — 变换直线
- **P1｜建议**：对投影变换检查线段内部是否穿过极点/无穷远；端点连线本身正确，但不能代表穿过极点的完整像集。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CoordinateNodes.cs:290-305`；`backend/src/VisionStudio.Abstractions/VisionData.cs:101-108`。
- **验收**：仿射端点变换正确；穿越极点的投影线段明确拒绝或输出分段/采样表示。

### `coordinate.transformPoint` — 图像点坐标变换
- **P1｜建议**：避免默认 unattributed 被当作完整溯源；增加 provenanceComplete，生产门控可要求 sourceImageId。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CoordinateNodes.cs:269-277`；`backend/src/VisionStudio.Engine/NodeCatalog.Coordinate.cs:14`。
- **验收**：无来源可调试但标记不完整；同像素不同相机结果不混淆。

### `coordinate.transformPose` — 变换位姿
- **P1｜建议**：增加手性/反射诊断；负行列式会改变朝向含义，但现有 transformType 无法识别。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CoordinateNodes.cs:317-324`；`backend/src/VisionStudio.Abstractions/CoordinateValidation.cs:103`。
- **验收**：正旋转、镜像、剪切分别测试；反射默认拒绝或标记 handednessChanged。

## 特征检测

### `feature.circle` — 多圆检测
- **P1｜建议**：补实际未输出的 diagnostics，区分无候选、拟合失败、Hough 回退和质量门限拒绝；报告原始/精修/合格数量。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:301-362`；`backend/src/VisionStudio.Engine/NodeCatalog.ImageProcessing.cs:325`。
- **验收**：空白、弱边缘、拟合和回退均有 reasonCode；回退候选不被误报为高质量圆。

### `feature.corner` — 角点检测
- **P1｜建议**：响应值相同时用 X/Y 次级键保证 maxCorners 截断确定性；FAST 距离抑制可改空间网格。
- **依据**：`backend/src/VisionStudio.Algorithms/FeatureDetectionAlgorithms.cs:66-71`；`backend/src/VisionStudio.Engine/Nodes/FeatureDetectorNodes.cs:100-115`。
- **验收**：同响应候选打乱顺序后前 N 个一致；大图抑制耗时可控。

### `feature.edge` — 边缘检测/Canny
- **P1｜建议**：统一非空、位深和像素预算；输出二值图保留源坐标帧，区分 chains 截断数与 chainCount。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:51-111`；`backend/src/VisionStudio.Engine/Nodes/FeatureDetectorNodes.cs:14`。
- **验收**：16 位/浮点、空图和超预算有统一错误；超过 100 条链时 truncated=true。

### `feature.ellipse` — 椭圆检测
- **P1｜建议**：修正目录纵横比范围：实现为 `0<ratio≤1`，目录却允许 100；排序补中心坐标和倾角次级键。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureDetectorNodes.cs:179-181`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/FeatureDetectorCatalog.cs:91`；`backend/src/VisionStudio.Algorithms/FeatureDetectionAlgorithms.cs:148`。
- **验收**：目录与运行时一致；圆、扁平椭圆和反向轴比行为明确；同支撑点顺序稳定。

### `feature.gaborBank` — Gabor 纹理能量
- **P1｜建议**：修正 energyMode=sum 时方向图仍输出但恒为零；独立计算方向图或标记不适用。
- **依据**：`backend/src/VisionStudio.Algorithms/FeatureDetectionAlgorithms.cs:195,243-246`；`backend/src/VisionStudio.Engine/Nodes/FeatureDetectorNodes.cs:547,589`。
- **验收**：sum/max 方向图语义明确；max 现有方向编码回归通过，sum 不再输出伪零图。

### `feature.line` — 直线检测
- **P1｜建议**：长度/RMS 相同时补稳定排序键，并增加 ROI 触边诊断，避免边缘被裁后仍报正常。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:150-204`。
- **验收**：同几何不同输入顺序一致；贴近 ROI 边界时给触边标记和扩大 ROI 提示。

### `feature.ridge` — 脊线/中心线
- **P1｜建议**：对原生脊线和桥接等距候选稳定排序；分别报告桥接前后数量和宽度缺失点。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureDetectorNodes.cs:329-450`。
- **验收**：交换同长度脊线后索引稳定；交叉、平行和等距多候选结果可重复。

### `feature.edgeSubpixel` — 亚像素边缘
- **P1｜建议**：将诊断合并为单个 JSON，并统一输出 filterBackend、effectiveSigma 和短剖面统计。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:444-450,537-563` 已有多段诊断构造。
- **验收**：长短剖面混合时诊断可一次反序列化；fallbackUsed、后端和有效 sigma 与实际一致。

### `feature.superpixel` — 超像素分割
- **P1｜建议**：补通道数和像素总量预算，并将取消检查延伸到分割后的扫描阶段。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureGapNodes.cs:28-42`；`backend/src/VisionStudio.Algorithms/SuperpixelAlgorithms.cs:10`。
- **验收**：1/3/4 通道正常，2 通道和浮点明确拒绝；超大图在原生分配前失败。

## 定位匹配

### `contour.matchXld` — 轮廓形状匹配
- **P1｜建议**：关闭旋转时规范化轮廓起点或单独做相位对齐；当前半径签名依赖首点，同轮廓移动首点会掉分。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureGapNodes.cs:193-205,329`。
- **验收**：同一多边形移动首点后分数不变；旋转/缩放正例保持，镜像语义明确。

### `match.feature` — 特征点匹配
- **P1｜建议**：重新评估 Deterministic=true；RANSAC 未见显式随机种子或跨进程验证，应播种或标记非确定。
- **依据**：`backend/src/VisionStudio.Algorithms/FeatureMatchingAlgorithms.cs:166-170`；`backend/src/VisionStudio.Engine/Catalogs/ImageProcessing/OpenCvExtraCatalog.cs:232`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Matching/FeatureMatchNodeTests.cs:78`。
- **验收**：同进程、并发和跨进程比较位姿与内点；不能保证时目录不得声明确定。

### `match.homography` — 单应配准
- **P1｜建议**：分别报告内点与全部点重投影统计；corners 输出完整源包围盒四角而非首末两点。
- **依据**：`backend/src/VisionStudio.Algorithms/MatchingGeometryAlgorithms.cs:44-68`；`backend/src/VisionStudio.Engine/Nodes/MatchingGeometryNodes.cs:105,143`。
- **验收**：大外点不污染内点 RMS/max；四角与投影矩阵逐点一致。

### `match.pose3d` — PnP 位姿
- **P0｜建议**：在位姿发布前增加相机前方/正深度和镜像解校验。现有重投影 RMS 门禁保留，不应误报为“无重投影校验”。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MatchingGeometryNodes.cs:345-415`；`backend/src/VisionStudio.Algorithms/MatchingGeometryAlgorithms.cs:104,137`。
- **验收**：平面双解、背面标记、共线近退化、单位错配和遮挡外点；负深度或错误方向不发布。

### `image.register` — 图像配准
- **P1｜建议**：亚像素修正要求中心邻域为局部最大值，并在修正后重算 NCC；当前中心分数大于零即可接受偏移。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:128-147`；`backend/src/VisionStudio.Algorithms/RegistrationRefinement.cs:31-37`。
- **验收**：非局部峰值和边界窗口；修正后低于 minScore 拒绝，诊断给前后分数与偏移。

### `match.shape` — 形状匹配
- **P1｜建议**：尺度容差执行有限值和范围校验而非仅 Clamp；NaN 不应进入比较，托管引擎不支持各向异性时直接失败。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ShapeMatchNodes.cs:97-110,165-167`。
- **验收**：负值、超 50%、NaN/Inf 有稳定错误；native/managedChamfer 能力差异运行前可判定。

### `match.template` — NCC 模板匹配
- **P1｜建议**：为 scoreThenAbsAngle/scoreThenScale 补 X/Y/候选索引次级键，避免同分目标 NMS 和截断顺序不稳定。
- **依据**：`backend/src/VisionStudio.Algorithms/JLVisionMatching.cs:189-195`；`backend/src/VisionStudio.Engine/Nodes/MatchingNodes.cs:65`。
- **验收**：同分不同角度/尺度候选顺序固定；NMS 和截断数量可重复。

## 识别

### `recognition.aruco` — ArUco 标记识别
- **P0｜建议**：每个标记位姿发布前增加四角正深度、刚体矩阵和重投影误差校验。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ArucoMarkerNode.cs:133-146,301-316` 仅检查数组长度和有限性。
- **验收**：正常标记恢复已知位姿；背面、近平共线、负深度和发散不发布并给逐标记原因。

### `recognition.barcode` — 条码/二维码解码
- **P1｜建议**：解码器无几何点时不要仅按内容合并不同物理符号；输出 unlocatedCount/locationAmbiguous，并稳定空间排序。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RecognitionNodes.cs:191-216`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch3RecognitionNodeTests.cs:66`。
- **验收**：有位置时同内容不同位置分别计数；无位置时明确不可定位。

### `recognition.barcodeQuality` — 条码质量指标
- **P1｜建议**：非矩形 ROI 使用真实掩膜而非包围盒，或诊断 bboxOnly；1 行/列时轴向指标标记不适用。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/BarcodeQualityNode.cs:93-95,158-179`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/BarcodeQualityNodeTests.cs:104`。
- **验收**：圆形/多边形 ROI 排除外部背景；1×N/N×1 不产生无依据 AN。

### `color.classify` — 颜色聚类/分类
- **P1｜建议**：RGB 聚类排序使用 R/G/B 字典序和中心色破平局；当前只按通道和排序，等键顺序不稳定。
- **依据**：`backend/src/VisionStudio.Algorithms/ColorClassificationAlgorithms.cs:162-185,265`。
- **验收**：构造通道和相同的不同颜色，重复/并发后标签、中心色和统计一致。

### `recognition.ocr` — 文字识别/OCR
- **P1｜建议**：统一置信度过滤后的 text/words/chars 口径，并增加 found/reason；当前字符可能仍包含已过滤单词。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RecognitionNodes.cs:456-496`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/OcrEnginePoolTests.cs:11`。
- **验收**：低置信度过滤后字符和文本同步；全过滤 found=false。

### `text.validate` — 文本校验
- **P1｜建议**：统一字面量模式证据：matchedText 为实际比较片段，matchIndex/matchedLength 给真实位置和长度。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/TextValidationNodes.cs:143-169`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/ColorTextNodeTests.cs:226`。
- **验收**：重复子串、空串、Unicode、忽略大小写；切片可复现匹配证据。

## 几何计算

### `geometry.lineConstruct` — 构造直线
- **P1｜建议**：切线点容差和共线判断改为尺度相关阈值，输出前检查有限且非退化。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Geometry.cs:79-132`。
- **验收**：不同坐标尺度下圆上点、近切点和反向平行线行为一致；线长有限且大于零。

### `geometry.fitFromPoints` — 点集拟合
- **P0｜建议**：圆拟合先去中心化和尺度归一化再计算矩/条件数，避免大偏移平方和抵消及绝对 `1e-12` 退化阈值。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueListNodes.cs:374,408,461-512`。
- **验收**：同圆点平移到 1e9 或缩放到 1e-6 后圆心/半径不变；共线和短弧明确拒绝。

### `geometry.intersections` — 几何求交
- **P0｜建议**：零交点返回 found=false，不要先用默认 index=0 做越界判断。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedNodes.cs:562-579`；`backend/src/VisionStudio.Engine/Catalogs/JlVision/JlVisionAdvancedCatalog.cs:124`。
- **验收**：分离、相切、相交、重合、重叠均测试；零交点正常返回，非零越界才失败。

### `jlvision.geometry` — 几何运算
- **P1｜建议**：每个算子增加退化几何校验，原生返回后检查所有数值有限；零长线、负半径和 NaN 不得进入输出。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionGeometryNode.cs:52-117`；`backend/src/VisionStudio.Algorithms/JlGeometryOperations.cs:68-82`。
- **验收**：距离、角度、交点、椭圆覆盖退化输入；无几何点 found=false。

### `jlvision.homMat` — 齐次变换
- **P2｜已闭环**：删除重复 compose 字典项并增加静态构造/全算子枚举测试。集合初始化器的重复键是后者覆盖前者，不会抛异常，但会造成不可见覆盖和维护歧义。
- **依据**：`backend/src/VisionStudio.Algorithms/JlHomMatOperations.cs:91-97,137-144`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionOperatorSurfaceHomMatTests.cs:14`。
- **验收**：类型初始化不抛异常；compose 与 translate+rotateLocal 的右乘语义一致。

### `geometry.angle` — 直线夹角
- **P1｜建议**：增加平行/垂直容差并记录端点方向；当前 `1e-9` 精确判断对噪声直线几乎恒为 false。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:856-863`；`backend/tests/VisionStudio.Engine.Tests/Vision/GeometryNumericStabilityTests.cs:117`。
- **验收**：反转 embraced 端点时有向角变号、锐角不变；近平行/近垂直分类一致。

### `geometry.intersection` — 直线交点
- **P2｜已闭环**：将已有 tA/tB、端点到交点距离和线段 Membership 提升为可选端口，区分延伸交点、端点接触和线段内交点。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:786-800`；`backend/tests/VisionStudio.Engine.Tests/Vision/GeometryNumericStabilityTests.cs:75`。
- **验收**：新增端口与诊断一致；大坐标和角度容差回归通过。

### `jlvision.matrixOp` — 矩阵运算
- **P1｜建议**：为条件数估计增加维度和计算预算；允许 1000×1000 方阵却用 O(n³) 托管全逆，可能长时间阻塞。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionMatrixNode.cs:72-76`；`backend/src/VisionStudio.Algorithms/JlMatrixOperations.cs:143,203-223`。
- **验收**：超大矩阵计算前拒绝，或返回 conditioningAvailable=false/reason；小矩阵结果准确。

### `geometry.distance` — 点间距离
- **P0｜建议**：不要仅凭手填 sourceUnit/sourceFrame 将像素距离标记为毫米；要求带溯源的坐标点或显式标定转换证明。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:814-844`；`backend/src/VisionStudio.Engine/NodeCatalog.ImageProcessing.cs:450`。
- **验收**：手改单位不能释放物理尺寸；带真实转换证据的距离才可用于毫米公差。

## 本组覆盖

48/48，每个节点恰好一个条目。主要审查坐标契约、特征/匹配/识别/几何节点、对应算法、目录和后端测试；对 P0 结论做了单独源码复核。
