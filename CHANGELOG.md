# 变更日志

按版本记录**对现场有影响**的变更：新增能力、行为变更、升级注意、回滚注意。纯内部重构不逐条列。

约定：

- 每次发布前新增一节，标题 `## <version> - YYYY-MM-DD`，版本必须与
  `backend/src/VisionStudio.Api/VisionStudio.Api.csproj` 的 `<Version>` 一致
  （`scripts/static-audit.py` 会校验，版本升了却忘写日志会直接红）；
- "升级注意"只写会让现场多做一步、或不做会出事的条目；
- 不写"修复若干问题"这类无法验证的措辞——现场要能据此判断"我是否受影响"。

## 未发布

### 新增

- **统一坐标契约**：所有坐标值统一携带 `x/y/z/frame/unit/timestamp/valid/uncertainty{sigmaX,sigmaY,sigmaZ}`；
  坐标系名称、单位、原点定义、轴方向与左/右手约定由 `VisionFrameContract` 定义一次，不再靠口头约定。
  `coordinate.point` / `coordinate.point3D` / `coordinate.pose` 新增时间戳（ISO-8601 UTC）、有效性、
  1σ 不确定度与可选坐标系定义 JSON 参数，并输出 `coordinateJson` / `frameContractJson`；
  坐标系间变换保留时间戳与有效性，并按变换 Jacobian 传播位置不确定度。`VisionRobotTarget2D`
  也携带同一组元数据，OpenAPI 中这些后加字段保持可选。
  **升级注意**：新增字段均为可选且有默认值，现有工作流与已编译插件无需改动；
  时间戳必须写 UTC（`Z` 或 `+00:00`），`valid=false` 只做标记，几何消费方需显式拒绝。

- **商业化工序示例**：`samples/commercial/` 提供 10 条可导入的完整工序（电子元件尺寸、注塑外观、五金缺陷、螺纹、胶路、吸尘器零部件、电池壳体、连接器、条码/OCR 追溯、多相机联合），每条带合成图像、参数说明、节点连接、预期结果、耗时预算、错误样本和现场注意事项。图像是与窗口对齐的合成件，不是产线照片。`CommercialRecipeTests` 会实际跑通合格件和错误件。
- **插件安全与生命周期加固**：插件安装与运行时加载共用同一份 DLL SHA-256 白名单
  （`data/plugin-trust/allowed-assemblies.json`，管理接口 `/api/plugin-assembly-allowlist` 增删改；
  `PluginPackages:RequireAssemblyAllowlist=true` 时对未登记 id 一律拒绝，默认 false 只约束已登记插件）。
  安装包元数据新增安装人（`InstalledBy`）与来源文件，安装接口从登录身份记录操作者；
  `.vspkg` 支持并交叉校验 `manifest.sha256` / `signature.sig` / `compatibility.json`，
  `plugin.deps.json` / `plugin.runtimeconfig.json` 存在时必须为合法 JSON，Packager 自动产出这些附加清单。
- **Plugin Worker 沙箱与资源预算**：每个 Worker 使用独立运行目录作为工作目录，默认剥离凭据类环境变量、
  默认拒绝网络地址；路径白名单只含插件包目录、运行目录与共享内存目录，额外放行由
  `PluginWorkers:SandboxAllowedRoots` / `SandboxAllowedHosts` 显式配置。新增单次执行托管分配上限
  （`MaxAllocatedBytesPerExecution`）、输出图像像素/字节与条目数预算，Windows Job Object 增加累计
  CPU 时间上限（`MaxCpuTimeMs`）。被取消或越预算的执行不再回传成功结果。
  运行状态/性能画像新增累计调用次数、失败次数与总耗时（滚动窗口 reset 不清零）。
  **升级注意**：现有包无需附加清单即可继续使用；开启白名单前必须先登记对应 DLL 哈希。
  插件若依赖"工作目录=宿主根目录"或任意网络/文件访问，需显式配置放行根目录/主机，否则会报沙箱拒绝。
- **条码质量分级补全 FPD/GN 与完整分级输出（`recognition.barcodeQuality`）**：新增网格不均匀性
  （GN：扫描线灰度中点穿越拟合均匀网格后取模块中心最大偏移/节距，阈值 A≤0.38 / B≤0.50 / C≤0.63 / D≤0.75）
  与固定图形损伤（FPD：`symbolType=auto/qr/dataMatrix` 按 QR 定位图形/时钟轨或 DataMatrix L 边/时钟轨的
  单元极性核对；generic 或识别不出时 `fpdApplicable=false`，不给假分数）。逐参数等级端口
  `scGrade/modGrade/anGrade/gnGrade/fpdGrade/decodeGrade` 与 `gradeReportJson` 结构化报告
  （值/单位/阈值/测量方法/近似声明 + 总评/覆盖与缺失清单）。MOD 仍为近似、UEC 与校准反射率仍缺失，
  输出仍叫"指示性等级"（standard=ISO/IEC 15415 indicative），不能替代认证合规报告。
- **match.feature 多目标匹配（`match.feature`）**：新增 `maxTargets`（默认 1，行为与旧版一致）。
  大于 1 时用多假设 RANSAC 逐目标提取（估一致变换 → 收内点 → 从匹配池剔除内点再估），
  输出 `targetCount` / `targetsJson`（逐目标位姿/变换/得分/包围盒）与逐目标 `detections`；
  x/y/angle/scale/pose/transformJson 恒为内点最多的目标。密集重复纹理或几十个实例仍建议
  `match.shape`（旋转训练 + 金字塔搜索），本节点为兜底。门限失败会终止后续假设并按单目标口径回报原因。
- **image.load 视频帧序列与基础 DNG 解码**：视频文件（mp4/avi/mov/mkv/m4v/wmv/webm）在文件模式按
  帧序列加载——`sequence`/`index` 选帧、`frameCount` 为容器总帧数、`indexPolicy`（fail/wrap）适用，
  文件模式对视频不再要求 index=0；目录/清单模式不枚举视频（清单模式加载视频直接报错）。
  基础 DNG（未压缩/PackBits TIFF-CFA、8/16 位、单采样条带）双线性去马赛克输出 8 位 BGR
  （16 位按项目统一 1/257 线性口径）；厂商私有裸流、压缩/平铺/多采样 DNG 带 `unsupported:*` 原因码拒绝，
  不静默出错图。扩展名白名单默认值加入 `.dng`。视频逐帧流式解码，不套 `maxMegabytes`
  （像素预算在解码帧上执行）；诊断新增 `decoder`（imdecode/dng-demosaic/video-frame）与 `videoFps`。
