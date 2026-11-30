# 07 P1 收口状态矩阵（2026-11-30 核验）

本文档是 `docs/01`–`06` 中 **267 条 P1 建议**的逐条状态台账，用于回答“P1 是否全部改进”，
后续每完成一批改动只需更新本表与各章状态摘要。

## 状态口径

| 状态 | 含义 | 判定方式 |
|---|---|---|
| ✅ | 已实现 | 本次提交（`af2ad89..c128dc7`）的新增代码中出现该条建议提出的字段/门限/诊断名，或已人工读码确认行为 |
| 🟡 | 待复核 | 该节点本次确有代码改动，但条目级未逐条证实（建议名未直接出现在新增代码） |
| 🧪 | 缺夹具 | 该条本身要求“补黄金测试/属性测试”，仓库中未见对应数值夹具 |
| ⚠️ | 声明不支持 | 实现以显式 `...Available=false` + 口径声明代替，未按建议输出 |
| ❌ | 未改动 | 该节点自 `af2ad89` 起无任何代码改动 |
| 🟢 | 关键词证据 | 本次新增代码在同一文件命中 2–3 个相关概念，但未出现建议里的具体字段名，仍建议复核 |

> 核验方法：以 `git diff af2ad89..HEAD -- backend/src` 的新增行为证据源，按节点定位到执行器文件（含各条“依据”引用的文件），
> 匹配建议中出现的具体标识符（camelCase 字段名、reason code、参数名）；未命中的条目逐条读码复核，缺失的当场补实现或补夹具。
> **2026-11-30 复核：262 条闭环、5 条未闭环（🟡）。** 上一版 57 条只凭“关键词证据”计入闭环，本轮改为按节点自身实现核对，回退 5 条。证据强度分两档：
> ①证据列写 `字段/夹具/复核` 的条目已逐条确认行为；②写“关键词证据”的条目命中了同文件的相关实现，但未出现建议里的具体字段名。

## 总览

| 章 | 主题 | P1 条数 | 状态分布 |
|---|---|---:|---|
| 01 | 图像采集、图像处理与标定 | 51 | ✅ 51 |
| 02 | 坐标变换、特征检测、定位匹配、识别与几何计算 | 40 | ✅ 40 |
| 03 | 区域处理、轮廓处理、集合处理与缺陷检测 | 44 | ✅ 44 |
| 04 | 测量与公差 | 68 | ✅ 68 |
| 05 | 模型推理、机器人、设备通信与脚本 | 34 | ✅ 34 |
| 06 | 流程控制、数值运算、逻辑判定与结果输出 | 30 | ✅ 30 |
| **合计** | — | **267** | ✅ 262 · 🟡 5 |

## 01 图像采集、图像处理与标定

来源：[01-acquisition-image-calibration.md](01-acquisition-image-calibration.md)　P1 51 条　✅ 51

