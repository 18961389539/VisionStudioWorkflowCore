# 01 图像采集、图像处理与标定节点改进建议

覆盖 47 个节点。优先级：P0 正确性/安全/数据损坏，P1 可靠性/性能/可诊断性，P2 体验/维护。所有路径均相对于仓库根目录。
> **P1 收口状态（2026-11-30 复核）**：
> P1 51 条 → ✅ 已复核 48 · 🟡 未闭环 3。
> 逐条状态与证据见 [07-p1-status-matrix.md](07-p1-status-matrix.md)。
> **P2 收口状态（2026-11-30）**：P2 1 条 → ✅ 已闭环 1；证据见 [08-p2-status-matrix.md](08-p2-status-matrix.md)。














## 图像采集

### `image.acquire` — 采集图像
- **P1｜建议**：为回放解码增加文件体积、解码像素数和尺寸预算；损坏文件与解码失败返回稳定原因码。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CameraNodes.cs:19-33` 的回放路径直接解码；`backend/tests/VisionStudio.Engine.Tests/ReplayInputAuthorizationTests.cs:56-80` 仅覆盖小图。
- **验收**：超大尺寸、压缩炸弹和截断 PNG 在原生解码前或解码后立即拒绝，且不泄漏 Mat。

### `frameset.image` — 帧组取图
- **P1｜建议**：输出选中相机前校验整个 FrameSet 的成员键、元数据、序列号、空图和 skew 有限性，并增加 `memberValidation` 诊断。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CameraNodes.cs:357-378` 仅检查选中成员；`backend/tests/VisionStudio.Engine.Tests/Camera/FrameSetWorkflowTests.cs:17-33` 只覆盖正常路径。
- **验收**：未选成员损坏时明确指出相机 ID；正常 FrameSet 仍保持零克隆和同一图像引用。

### `image.load` — 加载图像
- **P0｜建议**：所有目录模式跳过并拒绝重解析点；普通文件和目录枚举结果重新经过授权边界校验，防止授权目录内链接指向外部。
- **P1｜建议**：在文件字节限制之外增加解码像素预算，避免小体积高分辨率图片耗尽内存。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageLoadNode.cs:66,109,125-126,161-166,245-253`。
- **验收**：文件符号链接和目录联接不能越界读取；超像素预算图片返回稳定错误；正常目录顺序不变。

### `camera.syncCapture` — 同步采集
- **P1｜建议**：用统一所有权作用域管理已采集 FrameSet，确保最少相机数、skew、容差和分组门限失败时释放全部图像；校验字典键与 `CameraId` 一致。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CameraNodes.cs:220-265,308-320`。
- **验收**：使用可追踪释放的假图像触发各失败门限，每张图恰好释放一次；键与元数据不一致时拒绝。

### `image.synthetic` — 合成测试图像
- **P1｜建议**：增加总像素预算和并行执行上限；当前 16384 单轴上限仍允许约 2.68 亿像素。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/OpenCvNodes.cs:27-43,151-159`。
- **验收**：超预算在分配前失败；固定种子、样本和放置模式下像素及元数据逐字节一致。

## 图像处理

### `image.bilateral` — 双边滤波
- **P1｜建议**：小 ROI 采用“ROI 加 halo 裁剪计算，再合成”，并增加输入像素预算。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessGapNodes.cs:269-295` 仅用掩膜合成；`backend/src/VisionStudio.Algorithms/PreprocessEnhancementAlgorithms.cs:94-106` 对全图滤波。
- **验收**：裁剪与全图结果一致；ROI 外逐字节不变；超预算在滤波前失败。

### `image.channel` — 通道提取
- **P1｜建议**：显式限制输入通道为 1/3/4，拒绝 2 通道等不支持格式，而不是全部按彩色处理。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessNodes.cs:106-123,156-169`。
- **验收**：2 通道返回 `unsupportedChannelCount`；BGRA 的 alphaIgnored 和 HSV 折叠范围保持正确。

### `image.channelMix` — 通道混合
- **P1｜建议**：明确 `channels` 表示输入还是输出通道；输出始终单通道时增加 `inputChannels/outputChannels`。
- **P1｜建议**：校验权重和偏移在 float32 中的可表示范围，避免有限 double 转 float 后变 Inf 并静默饱和。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessGapNodes.Color.cs:384-408,446`；`backend/src/VisionStudio.Algorithms/PreprocessEnhancementAlgorithms.cs:208-218`。
- **验收**：BGR 输入明确报告输入 3、输出 1；超大权重返回参数错误；既有 Rec.601 结果不变。