- **掩码预算可配与溢出策略（`region.fromMask` / `contour.fromMask`）**：`region.fromMask` 新增
  `minArea`（组件级滤噪）、`maxComponents` / `maxRuns`（可在 VisionRegion 硬上限 10000 / 1000000 内收紧）
  与 `overflowPolicy`（`fail` 默认原子失败；`keepLargest` 按面积从大到小保留到预算装下）。输出掩码改为
  按保留组件渲染，region / image / area 三者口径一致；`truncated` / `droppedComponents` / `droppedPixels`
  显式报告损耗。`contour.fromMask` 新增 `overflowPolicy`（`fail` 默认原子失败；`keepLargest` 按面积截断；
  `decimate` 对超 `maxPoints` 的轮廓均匀抽稀（保留首末点）后再按面积截断），`truncated` /
  `droppedContours` / `decimatedContours` 显式计数；被丢弃父轮廓的孔洞退化为无父（-1）。
  **升级注意**：默认参数下行为不变；`region.fromMask` 预算失败信息里的 `runCount` 改为总行程数
  （此前是触发上限那一刻的计数），依赖该字段做断言的配方需同步。

- **双相机外参标定诊断（`calibration.dualCameraExtrinsics`）**：配对列表输出时间差、帧号和两相机中的共享板姿态，并标记时间差、帧号或板姿态不一致的疑似错配（`syncPairDiagnosticsJson`）。结果除矩阵外同时给出 A→B 与 B→A 的平移轴、旋转轴和基线（`axisBaselineJson`，基线长度相同、轴向随相机坐标系变化）。`heldOutPairIndices` 把未参与拟合的同步板单独用于双视图重投影和尺度偏差检查（`stereoHeldOutReportJson`，可用 `maxHeldOutReprojectionPx` / `maxHeldOutScaleDeviation` 设门限）。`excludedPairIndices` 对比剔除前后的基线与残差；`supportReportJson` 给出逐对剔除影响，并标出只由少数配对支撑的簇，`rejectMinoritySupport` 开启后才会因此拒绝结果。旧工作流不填写这些参数时求解结果不变。标定向导新增「双相机外参」页，可直接查看上述列表和对比。

- **标定平面映射拆分为四个独立节点（`jlvision.worldPlaneDirect` / `jlvision.worldPlaneMap` /
  `jlvision.worldPlaneApply` / `jlvision.worldPlaneContour`）**：原 `jlvision.worldPlane` 单节点按
  `operator` 一分为四——直接映射、生成映射表、应用映射表、轮廓投影各自成为可单独放置的入口，
  直接映射与应用映射表各自声明固定的 `worldPlane` 坐标帧，轮廓投影输出物理平面坐标帧
  `world:{nodeId}:plane:{unit}`。**映射表封装为单一可校验引用 `mapRef`（`PlaneMap` 类型）**：
  行列映射与源尺寸、标定指纹、标定版本、行列 SHA-256 指纹同源绑定，应用映射表时逐一校验，
  行列取自不同来源、标定被换过或引用被篡改都会直接报错，不再出现三路 `mapRows`/`mapColumns`/
  `mapInfo` 错接还静默出图的情况。直接映射与应用映射表新增 `validMask` 有效掩膜输出与
  `validPixelCount`/`invalidPixelCount`/`validRatio` 统计。配置页新增平面网格预览：按当前平面单位
  绘制网格、叠加有效区（无效像素标注为「源图外」）并显示有效占比，同时明确区分**图像采样间距**
  （`pixelSize`，每个输出像素代表的平面长度）与**轮廓物理坐标**（轮廓输出的是平面单位下的实际坐标）。
  输出像素与视场联动预估：宽度×高度超过 80 MP 提示、超过 100 MP 直接拦截，并给出保持视场不变的
  像素间距与宽高调整建议。**升级注意**：保存的旧流程在打开时会按原 `operator` 自动迁移到对应新节点，
  原三路映射连线折叠为一条 `mapRef` 连线，旧 `operator` 参数不再保留；旧节点类型仍作为兼容别名存在。

- **多点拟合直线（`measure.fitLine`）新增拟合方法与几何可靠性诊断**：`fitMethod` 支持
  `tls`（普通总最小二乘）、`huber`、`tukey`（默认，沿用原 pair-consensus + JLVision TLS +
  MAD/Tukey 流程，旧工作流结果不变）、`ransac` 与 `theilSen`；可选 `points: PointList` 与
  `weights: NumberList` 输入（与 point1..point12 互斥，旧接口保留）。新增单位无关的
  `seedInlierThreshold` / `residualUnit`，旧 `seedInlierThresholdPx` 仍兼容；未设置时从点坐标
  噪声自动估计阈值并在诊断中记录单位与来源。新增几何门 `minSpan` / `maxError` /
  `maxOutlierRatio` / `minDirectionConfidence` / `maxConditionNumber`（失败仍保留拟合线与稳定
  `reason`），以及 `angleStdDev`（度）、`directionStdDev`（弧度）、`lineOffsetStdDev`、
  `positionStdDev`、`confidence`、`covarianceJson`、`effectivePointCount`、`supportSpan`、
  `conditionNumber`、`fitIterations`、`fitElapsedMs` 输出。结果叠加层区分内点（绿）、异常点
  （红）、拟合线、有效跨度、最大残差点、RMS 误差带和 95% 置信带。RANSAC/IRLS/Theil-Sen
  支持 `maxIterations` / `ransacConfidence` / `randomSeed` 与取消令牌检查。