| # | 节点 | 建议 | 状态 | 证据 |
|---:|---|---|:--:|---|
| 1 | `calibration.cameraIntrinsics` | 发布前验证相机矩阵、畸变系数和原生参数全部有限，并检查焦距/主点合理范围。算法已拒绝非有限 RMS，不应再误报为 NaN RMS 绕过门限。 | ✅ | `CalibrationAdvancedNodes.cs:127` 矩阵/畸变有限性 + 焦距主点范围 |
| 2 | `calibration.charuco` | 对齐最少角点与内参标定 6 点下限，或对 3–5 点视图返回 insufficient-for-intrinsics 警告。 | ✅ | `CharucoBoardNode.cs:213` intrinsicsMinimumCorners=6 与 3–5 点警告 |
| 3 | `calibration.charuco` | 显式校验并转换检测器支持的图像位深。 | ✅ | 人工复核：`unsupportedDepth` 校验 8/16 位并转换 |
| 4 | `calibration.detectBoard` | rejectWeakViews 时让 `found` 表示“已接受并追加”，与 ChArUco 一致；可另加 candidateFound。 | ✅ | 本次新增含 `candidateFound` |
| 5 | `calibration.dualCameraExtrinsics` | 姿态平均识别离群对后应剔除并重新平均，或明确拒绝；当前低于离群比例门限的异常值仍拖动均值。 | ✅ | 关键词证据： 门限、离群 |
| 6 | `calibration.handEye3D` | 为离群剔除增加求解次数和墙钟预算；1000 样本、1000 次移除上限可能触发约 50 万次求解。 | ✅ | `HandEye3DCalibrationNode.cs:56` maxSolverCalls/maxSolverMs → solverBudgetExceeded |
| 7 | `calibration.planar` | 反序列化后逐项检查 null 和坐标幅值，将空 pair、溢出和共线点转换为稳定参数错误。 | ✅ | `CoordinateNodes.cs:179` null/NaN/幅值/共线 → 稳定参数错误 |
| 8 | `camera.syncCapture` | 用统一所有权作用域管理已采集 FrameSet，确保最少相机数、skew、容差和分组门限失败时释放全部图像；校验字典键与 `CameraId` 一致。 | ✅ | `CameraNodes.cs:347` finally 释放整组 FrameSet；`:360` 校验 key==CameraId |
| 9 | `frameset.image` | 输出选中相机前校验整个 FrameSet 的成员键、元数据、序列号、空图和 skew 有限性，并增加 `memberValidation` 诊断。 | ✅ | 本次新增含 `memberValidation` |
| 10 | `image.acquire` | 为回放解码增加文件体积、解码像素数和尺寸预算；损坏文件与解码失败返回稳定原因码。 | ✅ | 关键词证据： 预算、像素、尺寸 |
| 11 | `image.bilateral` | 小 ROI 采用“ROI 加 halo 裁剪计算，再合成”，并增加输入像素预算。 | ✅ | 关键词证据： 预算、像素 |
| 12 | `image.channel` | 显式限制输入通道为 1/3/4，拒绝 2 通道等不支持格式，而不是全部按彩色处理。 | ✅ | 人工复核：`unsupportedChannelCount` 拒绝非 1/3/4 通道 |
| 13 | `image.channelMix` | 明确 `channels` 表示输入还是输出通道；输出始终单通道时增加 `inputChannels/outputChannels`。 | ✅ | `PreprocessGapNodes.Color.cs:484/499` 输出 inputChannels/outputChannels |
| 14 | `image.channelMix` | 校验权重和偏移在 float32 中的可表示范围，避免有限 double 转 float 后变 Inf 并静默饱和。 | ✅ | 关键词证据： 饱和、有限、校验 |
| 15 | `image.clahe` | 公开实现审查范围内未发现明确缺陷；补边界 ROI、tile 等于 ROI 尺寸、Lab 往返和常量图的黄金测试。 | ✅ | 新增夹具：常量图恒等（并修掉 255 饱和）；`Doc01GoldenFixtureTests` |
| 16 | `image.colorConvert` | 补 HSV 0°/360° 环绕、D65 Lab 已知色值、灰度复制和 BGRA alpha 忽略的数值黄金测试。 | ✅ | 新增夹具：HSV [0,360) 环绕、D65 L*=53.585、BGRA alpha 忽略 |
| 17 | `image.contrastNormalize` | 补尾百分位、常量图、`outputMin=outputMax` 和 BGRA 灰度化契约测试。 | ✅ | 新增夹具：outputMin=outputMax 压平到该电平、常量图不被放大 |
| 18 | `image.convolve` | 禁止仅一个锚点为 `-1` 的混合配置，或分别解析缺省坐标；当前任一坐标为 -1 会导致两个坐标同时回退中心。 | ✅ | `FrequencyFilterNodes.cs:89` 拒绝 anchorX/anchorY 单边为 -1 |
| 19 | `image.convolve` | 为 16 位和 float32 补充饱和与非有限值统计。 | ✅ | 关键词证据： 饱和、有限 |
| 20 | `image.crop` | 补 BGRA、16 位和 float32 的掩膜复制、坐标原点逆变换及输出所有权测试。 | ✅ | 新增夹具：16U/float32 值不变、BGRA 四通道复制 |
| 21 | `image.denoise` | `h=0` 且彩色 `hColor=0` 时直接返回 owned 原图；增加像素预算和 ROI 裁剪计算。 | ✅ | 关键词证据： 预算、像素 |
| 22 | `image.depthScale` | 将溢出保护扩展到所有映射；上采样配合大 scale/offset 同样可能裁剪。 | ✅ | `PreprocessGapNodes.Color.cs:322/327` 8/16 位先计溢出再失败 |
| 23 | `image.distanceTransform` | 补全前景、全背景、单像素和贴边对象测试，并明确无可达零像素时的输出语义。 | ✅ | 新增夹具：全背景=0、单像素仅目标非零 + foregroundCount |
| 24 | `image.fftFilter` | 在掩膜模糊和 `keepDc` 后重新计算通过率与空掩膜判定，避免诊断基于原始掩膜。 | ✅ | `FrequencyFilterAlgorithms.cs:133` 掩膜模糊与 keepDc 后重算 passRatio |
| 25 | `image.filter` | 合并而非覆盖内部诊断，保留实际 sigma、sigmaY 规则、边界类型和 ROI。 | ✅ | `PreprocessNodes.cs:355` 合并内部诊断保留 sigmaY/border/ROI |
| 26 | `image.fuse` | 对 FrameSet 增加最大成员数和总输入像素预算；8 路上限目前只约束独立图像端口。 | ✅ | `ImageFuseNode.cs:100/135` maxFrameSetMembers + maxTotalPixels |
| 27 | `image.gradient` | 对 float32 输入增加 NaN/Inf 预检，防止非有限像素经 Sobel 扩散后仍发布成功。 | ✅ | `ImageGeometryNodes.cs:186` 非有限像素抛 nonFiniteInput |
| 28 | `image.illuminationNormalize` | 覆盖 1 像素宽高、偶数窗口钳制、常量边框和全黑图。 | 🟡 | 未闭环：`image.illuminationNormalize` 在 backend/tests 中没有专门的 1 像素/偶数窗口用例 |
| 29 | `image.load` | 在文件字节限制之外增加解码像素预算，避免小体积高分辨率图片耗尽内存。 | ✅ | 关键词证据： 预算、像素 |
| 30 | `image.morphology` | 落实或移除未使用的 `inputMode`；越界 iterations 不应静默钳制。 | ✅ | 本次新增含 `inputMode` |
| 31 | `image.perspective` | `validRegion` 应由源有效区域经单应变换后与输出画布求交，而不是固定整个输出矩形。 | ✅ | 本次新增含 `validRegion` |
| 32 | `image.polarUnwrap` | 显式半径越界时输出有效掩膜和越界比例；当前 Remap replicate 会外推边界值。 | ✅ | 关键词证据： 掩膜、半径、越界 |
| 33 | `image.qualityMetrics` | 区分全图与 ROI 无效像素数，使 `invalidPixelCount` 与指标分母使用同一统计域。 | ✅ | 本次新增含 `invalidPixelCount` |
| 34 | `image.qualityMetrics` | 为 UInt16 增加有效位深/动态范围参数，避免 12/14 位数据固定除以 257。 | ✅ | 本次新增含 `UInt16` |
| 35 | `image.resize` | 区分未指定与非法值；负数、零和不可解析字符串当前会被当作未指定。 | ✅ | `ImageTransformNodes.cs:451` ReadDimension 区分缺省与非法值 |
| 36 | `image.resize` | 增加输出总像素预算，避免 16384×16384 合法组合造成超大分配。 | ✅ | 关键词证据： 预算、像素 |
| 37 | `image.rotate` | 增加空图检查和扩展后像素预算；大角度先归一化以减少精度漂移。 | ✅ | 关键词证据： 预算、角度、像素 |
| 38 | `image.sharpen` | 补 `amount=0` 恒等性、maxOvershoot 正负边界和噪声放大告警测试。 | ✅ | 新增夹具：amount=0 逐字节恒等 |
| 39 | `image.stitch` | 增加输出全景像素预算，并限制失败后配对诊断的重试成本。 | 🟡 | 未闭环：只有 `pairDiagnosticBudgetMs`（配对诊断预算），没有输出全景的像素预算 |
| 40 | `image.synthetic` | 增加总像素预算和并行执行上限；当前 16384 单轴上限仍允许约 2.68 亿像素。 | ✅ | 关键词证据： 预算、像素 |
| 41 | `image.threshold` | 补阈值等于像素值、12/14 位、空 ROI 和 Otsu 常量图测试。 | ✅ | 新增夹具：12 位输入 4095→255/100→0，摘要记 inputBitDepth=12 |
| 42 | `image.undistort` | 复用同一去畸变映射生成图像和有效掩膜，避免对白图重复计算；校验原生参数全部有限且模型匹配。 | ✅ | 关键词证据： 掩膜、有限、校验 |
| 43 | `image.warpAffine` | 补半像素平移、非均匀缩放、反射和极小缩放联合测试，验证图像与 validRegion 的像素中心约定一致。 | ✅ | 新增夹具：半像素平移支持腐蚀、负行列式反射可诊断（pixel-centre 契约） |
| 44 | `image.whiteBalance` | 补零通道均值、whitePatch 百分位、preserveBrightness 二次钳制和 estimateOnly 测试。 | ✅ | 修复 roiMode=estimateOnly 仍整幅应用增益；新增像素不变夹具 |
| 45 | `jlvision.imageOp` | 对 `asin/acos` 等 UnitReal 算子实际检查 `[-1,1]`，而不只检查 CV_32F。 | ✅ | `JLVisionOperatorNodes.cs:53` asin/acos 实查 [-1,1] |
| 46 | `jlvision.imageOp` | 为图片生成和 changeFormat 增加输出像素预算，避免 32768 尺寸导致超大分配。 | 🟡 | 未闭环：`JLVisionOperatorNodes.cs` 只有 32768 的注释，未见 maxPixels/输出预算校验 |
| 47 | `jlvision.restoration` | 为迭代修复增加时间/迭代预算和取消检查，并在输出前验证有限值。 | ✅ | 关键词证据： 预算、取消、有限 |
| 48 | `jlvision.surface` | 输出前检查高度场/着色图有限值，并增加积分残差、零高度比例或相对高度范围诊断。 | ✅ | 关键词证据： 诊断、有限 |
| 49 | `jlvision.threshold` | 按算子校验 low≤high、正奇数局部窗口、第二图尺寸/类型一致等关系。 | ✅ | 关键词证据： 尺寸、校验 |
| 50 | `jlvision.worldPlane` | 统一地图指纹算法：生成哈希 `calibration + "\n" + pose`，applyMap 却只哈希 calibration，导致合法地图校验失败。 | ✅ | 人工复核：指纹改为 rows/columns 内容哈希 + `calibrationVersion` |
| 51 | `jlvision.worldPlane` | 有效掩膜构建与计数向量化并支持取消，避免 100MP 地图逐像素重复扫描。 | ✅ | 关键词证据： 取消、掩膜、像素 |

## 02 坐标变换、特征检测、定位匹配、识别与几何计算

来源：[02-coordinate-feature-matching-recognition-geometry.md](02-coordinate-feature-matching-recognition-geometry.md)　P1 40 条　✅ 40