### `image.clahe` — CLAHE 局部对比度增强
- **P1｜建议**：公开实现审查范围内未发现明确缺陷；补边界 ROI、tile 等于 ROI 尺寸、Lab 往返和常量图的黄金测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessGapNodes.cs:41-54`；`backend/src/VisionStudio.Algorithms/PreprocessEnhancementAlgorithms.cs:13-55`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Preprocess/PreprocessGapNodeTests.cs:102-128`。
- **验收**：边界 ROI 无块状错位；彩色 ROI 外像素不变；常量图不产生非有限值。

### `image.colorConvert` — 色彩空间转换
- **P1｜建议**：补 HSV 0°/360° 环绕、D65 Lab 已知色值、灰度复制和 BGRA alpha 忽略的数值黄金测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ColorEnhancementNodes.cs:22-54`；`backend/tests/VisionStudio.Engine.Tests/Contracts/NodePolicyContractTests.cs:36-55`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchRaise71ScoreFloorTests.cs:24-37`。
- **验收**：标准红、灰和环绕色相与参考实现误差受限；诊断准确记录输入色序。

### `image.crop` — 图像裁剪
- **P1｜建议**：补 BGRA、16 位和 float32 的掩膜复制、坐标原点逆变换及输出所有权测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageTransformNodes.cs:43-80`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch2ImageNodeTests.cs:267-337`。
- **验收**：各支持位深下 `roiMask` 与 `croppedRoi` 一致；`cropOrigin + transform` 可还原源坐标；释放输入后输出仍可读。

### `image.convolve` — 自定义卷积
- **P1｜建议**：禁止仅一个锚点为 `-1` 的混合配置，或分别解析缺省坐标；当前任一坐标为 -1 会导致两个坐标同时回退中心。
- **P1｜建议**：为 16 位和 float32 补充饱和与非有限值统计。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FrequencyFilterNodes.cs:81-89,108-119`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Preprocess/FrequencyFilterNodeTests.cs:16-76`。
- **验收**：`anchorX=-1,anchorY=2` 不静默变为 `(1,1)`；高低饱和像素数和裁剪量可核对。

### `image.depthScale` — 位深缩放
- **P1｜建议**：将溢出保护扩展到所有映射；上采样配合大 scale/offset 同样可能裁剪。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessGapNodes.Color.cs:268-295`；`backend/tests/VisionStudio.Engine.Tests/Nodes/P0ImageContractTests.cs:55-75`。
- **验收**：8→16 大 scale 不静默饱和；`fail/saturate` 对升降位深一致；统计按像素计数。

### `image.distanceTransform` — 距离变换
- **P1｜建议**：补全前景、全背景、单像素和贴边对象测试，并明确无可达零像素时的输出语义。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageGeometryNodes.cs:267-310`；`backend/src/VisionStudio.Algorithms/ImageGeometryAlgorithms.cs:101-131`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchImageGeometryTests.cs:124-162`。
- **验收**：空/满掩膜和 1×1 输入返回有限值及明确诊断；贴边比例与手算一致。

### `image.fftFilter` — 频域滤波（FFT）
- **P1｜建议**：在掩膜模糊和 `keepDc` 后重新计算通过率与空掩膜判定，避免诊断基于原始掩膜。
- **依据**：`backend/src/VisionStudio.Algorithms/FrequencyFilterAlgorithms.cs:45-48,122-131`；`backend/src/VisionStudio.Engine/Nodes/FrequencyFilterNodes.cs:243-258`。
- **验收**：1×N 高通且 keepDc=true 不误报空掩膜；`maskPassRatio` 等于最终增益大于零的频谱比例。

### `image.fuse` — 多帧融合
- **P1｜建议**：对 FrameSet 增加最大成员数和总输入像素预算；8 路上限目前只约束独立图像端口。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageFuseNode.cs:16,49-66,97-108`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/P1CompletionNodeTests.cs:167-186`。
- **验收**：超成员数或总像素预算在克隆前拒绝；排序、均值和诊断保持不变。

### `image.gradient` — 梯度幅值与方向
- **P1｜建议**：对 float32 输入增加 NaN/Inf 预检，防止非有限像素经 Sobel 扩散后仍发布成功。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageGeometryNodes.cs:32-48`；`backend/src/VisionStudio.Algorithms/ImageGeometryAlgorithms.cs:29-53`。
- **验收**：单个 NaN 返回 `nonFiniteInput`；正常图的幅值、P99 和方向图不变。