- **相机内参标定可信度改进（`calibration.cameraIntrinsics`）**：新增传感器角点覆盖热图与边缘盲区报告（`coverageHeatmapJson`，含逐视图网格、边缘覆盖率与盲区单元坐标）；`heldOutViewIndices` 可把视图排除在拟合之外，仅用拟合模型计算中心/边缘分区残差（`heldOutReportJson`、`heldOutRms`/`heldOutCenterRms`/`heldOutEdgeRms`，可选 `maxHeldOutEdgeRms` 门限），`viewStats` 同步标记 `heldOut` 且最差/离群视图只在拟合集上统计；`compareCandidates` 在同一组视图上对比针孔/鱼眼/远心的误差与视场覆盖（`candidateComparisonJson`），仅报告、绝不自动替换所选镜头模型；`workingProfileJson` 记录工作模式、ROI/裁切、分辨率与镜头设置并写入 `calibrationJson`，内参资产发布前必须校验通过。标定向导相应增加覆盖热图/盲区、留出视图输入与分区残差、候选对比表和发布前工作配置表单及校验提示。旧工作流在未设置新参数时行为不变，但未记录工作配置的既有资产版本不能直接发布，需先补全工作配置并重新求解保存新版本。
- **ChArUco 标定板诊断增强（`calibration.charuco`）**：结果图新增叠加角点 ID、被板型检查跳过的
  ArUco 标记（红色 `SKIP M{id}`，`skippedMarkerCount` / `skippedMarkerIds`）和未覆盖/部分覆盖板区
  （整板轮廓投影 + 板区着色，`uncoveredCellCount` / `missingCornerIds`）。弱视图改为输出
  `failedChecks` 明细（每项含 id / severity: fail|warn / reason / actual / threshold / message；
  覆盖不足、模糊、角点数/标记数不足、板面不完整、共线、内参最少角点等逐项列出，不再只报第一个
  `qualityReason`），并把同一份失败项随视图写入 `calibrationDataJson` 的 `Quality` 字段。
  新增 `boardSpec`（打印尺寸、板型、预期角点/标记数）、`dictionaryFingerprint`（字典字节矩阵
  SHA-256）与 `boardFingerprint`，累计多视图前核对每张视图保存的板元数据与指纹，不一致直接报错；
  升级前落库的无指纹旧视图允许继续累计并计入 `legacyFingerprintViews`。
  新增 3 张边界回放样本（`charuco-5x7-specular.png` / `charuco-5x7-occluded.png` /
  `charuco-5x7-small-tilted.png`）与 `samples/test_images/charuco-replay-manifest.json` 录制清单
  （含 SHA-256，可配 `image.load` 的 `pathMode=manifest` 回放）。原有参数与 `found`/`quality` 语义不变。
- **标定板点阵检测诊断增强（`calibration.detectBoard`）**：结果图现在叠加全部原始候选点，
  最终行列点用 `r{行}c{列}` 编号标注；被剔除点为红色、`NearLimit` 点为黄色、缺失格位在预测位置
  画橙色 `?r{行}c{列}`。对称点阵新增可见原点确认（`O(r0c0)` + `col+` / `row+` 方向箭头），近等残差
  时固定采用同一绕序避免多张图行列方向相反，`directionAmbiguous` / `originConfirmed` 暴露确认状态。
  质量失败项改为逐项输出 `qualityIssues`（清晰度、X/Y 覆盖率、网格误差、角点完整性，每项含
  measured/limit/unit/guidance），内参标定向导的审核表新增「未通过项」列。新增输出端口
  `boardAnalysis`（逐候选状态、缺失格位、原点与轴向量）、`gridErrorPx`、`originConfirmed`。
  新增 3 张回放样本（近边缘 / 局部高光 / 半间距等距伪点）验证候选不会被误提交为标定视图。
  原有参数与 `found` / `accepted` 语义不变。
- **PP-OCR 文字识别插件（`recognition.ppocr`）**：以 WorkerProcess 隔离加载的插件包，内置
  PaddleOCR PP-OCRv3 mobile 的检测（DB）与识别（CTC）两个 ONNX 模型，纯 CPU 推理，不依赖
  Tesseract 语言包。节点输出 `text`（按阅读顺序换行拼接）、`found` / `count` / `confidence` /
  `lines`（每行含源图四点坐标的 JSON）/ `diagnostics`（det/post/rec 分段耗时），并在结果图上
  输出每行的四边形叠加。
  安装：`./scripts/install-ppocr-plugin.ps1`，随后重启 API 或在 Plugins 页面重新扫描。
  示例：`samples/plugins/ppocr-workflow.json`。
  **实测**（i9-12900K / 4 线程 / 960×640）：算法耗时 det 85–116 ms、rec 38 ms，合计 128–157 ms；
  端到端工作流 177–193 ms（含 Worker IPC 与节点框架）。首次执行含模型加载约 940 ms。
  **限制**：字典从识别模型 metadata（`character`）读取，换用未内嵌字典的导出需另行提供词表；
  不支持方向分类（0/180），竖排文本依赖裁剪阶段的旋转判断。
- **插件共享图像类型**：宿主与插件 Worker 的 `sharedTypes` 增加 `OpenCvSharp.Mat`。
  此前任何需要像素的插件都会拿到插件 ALC 自己那份 `Mat`，与宿主传入的图像类型身份不一致，
  表现为 `NativeImage is not Mat`。示例插件不碰图像，所以这个问题一直没暴露。

### 变更

- **match.template 掩膜计分图峰值修复（`scoreMapWeighting=templateMask`）**：OpenCV 掩膜归一化相关在
  滑窗内场景方差为零的退化位置（如模板盖在纯黑背景）返回 NaN/Inf，字节缩放后成为假的 255 峰，
  `scoreMapPeakX/Y` 会指向假位置。现按滑窗方差把退化位置清零并兜底清除非有限值，峰值只来自有定义的
  相关性（真实匹配位置）。使用 templateMask 加权且依赖 scoreMap 峰值坐标的流程行为变正确；
  canvas 加权路径不受影响。
- **jlvision 生成器算子拆分为独立节点（`jlvision.imageGen` / `jlvision.regionGen` / `jlvision.contourGen`）**：
  imageOp 的 genImageGrayRamp/genImageSurface*、regionOp 的 gen*（14 个）、contourOp 的 genCircle/genEllipse/
  genRectangle2/genCross/genContourPolygonRoundedXld 从万能节点拆出为无数据输入的生成器节点（沿用
  jlvision.dxf/worldPlane 拆分先例）。旧流程自动按 operator 分流迁移（分支参数保留；指向生成器节点的
  image/region/contour 输入边与 imageGen.transform 输出边剪除），非生成器算子留在原节点不受影响。
  万能节点的数据端口恢复无条件必填；regionOp 的 canvasWidth/canvasHeight 移到 regionGen（生成器画布显式给出，
  生成结果超出画布裁剪）；contourOp 的 Generated Frame/Unit 移到 contourGen。`genImageProto` 是模板式生成
  （输出尺寸跟输入图）仍留在 imageOp。生成器节点归入 Pipeline 执行侧；regionGen 的随机生成算子
  （genRandomRegion/genRandomRegions）标 Deterministic=false（重试得另一区域），原 regionOp 因此恢复确定性。