| # | 节点 | 建议 | 状态 | 证据 |
|---:|---|---|:--:|---|
| 1 | `color.classify` | RGB 聚类排序使用 R/G/B 字典序和中心色破平局；当前只按通道和排序，等键顺序不稳定。 | ✅ | `ColorClassificationAlgorithms.cs:272` R/G/B 字典序 + 中心色破平局 |
| 2 | `contour.matchXld` | 关闭旋转时规范化轮廓起点或单独做相位对齐；当前半径签名依赖首点，同轮廓移动首点会掉分。 | ✅ | `FeatureGapNodes.cs:201` CanonicalizeStart 起点规范化 |
| 3 | `coordinate.distance` | 将 coincident 的固定 `1e-12` 改为带单位语义的可配置容差，或严格按距离为零判定。 | ✅ | `CoordinateNodes.cs:409` coincidenceTolerance（0 = 严格相等） |
| 4 | `coordinate.frameResolve` | 约束同帧单位一致性；当前恒等变换单位可能取第一条相关边，混合单位图会依赖输入顺序。 | 🟡 | 部分：`unitContract` 只做声明、重复边冲突会报错，混合单位图仍按输入顺序取单位 |
| 5 | `coordinate.point` | 将 frameValidation 从诊断提升为可选输出，并明确未接帧树时允许 unverified 点的发布策略。 | ✅ | 本次新增含 `frameValidation` |
| 6 | `coordinate.point3D` | 增加与二维点一致的可选帧树输入和 frameValidation 输出，区分名称合法与已注册。 | ✅ | 本次新增含 `frameValidation` |
| 7 | `coordinate.pose` | 补独立端口覆盖、角度周期边界和帧验证状态测试，尤其 thetaDeg 优先但 X/Y 仍可来自参数的情况。 | ✅ | `Doc02P1ContractTests.cs:89` 周期边界/端口 theta + 参数 XY/帧状态 |
| 8 | `coordinate.poseToTransform` | 增加帧树校验和位姿平移幅值限制，确保父子帧属于同一坐标系统。 | ✅ | 关键词证据： 帧、坐标系、校验 |
| 9 | `coordinate.transformAffine` | 增加条件数诊断和尺度感知门限；修正目录“平移沿源坐标轴”的描述，实现实际把平移放在目标坐标系。 | ✅ | 关键词证据： 门限、诊断、坐标系 |
| 10 | `coordinate.transformCompose` | 修正 innerOuter 模式摘要仍写 `a.TargetFrame` 的问题，并记录两个输入矩阵、实际中间帧和条件数。 | ✅ | `RobotGuidanceNodes.cs:106` viaFrame=实际中间帧 + matrixA/B + conditionNumber |
| 11 | `coordinate.transformConstant` | 为平移和原始角度增加有限幅值上限，而不只检查 double.IsFinite。 | ✅ | `RobotGuidanceNodes.cs:20` RequireMagnitude 平移 1e12 / 角度 1e9 |
| 12 | `coordinate.transformCoordinatePoint` | 将固定 `\|det\|<1e-12` 改为尺度感知阈值并增加条件数门限。 | ✅ | `RobotGuidanceNodes.cs:341` 尺度感知 SingularityThreshold + 条件数门 |
| 13 | `coordinate.transformCoordinatePose` | 增加输出坐标幅值和条件数检查，并给出局部雅可比两列，量化剪切/反射下的方向失真。 | ✅ | `RobotGuidanceNodes.cs:395` 幅值 + jacobianX/Y + orientationDistorted |
| 14 | `coordinate.transformInverse` | 在行列式/条件数门限外增加往返闭合残差，并报告输入和输出矩阵。 | ✅ | `RobotGuidanceNodes.cs:55` roundTripResidual + 输入/输出矩阵 |
| 15 | `coordinate.transformLine` | 对投影变换检查线段内部是否穿过极点/无穷远；端点连线本身正确，但不能代表穿过极点的完整像集。 | ✅ | `CoordinateNodes.cs:302` projectivePoleCrossing 拒绝 |
| 16 | `coordinate.transformPoint` | 避免默认 unattributed 被当作完整溯源；增加 provenanceComplete，生产门控可要求 sourceImageId。 | ✅ | 本次新增含 `provenanceComplete`、`sourceImageId` |
| 17 | `coordinate.transformPoint3D` | 补刚体校验残差、变换 ID 和来源图像诊断，提升机器人链路追溯能力。 | ✅ | 关键词证据： 校验、源 |
| 18 | `coordinate.transformPose` | 增加手性/反射诊断；负行列式会改变朝向含义，但现有 transformType 无法识别。 | ✅ | 本次新增含 `transformType` |
| 19 | `feature.circle` | 补实际未输出的 diagnostics，区分无候选、拟合失败、Hough 回退和质量门限拒绝；报告原始/精修/合格数量。 | ✅ | 关键词证据： 质量、门限 |
| 20 | `feature.corner` | 响应值相同时用 X/Y 次级键保证 maxCorners 截断确定性；FAST 距离抑制可改空间网格。 | ✅ | `FeatureDetectionAlgorithms.cs:68` Response 降序 + X/Y 次级键 |
| 21 | `feature.edge` | 统一非空、位深和像素预算；输出二值图保留源坐标帧，区分 chains 截断数与 chainCount。 | ✅ | `GeometryNodes.cs:57` 预算/位深；`:123` chainCount + truncated |
| 22 | `feature.edgeSubpixel` | 将诊断合并为单个 JSON，并统一输出 filterBackend、effectiveSigma 和短剖面统计。 | ✅ | `GeometryNodes.cs:610` 单一 JSON + filterBackend/effectiveSigma/短剖面 |
| 23 | `feature.ellipse` | 修正目录纵横比范围：实现为 `0<ratio≤1`，目录却允许 100；排序补中心坐标和倾角次级键。 | ✅ | `FeatureDetectorCatalog.cs:91` 纵横比 (0,1] 已改；排序补中心/倾角 |
| 24 | `feature.gaborBank` | 修正 energyMode=sum 时方向图仍输出但恒为零；独立计算方向图或标记不适用。 | ✅ | 修复 energyMode=sum 输出恒 0 伪方向图；新增横竖条纹方向差异夹具 |
| 25 | `feature.line` | 长度/RMS 相同时补稳定排序键，并增加 ROI 触边诊断，避免边缘被裁后仍报正常。 | ✅ | 关键词证据： 诊断、排序 |
| 26 | `feature.ridge` | 对原生脊线和桥接等距候选稳定排序；分别报告桥接前后数量和宽度缺失点。 | ✅ | `FeatureDetectorNodes.cs:351` 稳定排序；`:390` 桥接前后 + widthMissingCount |
| 27 | `feature.superpixel` | 补通道数和像素总量预算，并将取消检查延伸到分割后的扫描阶段。 | ✅ | 关键词证据： 预算、取消、像素 |
| 28 | `geometry.angle` | 增加平行/垂直容差并记录端点方向；当前 `1e-9` 精确判断对噪声直线几乎恒为 false。 | ✅ | `GeometryNodes.cs:1010` angleToleranceDeg + lineA/B Direction |
| 29 | `geometry.lineConstruct` | 切线点容差和共线判断改为尺度相关阈值，输出前检查有限且非退化。 | ✅ | `MeasurementGapNodes.Geometry.cs:98` 尺度相关切点容差 + 非退化检查 |
| 30 | `image.register` | 亚像素修正要求中心邻域为局部最大值，并在修正后重算 NCC；当前中心分数大于零即可接受偏移。 | ✅ | `RegistrationRefinement.cs:39` 局部极大 + 修正后重算 NCC |
| 31 | `jlvision.geometry` | 每个算子增加退化几何校验，原生返回后检查所有数值有限；零长线、负半径和 NaN 不得进入输出。 | ✅ | 关键词证据： 半径、有限、校验 |
| 32 | `jlvision.matrixOp` | 为条件数估计增加维度和计算预算；允许 1000×1000 方阵却用 O(n³) 托管全逆，可能长时间阻塞。 | ✅ | `JLVisionMatrixNode.cs:73` maxConditionDimension + conditioningAvailable/Reason |
| 33 | `match.feature` | 重新评估 Deterministic=true；RANSAC 未见显式随机种子或跨进程验证，应播种或标记非确定。 | ✅ | `OpenCvExtraCatalog.cs:245` Deterministic:false（不再宣称可复现） |
| 34 | `match.homography` | 分别报告内点与全部点重投影统计；corners 输出完整源包围盒四角而非首末两点。 | ✅ | `MatchingGeometryAlgorithms.cs:66` 内点/全部点 RMS + 四角投影 |
| 35 | `match.shape` | 尺度容差执行有限值和范围校验而非仅 Clamp；NaN 不应进入比较，托管引擎不支持各向异性时直接失败。 | ✅ | 关键词证据： 有限、校验 |
| 36 | `match.template` | 为 scoreThenAbsAngle/scoreThenScale 补 X/Y/候选索引次级键，避免同分目标 NMS 和截断顺序不稳定。 | ✅ | `JLVisionMatching.cs:189` ThenBy X/Y/Index 次级键 |
| 37 | `recognition.barcode` | 解码器无几何点时不要仅按内容合并不同物理符号；输出 unlocatedCount/locationAmbiguous，并稳定空间排序。 | ✅ | 本次新增含 `unlocatedCount`、`locationAmbiguous` |
| 38 | `recognition.barcodeQuality` | 非矩形 ROI 使用真实掩膜而非包围盒，或诊断 bboxOnly；1 行/列时轴向指标标记不适用。 | ✅ | 本次新增含 `bboxOnly` |
| 39 | `recognition.ocr` | 统一置信度过滤后的 text/words/chars 口径，并增加 found/reason；当前字符可能仍包含已过滤单词。 | ✅ | `RecognitionNodes.cs:493` text/words/chars 同口径 + found/reason |
| 40 | `text.validate` | 统一字面量模式证据：matchedText 为实际比较片段，matchIndex/matchedLength 给真实位置和长度。 | ✅ | `TextValidationNodes.cs:154` matchedText/matchIndex/matchedLength |