### `image.filter` — 图像滤波
- **P1｜建议**：合并而非覆盖内部诊断，保留实际 sigma、sigmaY 规则、边界类型和 ROI。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessNodes.cs:256-261,348-357`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchRaise7274Tests.cs:75-78`。
- **验收**：最终诊断可还原 `sigmaY=0`、非默认 borderType 和 ROI 场景的实际参数。

### `jlvision.imageOp` — 图像算子
- **P1｜建议**：对 `asin/acos` 等 UnitReal 算子实际检查 `[-1,1]`，而不只检查 CV_32F。
- **P1｜建议**：为图片生成和 changeFormat 增加输出像素预算，避免 32768 尺寸导致超大分配。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionOperatorNodes.cs:43-49`；`backend/src/VisionStudio.Algorithms/JlImageOperations.cs:123-145,203-208`；`backend/src/VisionStudio.Engine/OperatorParameterForms.cs:113-115`。
- **验收**：越界实数图和超大生成尺寸在原生调用前拒绝；合法算子表面测试继续通过。

### `image.qualityMetrics` — 图像质量指标
- **P1｜建议**：区分全图与 ROI 无效像素数，使 `invalidPixelCount` 与指标分母使用同一统计域。
- **P1｜建议**：为 UInt16 增加有效位深/动态范围参数，避免 12/14 位数据固定除以 257。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessGapNodes.Color.cs:161-178,182-192`。
- **验收**：ROI 外 NaN 不改变 ROI 指标；12 位满量程不被误判低对比度；计数定义明确。

### `jlvision.restoration` — 图像修复与复原
- **P1｜建议**：为迭代修复增加时间/迭代预算和取消检查，并在输出前验证有限值。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedImageNodes.cs:250-268`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:218-235,280-299`。
- **验收**：取消及时终止长迭代；非有限输出返回 `invalidRestorationResult`；PSF 能量归一化回归通过。

### `image.stitch` — 图像拼接
- **P1｜建议**：增加输出全景像素预算，并限制失败后配对诊断的重试成本。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageStitchNode.cs:37-39,106-128`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Preprocess/OpenCvExtraNodeTests.cs:132-156`。
- **验收**：病态几何的超大 panorama 在发布前拒绝；失败诊断耗时受限且保留 OpenCV 状态码。

### `jlvision.surface` — 灰度表面重建
- **P1｜建议**：输出前检查高度场/着色图有限值，并增加积分残差、零高度比例或相对高度范围诊断。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedImageNodes.cs:294-323`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:262-278`。
- **验收**：梯度不闭合或原生异常结果返回稳定错误；正常输出保持 relativeHeight/relative 契约。

### `image.flip` — 镜像翻转
- **P2｜已闭环**：统一空图策略：`passthrough` 当前生成保留源类型的 1×1 哨兵图，而目录承诺 1×1 8 位图；应明确 sentinel 或返回真正空图。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageGeometryNodes.cs:89-113`；`backend/src/VisionStudio.Engine/Catalogs/ImageProcessing/ImageGeometryCatalog.cs:45-48`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchImageGeometryTests.cs:59-70`。
- **验收**：16 位空输入的类型与目录一致；输出宽高与 Mat 一致。

### `image.morphology` — 形态学处理
- **P1｜建议**：落实或移除未使用的 `inputMode`；越界 iterations 不应静默钳制。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessNodes.cs:371-396`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchRaise7274Tests.cs:56-68`。
- **验收**：binary/gray 产生可验证差异，或兼容参数被明确拒绝；越界迭代返回错误。

### `image.denoise` — 非局部均值降噪
- **P1｜建议**：`h=0` 且彩色 `hColor=0` 时直接返回 owned 原图；增加像素预算和 ROI 裁剪计算。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageDenoiseNode.cs:46-59,72-92`；`backend/src/VisionStudio.Engine/Catalogs/ImageProcessing/OpenCvExtraCatalog.cs:66-67`。
- **验收**：零强度与输入逐字节一致且不调用滤波；小 ROI 不因大图超时。

### `image.contrastNormalize` — 对比度归一化
- **P1｜建议**：补尾百分位、常量图、`outputMin=outputMax` 和 BGRA 灰度化契约测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ColorEnhancementNodes.cs:489-515`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchRaise71ScoreFloorTests.cs:41-55`。
- **验收**：百分位与独立直方图一致；常量图按策略处理；输出始终 owned 8 位单通道图。

### `image.illuminationNormalize` — 光照归一化
- **P1｜建议**：覆盖 1 像素宽高、偶数窗口钳制、常量边框和全黑图。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ColorEnhancementNodes.cs:542-578`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/ColorTextCatalog.cs:43-48`。
- **验收**：极小图无非法 BoxFilter；全黑图输出有限；targetMean=0 保持全零语义。

### `image.perspective` — 透视矫正
- **P1｜建议**：`validRegion` 应由源有效区域经单应变换后与输出画布求交，而不是固定整个输出矩形。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageTransformNodes.cs:530-562`。
- **验收**：源角点部分在图外时，投影自图外的像素不被标为有效；图像与区域逐像素一致。