- **jlvision 万能算子节点表单契约修复与"高级/兼容入口"标记（`jlvision.imageOp` / `jlvision.regionOp` 等）**：
  生成器算子（imageOp 的 genImageGrayRamp/genImageSurface* 与 regionOp 的 gen* 共 17 个）不再要求
  输入图/区域——对应端口改为按算子条件必填，旧流程不受影响（只放宽）；`genImageProto` 是模板式生成
  （输出尺寸跟输入图）仍要求输入。regionOp 生成器新增 `canvasWidth`/`canvasHeight`（默认 1024×1024，
  连接 region 输入时画布仍随输入）。修复执行器消费参数（`maxOutputPixels`/`maxConditionDimension`/
  `contourOp.coordinateFrame/unit`）在配置表单里永不显示的缺陷。与 image.* / region.* / contour.*
  标准节点重复的算子（约 90 个）在 operator/feature 下拉里标注 "prefer X"（中文"推荐 X"），
  工具箱对万能节点搜索降权并加"高级"徽标；单步操作建议走标准节点（自带 ROI、像素预算与质量诊断）。
- **椭圆拟合（`measure.fitEllipse`）改为鲁棒拟合（行为变更）**：默认 `fitMethod=auto` 使用确定性
  RANSAC 种子 → Taubin 代数拟合 → 几何距离 Levenberg-Marquardt 精修（Huber/Tukey 损失），
  不再只做单次原生代数拟合；离群点由 `outlierThreshold`（0 为按数据尺度自动确定）标为
  `outlierCount` / `outlierPointIndicesJson`，并用红/绿预览内外点。新增弧诊断 `coverageDeg` /
  `maxAngularGapDeg` / `startAngleDeg` / `endAngleDeg` / `arcDirection`（以椭圆参数角计，图像坐标
  y 向下，递增为 cw）、轴门限 `minMajorAxis` / `minMinorAxis` / `minAxisRatio` / `maxAxisRatio`，
  以及中心/轴长标准差、2×2 协方差 JSON 与 `confidence`。轴语义固定为 `width >= height`、
  `axisRatio = width / height`、`angle` 为长轴方向并归一到 `[0,180)`；`minor/major >= nearCircleMinorRatio`
  （默认 0.98）时输出 `isNearCircle=true` / `angleValid=false` / `shape=circle-like`，
  `angleStdDev=90` 表示方向未定义，不再给出看似精确的近圆角度。
  **行为变更**：点数不足、重复点过多、近共线、病态或 NaN 结果现在返回 `found=false` 与稳定
  `reason`（`insufficient-points` / `duplicate-points` / `near-collinear` / `ill-conditioned` /
  `non-finite-result` / `axis-degenerate`），不再对点数不足抛异常；旧参数 `robustFit` 保留兼容但不再参与计算，
  `maxEccentricity` 作为 `maxAxisRatio = 1/sqrt(1-e²)` 的旧别名继续生效（显式设置 `maxAxisRatio` 时忽略）。
  镜头畸变不会在本节点内校正，需在上游使用 `image.undistort`；多候选椭圆仍由 `feature.ellipse` 提供。
- **畸变校正（`image.undistort`）尺寸映射改为显式声明（行为变更）**：此前只要输入图像与标定图像尺寸不同，节点一律按宽高比例缩放内参，整图缩放与居中裁切/相机 ROI 会产生相同的尺寸却对应不同的内参，图像看似正常但测量位置会偏。现在新增 `sizeMapping`：`strict` 要求输入尺寸与标定尺寸一致（不匹配时报 `image.undistort.sizeMismatch`）；`scale` 保留旧的整图等比缩放行为（旧配方没有该参数时仍按 `scale` 兼容，不改变既有流程行为）；`crop` / `cameraRoi` 通过显式 `roiOffsetX`/`roiOffsetY` 与 `roiScaleX`/`roiScaleY`（源像素/标定像素，纯裁切填 1，Binning 填 1/binning）描述裁切或传感器 ROI，并校验映射范围不超出标定图像。**新建节点默认 `strict`**，升级后旧流程打开编辑时会回填 `scale`，未重新编辑的旧流程在运行时仍按 `scale` 兼容；需要裁切/相机 ROI 的配方请显式选择 `crop` 或 `cameraRoi`。
  同时新增 `validMask` 语义与有效区统计：`validMask` 只把插值采样完全落在源图内的像素标为 255（边界混合像素不算有效，且不依赖像素是否非黑）；新增 `validPixelCount`/`validRatio` 与仅统计有效区的 `validMeanIntensity`/`validMinIntensity`/`validMaxIntensity` 输出，旧 `meanIntensity`/`minIntensity`/`maxIntensity` 仍按整图计算不变。新增 `outputIntrinsics` 输出实际校正后使用的相机内参（鱼眼会随 `fisheyeBalance` 变化，不等同于诊断里的 `scaledIntrinsics`）；新增可选 `points`（PointList，源图畸变坐标系）输入与 `mappedPoints` 输出，按镜头模型逐点映射到校正输出坐标系，不用仿射近似。前端配置页会在预览上叠加有效区/黑边并显示有效占比，测量 ROI 或卡尺几何压到无效区时给出告警；`fisheyeBalance` 与尺寸映射参数已纳入像素坐标指纹，变更后下游已保存的 ROI 基准会提示重新复核。