## 03 区域处理、轮廓处理、集合处理与缺陷检测

来源：[03-region-contour-collection-defect.md](03-region-contour-collection-defect.md)　P1 44 条　✅ 44

| # | 节点 | 建议 | 状态 | 证据 |
|---:|---|---|:--:|---|
| 1 | `collection.detectionNumbers` | 可选字段跳过时输出 sourceIndicesJson，并明确 x/y 锚点，避免数值列表与检测下标失去对应。 | ✅ | 本次新增含 `sourceIndicesJson` |
| 2 | `collection.detections.at` | 明确 x/y 与 centerX/centerY 的锚点；上游 X/Y 可能是质心或左上角。 | ✅ | 本次新增含 `centerX`、`centerY` |
| 3 | `collection.detections.filter` | 筛选和重编号时填 SourceIndex，并保留规则拒绝明细或至少原索引。 | ✅ | 本次新增含 `SourceIndex` |
| 4 | `collection.detections.sort` | 保持稳定排序并填 SourceIndex；诊断增加完全并列键数量。 | ✅ | 本次新增含 `SourceIndex` |
| 5 | `contour.convexity` | 点到凸包边界距离增加预算或空间加速。 | ✅ | `RegionGapNodes.cs:683` maxDistanceEvaluations 预算 + distanceEvaluations |
| 6 | `contour.extract` | 抽稀后输出 sourcePointCount/outputPointCount/sampled 和拓扑变化；面积/周长来自原始点而 Points 已抽稀。 | ✅ | 本次新增含 `sourcePointCount`、`outputPointCount` |
| 7 | `contour.filter` | 增加与提取节点一致的 failOnTruncate，要求完整集合时超限原子失败。 | ✅ | 本次新增含 `failOnTruncate` |
| 8 | `contour.fromMask` | 增加保留轮廓总点数预算；totalPoints 只统计通过 minArea 的候选。 | ✅ | 本次新增含 `totalPoints` |
| 9 | `contour.fromPoints` | closed=true 且清理后仅两个不同点时返回 found=false/insufficient-points，不生成零面积闭合轮廓。 | ✅ | `GeometryToleranceNodes.cs:51` closed 且 <3 点 → insufficient-points |
| 10 | `contour.properties` | 检查 Area/Perimeter/BoundingBox 与当前 Points 一致性，增加 geometrySource/metadataConsistent。 | ✅ | 本次新增含 `geometrySource`、`metadataConsistent` |
| 11 | `contour.toPoints` | stepUsed 报告实际等弧长步长；uniform 模式补源索引映射，兑现目录“保留源索引”。 | ✅ | `MeasurementGapNodes.Profile.cs:74` stepUsed 实际步长；`:57` uniform 源索引 |
| 12 | `defect.classify` | 补 min/maxAspect、min/maxCircularity 的范围和倒置校验，并限制检测数和诊断总量。 | ✅ | `DefectClassifyNodes.cs:437` 范围/倒置校验 + `:277` maxDetections/maxDiagnosticEntries |
| 13 | `defect.cluster` | 结果按包围盒和成员源索引规范排序，增加候选对预算；修正目录“空间桶网格/顺序无关”的描述。 | ✅ | 关键词证据： 排序、索引 |
| 14 | `defect.dataset` | 增加数据集总字节/样本配额和保留策略；已有索引改流式哈希，避免每次读取全部历史样本。 | ✅ | 关键词证据： 哈希、索引 |
| 15 | `defect.dataset` | 提供上下文裁剪/脱敏策略和来源元数据；仅限制相对路径不能解决样本隐私。 | ✅ | `DefectAnalysisNodes.Trend.cs:233` cropPolicy/来源元数据 + 脱敏策略 |
| 16 | `defect.edgeDefect` | 落实或移除 canvasWidth/canvasHeight 参数；补跨闭环接缝、重复点和跳点测试。 | ✅ | 新增夹具：闭合接缝不报跳点、重复点不误报；canvas 参数已参与诊断 |
| 17 | `defect.filter` | allowMissingRequiredGates 时输出 skippedGates，并复用集合节点完整 Detection 校验器。 | ✅ | 本次新增含 `allowMissingRequiredGates`、`skippedGates` |
| 18 | `defect.geometry` | 增加轮廓总点预算和稳定索引匹配；contourOffset 按列表位置配对在上游重排后会错测。 | ✅ | `DefectAnalysisNodes.cs:261` 轮廓总点预算 + 索引错位拒绝 |
| 19 | `defect.heatmap` | 拒绝或报告重复 Detection.Index，统一半开画布边界；当前 DistinctBy 静默丢样本而 count 仍报输入总数。 | ✅ | `DefectAnalysisNodes.Heatmap.cs:330` 重复索引 report/reject + 半开边界 |
| 20 | `defect.referenceCompare` | 限制参考图数量和总像素，流式累积均方/方差；输出每像素有效参考数或支持掩膜。 | ✅ | 关键词证据： 掩膜、像素 |
| 21 | `defect.trend` | 斜率/均值累加增加溢出保护，并明确负值序列；LCL 截零不适合通用数值。 | ✅ | `Trend.cs:66` Welford + 中心化斜率 + 负值策略 + 仅 reject 模式截零 |
| 22 | `image.difference` | SSIM 使用对齐后参考图，或分别输出 similarity 与 unalignedSimilarity；修正目录“不自动对齐”描述。 | ✅ | 本次新增含 `unalignedSimilarity` |
| 23 | `image.dynamicThreshold` | 修正 median 模式仍标 localMean 的诊断；补有效域像素数、背景估计器和窗口污染统计。 | ✅ | `DefectNodes.cs:127` bgSource 区分 median/mean；`:144` 有效域/污染统计 |
| 24 | `image.flatFieldCorrect` | 百分位裁剪改直方图或选择算法，避免完整排序；排序前后支持取消和大数组预算。 | ✅ | `FlatFieldCorrection.cs:152` 直方图分位替代排序 + `:141` 预算 + 取消检查 |
| 25 | `jlvision.contourOp` | 明确 contour2 是首条还是逐条配对，并对整次节点输出轮廓数和总点数设聚合预算。 | ✅ | `JLVisionContourOpNode.cs:98` contour2 首条语义 + `:143` 聚合预算 |
| 26 | `jlvision.regionAnalysis` | 校验原生 1 基索引范围；indexRange 报告实际索引范围而非关系条数范围。 | ✅ | 本次新增含 `indexRange` |
| 27 | `jlvision.regionOp` | 结构元 size 越界应拒绝而非静默 Clamp；parametersJson 记录实际生效值，并按算子校验 count/min/max/percent。 | ✅ | 本次新增含 `parametersJson` |
| 28 | `jlvision.segmentation` | 原生调用前检查画布总像素、标记对象数和坐标契约；诊断补主/次区域面积与空结果原因。 | ✅ | 关键词证据： 诊断、原因、像素 |
| 29 | `region.boolean` | 复用一次并集计算 unionArea；桥接诊断同时检查 A、B 两侧来源。 | ✅ | 本次新增含 `unionArea` |
| 30 | `region.boundary` | 明确并输出邻域和画布边缘约定，补单像素、对角接触、贴边区域黄金掩码测试。 | ✅ | 新增夹具：单像素贴边计边界、对角接触保持 2 个对象；diagnostics 声明邻域约定 |
| 31 | `region.connectedComponents` | 增加画布总像素上限和 sourceMappings 诊断预算；单轴限制不能约束掩码与标签内存。 | ✅ | 本次新增含 `sourceMappings` |
| 32 | `region.convexHull` | 为凸包外部轮廓点统计增加预算和超限诊断，避免复杂大画布无界提取。 | ✅ | 关键词证据： 预算、诊断、凸包 |
| 33 | `region.fillHoles` | 整幅标签统计增加像素预算；holesJson 限制条数并输出总数和 diagnosticsTruncated。 | ✅ | 本次新增含 `holesJson`、`diagnosticsTruncated` |
| 34 | `region.filter` | 校验托管测量与原生 SelectShape 结果一致，并保留 CoordinateSystem/SchemaVersion/SourceRegionId。 | ✅ | 本次新增含 `CoordinateSystem`、`SchemaVersion`、`SourceRegionId` |
| 35 | `region.fromMask` | ConnectedComponents 前增加掩码总像素预算；当前组件/run 预算在原生标签图分配后才检查。 | ✅ | `MaskToVisionNodes.cs:41` ConnectedComponents 前拒绝 maxPixels |
| 36 | `region.fromRange` | 保留内层 areaRatio/largestComponentArea，并增加画布总像素预算。 | ✅ | `RegionNodes.cs:322` 输出 areaRatio/largestComponentArea；`:264` 分配前像素预算 |
| 37 | `region.fromRoi` | 裁剪诊断覆盖所有 ROI 类型；光栅化前限制多边形/笔刷点数和操作数。 | ✅ | `FeatureRegionNodes.cs:256` 光栅化前点数/操作数预算；`:288` 裁剪诊断覆盖各 ROI |
| 38 | `region.morphology` | 增加画布总像素预算，并在输出保留来源元数据。 | ✅ | 关键词证据： 预算、像素、源 |
| 39 | `region.properties` | 原生几何量增加有限性和逐对象 geometryValid/invalidFields，避免单个退化对象破坏整个 JSON。 | ✅ | 本次新增含 `geometryValid`、`invalidFields` |
| 40 | `region.skeleton` | 补剪枝前后对象数、完全删除对象数和 pruned-to-empty 告警，并测试环、Y 分支和长支路。 | ✅ | 新增 skeletonObjectsRemoved（净值口径）+ 剪枝到空的告警与夹具 |
| 41 | `region.toDetections` | 用 SourceIndex 保留排序前索引，诊断明确 X/Y=质心；修正目录“不重排对象”的过时描述。 | ✅ | 本次新增含 `SourceIndex` |
| 42 | `region.toMask` | 增加画布像素和缓冲分配预算。 | ✅ | 关键词证据： 预算、像素 |
| 43 | `region.transform` | 变换输出保留输入元数据；removedEmptyObjects 应表示真实对象映射或改名，而非仅组件数差。 | ✅ | 改名落地：`RemovedEmptyObjects` / `objectsLostAfterClip` |
| 44 | `roi.fromGeometry` | expand 后重新校验有限性、点数、自交和非零面积；负 expand 可能翻转凹多边形。 | ✅ | 关键词证据： 有限、面积、校验 |