### `image.polarUnwrap` — 极坐标展开
- **P1｜建议**：显式半径越界时输出有效掩膜和越界比例；当前 Remap replicate 会外推边界值。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessGapNodes.cs:149-186`；`backend/src/VisionStudio.Algorithms/PreprocessEnhancementAlgorithms.cs:63-89`。
- **验收**：圆环完全在图内时有效率 1；越界区域准确掩膜；自动半径仍限制在图内。

### `image.resize` — 图像缩放
- **P1｜建议**：区分未指定与非法值；负数、零和不可解析字符串当前会被当作未指定。
- **P1｜建议**：增加输出总像素预算，避免 16384×16384 合法组合造成超大分配。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageTransformNodes.cs:411-425,440-448`。
- **验收**：`-1/0/"bad"` 返回参数错误；真正缺省继承源尺寸；超预算在 Resize 前拒绝。

### `image.rotate` — 图像旋转
- **P1｜建议**：增加空图检查和扩展后像素预算；大角度先归一化以减少精度漂移。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageTransformNodes.cs:461-490`。
- **验收**：空输入明确失败；超预算在分配前拒绝；0/90/180° 和超大角度与参考实现一致。

### `image.sharpen` — 图像锐化
- **P1｜建议**：补 `amount=0` 恒等性、maxOvershoot 正负边界和噪声放大告警测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ColorEnhancementNodes.cs:602-632`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/ColorTextCatalog.cs:49-53`。
- **验收**：零强度灰度结果与输入一致；裁剪计数与实际一致；彩色转灰度被明确诊断。

### `image.threshold` — 单阈值分割
- **P1｜建议**：补阈值等于像素值、12/14 位、空 ROI 和 Otsu 常量图测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/OpenCvNodes.cs:340-399`；`backend/src/VisionStudio.Engine/Nodes/PreprocessNodes.cs:551-601`。
- **验收**：等值像素处理符合 OpenCV；前景比例以 ROI 为分母；空 ROI 不进入直方图。

### `jlvision.threshold` — 阈值与区域分割
- **P0｜建议**：为 regionGrowing 栅格增加平方像素预算；同一 count 用作两维且目录上限达 100000。
- **P1｜建议**：按算子校验 low≤high、正奇数局部窗口、第二图尺寸/类型一致等关系。
- **依据**：`backend/src/VisionStudio.Algorithms/JlThresholdOperations.cs:39-52`；`backend/src/VisionStudio.Engine/Nodes/JLVisionThresholdNode.cs:25-67`；`backend/src/VisionStudio.Engine/Catalogs/JlVision/JlVisionOperatorCatalog.cs:251`。
- **验收**：超大栅格在原生调用前拒绝；非法参数返回稳定错误。

### `image.undistort` — 畸变校正
- **P1｜建议**：复用同一去畸变映射生成图像和有效掩膜，避免对白图重复计算；校验原生参数全部有限且模型匹配。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CalibrationAdvancedNodes.cs:235-247,269-281`。
- **验收**：掩膜与一次映射一致；NaN 参数在调用前拒绝；耗时显著下降。

### `image.warpAffine` — 仿射变换图像
- **P1｜建议**：补半像素平移、非均匀缩放、反射和极小缩放联合测试，验证图像与 validRegion 的像素中心约定一致。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:9-37,184-217`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/AlignmentRegionNodeTests.cs:91-101,119-129`。
- **验收**：半像素无系统偏移；有效区域与变换一致；近奇异矩阵拒绝。

### `image.whiteBalance` — 白平衡
- **P1｜建议**：补零通道均值、whitePatch 百分位、preserveBrightness 二次钳制和 estimateOnly 测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/PreprocessGapNodes.Color.cs:37-74`；`backend/src/VisionStudio.Algorithms/PreprocessEnhancementAlgorithms.cs:109-175`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Preprocess/PreprocessGapNodeTests.cs:199-264`。
- **验收**：全黑图明确错误；manual/estimateOnly 不意外修改图像；诊断增益等于实际增益。

## 标定

### `calibration.handEye2D` — 二维手眼标定
- **P0｜建议**：默认在 `converged=false` 时拒绝发布 transform，或要求显式 `allowUnconverged`。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CalibrationAdvancedNodes.cs:361-402,465-491` 仅记录收敛状态并检查有限性。
- **验收**：停滞/持续拒绝步长时默认不发布；显式放行时诊断包含未收敛和迭代数。