- **条码解码默认改用 zxing-cpp 原生引擎（行为变更）**：`recognition.barcode` 新增 `engine` 参数
  （`auto` / `zxingcpp` / `zxingnet`，默认 `auto`）。`auto` 先用 zxing-cpp 单次解码——降采样、旋转、
  反色极性重试都在库内完成——只有整图解不出任何码时才回退到原来的 ZXing.Net 多变体 + tile 恢复链路。
  实测 15 张随仓库分发的条码样图（QR / DataMatrix / PDF417 / Aztec / Code128，含低对比、旋转、反色、
  小尺寸、多码）：**15/15 成功，中位 6.5 ms（原 486.8 ms），最慢 179.9 ms（原 2524.2 ms），中位快 74.7 倍**。
  密集 DataMatrix 网格（3×3）一次调用即可全解，不再依赖 tile 补扫。
  **行为变更**：`diagnostics` 与 summary 的 `algorithmBackend` 现在报告实际后端（`zxingcpp` / `zxing`），
  并新增 `engine` / `backend` / `attempts` 字段。按 `algorithmBackend == "zxing"` 做断言的脚本需要放宽。
  **顺带修正**：`pdf417-sample.png` 此前被计为 2 个符号，实际只有 1 个（旧链路同一符号在不同 pass 命中后
  因位置差超出合并半径而重复计数），现在返回 1 个。
  **不受影响**：需要完全复现旧行为的现场把 `engine` 设为 `zxingnet`；旧链路的 tile 恢复、极性、
  预处理参数语义均未改动。
- **两个识别节点的首轮性能收口**：
  - `recognition.barcode` **回退收敛**：`engine=auto` 时原生引擎已用降采样/旋转/双极性扫过原图，
    回退只再补一次 Otsu，不再重放 6 遍全变体 + 分块补扫。实测「只开 2D 但图里是 1D」的错配场景
    **1067 ms → 37 ms（29 倍）**。`engine=zxingnet` 仍走完整旧链路，耗时与行为不变。
  - `recognition.barcode` 新增 `tryDenoise`（DPM/点针打标用，默认关）；`preprocess` 现在真正映射到
    原生引擎的 Binarizer（`otsu`→GlobalHistogram，其余→LocalAverage）——此前该参数在默认路径上是空操作。
  - `recognition.barcode` 的 `results` 每项新增 `Symbology`（GS1 应用标识符前缀，如 `]d1`），仅原生引擎有值。
  - `recognition.ppocr` 新增 `resizeMode`：默认 `short` 保持 PaddleOCR 参考行为；`long` 只缩不放，
    960×640 标签实测 **129 ms → 70 ms（-45%）**，`long` + `maxSideLen=480` 为 **52 ms（-60%）**，识别文本一致。
  - `recognition.ppocr` 的 ONNX 会话改为**插件进程内共享**（按模型目录 + 线程数复用，引用计数释放）：
    多个节点或工位共用一份权重与线程配额，不再每个节点各加载 13 MB 并各自按满核超订 CPU。
  - `recognition.ppocr` 预处理归一化改用 OpenCV 原生 `ConvertTo`（`dst = src·1/(255·σ) − μ/σ`），
    检测前处理从托管逐像素循环（1088×736 约 5 ms）降到 **2.6 ms（-49%）**；识别侧同改。
  - `recognition.ppocr` 的 `resizeMode=long` 增加**短边下限 480 px**：此前 960×1920 的高瘦标签会被压到
    368×736，九行文字塌成三行；现在最低保持 480 短边，长图不再被压扁。
- **启动守卫收紧（升级前必须确认）**：`Security:Enabled=false` 在 Production 环境**拒绝启动**。
  免密实例只允许 Development，或显式设置 `Security:AllowDisabledInProduction=true`
  （仅供隔离测试网与工程验证）。沿用开发期免密配置的现场升级后服务起不来——
  这是有意为之：免密实例不该出现在产线。
- **标定与相机端点收紧到 Engineer**：Operator 账号访问标定/相机配置端点会得到 403。
  需要操作员继续调参的现场，先调整角色分配。
- **配方编译期校验**：`flow.try` body 内含 `flow.loopEnd` / `flow.break` 现在编译失败。
  这两个节点依赖循环的置位步，写在 try body 里此前是运行时静默失效或报错；
  受影响配方需把跳转移出 try body，或改用 `flow.try` 自身的重试语义。
- **追溯处置态统一大写（schema v42，升级时自动迁移）**：`run_traces.disposition` 写入端统一
  `ToUpperInvariant`，历史行由 v42 一次性归一。此前脚本/节点可通过 `qualityDisposition` 写入小写值，
  追溯列表与统计对列套 `UPPER()` 比较，既让 `ix_run_traces_disposition_started` 完全失效
  （大表上每次分页与统计都是全表扫描），前端又因按 `'OK'` / `'NG'` 比较把小写行渲染成非不合格。
  **受影响**：写过小写处置态的配方，升级后这些历史行的判定显示会变成规范的大写值；
  追溯查询接口的 `disposition` 参数语义不变（仍按大小写不敏感匹配）。
- **报警版本戳与配方列表改为服务端聚合/批量查询**：`AlarmStore.RevisionStamp()` 由"每秒全表物化
  再内存聚合"改为单条 SQL 聚合，`JobStore.ListAsync` 由 `1+2N` 条串行查询改为固定 4 条。
  两者返回结构不变，仅在高报警量/多配方时明显变快。前者由监视推送每秒触发，
  此前只要有监视面板在线就是每秒一次全表扫描。
- **前端请求默认带期限（行为变更）**：`apiFetch` 此前在调用方不传 `timeoutMs` 时是裸 `fetch`，
  两百多个调用点里绝大多数没有任何上限——连接被半开丢包（工业网段代理、主机挂起）时
  `finally { setBusy(false) }` 永远不执行，操作员只能刷新页面并丢掉未保存的改动。
  现在未显式指定时按方法分档：**GET/HEAD 15 秒，其余方法 60 秒**。
  **受影响的操作**：配方面板的保存/发布/运行、设备与机器人连接的建立与写标签、追溯查询等，
  超时后会明确提示而不是无限 loading；配方发布的超时提示特别标注"结果未确认，请先刷新核对"，
  避免操作员把超时当失败重复发布。
  时长由文件大小决定的请求已显式豁免（不限期）：媒体批量导入/批量移动/清单校验/索引修复、
  插件包安装、标定会话导入导出、诊断包导出、模型包预检导入与冒烟、备份创建、回放执行。
- **配方面板不再可能"关不掉"**：发布/回滚进行中时 `closable` / `keyboard` 此前与 `mask` 一起被
  锁死，接口停滞时整个面板既不能关也没有超时提示。现在点遮罩仍不关闭（防误触），但 X 与
  Esc 始终可用，并在关闭时提示"操作仍在进行，关闭不会取消它"。
  同时修正面板内 10 处"先 `response.json()` 再判 `response.ok`"：网关返回 HTML 错误页
  （502/504）时操作员此前看到的是 `Unexpected token '<'`，现在显示带状态码的业务提示。