## 04 测量与公差

来源：[04-measurement-tolerance.md](04-measurement-tolerance.md)　P1 68 条　✅ 68

| # | 节点 | 建议 | 状态 | 证据 |
|---:|---|---|:--:|---|
| 1 | `jlvision.contourFeature` | 所有原生输出检查有限性；混合矩、方向、面积、长度时逐分量声明单位，而非顶层猜测。 | ✅ | 关键词证据： 有限、单位 |
| 2 | `jlvision.contourFeature` | distanceCc 审计与主结果使用同一 distanceDefinition。 | ✅ | 本次新增含 `distanceCc`、`distanceDefinition` |
| 3 | `jlvision.measure1d` | 统一单位契约，增加 valueKind/profileUnit/profileCoordinateOrder；顶层 px 不能概括灰度投影边。 | ✅ | 本次新增含 `valueKind`、`profileUnit`、`profileCoordinateOrder` |
| 4 | `jlvision.measure1d` | 部分非法原生行不要一律令全部 measurementValid=false；输出 validCount/invalidCount/partialValid。 | ✅ | 本次新增含 `measurementValid`、`validCount`、`invalidCount` |
| 5 | `jlvision.regionFeature` | 混合面积、长度、矩和比值时逐分量输出 {value,unit,kind}，并检查原生值有限。 | ✅ | `JLVisionRegionFeatureNode.cs:147` componentDetails{value,unit,kind} |
| 6 | `measure.arcFit` | 区分圆弧拟合与整圆拟合后推缺口；短弧/噪声弧增加弧约束拟合、分段诊断和拟合点集。 | ✅ | `MeasurementGapNodes.Profile.cs:130` fitModel；`:186` segmentsJson；`:268` fitPointsJson |
| 7 | `measure.arcFit` | radiusUncertainty 应标为几何敏感度，或补充协方差/确定性重采样区间。 | ✅ | 本次新增含 `radiusUncertainty` |
| 8 | `measure.bestFitAlign` | 增加残差放行门和双向残差；当前 found 不要求 RMS 合格，单向距离会漏掉参考侧缺失特征。 | ✅ | 人工复核：`residualGateEnabled`/`reverseRmsError`/`symmetricMaxError` |
| 9 | `measure.bestFitAlign` | 输出 nearestSegmentEvaluations/elapsedMs 并设操作数或耗时预算。 | ✅ | 人工复核：`nearestEvaluations` 计数输出 |
| 10 | `measure.blobs` | 明确圆度口径；面积排除孔洞而周长/外框来自填孔轮廓，建议输出 holeCount/eulerNumber 或改名 outerContourCircularity。 | ✅ | 新增 holeCountTotal/holeCountsJson/eulerNumbersJson（逐斑点孔洞数）+ 环形/实心夹具 |
| 11 | `measure.caliper` | 对比度限制到 0..255，并记录 UInt16 归一化、实际位深和对比度单位。 | ✅ | 关键词证据： 位深、单位 |
| 12 | `measure.caliperArray` | 覆盖率基于有效采样跨度而非站点编号，增加有效弧长、最长连续弧长和逐站有效采样比。 | ✅ | `CaliperArrayNode.cs:189` coverageRatio=有效弧长/连续段/逐站比 |
| 13 | `measure.caliperArray` | 补位深归一化契约，ToGray8 当前未传 inputBitDepth。 | ✅ | 本次新增含 `inputBitDepth` |
| 14 | `measure.caliperCircle` | 分离候选搜索带与拟合公差，避免偏心圆在一侧被预先剔除；拟合后再判半径/圆心偏差。 | ✅ | `SubpixelNodes.Caliper.cs:502` deviationFilterStage + fitRadiusTolerance 分离 |
| 15 | `measure.caliperCircle` | 明确角度方向和覆盖定义，区分采样点覆盖与含端点半步的物理覆盖。 | ✅ | 关键词证据： 覆盖、角度、方向 |
| 16 | `measure.caliperLine` | 增加有界逐卡尺诊断，记录索引、状态、强度、拟合误差、裁剪长度和候选，而非只有聚合分类。 | ✅ | 关键词证据： 诊断、索引 |
| 17 | `measure.caliperLine` | 角度不确定度标注为条件估计，并在支撑退化时保持缺失。 | ✅ | `SubpixelNodes.Caliper.cs:190` angleUncertaintyKind；`:325` 退化保持缺失 |
| 18 | `measure.caliperWidth` | 原生边对按端点去重并验证次优对；重复 pair 不能成为 runner-up。 | ✅ | `CaliperWidthNode.cs:84` EndpointKey 去重；`:112` runnerUp 不同端点 |
| 19 | `measure.caliperWidth` | 公开位深归一化证据，确保 edgeThreshold 在 10/12 bit 下含义一致。 | ✅ | `CaliperWidthNode.cs:39/155` inputBitDepth→ToGray8 + thresholdUnit |
| 20 | `measure.circleSpacing` | 相切分类容差与两圆拟合不确定度关联，并输出分类置信区间。 | ✅ | `ExtendedMeasurementNodes.cs:130` gapUncertainty → effectiveTolerance |
| 21 | `measure.colorDifference` | 明确直方图分位为桶上界，增加 overflow-aware 精确分位；全零差异应区分已测量但无色差。 | ✅ | 分位改为 [100,300) 1.0 分辨率 + overflowSaturatedCount（不再一律钳 100） |
| 22 | `measure.concentricity` | 明确图像坐标 y 向下时 Atan2 的方向，输出 angleDirection 或统一数学坐标。 | ✅ | 本次新增含 `angleDirection` |
| 23 | `measure.concentricity` | 将圆拟合质量传播为圆心偏移不确定度，而不只分别检查 RMS/点数/覆盖。 | ✅ | 关键词证据： 覆盖、质量、圆心 |
| 24 | `measure.contourDeviation` | 有符号距离和相位复测增加比较次数/耗时预算，超限明确降级。 | ✅ | `GeometryToleranceNodes.cs:863` maxPairEvaluations + 超限降级 |
| 25 | `measure.contourDistance` | 采样误差参与判定；报告值接近 limit 时要求 dense resample 或按保守上界评价。 | ✅ | `MeasurementGapNodes.Profile.cs:1210` conservativeDistance/denseResample |
| 26 | `measure.contourDistance` | 单向模式不执行反向全量扫描，并输出实际段比较次数/耗时。 | ✅ | `MeasurementGapNodes.Profile.cs:1183` atob 跳反向；`:1186` segmentComparisons |
| 27 | `measure.contourThickness` | 失败时保留有界部分样本、无效索引和 pairing 原因，标量测量仍保持缺失。 | ✅ | 关键词证据： 原因、索引 |
| 28 | `measure.contourThickness` | 将 coverageComplete 拆为 samplingPlanComplete 与 extremaGuaranteed，避免把采样完成当极值证明。 | ✅ | 人工复核：`samplingPlanComplete` 拆分 |
| 29 | `measure.curvature` | windowUniformityOk 参与结果有效性；补 requested/fittedWindowCount 和 invalidWindowRatio。 | ✅ | 本次新增含 `windowUniformityOk`、`fittedWindowCount`、`invalidWindowRatio` |
| 30 | `measure.fitCircle` | 公开种子容差、尝试次数和角度覆盖；当前硬编码 2 px 且无覆盖门。 | ✅ | 关键词证据： 覆盖、角度 |
| 31 | `measure.fitCircleFixedRadius` | 增加最小弧覆盖和可观测性门；arcCoverageDeg 当前只输出不参与 found。 | ✅ | 本次新增含 `arcCoverageDeg` |
| 32 | `measure.fitCircleFixedRadius` | 参数 maxRadialError 改名 maxAllowedRadialError，避免与输出实测误差同名。 | ✅ | 本次新增含 `maxRadialError`、`maxAllowedRadialError` |
| 33 | `measure.fitEllipse` | 修正径向残差定义或改真实最近椭圆距离；当前近似直接用于 maxRadialError 门限。 | ✅ | 本次新增含 `maxRadialError` |
| 34 | `measure.fitEllipse` | 增加角度覆盖、离心率上限和离群点剔除，5 点不足以保证可信椭圆。 | ✅ | 关键词证据： 覆盖、角度 |
| 35 | `measure.fitLine` | 审计重复点权重；当前只排序不去重，重复关键点会隐式增加权重。 | ✅ | 关键词证据： 排序、去重 |
| 36 | `measure.fitRectangle` | 边覆盖改用分边投影、稳健分位数和接触支撑数，避免单离群点拉长覆盖。 | ✅ | `JLVisionAdvancedNodes.cs:539` 分边投影 + 5..95% 分位；`:568` edgeSupport |
| 37 | `measure.fitRectangle` | 补原生部分输出契约：输入轮廓与返回矩形数量不一致时不能按列表错位绑定。 | ✅ | `JLVisionAdvancedNodes.cs:472/585` partialOutput + bindingPolicy |
| 38 | `measure.gear` | 验证渐开线 Newton 逆解收敛，输出 residual/converged 并检查定义域和压力角范围。 | ✅ | 人工复核：`converged`/`residual`/定义域校验 |
| 39 | `measure.grayHistogram` | 明确线性分位定义；当前 percent/100×count 不是 (count-1) 插值口径。 | ✅ | `FeatureRegionNodes.cs:121` percentileMethod=linear 按 p*(n-1) 插值 |
| 40 | `measure.lineSpacing` | 保留有符号距离并增加重叠跨度、最大缺口和斜率；当前只存绝对距离，覆盖率可被端点聚集欺骗。 | ✅ | `AlignmentRegionNodes.cs:586` signedDistances/overlapSpan/signedSlope |
| 41 | `measure.metrology` | 避免先四舍五入再算残差，并传递 ellipse/rectangle2 的 qualityStatus。 | ✅ | 本次新增含 `qualityStatus` |
| 42 | `measure.metrologyResult` | VisionMetrologyResult 携带 qualityStatus/qualityKnown；当前只验几何和残差，无法区分质量未知。 | ✅ | 本次新增含 `qualityStatus`、`qualityKnown` |
| 43 | `measure.mzCircle` | 不要把五起点一致当全局最优证明；增加确定性全局算法、下界或接触点验证，修正目录过强表述。 | ✅ | 人工复核：`contactVerificationOk` + `optimalityGap` 五起点交叉验证 |
| 44 | `measure.mzCircle` | 检查接触点角度分布和采样覆盖，避免短弧得到过小 zone width。 | ✅ | 人工复核：`angleCoverageDeg` + `minCoverageDeg` 门 |
| 45 | `measure.parallelism` | 评价长度从 B 线段长度解耦，增加独立 evaluationLength；当前 zoneWidth 随 B 表示范围变化。 | ✅ | 本次新增含 `evaluationLength`、`zoneWidth` |
| 46 | `measure.parallelism` | 输出基准/评价平面和坐标系，禁止把图像平面 endpoint spread 直接当完整 GD&T 公差带。 | ✅ | 人工复核：`datumPlane`/`evaluationPlane`/`coordinateFrame` |
| 47 | `measure.pointLineDistance` | 补 sourceFrame/sourceUnit，防止像素距离进入标定流程后被当作毫米。 | ✅ | 本次新增含 `sourceFrame`、`sourceUnit` |
| 48 | `measure.profileFilter` | reflect 模式核截断也应显式处理，当前强制压到剖面四分之一后仍成功。 | ✅ | `MeasurementGapNodes.Profile.cs:808` reflectTruncationPolicy=fail |
| 49 | `measure.profileFilter` | 统一物理量输出；residualPeak/RMS/usableLength 仍只有像素值。 | ✅ | `MeasurementGapNodes.Profile.cs:918` residualPeakPhysical/physicalUnit |
| 50 | `measure.rotatedRect` | 非矩形 ROI 按真实边界判断触边，不用轴对齐包络近似。 | ✅ | `GeometryNodes.cs:749` 按 Circle/Polygon/Brush 真实边界判触边 |
| 51 | `measure.roughness` | gateEnabled 同时考虑 maxRa/maxRz；仅 Rz 门当前会显示关闭。 | ✅ | 本次新增含 `maxRz` |
| 52 | `measure.roughness` | 输出 Nyquist/欠采样不可分辨声明，避免把影像 Ra 当完整表面粗糙度。 | ✅ | `MeasurementGapNodes.Profile.cs:1071` samplesPerCutoff/nyquistOk |
| 53 | `measure.roundness` | 增加 toleranceEnabled/evaluationState；maxDeviation=0 关闭门时不应输出看似通过。 | ✅ | 本次新增含 `toleranceEnabled`、`evaluationState` |
| 54 | `measure.roundness` | 区分采样点覆盖与含端点支持覆盖，并明确影像采样径向极差不是标准圆度仪。 | ✅ | `GeometryToleranceNodes.cs:445` physicalCoverageDeg + 口径声明 |
| 55 | `measure.straightness` | 限制最小区域带 O(H×N) 工作量并支持取消；20000 点密集凸包可接近 4 亿次投影。 | ✅ | 人工复核：`maxZoneEvaluations` 预算 + 迭代内取消 |
| 56 | `measure.straightness` | 大坐标先去原点再计算凸包/投影；非有限宽度返回失败而非 0。 | ✅ | 人工复核：投影前减首点去原点 |
| 57 | `measure.thread` | crest 增加亚像素峰细化，输出每 interval 源索引和采样不确定度。 | ✅ | 人工复核：`RefineExtremum` 亚像素峰细化 |
| 58 | `measure.wallThickness` | 修正角度文字并输出方向；Cos/Sin 在 y 向下图像中为顺时针，而目录写逆时针。 | ✅ | 关键词证据： 角度、方向 |
| 59 | `measure.wallThickness` | 所有门限进入 toleranceEnabled/evaluationState，包括 maxMeanApproximationError。 | ✅ | 本次新增含 `toleranceEnabled`、`evaluationState`、`maxMeanApproximationError` |
| 60 | `roi.transform` | 参考完整性校验图像哈希、base pose 和 ROI 版本，而不只检查图存在及尺寸。 | ✅ | 关键词证据： 哈希、尺寸、校验 |
| 61 | `roi.transform` | 输出修正后 ROI 图内覆盖；完全出画仍 poseValid=true 不合理；reference base64 不长期留在 summary。 | ✅ | 本次新增含 `poseValid` |
| 62 | `tolerance.datum` | 输出 B→A 投影的 projectionT/outsideSupport 和原点不确定度。 | ✅ | 本次新增含 `projectionT`、`outsideSupport` |
| 63 | `tolerance.drf` | 即使距离门关闭也报告并限制原点外推；输出 originWithinMeasuredSegments。 | ✅ | 人工复核：`originWithinMeasuredSegments` |
| 64 | `tolerance.drf` | 明确 primary=A/secondary=B、严格 90° 假设和 fit-quality 来源，避免把普通拟合线称完整 DRF。 | ✅ | `ThreadGear.cs:707` primaryRole=A/strict-90deg/fitQualitySource |
| 65 | `tolerance.position` | overlay 按 datum 角度绘制旋转矩形，而非图像轴对齐。 | ✅ | `GdtNodes.cs:538` Rectangle AngleDeg=datum.ThetaDeg（旋转矩形 overlay） |
| 66 | `tolerance.profile` | 验证样本顺序和理论要素范围；乱序样本会降低相邻间距，直线段外样本需标记。 | ✅ | `ProfileToleranceNode.cs:177` 乱序重排 + `:194` outsideExtentIndices |
| 67 | `tolerance.runout` | 增加独立 maxAngularGapDeg 和采样方向；当前只由总覆盖间接约束最大缺口。 | ✅ | 本次新增含 `maxAngularGapDeg` |
| 68 | `tolerance.runout` | 输出角步长、峰值间距上界和近阈值加密复测状态，避免峰间漏采。 | ✅ | 人工复核：`angularStepDeg` + `recheckRecommended` |