### `calibration.handEye3D` — 三维手眼标定
- **P1｜建议**：为离群剔除增加求解次数和墙钟预算；1000 样本、1000 次移除上限可能触发约 50 万次求解。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/HandEye3DCalibrationNode.cs:52-63,89-130`；`backend/tests/VisionStudio.Engine.Tests/Calibration/HandEye3DNodeTests.cs:143-153`。
- **验收**：超预算返回 `solverBudgetExceeded`；正常样本结果不变；取消及时终止。

### `jlvision.worldPlane` — 标定平面映射
- **P1｜建议**：统一地图指纹算法：生成哈希 `calibration + "\n" + pose`，applyMap 却只哈希 calibration，导致合法地图校验失败。
- **P1｜建议**：有效掩膜构建与计数向量化并支持取消，避免 100MP 地图逐像素重复扫描。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedImageNodes.cs:86-98`；`backend/src/VisionStudio.Algorithms/JlPlaneMapContract.cs:14-21,41-61`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:302-318`。
- **验收**：相同标定和版本 applyMap 成功，修改标定/位姿拒绝；大地图计数可取消且结果不变。

### `calibration.cameraIntrinsics` — 相机内参标定
- **P1｜建议**：发布前验证相机矩阵、畸变系数和原生参数全部有限，并检查焦距/主点合理范围。算法已拒绝非有限 RMS，不应再误报为 NaN RMS 绕过门限。
- **依据**：`backend/src/VisionStudio.Algorithms/JLVisionCalibration.cs:55-58,105-109`；`backend/src/VisionStudio.Engine/Nodes/CalibrationAdvancedNodes.cs:124-128,181-208`。
- **验收**：异常焦距/主点或原生 NaN 不输出 calibrationJson；正常内参与去畸变联动回归通过。

### `calibration.charuco` — ChArUco 标定板检测
- **P1｜建议**：对齐最少角点与内参标定 6 点下限，或对 3–5 点视图返回 insufficient-for-intrinsics 警告。
- **P1｜建议**：显式校验并转换检测器支持的图像位深。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CharucoBoardNode.cs:33-53,134-167`；`backend/src/VisionStudio.Engine/Nodes/CalibrationAdvancedNodes.cs:51-52`。
- **验收**：3–5 点视图不被静默视为完整可用；16 位输入有明确支持/拒绝说明。

### `calibration.conveyor` — 传送带跟踪换算
- **P0｜建议**：发布 compensatedPosition 前检查位置与补偿量有限；极小 countsPerUnit 可导致 Inf 仍通过方向门限。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ConveyorCalibrationNode.cs:78-81,111,135-143,157-160`。
- **验收**：极小比例返回 `nonFiniteTarget`，targetAllowed=false；正常单位换算不变。

### `calibration.detectBoard` — 标定板点阵检测
- **P1｜建议**：rejectWeakViews 时让 `found` 表示“已接受并追加”，与 ChArUco 一致；可另加 candidateFound。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CalibrationBoardNode.cs:107-158`；`backend/src/VisionStudio.Engine/Nodes/CharucoBoardNode.cs:186-205`。
- **验收**：弱视图拒绝时 found=false、accepted=false，累计视图不变。

### `calibration.dualCameraExtrinsics` — 双相机外参标定
- **P1｜建议**：姿态平均识别离群对后应剔除并重新平均，或明确拒绝；当前低于离群比例门限的异常值仍拖动均值。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DualCameraExtrinsicsNode.cs:95-104`；`backend/tests/VisionStudio.Engine.Tests/Calibration/DualCameraExtrinsicsTests.cs:155-176`。
- **验收**：少量离群对被剔除并输出 inlierPairIndices，或拒绝；干净数据均值不变。

### `calibration.planar` — 平面标定
- **P1｜建议**：反序列化后逐项检查 null 和坐标幅值，将空 pair、溢出和共线点转换为稳定参数错误。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CoordinateNodes.cs:165-179,210-226`。
- **验收**：`[null]`、超大有限坐标和共线点均不触发 NullReference；正常残差和 RMSE 不变。

## 本组覆盖

47/47，每个节点恰好一个条目。主要审查了 `backend/src/VisionStudio.Engine/Nodes` 下采集、预处理、图像几何/变换、融合、拼接、色彩、JLVision 和标定实现，以及 `backend/src/VisionStudio.Algorithms` 对应算法与 `backend/tests/VisionStudio.Engine.Tests` 相关测试。