- **追溯查询与发布核对弹窗改为单一超时源**：这两处此前各挂一个 `setTimeout` 自己 abort
  controller，与 `apiFetch` 的默认期限形成两层时钟——默认期限先到时自己的 signal 仍未 abort，
  "超时"会被判成"失败：未知错误"。现在期限统一交给 `apiFetch`，判定改用 `isTimeoutError`。
- **节点配置弹窗不再逐键重算整图**：测量连接与坐标系一致性判定（`resolveMeasurementConnections`，
  含递归帧谱系遍历）与参考帧绑定指纹此前都在渲染体里裸调用，每敲一个字符就重跑一遍；
  大流程（200 节点）调参时可观察到输入迟滞。现在按真实依赖 memo 化。行为不变。
- **相机面板预览不再每 500 ms 重渲染整个面板**：预览 tick 原本是面板 state，一次 `setState`
  就让右列 6 个标签页与媒体库表格全部重建。现在抽成独立的预览缩略图组件，只有 `<img>` 自己刷新。
  同时"同步测试"的 1 s 轮询改为只在“同步”标签可见时运行——此前停在媒体库或诊断页也会每秒发请求。
- **连线后"添加兼容节点"浮层补齐键盘支持（行为变更）**：该浮层是手写 `role="dialog"`，
  但没有焦点管理——打开后焦点仍留在画布上，按 Tab 会一路走到画布背后的节点，**按 Delete 会删掉
  画布上选中的节点**。现在打开即把焦点移入并做 Tab 循环，同时纳入画布快捷键的遮罩判断。
  **受影响**：习惯用键盘在该浮层里操作的同学会发现画布快捷键不再穿透（这是修复）。
- **报警与热路径的三处摊还**：①`AlarmStore.RaiseAsync` 此前每条报警都在写事务内做一次
  "全表统计 + 越界删除"，报警风暴时逐条拉长 SQLite 写锁；现在只在**新增标签**时裁剪
  （重复报警走 `OccurrenceCount` 合并，行数不变）。②`GetSummaryAsync` 的 3 条 `Count` 合成 1 条聚合，
  工位页与 `/api/alarms/summary` 每次刷新少 2 次数据库往返。③`VisionWorkflowData.AddReport`
  在无进度观察者时不再逐节点构造 `NodeRunProgressEvent`（生产执行通常没有观察者，纯属每帧垃圾）。
- **媒体库错误提示走统一链路**：此前只取后端 `detail`/`error` 原文，没有业务码与关联号，
  `error` 是对象时还会渲染成 `[object Object]`，且"状态/集合/列表"三个接口的失败被压成同一句
  "媒体库不可用"。现在统一为"发生了什么 + 下一步 +（业务码 · 关联号）"，并标出是哪个接口失败
  （`[status]` / `[collections]` / `[items]`），现场报障能直接定位。
- **生产页轮询跟随页面可见性**：`useProductionPoll`（5 个使用点，4–10 s 各一档）与
  `useProductionMonitor` 的 10 s 兜底轮询此前在页面隐藏后继续空转。现在切换到后台即挂起，
  恢复可见立刻补一次并清掉加载态。生产大屏常驻可见，行为不变；工程师切走标签页时才生效。
- **CodeMirror 版本统一（依赖变更）**：顶层 `@codemirror/view` 由 6.38.6 升到 6.43.15。
  原因是 `@codemirror/lint@6.9.7` 要求 `view@^6.42.0`，而 package.json 钉死了 6.38.6，
  npm 只能在 lint 下再嵌一份 6.43.15 —— 同一页面存在两个 `EditorView` 实例时，
  跨包传 view 的 API（`forceLinting` / `setDiagnostics`）类型不兼容、运行时也不安全。
  升级后全部 dedupe 到 6.43.15；其余 CodeMirror 包对该版本均兼容。
- **脚本编辑器诊断刷新不再重建整条扩展链**：`ScriptEditor` 的 linter 扩展此前依赖 `diagnostics`，
  每次服务端校验返回（500ms 防抖后）都会重建整个 `extensions` 数组，连带 `StreamLanguage`
  语言定义与自动补全一起 reconfigure。现在扩展只建一次，诊断走 ref + `forceLinting`。
- **形状模型资产 GC 改流式扫描**：`ShapeModelAssetGc.PlanAsync` 此前把整表 `job_versions.workflow_json`
  与 `runtime_dependency_manifests.manifest_json` 一次性读进内存再逐个反序列化——两者都是完整
  工作流快照，版本数上百时是几十到上百 MB 的峰值。改为 `AsAsyncEnumerable` 逐行读取，
  峰值降到单条，判定逻辑与结果完全不变。

### 新增

- **图像缩放与参数核对效率改进**：所有图像查看器新增缩小/放大按钮，聚焦后可用 `+` / `-` / `0` / `1`
  缩放、适应窗口或按原始像素显示；手动缩放不会被容器尺寸变化强行重置。节点参数超过 8 项时新增
  「只看改动」：配置弹窗中只列本次相对打开时修改过的参数与校验异常，其他面板则列出偏离出厂默认值
  的参数；字段同时区分「本次已改」与「非默认」。`F1` 与顶栏「?」可随时打开快捷键说明，
  窄屏隐藏顶栏问号但仍可从「工具」菜单进入。
- **升级回滚演练**：`scripts/test-upgrade-rollback.ps1`（Backend 门禁内）覆盖
  「宿主运行中取检查点 → 升级后写入新数据 → 强杀停机 → `SqliteSnapshot restore` → 重启」完整链路，
  断言主库与检查点**字节一致**、旧版本能重新启动、快照之后的业务数据被回滚。
  此前回滚是纯手工操作且从未被机器验证过一次。
- **schema 降级守卫测试**：`SchemaDowngradeGuardTests` 锁住三条——schema_info 更高版本拒绝启动、
  history 更高版本同样拒绝、以及**拒绝时库必须零改动**（旧版本若顺手把版本降回去，
  再升级会重复执行 DDL，比启动失败严重得多）。