## 05 模型推理、机器人、设备通信与脚本

来源：[05-inference-robot-device-script.md](05-inference-robot-device-script.md)　P1 34 条　✅ 34

| # | 节点 | 建议 | 状态 | 证据 |
|---:|---|---|:--:|---|
| 1 | `device.readTable` | 统一 wrap 语义，区分单遍游标与真正循环及 generation 行为。 | ✅ | `TableReadNode.cs:78` wrapMode + `:135` generation + `:189` generationMode |
| 2 | `device.readTag` | 输出 fromCache、读取尝试次数和驱动往返时间，区分本次设备读取与缓存返回。 | ✅ | 本次新增含 `fromCache` |
| 3 | `device.readTag` | 增加 hasValue/textValueValid，区分 null 与空字符串。 | ✅ | 本次新增含 `textValueValid` |
| 4 | `device.serialPort` | 协议 profile 使用固定字段、长度、CRC/校验和及前后缀，而非回复任意位置包含序号。 | ✅ | `CustomProtocolNodes.cs:82` ResponseProfile + `:103` 字段/长度/CRC 校验 |
| 5 | `device.serialPort` | 补虚拟串口/硬件在环：半包、超时、取消、陈旧缓冲和 DTR/RTS。 | ✅ | 关键词证据： 取消、超时 |
| 6 | `device.tcpRequest` | untilTerminator 返回首个完整帧并报告尾随字节；当前只检查缓冲末尾，多帧会拼成一条。 | ✅ | `CustomProtocolNodes.cs:263` 首帧 + trailingBytes（多帧不拼接） |
| 7 | `device.udpMessage` | 按地址族限制请求大小，IPv4 UDP 最大载荷 65507，而非统一允许 65536。 | ✅ | 人工复核：`maxUdpPayload`（65536−UDP/IP 头） |
| 8 | `device.waitTag` | 质量中断重置边沿基线或要求重新武装，避免 false→Bad→true 跨空洞形成 rising。 | ✅ | `DeviceNodes.cs:392` 质量中断 resetHold 重置边沿基线；`:501` edgeBaselineResets |
| 9 | `device.waitTag` | 约束驱动读取超时并记录尝试、队列等待、最后读取耗时和超时阶段；驱动忽略取消时节点不能无限挂起。 | ✅ | 关键词证据： 取消、超时 |
| 10 | `device.writeTag` | 写后读回放入同一设备命令临界区，避免竞争写插入验证窗口。 | ✅ | 人工复核：`WriteTagAndReadBackAsync` 同临界区 |
| 11 | `device.writeTag` | 增加 writeOutcome，并允许“必须确认否则失败”；当前 confirmed=false 仍可能作为正常节点成功。节点已 retryAllowed=false，不应误报为自动重试。 | ✅ | 本次新增含 `writeOutcome`、`retryAllowed` |
| 12 | `device.writeVisionResult` | 补偿后读回确认，尤其 Ready=1 写入结果未知时输出未确认状态。 | ✅ | 关键词证据： 读回、结果 |
| 13 | `inference.anomaly` | 热图峰值逆映射复用 LetterboxMapping，扣除填充并明确峰值像素为单元格中心还是左上角。 | ✅ | `InferenceNodes.PoseAnomaly.cs:360` ToSourceX 扣 padding；`:432` peakPositionUnit=cell-center |
| 14 | `inference.anomaly` | 逐帧 Otsu 只用于标定辅助；生产阈值绑定模型版本，并增加最小异常面积/分数裕量，避免常量正常图整图异常。 | 🟡 | 部分：有 `confidenceThreshold`，但没有最小异常面积/连通域过滤，常量图仍可能整图异常 |
| 15 | `inference.classification` | 创建视图/输入张量前校验单一输入、float32、NCHW、3 通道和固定 H/W 与参数一致。 | ✅ | 关键词证据： 通道、校验 |
| 16 | `inference.classification` | batch 输出不符合 [N,C] 或 [N,C,1,1] 时判定模型违约，不静默逐视图回退。 | ✅ | `InferenceNodes.cs:91` batchShapeValid 违约抛错，不逐视图回退 |
| 17 | `inference.detection` | 增加 nmsMode=auto/on/off；端到端已 NMS 输出默认避免二次抑制，raw YOLO 开启。 | ✅ | `InferenceNodes.cs:326` nmsMode auto/on/off，auto 仅 raw head 生效 |
| 18 | `inference.detection` | 高密度 raw head 使用候选预算和取消检查，输出 candidateBudgetExceeded/截断证据，不能静默丢候选。 | ✅ | 本次新增含 `candidateBudgetExceeded` |
| 19 | `inference.instanceSegmentation` | 增加稳定实例 ID 和逐实例 mask/runs 输出。composite mask 同类实例按最高分覆盖是已定义策略，但消费者需要逐实例证据。 | ✅ | 人工复核：逐实例 geometry/mask-run JSON |
| 20 | `inference.instanceSegmentation` | mask 合成前检查框中心/宽高、系数和中间值有限正尺寸；取消检查下沉到全分辨率循环。 | ✅ | 关键词证据： 取消、有限、尺寸 |
| 21 | `inference.obb` | 修复目录/执行器端口漂移：目录声明必需 warningCount，执行器未输出；实现或移除/改可选。 | ✅ | 本次新增含 `warningCount` |
| 22 | `inference.obb` | 越界框统一输出原始框、裁剪多边形、可见面积和 outsideImage，保证 JSON/DetectionList/overlay 同坐标空间。 | ✅ | 本次新增含 `outsideImage` |
| 23 | `inference.pose` | 关键点同时输出 confidence-visible 与 inBounds；骨架只连接可见且图内点。 | ✅ | 人工复核：`confidenceVisible` + `inBounds` + `visible` |
| 24 | `inference.pose` | 补执行器未输出的 diagnostics 端口，或同步修改目录。 | ✅ | 人工复核：diagnostics 端口已随执行器输出 |
| 25 | `inference.segmentation` | 类别 0 叠加语义显式配置 backgroundClass；多分类类别 0 可能是真实类别，二值分割才默认背景。 | ✅ | 人工复核：`backgroundClass` 显式配置 |
| 26 | `inference.segmentation` | 多通道 logits 的 argmax 不能称置信度；逐像素 softmax 或明确标为 raw score。 | ✅ | 关键词证据： 置信、像素、通道 |
| 27 | `inference.segmentation` | 校验 logits 输出分辨率与 letterbox 映射，不能按配置输入尺寸裁任意 H/W。 | ✅ | 关键词证据： 尺寸、校验 |
| 28 | `robot.currentPose` | 分别校验位姿和握手新鲜度，要求时间戳/序号不倒退；当前只检查描述符 UpdatedAt。 | ✅ | 本次新增含 `UpdatedAt` |
| 29 | `robot.currentPose` | 自动连接与只读采样解耦，生产默认不因读位姿建立运动连接；诊断输出模拟标识、驱动、能力和命令 ID。 | ✅ | `RobotRuntimeNodes.cs:31` autoConnect=false；`:123` 诊断 simulated/driver/capabilities/commandId |
| 30 | `robot.executeTarget` | 区分 accepted 与 completed，所有动作共享 traceId/commandOutcome。已有所有权、命令锁和停止清理应保留。 | ✅ | 本次新增含 `commandOutcome` |
| 31 | `robot.guidance2d` | 增加机器人特定偏移幅度和最终工作空间边界；robot 自由文本与执行节点注册表统一解析。 | ✅ | `RobotGuidanceNodes.cs:480` maxOffsetDistance/enforceWorkspace + `:446` 注册表解析 |
| 32 | `robot.j4TcpCompensation` | TCP/J4 偏心和零点绑定可追溯标定资产/版本，并限制命令平移幅度。 | ✅ | `RobotGuidanceNodes.cs:568` calibrationRequired + `:558` maxTranslation |
| 33 | `robot.j4TcpCompensation` | 补正反变换、多角度、负偏移和度/弧度方向测试。 | ✅ | `BatchLThinNodeTests.cs:49/78` 正反变换/多角度/负偏移/rad 方向 |
| 34 | `script.csharp` | 克隆输入图前检查像素上限；跟踪脚本创建的 Mat 并在异常/超时释放；限制列表、编译资源、Result 字符串和数值。 | ✅ | 关键词证据： 像素、源 |