- **可安装为桌面应用（PWA）**：补齐 `frontend/public/manifest.webmanifest` 与图标
  （192/512/maskable 各一份，`scripts/generate-app-icons.py` 可重新生成），浏览器地址栏因此出现
  "安装应用"入口，装出来是带图标与名称的独立窗口，而不是只有标题栏的通用快捷方式。
  **刻意不注册 service worker**：前端由 `wwwroot` 整包替换发布，cache-first 会让现场长期跑旧版 JS；
  代价是没有离线启动，离线能力要另立议题。宿主侧补了 `.webmanifest` / `.svg` 的显式 MIME
  （Kestrel 默认表缺 `.webmanifest`，会按 `application/octet-stream` 发出，DevTools 的 Manifest 面板
  报解析失败），发布冒烟把 `wwwroot/manifest.webmanifest` 列入必需资产。
  **前置条件**：安装入口要求安全上下文（`https://` 或本机 `localhost`）；直接访问 `http://<内网IP>`
  不会出现该图标——这是浏览器策略，不是配置项。

### 移除

- **`docs/` 目录整体移除**：22 份设计与运维文档不再随仓库分发。`scripts/audit/` 中针对这些文档的
  存在性/token 断言同步退役；**能力本身的代码断言与回归测试全部保留**，门禁强度不变。
  升级注意：安装/升级/回滚、自动备份、诊断包、安全响应头、登录锁定、帧池、引擎基准等
  现场操作说明不再有独立文档。这些知识改由代码承载——`scripts/install-windows-service.ps1`、
  `scripts/publish-runtime.ps1`、`scripts/test-upgrade-rollback.ps1` 的头部注释，
  `AuditChain` 与 `VisionWorkflowData` 的类注释，以及 `README.md` 的配置要点表。
  需要旧版说明时用 `git show <commit>:docs/<文件名>` 取回。
- **WPF 桌面客户端**：仓库不再包含 `wpf/`、`third_party/ImageViewer`、WPF 启动/发布/测试脚本
  与 `docs/wpf-desktop.md`；质量门禁从 Backend / Frontend / WPF / E2E 四段收敛为三段，
  根解决方案 `VisionStudio.slnx` 只保留后端项目。
  升级注意：0.63.0 的桌面试用包不再随之交付，现场只能通过浏览器使用 Web 编辑器；
  既有桌面数据根（`%LOCALAPPDATA%\VisionStudio\Trial\data`）不会被新版本读取，
  流程与留证需先导出再导入 Web 数据根，否则等同丢失。

## 0.63.0 - 2026-11-12

### 新增

- **节点级单次执行快照**：`GET /api/diagnostics/node-spans` 与诊断包内的
  `diagnostics/node-spans.json`，记录最近 1024 次节点执行的耗时、超时与错误，重启清零。
  与既有 `node-durations`（分位数）分工：一个回答"平时多慢"，一个回答"刚才那一次为什么慢"。
- **一键诊断包**：`GET /api/diagnostics/bundle`（管理员），打包版本/环境、健康计数、资产与耗时摘要、
  审计尾部、当天日志尾部；刻意不含数据库、留证图像、配置原文（可能含口令）。
- **登录失败锁定**：连续失败按账号锁定，返回 429；管理员可解锁。与按 IP 限流分工不同：
  限流防爆破速率，锁定防单账号被持续猜测。
- **手眼标定向导（2D/3D）**：会话草稿、不可变资产版本（发布/pin/回滚）、条件数门限、
  单位自检、鲁棒剔除上限；新增 `docs/hand-eye-calibration.md` 说明口径与踩坑。
- **模型资产**：`.vsasset` 导入导出、未引用版本回收、进入运行时依赖清单、训练工作区保存为资产。
- **流程级金样回归**：提交进仓库的固定 PNG 夹具 + 真实执行器，按容差而非哈希比对。

### 变更

- **桌面编辑与生命周期保护**：执行期间禁改图及参数，替换文档或关闭前提示未保存变更，
  修订冲突与非法图/参数明确拒绝；状态刷新失败标为未知/陈旧。关闭等待取消、工位停止与
  日志/数据库句柄释放，同一桌面数据根重复启动明确拒绝。
- **桌面数据与支持边界**：开发默认仍为 `artifacts/wpf-data`，发布默认改为用户级
  `%LOCALAPPDATA%\VisionStudio\Trial\data`。本轮仅交付已验证内部候选包，真实硬件、
  Windows 11 / Windows 10 22H2 具体版次及真实 DPI 尚未认证；.NET 10 的 Windows 10
  LTSC/Enterprise 支持限制必须纳入目标机验收。
- 前端类型安全：`tsconfig.app.json` 开启 `strict`，手写镜像类型按后端真实可空性放宽；
  引入 oxlint（`--max-warnings 0`）替代装不上的 typescript-eslint。
- **发布门禁**：含 Preview/Experimental 节点的配方发布必须显式确认，未确认返回
  `409 NODE_MATURITY_ACK_REQUIRED`；发布审计里记录确认的节点数量。回滚端点不设门禁。
- **反向代理支持**：`ReverseProxy:Enabled` 默认关闭；部署在 TLS 终止代理后必须打开，
  否则限流按代理 IP 分区、会话 Cookie 丢失 Secure、审计来源 IP 全为代理地址。
  开启后按 `KnownProxies` / `KnownIPNetworks` 声明可信代理。
- **文件规模预算与度量下限成为门禁**：单文件行数只许降不许升；测试数量与节点目录条数只许升。
- **空 catch 与依赖治理接入门禁**：未写原因的空 catch 锁定 106 处基线只许减；NuGet 版本收敛到
  `Directory.Packages.props`；前后端各跑一次 high/critical 漏洞扫描（离线时明确打印"跳过"，不静默当通过）。
- **监视面板改为推送**：相机/设备/机器人列表由 `/hubs/monitor` 在内容变化时广播，定时轮询降为
  10 s 兜底；数据陈旧的 TTL 判定拆成独立 500 ms 节拍，不跟着轮询放慢。
- **报警存储迁移到 SQLite**：`production/alarms.json` 在首次使用时导入 `visionstudio.db` 的
  `alarms` 表（schema v29），原文件归档为 `alarms.json.migrated-<时间戳>`；列表/确认/恢复接口
  契约不变。升级后旧宿主会因 schema v29 高于自身支持版本而拒绝启动——**回滚需先恢复旧版本的
  数据快照**，不要让新库直接落到旧包上。
- **交付可追溯**：发布产物新增 `build-info.json`（版本、commit、分支、工作区是否脏、API DLL 哈希）；
  版本变更必须在本文件有对应小节，否则静态审计失败。
- **参数分组中文反查冲突**：`Lattice`/`Grid`、`Measure`/`Measurement`、`Provenance`/`Source`、
  `Decoding`/`Decode` 四组此前共用同一个中文名，`canonicalParameterGroup` 反查会写回另一个契约值，
  保存配方时可能把错误的 group 写进文档。四组中文现已区分并加唯一性断言；界面文案随之变化：
  `网格`→`点阵`(Lattice)、`测量`→`测量项`(Measurement)、`来源`→`输入来源`(Source)、
  `解码`→`解码设置`(Decode)。已保存的配方若含旧中文分组名，升级后需重新选一次分组。

### 内部改进（不改变现场行为）

- 浅色主题可读性：62 处绕过主题令牌的硬编码颜色收敛为语义 token，文字/图形对比度按 WCAG AA
  （4.5:1 / 3:1）加 `npm run check:theme` 门禁；深色主题视觉不变，浅色主题的警告、链接、节点状态色加深
  （此前警告色与端口色在白底上最低约 2.2:1）。
- 前端验证补强：生产操作台真浏览器 e2e（告警确认链路、状态接口失败时降级为"状态未确认"）
  与 CameraPanel 连接/参数失败单测；`react/exhaustive-deps` 以 65 处存量基线纳入 lint 棘轮。
- i18n 收尾：端口显示名剩余 157 条未翻译全部补齐（齿轮/螺纹/粗糙度/位姿等测量域），
  `i18nPortCoverage` 基线固定为 0；端口面板与节点端口提示不再中英混排。

- 三个巨型文件按域纯移动拆分：`VisionWorkflowCompiler` 1740 → 5 个 partial（最大 584 行）、
  `NodeCatalog` 1622 → 6 个（最大 471 行）、`ProductionRuntime` 1498 → 5 个（最大 416 行）。
  拆分脚本做逐行/多重集校验，目录导出器金样（242 节点、哈希不变）与 2790 个后端测试确认行为未变。
- i18n 收尾：清掉 `descriptions` 里 11 条以整句英文为键的**死翻译**（查表只按节点类型，原本永不命中）；
  补齐 40 个目录分组的中文登记；新增稳定键守卫（禁止原文键、悬空语义键棘轮 126 条、分类/分组零回落、
  中文值唯一、真实目录双语本地化）。
- 门禁稳定性：v8 覆盖率产物移到系统临时目录（provider 会无条件递归删内部 `.tmp`，在本机会触发
  批量删除守卫并把 vitest 打断成 unhandled error）；后端覆盖率改用独立目录，只清少量 GUID 子目录。
- 门禁稳定性（续）：E2E 段拉起真宿主前，对仅大小写不同的重复环境变量做进程内等价去重
  （`HTTP_PROXY`/`http_proxy` 会让 Windows PowerShell 5.1 的 `Start-Process` 抛 `ArgumentException`）；
  浏览器改用 `playwright install chromium --no-shell`，只装配置里实际启动的完整 Chromium，
  不再每轮额外下载 118 MiB 的 headless shell；真后端宿主改为从 DLL 目录启动（原先 CWD 是仓库根，
  宿主读不到 `appsettings.json` 而把 `AutoLoginAdmin` 退化成 false），并显式钉死该项配置、
  把 `/api/auth/status` 响应打进门禁日志；每轮 e2e 用独立的临时 `outputDir`，避免 Playwright
  递归清空历史 trace 时撞上批量删除守卫；修正 CI 上传 Playwright 报告的路径。
- 门禁稳定性（CI 段）：`-Scope E2E` 在缺 `node_modules` 时按锁文件 `npm ci`——三段并行各独立
  checkout，原先 E2E job 根本没有前端依赖，`npx playwright` 会临时拉一个与锁文件不一致的版本；
  环境去重只在 Windows PowerShell 5.1 执行（pwsh/.NET Core 无此缺陷且删除语义不同），
  已用 pwsh 7 + `CI=true` 本地复跑 9 个 e2e 用例验证。
- 门禁稳定性（前端段）：Vite `cacheDir` 与 Vitest `fsModuleCachePath` 改到系统临时目录
  （默认 `node_modules/.vitest-cache` 攒到 500+ 文件后，清理会撞批量删除守卫并报 `Startup Error`）；
  `testTimeout`/`hookTimeout` 15 s → 30 s、`maxWorkers` 8 → 4，适配 CI 的慢 runner；
  两个会抢在 state 更新前的 DOM 断言改成等待（断言内容不变）。CI 用例口径不变。

### 升级注意

- 源码构建/发布不再将后端项目 `data` 目录作为默认内容复制到版本包；源数据不会删除。
  运行数据必须通过外部数据根及既有备份/迁移流程保留，不能依赖发布自动携带开发机运行状态。
- 数据根必须位于版本目录**之外**；升级换目录不会迁移或重建数据库。发布脚本会在
  `publish-runtime.ps1` 里做升级前 SQLite 在线备份 checkpoint，产物见数据根的 `upgrade-checkpoints/`。
- 数据库 schema **只向前**：被新版本迁移过的库会被旧版本拒绝启动。回退旧版本必须同时恢复
  checkpoint（发布脚本输出里有完整步骤），只换包不够。
- 生产环境（Production）会强制跳过内置虚拟机器人/PLC 适配器并告警，配了也不会启动；
  现场联调请使用 Testing 环境或真实设备。
- 非 loopback 明文监听默认拒绝启动；隔离测试网需要显式设置
  `Security:AllowInsecureRemoteTransport=true`。
- **健康检查拆分（2026-11-13）**：匿名探针改为 `GET /healthz`（仅 `status/ready/productionReady`）；
  `GET /api/health` 需要登录，保留降级原因、阻断项与内部计数。现场监控、反向代理与编排的
  健康检查请改用 `/healthz`，否则会收到 401。

### 回滚

1. 停宿主，把 `<output>.previous` 换回 `<output>`；
2. 用 `VisionStudio.SqliteSnapshot restore <checkpointDir> <liveDb>` 恢复升级前数据库
   （工具会校验 checkpoint 并清理目标 WAL/SHM）；
3. 重新核对物理设备状态后再恢复生产——数据回滚**不能**替代设备动作核对。