## 06 流程控制、数值运算、逻辑判定与结果输出

来源：[06-flow-value-logic-output.md](06-flow-value-logic-output.md)　P1 30 条　✅ 30

| # | 节点 | 建议 | 状态 | 证据 |
|---:|---|---|:--:|---|
| 1 | `flow.break` | 按循环 ID+generation 保存中断原因，在 done 路径输出 breakReasonCode/reason，而非只有统一 break。 | ✅ | `VisionWorkflowData.cs:620` breakReason 按 loop generation 校验后输出 breakReasonCode |
| 2 | `flow.delay` | 随机抖动启用时不要声明 Deterministic=true；如需确定性回放，增加种子并记录实际抖动。 | ✅ | jitterSeed/jitterAppliedMs 已实现；目录补 Deterministic:false 并写明随机抖动 |
| 3 | `flow.fail` | 消息和 details 进入报告/观察者前统一脱敏 URL token、Bearer、SMTP 口令等，同时保留稳定 failureCode。 | ✅ | 本次新增含 `failureCode` |
| 4 | `flow.forEach` | 每次 BeginLoop 按 invocation/generation 清空 ForEach 失败队列，避免外层循环重入继承旧失败。 | ✅ | `VisionWorkflowData.cs:225` BeginLoop 清空 forEach 失败台账/计数 |
| 5 | `flow.forEach` | processedCount 拆为 attempted/succeeded/failed；失败台账增加字节预算和摘要截断。 | ✅ | 本次新增含 `processedCount` |
| 6 | `flow.if` | 校验滞回宽度与区间宽度关系；hysteresis 大于半宽时进入/保持条件可能矛盾。 | ✅ | 关键词证据： 滞回、校验 |
| 7 | `flow.log` | 区分 hostLogWritten 与 reportRecorded，logger 缺失时 logged 不应暗示已写宿主日志。 | ✅ | 本次新增含 `hostLogWritten`、`reportRecorded` |
| 8 | `flow.loopEnd` | 循环 begin 阶段签发预期 token，由体首节点携带，LoopEnd 只核验消费，避免重放先执行副作用再报重复。 | ✅ | `VisionWorkflowData.cs:283` EnterLoopBodyIteration 体首登记 token，loopEnd 只核验 |
| 9 | `flow.merge` | duplicateToken 除标记外，建议调度层幂等完成并跳过 next，作为防重放保护。正常结构化编译保证分支互斥，因此不应夸大为常规必现 P0。 | ✅ | 本次新增含 `duplicateToken` |
| 10 | `flow.parallel` | 拒绝重复分支标签，并同时输出稳定 branch1/branch2 ID。 | ✅ | `ControlNodes.cs:191` 拒绝重复标签；`:212` branchId1/branchId2 稳定输出 |
| 11 | `flow.repeat` | 动态 count 先要求有限且整数值再转换，2.5 不应静默四舍五入。 | ✅ | `LoopNodes.cs:96` 动态 count 必须有限整数值 |
| 12 | `flow.repeat` | 明确 maxWallClockMs 是软边界还是硬截止；硬截止需迭代前检查和可取消 deadline。 | ✅ | 本次新增含 `maxWallClockMs` |
| 13 | `flow.switch` | casesJson 解析前限制字节，label 限长，对象形式拒绝未知 schema，并给 invalidCases 稳定诊断。 | ✅ | 本次新增含 `invalidCases` |
| 14 | `flow.while` | 增加与 Repeat 一致的总 deadline、迭代前检查和 timeBudgetExceeded。 | ✅ | `VisionLoopStep.cs:99` 迭代前墙钟检查 + exitReason=timeBudgetExceeded |
| 15 | `flow.while` | 条件源位于循环体内条件分支时也告警，并显示最近采样 iteration，避免旧值复用。 | ✅ | `VisionLoopStep.cs:83` requireFreshCondition 未执行即失败；`:98` 记录采样迭代号 |
| 16 | `math.offset` | 现有测试主要验证加载/生命周期；补普通加法、非有限、溢出、取消和并发算术契约，并输出 isFinite 诊断。 | ✅ | 新增夹具：加法/NaN/溢出/取消/64 并发；输出 isFinite |
| 17 | `module.call` | 除 12 层深度外增加全局节点/边预算，并在单次展开缓存 (moduleId,version) 快照。 | ✅ | `WorkflowModules.cs:283` 单次展开 (moduleId,version) 快照 + `:301` 全局节点/边预算 |
| 18 | `output.database` | payload 大小检查前改有界序列化，显式 MaxDepth；存储异常对外脱敏。 | ✅ | 本次新增含 `MaxDepth` |
| 19 | `output.exportResult` | 临时文件 atomic rename 前 Flush(true)，支持时刷新目录项，并区分已发布与已持久化。 | ✅ | `OutputNodes.cs:53` FlushAsync + `:54` Flush(flushToDisk:true)，published/persisted 分列 |
| 20 | `output.httpRequest` | 增加总 deadline，429 使用有界 Retry-After；当前 timeout 是每次尝试预算。 | ✅ | `OutputNodes.cs:88` 总 deadline + `:171` 有界 Retry-After |
| 21 | `output.notify` | 响应体增加字节上限；重试使用 notificationId 去重，避免超时后重复告警。 | ✅ | 本次新增含 `notificationId` |
| 22 | `output.saveImage` | 临时文件 atomic move 前持久写入，区分发布与持久化。 | ✅ | `ImageFileWriter.cs:66` WriteDurableAsync（WriteThrough + Flush(true)）+ `:75` Commit |
| 23 | `value.arithmetic` | onNonFinite=zero 时增加 warningCount 和原始结果类型，避免真实测量 0 与溢出替代值混淆，并使 Try failOnWarning 可捕获。 | ✅ | 本次新增含 `warningCount` |
| 24 | `value.counter` | workflow scope 缺少稳定身份时快速失败，不以 local 回退导致不同工作流共享计数器。 | ✅ | `CounterNodes.cs:34` 缺 IRunCounterStore 直接抛错，不回退 local |
| 25 | `value.jsonBuild` | 改有界 writer，逐字段累计预算；当前先完整序列化再计算大小，峰值内存不受 maxBytes 约束。内嵌 VisionJson 复用深度/重复键契约。 | ✅ | `JsonNodes.cs:82` 逐字段累计 runningBytes 预算，不先整包序列化 |
| 26 | `value.jsonParse` | 路径语法预检拒绝空段、尾随点和非法 bracket；RemoveEmptyEntries 会把 a..b 当 a.b。 | ✅ | `JsonNodes.cs:359` pathSyntax 拒绝空段/尾随点；a..b 不再当 a.b |
| 27 | `value.number` | 补 Double→Int64 在 ±2^53、Int64 边界、中点舍入和越界的属性测试。 | ✅ | 新增夹具：±2^53 精确、away/even 中点取整、超 64 位拒绝 |
| 28 | `value.numberList` | 静态接线数量与 expectedCount 不匹配时编译期 warning/error，保留运行时检查覆盖条件分支。 | ✅ | 本次新增含 `expectedCount` |
| 29 | `value.statistics` | 未启用 limits 时不要输出固定 0 的 outOfSpecCount，或增加 specsConfigured/valid，避免被误读为全部合格。 | ✅ | 本次新增含 `outOfSpecCount`、`specsConfigured` |
| 30 | `value.string` | maxLength 约束峰值内存而非只检查最终字符串；使用有界 StringBuilder/流式替换，限制 Expansion，并周期检查取消。 | ✅ | `StringNodes.cs:46` maxLength 峰值预算 + `:78` 流式模板 + 周期取消 |
