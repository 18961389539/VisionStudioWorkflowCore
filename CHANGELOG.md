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

- **动态阈值节点 P0 增强（`image.dynamicThreshold`）**：分区阈值改为真正的区域覆盖——`regionThresholdsJson`
  支持 `rect:{x,y,width,height}`（或 `x/y/width/height`、`x1/y1/x2/y2`、数组）与 `componentIndex`（引用 `region`
  输入端口连通分量）解析实际几何；每个区域先清除区域内全局检测结果，再按区域 `offset/polarity` 重检并合并，
  支持 `disabled:true`/`polarity=none` 忽略区域；提高局部阈值可消除该区域误检、降低可找回漏检，区域外像素逐像素
  保持不变。统一背景源解析并禁止静默退化：`backgroundSourceMode=fixed` 无端口时必须使用 `backgroundMode=model`
  且 `modelBackgroundPath` 存在可读（缺失/不可读/尺寸不符明确抛错），`backgroundMode=model` 即使 sourceMode=realtime
  也读取模型文件；诊断 `backgroundEstimator` 与执行算法一致。新增背景算法：`gaussian`、`morphologicalOpening`（亮缺陷）、
  `morphologicalClosing`（暗缺陷）、`rollingBall`、`polynomialSurface`、`localMeanStdDev`、`sauvola`（参数
  `stdDevFactor`/`sauvolaK`/`sauvolaR`/`rollingBallRadius`/`polynomialDegree`）。新增输出
  `thresholdMapBright`/`thresholdMapDark`/`noiseMap`/`effectiveThresholdMap`/`localContrastMap`/`regionStatisticsJson`，
  双极性模式同时输出亮/暗阈值图，`thresholdMap` 保留为生效阈值图兼容别名。
  **升级注意**：分区阈值无几何且未连接单分量 `region` 输入时不再标记 applied，而是在 `regionThresholdWarnings` 与
  `regionStatisticsJson` 中标记 `skipped:missing-geometry`；`backgroundSourceMode=fixed` 搭配 `mean/median` 等实时
  估计器且无背景端口时由“静默均值背景”改为明确失败；旧 `regionThresholdsJson:[{name,offset}]` 文本会被跳过并给出原因，
  需要按新格式补充几何。
- **图像差分节点 P0 增强（`image.difference`）**：修正 Mask 统计不一致——`fullImagePixelCount`、`validPixelCount`、
  `rawChangedPixelCount`、`filteredChangedPixelCount`、`rawChangedRatio`、`filteredChangedRatio`、`maskCoverageRatio`
  及兼容字段 `aboveThresholdFraction` 统一在 Mask 有效区域内统计，外部 Mask 变化不再影响 ROI 内统计；形态学前后的
  形态学处理都限制在 Mask 内。新增配准模式 `registrationMode=auto|none|translation|subpixelTranslation|phaseCorrelation|ecc|rotation|affine`：
  相位相关定位+亚像素细化、亚像素平移、ECC 精细平移、小角度旋转（ECC 欧氏，`maxRotationDeg` 限制）与仿射 ECC；
  输出 `registrationMode`/`registrationStatus`/`rotationDeg`/`registrationQuality`/`registrationOverlapRatio`/
  `registrationTransformJson`/`registrationValidMask`/`alignedReference` 以及 `differenceBeforeRegistration`/
  `differenceAfterRegistration`、`meanAbsDifferenceBeforeRegistration`/`meanAbsDifferenceAfterRegistration`/
  `differenceReductionRatio`；配准失败（ECC 不收敛、无纹理、旋转/位移/质量/重叠/误差超限）一律明确抛错，不再静默返回
  未配准或失败结果。多参考图建模前先按 `referenceAlignmentMode`（默认 `subpixelTranslation`）对齐到主参考图，执行
  `referenceQualityMinStd`/`referenceQualityMaxSaturation` 质量检查与异常残差剔除（`rejectOutlierReferences`、
  `referenceOutlierThreshold`、`minValidReferences`），支持 `multiReferenceMode=mean|median|trimmedMean`（`referenceTrimRatio`），
  输出 `referenceBackground`、`fluctuationMap`、`referenceQualityJson`、`referenceCount`/`validReferenceCount`/`rejectedReferenceCount`。
  节点层不再创建/持有 JlImage 临时对象（灰度转换、参考建模、配准与差分全部在算法层 OpenCV Mat 完成），
  所有 Mat 临时对象用 using + try/finally 在正常/异常/取消路径释放，消除多参考图聚合与亮度对齐过程中重复赋值导致的原生图像泄漏。
  **升级注意**：旧 `aboveThresholdFraction` 在连接 Mask 时改为 Mask 内有效区域原始比例（不再用全图分母）；未设置
  `registrationMode` 时 `auto` 保持旧 `registrationTolerance>0` 即平移搜索的兼容行为，`registrationTolerance=0` 仍禁用配准；
  新显式配准模式在失败时会终止节点而非返回普通差分结果；默认 `rejectOutlierReferences=true` 仅在有 3 张及以上参考图或
  配置了绝对阈值时触发自动残差剔除，单/双参考旧流程不受影响。
- **圆拟合节点 P0 增强（`measure.fitCircle`）**：新增小圆弧先验与风险策略——`expectedRadius`/`radiusPriorTolerance`、
  `expectedCenter`（JSON 参数或 Point2D 输入端口）/`centerPriorTolerance` 作为归一化几何精修中的软先验约束，并检查先验与数据
  冲突（`priorConflictsWithData`，冲突返回 `radius-prior-exceeded`/`center-prior-exceeded`，避免先验强行覆盖明显不一致的数据）；
  `smallArcPolicy=auto|allow|warn|requirePrior|reject|strict` 按可见覆盖角分级（≥270° normal、180–270° checkDistribution、
  90–180° enhancedStability、45–90° priorRecommended、<45° highRisk）结合先验与不确定度评价，auto 对 <45° 无有效先验返回
  `small-arc-high-risk`，requirePrior/strict 要求 <90° 提供先验，warn 标记 Review；新增 `maxRadiusUncertainty` 与
  `maxCenterUncertainty` 门限（reason `radius-uncertainty-exceeded`/`center-uncertainty-exceeded`）。
  新增圆心 95% 置信椭圆输出：`centerStdX`/`centerStdY`、`centerCovarianceXY`、`radiusStdDev`、`confidenceEllipseMajor`/
  `confidenceEllipseMinor`/`confidenceEllipseAngle`/`confidenceEllipseLevel`/`confidenceEllipseJson`（由圆心协方差特征分解，
  先验精度计入协方差）；多圆提取改用 RANSAC 共识分割，同心等支撑圆环不再被 MAD 合并。新增多圆竞争评价：
  `bestRunnerUpGap`/`candidateScoreGap`/`supportGap`/`rmsGap`、`candidateOverlapRatio`（圆盘 IoU）、
  `concentricWithRunnerUp`、`centerConsistencyPx`、`theoreticalRadiusDeviation`、`innerOuterPolarity`/`primaryEdgePolarity`/
  `runnerUpEdgePolarity`，候选接近/重叠时 `ambiguousCandidates=true`、`reviewStatus=review`、`reviewRequired=true`；
  `circleCandidatesJson` 补充候选椭圆、评分、极性、理论半径偏差与圆心一致性，另输出 `competitionJson`。
  **升级注意**：默认 `smallArcPolicy=auto` 会对 <45° 且无有效先验的圆弧返回 found=false（旧流程需要保留短弧拟合时显式设置
  `smallArcPolicy=allow`）；45–90° 无先验时标记为 review（仍 found=true），多圆候选模糊时返回 `reviewStatus=review`
  但保留 fitFound/found 的数学判定；既有质量门与输出字段保持不变。
+- **直线拟合节点 P0 增强（`measure.fitLine`）**：新增多线干扰识别：`maxLines`（1 保持旧单线行为；>1 用确定性
  RANSAC 逐条剥离真实边缘/倒角/反光/背景边）、`expectedAngleDeg`、`angleToleranceDeg`、`expectedPosition`、
  `minimumLineSeparation`、`lineSelection`（`maxSupport|longest|bestRms|expectedAngle|expectedPosition|expected`），
  输出 `lineCount`/`selectedLineIndex`/`lineCandidatesJson`/`expectedAngleMatched`/`selectedLineScore`/`lineOffset`；
  多线自动阈值按点集对角线 2% 封顶，避免混线间距把自动阈值抬高而合并两条边；期望角度无候选时 `found=false` 且
  `reason=no-line-matches-expected-angle`。新增方向连续性模式 `directionMode`（兼容 `directionPolicy` 别名）：
  `legacy|leftToRight|topToBottom|referenceDirection|previousDirection|normalVector`，支持 `referenceDirection`/
  `previousDirection` Line2D 输入或 `referenceDirectionDeg`/`previousDirectionDeg` 参数、`normalVector` Point2D 输入或
  JSON/坐标参数，输出 `directionPolicy`/`directionAngleDeg`/`directionVectorX/Y`/`normalVectorX/Y`/`directionFlipped`/
  `directionReferenceUsed`。新增残差形态分析：按直线方向排序点并分析有符号/绝对残差，输出 `residualPattern`
  （`randomNoise|middleBulge|continuousCurvature|localAbrupt|bimodal`）/`residualPatternSubtype`/`residualPatternConfidence`/
  `residualBimodality`/`residualCurvatureR2`/`residualMaxAdjacentJump`/`residualLocalAnomalyCount`/`residualNoiseSigma`/
  `residualAnalysisJson`（含截断后的排序残差剖线），用于辅助判断普通噪声、表面变形、非直线边缘、毛刺/缺口及第二边缘混入。
  **升级注意**：默认 `maxLines=1` 与 `directionMode=legacy` 保持既有输出与方向极性；`residualMorphology`/`residualShape` 为
  `residualPattern` 的兼容别名，旧质量门/输出字段不变。
- **统一视觉工站握手机制（第 14 项）**：新增纯状态机 `VisionStationHandshakeSession`（
  `backend/src/VisionStudio.Engine/Device/VisionStationHandshake.cs` + `VisionStationHandshakeModels.cs`）与 HTTP 服务
  `StationHandshakeService` / `/api/station-handshake/{stationId}/...`（详见 `docs/station-handshake.md`）。协议以
  `CycleId` 为唯一周期身份：`Trigger+CycleId → Busy/Ack → FrameAcquired(帧号绑定) → CompleteInspection(Done+Result+CycleId)
  → MarkResultPublishedToPlc → ResultAck → Ready`；同一 `CycleId` 重复触发、跨周期/旧周期读取、ACK 串号、未发布先 ACK 均返回
  稳定状态码并保持状态不变；断线/Plc 重启通过 `Disconnect/Reconnect/Resync` 保留现场与 Done/Result 重新确认；结果写入成功但
  ResultAck 丢失时重复发布/重复 ACK 幂等；相机采集超时、周期超时、取消、异常、结果写/ACK 超时、软件重启均产生明确
  `ERROR` 结果码或 Fault 码；生产中切换配方只影响后续周期并用 `RECIPE_MISMATCH` 拒绝旧配方触发；软件重启时未完成周期以
  `SOFTWARE_RESTART` ERROR 结果关闭而绝不重跑同一 CycleId。握手状态按工站持久化到 `runtime/station-handshake-sessions.json`
  （关键状态变化原子落盘、损坏 fail-closed，支持 HistoryCapacity/超时配置）；新增 10 万周期确定性仿真回归测试与 API 端点测试。
  **升级注意**：该服务提供协议状态机/API，真实 PLC 线圈寄存器与机器人程序仍需现场适配层映射信号与状态码；软件重启后的
  未完成周期需 PLC 走 ResultAck 关闭，重检必须使用新的 CycleId；旧 `PlcHandshakeSession` 保留兼容，不与新工站混用。
- **视觉工程师调试体验增强（第 12 项）**：先核对 12 项调试能力覆盖，再补齐缺口（完整覆盖矩阵见
  `docs/debugging-experience.md`）。实时参数预览（`ParameterTuningPanel` / `useTuningPreview`）将连续修改合并
  窗口从 550ms 收紧到 80ms，保留旧请求中止/归属校验并新增“取消”按钮；显示端到端往返耗时与 ≤100ms 目标提示、
  流程/节点耗时、质量评分（缺失时不伪造）、边缘点数与关键结果指标标签；新增参数历史（记录每次预览的节点参数快照、
  改动前后值、质量/耗时/预算，最多 12 条，可一键恢复）和“版本差异对比”弹窗。图像查看器新增同尺寸原图/处理图的
  左右分屏对比与可拖动分屏滑块（共享视口变换，缩放/平移联动；尺寸不一致自动降级为按住对比），主图像预览面板接入
  输入/输出对比源。节点耗时热力图新增画布着色与图例开关：按累计耗时占最慢节点比例分 4 级并显示占比角标。
  断点调试新增 NG 断点：`VisionRunOptions.BreakOnNg` + `VisionWorkflowData.HaltOnNgSummary` 在节点报告
  `disposition=NG` 后暂停，调试菜单可勾选且状态栏显示 NG 断点。图像预览新增“锁定结果”，冻结当前运行批次，后续运行
  不覆盖显示并提示新结果已到达。流程版本对比修复后端 `WorkflowPayload` 边字段适配（`diffWorkflowPayloads`），
  差异面板展示参数/属性/连线字段的修改前 → 修改后值并接入调优工作区。节点收藏与可复用复合节点经核对已存在，未改动。
  **升级注意**：实时预览 100ms 为轻量节点目标，超目标只提示不阻断；离线预览仍重放上游，重上游流程需后续预览会话缓存；
  条件断点（字段表达式）与跨运行上游缓存尚未实现；参数历史仅当前调优会话内存保存；结果锁定仅在当前编辑器会话内有效。
- **节点级性能基准与长稳门禁（第 11 项）**：`VisionStudio.Benchmark.Cli` 新增 `--node-bench`、`--node-lifecycle-check`
  与 `--node-soak`。`--node-bench` 基于确定性合成数据集 `node-bench-v1`（640x480/1920x1080/2448x2048/4096x3000/
  5472x3648/7680x4320 × gray8/gray16/bgr8 的高斯模糊、阈值、卡尺测宽，另含 4096x3000 大 ROI、4×4 多 ROI 与
  4 工位并发，standard 共 63 个用例），记录 first/avg/P50/P95/P99/max、托管分配、原生内存、图像复制次数、CPU 与
  GPU 显存（无 NVIDIA 驱动时标记 `Unavailable`，不伪造 0）；门禁基线为 `ci/node-benchmark-baseline.json`（当前在
  `DESKTOP-BLRGGS8` 以 Release、standard、5 采样、2 预热生成），同机同数据集下核心节点 P95 退化超过 10% 标记
  `REVIEW_REQUIRED` 并以退出码 10 失败，跨机器 `MACHINE_MISMATCH` 跳过，数据集指纹不符 `DATASET_MISMATCH` 退出码 12。
  新增 `scripts/node-benchmark-gate.ps1` 与 `.github/workflows/node-performance-gate.yml`（每夜固定 self-hosted 机器
  运行节点基准与生命周期检查并上传证据）。`--node-lifecycle-check` 验证取消、1ms 超时与节点异常后输出图像释放且输入
  保持可用；`--node-soak` 周期性采样工作集/私有字节/托管堆，预热 5 秒（封顶为运行时长）后强制完整 GC 并丢弃起始
  基线点，默认超过 64 MiB 或 10% 判 `MEMORY_GROWTH`，证据 JSON 的 `completed=true` 为进程未崩溃完成标记。
  **修复**：浸泡暴露出 `DefectNodeHelpers.Gray(real:true)` 依赖的 JLVision `ConvertImageType("real")` 每次调用保留
  原生图像内存，已改为经 OpenCV `ConvertTo(CV_32FC1)` 后 `FromMat` 重建 JLVision 图像；受影响节点（`measure.regionIntensity`、
  `image.dynamicThreshold`、`image.difference`、参考比较与平场校正等 real 灰度缺陷/ROI 节点）长时间运行不再持续增长内存，
  端口、数值与判定行为不变。
  **升级注意**：24h（`--node-soak --duration-minutes 1440`）无持续内存增长与 72h（`--duration-minutes 4320`）无未处理
  异常/崩溃为建议验收目标，尚未在专用生产硬件上验证，需在浸泡机执行并归档证据；绝对耗时基线绑定机器指纹，换基准机后
  必须重新 `--update-baseline` 并提交基线；GPU 显存仅在存在 NVIDIA 驱动时记录。
- **算法层与节点执行层进一步分离（第 10 项）**：清理节点层全部历史 OpenCV 直调，静态审计
  `OpenCV node direct-call guard` 从「68 个例外 / 24 个文件」降为「0/0」（`NODE_LAYER_CV_CALL_BUDGET = 0`，
  节点层仅保留 `ImRead/ImDecode/ImEncode/ImWrite` 与叠加层绘制原语等允许项；扫描剩余 46 处均为绘制/IO 原语）。
  迁移内容：`ColorEnhancementNodeAlgorithms` 接管 `image.colorDifference` 参考帧 `WarpPerspective` 与
  `image.illuminationNormalize` 的背景下限/归一化/low-pass 不均匀度；`PreprocessGapNodeAlgorithms` 接管
  `image.clahe` 掩膜合并与亮度饱和裁剪统计；新增 `MaskToVisionAlgorithms` 承接 `region.fromMask` /
  `contour.fromMask` 的连通域、InRange、阈值、取反与轮廓面积；新增 `BlobAnalysisAlgorithms` 承接
  `measure.blobs` 的二值判定与阈值；`FrequencyFilterAlgorithms` 接管 `image.fftFilter` 的通道均值与 16 位饱和统计；
  `FeatureDetectionAlgorithms` 接管角点/椭圆分析区均值方差；`JlVisionSurfaceNodeAlgorithms` 接管
  `jlvision.worldPlane*` 有效像素掩膜与表面高度极值；新增 `ArucoMarkerAlgorithms` 承接 `recognition.aruco` /
  `calibration.charuco` 的字典构造、检测、PnP、Rodrigues 与重投影；新增 `RecognitionImageAlgorithms` 接管识别灰度归一化；
  `image.denoise` 掩膜取反、`recognition.barcodeQuality` / `measure.rotatedRect` 等零散计数改走算法层辅助；
  `MorphologyNode` 阈值统一走 `ContourNodeAlgorithms.ThresholdBinary`。同时删除 24 条已失效的旧 allowlist 登记。
  **升级注意**：全部为节点内部实现迁移，端口、参数、判定与数值行为保持不变；后续任何新节点/新功能若在节点执行器
  文件直接调用非白名单 `Cv2.*`，静态审计将直接失败，必须把像素/几何/拟合/质量分析实现放入
  `VisionStudio.Algorithms.*` 并从算法层调用。
- **统一测量可信度体系（第 9 项）**：在 `MeasurementResultContract`（`measurement-result-v1`）之上新增
  `measurement-trust-v1` 信任模型，所有内置测量节点（`measure.*` / `tolerance.*` / `jlvision.measure1d`，共 48 个）
  统一声明并输出：`decision`（`OK`=可信且满足公差 / `NG`=可信但超出公差 / `Review`=可信度不足需复核 /
  `Error`=算法或设备异常）、`isReliable`、`conditionsMet`、`requiresManualReview`、`failureReason`（`none` 或稳定原因码）、
  `fitResidual`、`inlierRatio`、`edgeStrength`、`coverage`、`calibrationId`、`calibrationVersion`、`uncertaintyKind`
  （`Validated` / `AlgorithmEstimate` / `NotAvailable`）。核心判定字段在调度器 `Enrich` 中权威覆盖并写入摘要与
  `diagnosticsJson`（另含 `measurementTrustSchema`、`unmetConditions`、`uncertaintySource`、`trustSemantics`）；
  证据字段仅在有节点证据时输出，不伪造 0。判定规则：仅当测量条件全部满足（找到目标、标定有效或无需标定、基准有效、
  质量门通过）且质量等级为 Pass/Fail 时才判 `OK`/`NG`；若公差数值超限但同时质量门失败，降为 `Review` 而不是 `NG`；
  固定图像/标定异常等进入 `Error` 并标记需人工复核。**口径约束**：`qualityScore`/`fitResidual`/`inlierRatio`/
  `edgeStrength`/`coverage` 只是算法拟合质量证据，绝不等于经过验证的设备测量精度；节点提供的 `uncertainty` 默认归类
  `AlgorithmEstimate`，只有节点显式输出 `uncertaintyValidated=true`（或 `uncertaintyKind=Validated`）才标记
  `Validated`，无不确定度值时 `uncertaintyKind=NotAvailable`。同时补齐证据映射：`measure.caliperCircle/Line` 的覆盖率与
  `fitError/robustRms`、`measure.caliber` 的 `fitError`、`tolerance.profile` 的 `rmsDeviation/nominalExtentCoveredRatio`、
  `measure.arcFit` 的 `inlierRatio` 质量分。生产测量结果面板新增「可信判定」列，明细展示可信度、条件满足、人工复核、
  失败原因、算法质量评分、拟合残差、有效点比例、边缘强度、几何覆盖率、标定编号/版本与不确定度类型（并注明算法质量≠
  计量精度）；`productionConsole.extractMeasurements` 同步提取新字段（旧追溯记录保持 null 并兼容回退）。
  **升级注意**：所有测量节点的输出端口与 `summary` 新增字段（旧消费者忽略即可）；`summary` 中 `fitResidual/coverage`
  为新增可选别名，原 `residualRms/coverageRatio` 保留；依赖 `uncertainty` 字段的下游应同时检查 `uncertaintyKind`，
  不要把 `AlgorithmEstimate` 当作已验证计量不确定度；`catalog.generated.json` 已重新生成。
- **计量中心 MSA 模块增强（第 8 项）**：`/api/metrology/*` 与计量页面补齐统计口径与可视化。
  8.1 稳定性周期排序不再使用 `StringComparer.Ordinal`，按「各组最早 `MeasuredAt`（实际采集时间）→ 数值型周期编号 →
  显式 `PeriodOrder` → 输入顺序」排序，12 个及以上数字周期（1,2,…,12）按正确时间顺序分析，结果通过
  `statistics.orderingBasis`/`periodOrder` 与报告 `OrderingBasis`/`PeriodOrder` 明示。
  8.2 线性分析新增输入检查与拟合诊断：参考值全相同时明确拒绝为 `Invalid/referenceDegenerate`；统计缺失参考值样本数、
  不同参考值个数、参考量程、每个参考值重复次数；每个参考值仅 1 次重复或参考量程小于客户公差时降级为 `Uncertain`
  （`linearityReplicatesInsufficient`/`referenceCoverageInsufficient`）；新增 `Intercept`、`SlopeStandardError`、
  `SlopeCiLow/High`（t 分布 95% CI）、`ResidualStandardDeviation`、`MaxAbsResidual`、`MeanBias`、`LinearityReferences`。
  8.3 复核并拆清 GR&R 统计定义：`GrrResult` 新增 `GrrStandardDeviation`/`RepeatabilityStdDev`/`ReproducibilityStdDev`/
  `ExpandedUncertainty`/`CoverageFactor`；`Grr`/`Repeatability`/`Reproducibility` 保持 6σ 研究变差口径，`PercentGrr` 为
  %Study Variation，`PercentTolerance = 6σ_GRR / Tolerance × 100`，`ExpandedUncertainty = k·σ_GRR`（k=2，约 95%）；
  修复计量中心把 6σ 研究变差当扩展不确定度/重复性标准差输出的问题；新增测量系统分辨能力输出 `MeasurementResolution`、
  `ResolutionAdequate`、`ResolutionVerdict`（10% 法则）与 `ndc≥5` 判定，零 GR&R 且有零件变差时 ndc 记为 999999；
  装夹重复性扩展不确定度改为 `k=3` 的 `3·s_total`，并新增 `Unit`、`CoverageFactor`。
  8.4 新增后端统一生成的 `statistics.charts` 图表数据（直方图、Xbar/R 图、偏倚趋势、线性回归与偏倚分布、操作员对比、
  GR&R 贡献率、装夹误差分布、时间漂移曲线），计量页面以轻量 SVG 渲染；Excel 新增 Charts 工作表；HTML/PDF 报告内联
  SVG 并列出可视化数据。报告新增「计算方法与判定条件」「样本来源与采集证据」章节，明确单位（未提供时标注未指定）、
  公式、判定阈值与原始样本来源；固定图像重复模式一律 `AccuracyClaim=NotAssessed` 且永不判 `Pass`，报告显著提示
  不能作为完整设备精度验收。**升级注意**：`statistics` JSON 新增可选字段（旧记录读取兼容，但历史已保存的 GR&R/装夹
  记录不会自动重算，需重新创建以获得新口径）；GR&R 与重新装夹的 `ExpandedUncertainty` 语义由「6σ 研究变差/总 SD」
  改为真正的扩展不确定度（k=2/k=3），依赖该字段的 MES 映射需复核；`MetrologyStudyRequest` 新增可选 `unit`、
  `periodOrder`，旧请求保持兼容。
- **AI 视觉调试助手（第 6 项）**：新增 `VisionStudio.AI.Abstractions / AI.Providers / AI.Diagnostics / AI.Workflow / AI.Knowledge`
  与 `VisionStudio.Optimization` 六个模块及 `/api/ai/*` 端点。第一阶段提供圆拟合参数诊断：输入有效卡尺数、
  边缘对比度、拟合残差、角度覆盖、过曝比例与历史样本摘要，由确定性规则引擎输出问题清单与
  “当前值 → 建议值 + 风险等级”建议；本地规则引擎与可选的本地/云端 OpenAI 兼容模型均实现统一模型接口，
  模型只负责解释、不改建议数值，离线时自动回退本地模板。第二阶段支持自然语言生成候选检测流程
  （多孔圆拟合、孔径/孔间距 `value.range` 判定、布尔合并、`flow.result`、可选 `device.writeTag`），
  候选文档必须经 `VisionWorkflowCompiler` 编译校验后才能载入设计器。第三阶段提供确定性分层网格
  参数搜索计划与基于数据集验证结果的加权排名。所有 AI 建议保存前后快照、证据与状态历史，提供
  `/api/ai/suggestions` 查询、apply/undo/reject 与审计；AI 端点无发布配方、PLC 写入或设备运动能力，
  诊断请求不含图像字段。**升级注意**：`Ai` 配置默认 `OpenAiCompatible.Enabled=false`、隐私为
  `local-only`，无需联网即可启动；启用云端模型必须显式设置 `Ai:Privacy:AllowCloudProviders=true`。
- **点到直线距离增强（`measure.pointLineDistance`）**：新增 3D 输入 `point3D`（CoordinatePoint3D）与
  `line3D`（CoordinateLine3D），支持 3D 无限直线/线段距离、垂足/最近点 `closestPoint3D`/`projectedPoint3D`
  及标量 X/Y/Z；3D 有符号距离通过可选 `signedNormalJson` 投影到直线垂面，未提供时
  `signedDistanceDefined=false` 且 `signedDistance=lineDistance`。新增输出 `distanceVectorX/Y/Z`、
  `distanceDirectionX/Y/Z`、`distanceDirectionPolarDeg`、`signedNormalX/Y/Z`、`lineLength`、
  `projectionRatio` 与 `dimension`。支持单位转换：`targetUnit`、`pixelSize`、`allowUnprovenancedUnits`
  与输出 `unitConverted`/`unitConversionFactor`/`resultUnit`/`targetUnit`/`distanceInSourceUnit`；
  物理单位按 um/mm/cm/m/in 换算，2D px→物理需 `pixelSize>0`，3D 端点/点不同物理单位自动换算，2D 物理
  `sourceUnit` 需显式 `allowUnprovenancedUnits=true`（默认仍拒绝无溯源升级）。补充坐标系统信息输出：
  `pointFrame`/`lineFrame`/`resultFrame`、`pointUnit`/`lineUnit`/`lineEndUnit`/`resultUnit`、
  `coordinateMetadataSource`、`frameConsistent`、`lineEndpointsCompatible`、`pointValid`/`lineValid`；
  3D frame 不一致明确报错。**升级注意**：2D 默认参数与原 `point`/`line`、`sourceUnit=px` 行为及原有
  `distance`/`closestPoint`/`projectedPoint`/`projectionT` 输出保持兼容，`maxDistance` 门限按结果单位比较。
- **圆间距测量增强（`measure.circleSpacing`）**：新增可选 `circlesJson` 多圆数组输入（`{x,y,r}` 或 `[x,y,r]`，
  2..256 圆），同时保留 `circleA`/`circleB` 单对兼容；新增 `spacingMode=auto|pair|nearest|index|adjacent`
  选择主判定圆对（最近邻/指定排序后索引/阵列相邻对），`sortBy=input|x|y|radius|axis` 与 `sortDescending`
  定义圆排序策略（`indexA`/`indexB` 为排序后位置，`inputIndexA`/`inputIndexB` 为原始位置）。输出圆心距
  `centerDistance`、带符号边缘距离 `edgeDistance`、节距 `centerPitch`/`edgePitch`、方向角
  `directionAngleDeg`/`directionDeg360` 与单位方向向量；批量输出 `pairsJson`（全部无序圆对）、
  `adjacentPairsJson`、`nearestNeighborsJson`、全局最大/最小圆心距与边缘距离
  `minPairCenterDistance`/`maxPairCenterDistance`/`minPairEdgeDistance`/`maxPairEdgeDistance`
  （及 `minSpacing`/`maxSpacing`、有效间隙 `minPairGap`/`maxPairGap`）；阵列节距统计输出
  `arrayPitchCount`/`Mean`/`Min`/`Max`/`StdDev`/`Range`、边缘节距统计、`arrayPitchCoefficientOfVariation`、
  `arrayDirectionDeg`/`arrayDirectionCoherence`/`arrayDirectionDefined`。圆数量少于 2、JSON 非法、
  索引重复/越界、负半径会返回明确错误。**升级注意**：默认 `spacingMode=auto` 对旧 `circleA`/`circleB`
  保持原单对行为与原有 `gap`/`gapValid`/`relation` 语义，新增输出均为附加项；门限仍作用于所选主圆对。
- **同心度测量增强（`measure.concentricity`）**：新增显式输入 `datumCircle`（参考/基准圆）与 `measuredCircle`
  （被测圆），旧 `circleA`/`circleB` 保持兼容并继续在输出 `referenceCircle`/`measuredCircle` 标明角色；
  输出参考/被测圆心 `referenceCenter`/`measuredCenter` 与 `referenceRadius`/`measuredRadius`。新增
  `eccentricityMode=radial|diametral|coaxial`：`radial` 为半径制偏心量（`centerDistance`/`eccentricity`），
  `diametral` 为直径制同心度（2×圆心距），`coaxial` 为轴线同轴度（2×`axisRadialOffset`）；输出
  `measuredValue`/`toleranceBasis`/`toleranceLimit`/`toleranceUpperBound` 并以所选口径做公差判定，同时始终
  输出全部口径指标。偏移输出补充 `offsetX`/`offsetY`/`offsetDistance`/`offsetDirectionDeg`（0..360）、
  单位方向向量与 `directionDefined`。支持两圆不同坐标系：可选 `referenceTransform`/`measuredTransform`
  映射到同一目标坐标系（要求 TargetFrame/TargetUnit 一致）后比较，并输出 `comparisonFrame`/
  `comparisonUnit`/变换尺度。拟合不确定度支持质量 JSON 的 `centerStdDevX/Y`、`centerStdDev`、
  `centerUncertaintyPx`、`radiusStdDev`（兼容旧 fitError/coverage 退化），输出 `uncertaintySource`/
  `uncertaintyAvailable`/`referenceCenterUncertainty`/`measuredCenterUncertainty`/`offsetStdDevX/Y`。新增
  基准圆专属质量门 `requireReferenceQuality`/`maxReferenceFitError`/`minReferenceSampleCount`/
  `minReferenceCoverageDeg` 与 `referenceQualityOk`/`referenceQualityReason`。新增轴线同心度扩展：
  可选 `datumAxis` 直线或 `axisDirectionDeg` 方向，输出 `axisRadialOffset`/`axisAlongOffset`/
  `axisCoaxiality`/`axisSource`。**升级注意**：默认 `eccentricityMode=radial`、无变换/无新质量输入时保持
  旧行为（`circleA` 仍为参考圆）；`maxCenterDistance` 按所选 `eccentricityMode` 口径比较。
- **最佳拟合对齐增强（`measure.bestFitAlign`）**：`fitMode` 新增 `affine` 完整 2x3 仿射对齐（输出
  `scaleX`/`scaleY`/`shear`/`determinant`，均匀尺度仍以 `sqrt(|det|)` 参与尺度门限），刚体/相似/仿射均支持
  可选镜像开关 `allowMirror`（默认 false；仿射解出负行列式时 `found=false` 且 `reason=mirror-not-allowed`，
  允许时输出 `mirrorApplied`）；新增 `alignmentMode=contourICP|pointSetICP|procrustes` 以支持轮廓 ICP、
  无序点集最近顶点 ICP 或有序点对闭式对齐。新增可选输入 `weights`（点权重，按均值归一化）、
  `datumMeasured`/`datumReference` 基准点对约束（`datumWeight` 加权且不参与裁剪，输出 `datumApplied`/
  `datumCount`/`datumRmsError`/`datumMaxError`）与 `outlierMethod=trim|mad|none`/`outlierMadScale`
  （输出 `outlierCount`/`inlierRatio`/`outlierThresholdPx`/`outlierIndicesJson`）。残差评价新增
  `weightedRmsError`、最大偏差点 `maxDeviationPoint`/`maxDeviationSourceIndex`/`maxDeviationDistance`
  与逐点 `residualsJson`。**升级注意**：默认 `rigid`/`contourICP`/`trim`/`allowMirror=false` 保持旧行为，
  新增输出均为可选；`procrustes` 要求实测与参考点数相同。
- **旋转矩形测量增强（`measure.rotatedRect`）**：统一长/短边与角度语义：`width`/`length` 恒为长边、
  `height`/`breadth` 恒为短边，`angle`/`angleMod180` 为长边方向并按图像 y 向下、顺时针为正归一化到
  `[0,180)`，因此旋转跨越 90° 时不再出现长宽互换和角度跳变；`angleConvention` 明确该约定。新增可选输入
  `previousAngle`，将角度按 mod 180 连续化到最接近参考值的等价角并输出 `continuousAngleDeg`、
  `angleDeltaDeg`（仅提供参考时）与 `angleReferenceUsed`。输出四角点 `corners`/`cornersJson`/`cornerOrder`
  （从局部左上角起在图像坐标中顺时针 0..3）、轴对齐外接框 `outerBox` 与最大中心轴对齐内接框 `innerBox`。
  新增矩形偏差评价：`rectangularity`、`deviationRms`/`deviationMax`、`deviationTolerancePx`（新参数，默认 1px）、
  `inlierRatio`、`isRectangleLike`；方向稳定性：`edgeCoverageJson`/`minEdgeCoverage`、`edgeDirectionsJson`/
  `edgeGeometryValid`、`edgeDirectionDeviationDeg`、`directionStability`。**升级注意**：`angle` 的参考方向与
  取值范围统一为长边 `[0,180)`（旧流程若把 `angle` 当作无约定短边角使用需复核）；新增输出均为可选，
  `minArea` 与 `unit` 默认行为不变。
- **区域筛选多规则与单位换算（`region.filter`）**：在旧版单规则（`feature`/`min`/`max`）兼容基础上新增 `rulesJson`
  多规则数组（规则版本 `region-filter-rules-v1`，最多 64 条，每条 `{id, field, min, max, negate}`），
  `combineMode=and|or`、顶层 `negate`（NOT）与单规则 `negate/not`；支持字段 `area`、`perimeter`、
  `circularity`、`rectangularity`、`aspectRatio`、`anisometry`、`convexity`、`centroidX/Y`、
  `bboxX/Y/Width/Height`、`holeCount`、`meanGray`（可选 `image` 输入）、`orientationDeg`、`regionIndex`。
  新增 `sortBy`/`sortOrder`/`maxCount`（截断 `truncated`/`truncatedCount`）与 `measurementUnit`
  （px/mm/um/in）+`scale`（每像素单位数，长度乘 scale、面积乘 scale²，比例/计数/灰度/角度/索引不换算）。
  输出 `inputCount`/`matchedCount`/`rejectedCount`/`emittedCount`/`acceptedCount`、`originalIndices`、
  `filterDetails`（逐对象逐规则通过/剔除原因）、`ruleResultsJson`（规则定义、逐规则匹配/剔除统计、单位与
  排序）、`ruleVersion` 与 `unit`；`rulesJson` 非空时与旧版非默认参数冲突会在执行前拒绝。**升级注意**：
  新增参数/端口为附加项，`rulesJson` 为空时旧行为与旧 `filterDetails` 字段保持兼容。
- **标记分水岭分割增强（`region.markerSplit`）**：新增 `mode=gradient|distanceTransform`（gradient 保持灰度图地形；
  distanceTransform 基于前景距离变换反向图，在狭窄颈部切分粘连对象）、可选 `foreground` 输入与
  `foregroundThreshold`/`invertForeground` 前景来源（未连接时 gradient 模式不做前景评估，distanceTransform
  模式自动 Otsu）；`seedValidation=reject|warn` 检查种子是否在前景内部，`seedBoundaryMargin` 对靠近图像或
  前景边界的种子给出警告；基于前景连通目标统计每个目标种子数（多种子目标→`overSegmentationRisk`，无种子
  目标→`underSegmentationRisk`，无前景时以弱边界盆地诊断过分割）。输出 `region`（每个种子对应的区域）、
  `boundaryMask`（区域边界）、`seedCount`/`splitCount`（`count` 等于 `splitCount`，支持 2..255 个种子）、
  `quality`（边界对比度归一化质量）及逐区域 `quality`、`areas`/`centroids`/`regionsJson`（每区域面积、中心、
  包围盒、种子像素数、是否触及边界）、`warningsJson`/`warningCount`、`foregroundSource` 与 `diagnostics`。
  **升级注意**：默认 `mode=gradient`、无前景输入时保持旧标签图与计数行为；新增端口均为附加端口。
- **范围分割增强（`region.fromRange`）**：灰度模式保留 byte/uint2/int2/int4/real 原位深；颜色模式扩展支持单通道或
  BGR(A) 的 8U/16U/32F 输入与 RGB/HSV/Lab 每通道独立范围（HSV 色相可环绕）。新增可选 `roi`、`mask` 输入（与
  `region`/`domainImage` 共同限定有效分析域）；新增 `lowerInclusive`/`upperInclusive` 控制上下界开闭；
  `invert` 反选限制在有效分析域内。输出 `foregroundRatio`（有效分析域内前景比例）、`grayRangeSummary`
  （观测 min/max/mean 与有效边界/颜色通道摘要）、`thresholdSource`（parameters/ports/mixed）、
  `warningCount`/`warningsJson`（按 `narrowRangeRatio`/`wideRangeRatio` 输出 range-too-narrow /
  range-too-wide / empty-analysis-domain 警告），并新增 `regionObjectCount`、`connectedComponentCount`
  明确区分区域对象数与八连通组件数（`count`/`blobCount` 保持兼容）。**升级注意**：默认上下界仍为包含、
  无 ROI/mask 时行为与旧版一致；新增端口为附加端口。
- **ROI 栅格化增强（`region.fromRoi`）**：新增旋转矩形（`RotatedRectangle`）、圆环（`Ring`，`Radius` 外半径 +
  `InnerRadius` 内半径）形状，支持矩形/多边形/画笔的旋转角（画布坐标顺时针）与节点 `rotationDeg` 覆盖；
  画笔保留按顺序执行的添加/擦除操作。新增 `roiCoordinateSystem=imagePixelCenter|imagePixelCorner` 明确像素中心
  规则（输出区域始终为 `image-pixel-center-v1`）、`coordinateFrame` 与 ROI 自带 `CoordinateFrame` 元数据。
  输出生成的 `mask`、`effectiveArea`（裁剪后有效面积）、`clippedArea`/`clippedRatio`/`rasterizedArea`
  （被裁剪面积、比例与总栅格面积）、`roiCoordinateSystem`、`coordinateFrame`、`pixelCenterRule`、`rotationDeg`、
  `shapeType`。画布每轴上限提升到 32768，并新增 `maxCanvasPixels`（默认 6400 万，可调）预算参数，超限以
  `canvasBudgetExceeded` 提前失败。**升级注意**：矩形/圆/多边形/画笔在默认坐标系与零旋转下保持旧原生栅格结果；
  新增输出均为附加端口。
- **矩形拟合增强（`measure.fitRectangle`）**：新增 `mode=edgeFit|minAreaRect`（默认 `edgeFit`），`edgeFit` 保持原生
  FitRectangle2ContourXld 鲁棒拟合；`minAreaRect` 为纯托管凸包旋转卡尺最小外接旋转矩形，旋转不变且
  不依赖 JLVision），新增 `minRectangularity` 门限；输出 `mode`/`fitMethod`/`robustFitApplied`、
  `centerX/Y`、`width/height`、`length/breadth`、`aspectRatio`、`angle/angleMod180` 与 `angleDirection`
  约定、四个旋转角点 `corners`/`cornersJson`/`cornerOrder`、矩形度 `rectangularity`/
  `rectangularityPassed`/`isRectangleLike`、边缘方向诊断 `edgeDirectionsJson`/`edgeGeometryValid`/
  `edgeParallelismErrorDeg`/`edgePerpendicularityErrorDeg`，以及缺角/局部遮挡报告
  `underCoveredEdgesJson`/`missingCornerCount`/`missingCornersJson`/`partialOcclusion`（保留拟合矩形供复核）。
  **升级注意**：默认 `mode=edgeFit`、`minRectangularity=0` 时行为与旧版一致；新增输出均为可选，`minAreaRect`
  模式最少 3 点。
- **直线拟合增强（`measure.fitLine`）**：新增 `fitMethod=ols` 普通最小二乘（按方差主轴自动切换
  y 对 x / x 对 y 回归，水平线与垂直线稳定；原有 `tls` 继续提供正交距离总最小二乘，Huber/Tukey/
  RANSAC/Theil-Sen 保持不变）；新增 `outlierRatio` 输出、线段端点 `startPoint`/`endPoint`/
  `endpointSource`（最终内点投影范围）以及近重合点检查 `nearCoincident`/`nearCoincidentPairCount`/
  `nearCoincidentPointCount`/`minPointSeparation`（由 `nearCoincidentTolerance` 控制，0 关闭网格配对统计，
  精确重复仍由 `duplicatePointCount` 报告）。角度/位置不确定度沿用既有 `angleStdDev`/`lineOffsetStdDev`/
  `positionStdDev`/`covarianceJson`。**升级注意**：默认 `tukey` 行为不变，新增输出端口均为可选。
- **孔洞填充增强（`region.fillHoles`）**：新增 `processMode=union|perObject`（union 在整幅画布并集上按
  “边界连通背景→表面对象→1 级孔→内部前景岛→2 级孔…”BFS 计算嵌套层级；perObject 逐个输入对象在其
  包围盒内独立填孔并保持对象顺序、在孔洞记录中带 `objectIndex`）、`fillMode=all|level` 与 `holeLevel`
  （填充不超过指定嵌套层级的内部孔洞）、`maxHoleArea` 与 `preserveLargeHoles`（true 时保留超过面积上限
  的内部孔洞并计入 `preservedLargeHoleCount`；false 时以 `stage=large-hole-area` 明确拒绝）。边界连通的
  外部背景与内部孔洞分开统计：`internalHoleCount`/`holeCount`、`filledHoleCount`、`unfilledHoleCount`、
  `externalBackgroundCount`/`externalBackgroundPixels`；新增 `areaBefore`/`areaAfter`/`areaDiff`
  （与 `filledPixels` 同口径）和 `changedMask`（仅新增填充像素为 255 的 8 位变化掩膜）；`holesJson`
  逐条标注 `kind`（internal-hole / external-background）、`level`、`open`、`filled`、`preservedLarge`、
  `reason`。**升级注意**：`holeCount` 现在只统计内部孔洞（不再把与画布边界连通的背景算作孔洞）；
  新增端口均为附加端口，默认 `processMode=union`/`fillMode=all` 保持旧填充结果。
- **椭圆拟合增强（`measure.fitEllipse`）**：新增显式长/短轴与角度约定输出（`majorAxis`/`minorAxis`、
  `centerX`/`centerY`、`angleConvention`/`angleDirection`、`majorAxisUnitX/Y`、`majorAxisStart/End`）、
  轴比门限结论 `axisRatioPassed`、退化椭圆检测（`isDegenerate`/`degenerateReason` 与
  `degenerateAxisRatio` 门限，reason=`degenerate-ellipse`）、中心不确定度 `centerUncertaintyPx`、
  逐点拟合残差 `residualsJson`/`meanResidual`/`inlierResidualRms`/`inlierResidualMax` 及稳健阈值
  `outlierThresholdUsed`/`outlierThresholdSource`、采样覆盖结论 `coverageSufficient`/`coverageReason`
  与透视/斜视畸变诊断（`minorMajorRatio`、`estimatedTiltDeg`、`perspectiveDistortionRatio`、
  `perspectiveSeverity`、`perspectiveDistortionSuspected`、`perspectiveDiagnosticsJson`，可选
  `maxEstimatedTiltDeg` 门限，reason=`tilt-angle-exceeded`）。**升级注意**：默认参数下既有几何结果不变；
  新输出端口均为可选，`degenerateAxisRatio` 默认 10000 只拦截极端压扁椭圆。
- **固定半径圆拟合增强（`measure.fitCircleFixedRadius`）**：新增非对称径向误差范围
  （`maxAllowedRadialError` 外侧 + `minAllowedRadialError` 内侧，0 回退对称）、可选 `centerPrior`
  圆心先验输入与 `centerPriorWeight` 软约束、`outlierMethod=ransac` 固定半径两点圆交候选共识剔除
  （阈值/迭代/置信度/最小内点数/确定性随机种子），以及 `radiusDeviation`/`radiusDeviationPct`/
  `radiusDeviationSource`、`radiusUncertainty`/`radiusUncertaintySource`、`centerResidualsJson`（逐点
  径向残差向量与内点标记）、`inlierCount`/`outlierCount`/`ransacIterations`、`fitMode=centerOnly` 输出。
  当自由拟合半径偏离固定半径同时超过 3×自由拟合 RMS 与 `radiusDeviationWarningRatio`（默认 2%）×半径、
  径向残差呈系统性偏差或 RANSAC 剔除比例超过 30% 时，通过 `radiusWarning`/`warningCount`/`warningsJson`
  给出警告但不改变默认合格判定。**升级注意**：默认 `outlierMethod=none` 且不接 `centerPrior` 时算法
  结果与旧版一致；新增端口均为可选。
- **连通域节点完整计数、过滤与多标签输入（`region.connectedComponents`）**：支持 `region`（按 4/8 连通拆分）或
  `labelImage`（单通道 8U/16U/32S 多标签图，每个非零标签一个对象，原始索引保留标签值）二选一，可选 `image`
  用于平均灰度排序与逐区域质量；新增 `minArea`/`maxArea` 面积闭区间过滤、`maxRegions` 数量上限、
  `sortBy`（none/area/position/gray）与 `sortDirection`。输出显式区分 `componentCount`（拆分总数）、
  `filteredCount`（面积过滤数）、`emittedCount`/`count`（实际输出数）、`truncated`/`truncatedCount`
  （maxRegions 截断数与标志），并提供 `originalIndices`（输出顺序对应的原始组件索引）、`qualitiesJson`
  （逐区域质量：连接 image 时为该区域对画布其余像素的 Otsu eta²，否则为 JLVision 圆度）、
  `holeCount`/`holesJson`（逐区域孔洞数、孔洞面积与最大孔洞面积）、`filterDetails`（逐区域面积/位置/
  平均灰度/质量/孔洞及过滤/截断明细）与 `sourceMappings`。空输入遵循 `emptyPolicy`；旧输入的
  `count`/`area`/`found`/`region`/`image` 语义保持不变。**升级注意**：`region` 输入由必填改为与
  `labelImage` 二选一；新增输出均为附加端口。
- **区域分割模式化与统一输出（`jlvision.segmentation` + 四个标准分割节点）**：高级区域分割新增显式模式
  `threshold`（灰度区间阈值并拆分连通域）、`regionGrowing`（按种子与容差生长，`growSeedsJson` 最多 256 个
  `[row,column]` 种子）、`edgeSegmentation`（原生 Canny/NMS 边缘 + 闭运算提取被边缘包围的区域，8 位图），
  并保留 `watersheds`/`watershedsMarker`/`watershedsThreshold`/`mser` 兼容模式；每种模式只接受自身参数，
  对当前模式无关的非默认参数在原生调用前显式拒绝。支持 `image` 或 `domainImage` 二选一与 `roi` 端口/参数
  （结果按有效 ROI/domain 裁剪），新增 `minRegionArea` 小区域过滤、`maxRegions` 按面积保留上限
  （被省略时 `truncated=true`）与 `timeBudgetMs` 预算（超限以 `stage=time-budget` 拒绝）。统一输出
  `method` / `backend` / `candidateCount`（过滤前）/ `count`（过滤后）/ `foregroundRatio`（保留前景像素 /
  画布像素）/ `quality`（Otsu eta² 类间方差占比，0..1；前景或背景为空时为 0）/ `truncated`，
  `diagnostics` 记录有效参数、过滤/截断统计、前景/背景均值方差与耗时。新增标准节点
  `region.segmentThreshold`、`region.segmentRegionGrowing`、`region.segmentEdge`、`region.segmentWatershed`
  （单模式、精简参数、同样支持 ROI/domain 与统一输出）。**升级注意**：旧 `operator` 默认值与旧模式输出
  语义不变，新增端口为附加端口；跨模式非默认参数组合（如 threshold 模式携带非默认 `minArea`）现在会被拒绝。
- **测量节点统一结果模型（`measure.*` / `tolerance.*` / `jlvision.measure1d`）**：全部 48 个内置测量节点在
  目录中统一声明同一组结果端口：`found` / `passed` / `value` / `unit` / `nominal` / `tolerance` /
  `deviation` / `uncertainty` / `repeatability` / `confidence` / `sampleCount` / `inlierCount` /
  `outlierCount` / `algorithmBackend` / `diagnosticsJson`，并由调度器在输出契约校验前集中补齐。
  `found` / `passed` / `unit` / `algorithmBackend` / `diagnosticsJson` 恒有值；带门限的节点按
  `withinTolerance`/`qualityPassed`/`datumValid` 与门限开关推导 `passed`（未评估时等同 `found`），
  `nominal`/`tolerance`/`deviation` 仅在节点配置了标称或门限时输出，`uncertainty` / `repeatability` /
  `confidence` 等只在节点有对应统计证据时输出；没有证据的可选端口省略而不是写 0/NaN，摘要中保留 null。
  `diagnosticsJson` 合并节点原有 `diagnostics` JSON 并补充 `measurementResultSchema=measurement-result-v1`
  与统一字段；节点已有的同名端口（如 `measure.parallelism.deviation`）保持原语义。**升级注意**：
  新增端口全部为可选（既有 `found`/`unit`/`sampleCount` 的必需位不变），旧配方无需改动；
  若下游脚本按 `Summary` 标量顺序渲染，`diagnostics`/`diagnosticsJson` 已在摘要行中抑制。
- **位姿变换支持 PnP、2D→3D 平面约束与安全机器人目标（`coordinate.transformPose`）**：`pose`/`transform`
  改为可选，新增 `pnpPose`（Transform3D，来自 `match.pose3d`）、`cameraToTarget`（Transform3D）、
  `calibrationJson`、`extrinsics`/`extrinsicsJson`、`poseSource`、`confidence`、`reprojectionRms` 输入及
  `poseSource`、`confidence`、`minConfidence`、`rotationDirection`（ccw/cw）、`angleRange`
  （signed180/unsigned360）、`pixelConvention`、`roiOffsetX/Y`、`imageScaleX/Y`、`calibrationJson`、
  `distortionMode`、`extrinsicsJson`、`calibrationAsset`/`calibrationVersion`、`robot`、`guidanceMode`、
  `emitRobotTarget`、`baseFrame`、`toolFrame`、`tcpOffsetX/Y/Z`、`enforceWorkspace` 与 `workspaceMin/MaxX/Y/Z`
  参数。支持三种模式：planar（`pose`+`transform`，可选 calibrationJson 去畸变并保持旧版 2D 行为）、
  planeConstraint（`pose`+`calibrationJson` 内参/畸变+`extrinsics` 平面→相机外参，将像素位姿投影到
  Z=0 平面输出 `pose3D`/四元数/欧拉角）、pnp（`pnpPose`+`calibrationJson`，可用 `cameraToTarget` 合成到
  目标坐标系）。`poseSource` 必须非空并分类为 templateMatch/pnp/detection/manual/external，PnP 标签与
  `pnpPose` 必须匹配；`confidence` 支持 [0,1] 与 `minConfidence` 门限（`confidenceTooLow`）；
  `rotationDirection`/`angleRange` 控制 `thetaDeg` 约定与范围，CoordinatePose2D 内部保持规范 CCW 并输出
  `geometricThetaDeg`；输出 `inputPoseType`、`poseSource`/`poseSourceKind`、`poseConfidence`/
  `confidenceKnown`、`calibrationAsset`/`calibrationVersion`/`calibrationStatus`/`calibrationHash`、
  `transformChain`、`distortionModel`/`distortionApplied`、`extrinsicsUsed`、`calibrationPixelX/Y`/
  `undistortedPixelX/Y`、`rayScale`、`reprojectionRmsPx` 等。**安全约束**：`emitRobotTarget=true` 时才生成
  `robotTarget`（2D）或 `robotTargetJson`（3D）及 `robotTcpX/Y/Z`、`baseFrame`/`toolFrame`、
  `workspaceChecked`/`workspaceValid`/`workspaceBoundsJson`，且仅当 `calibrationStatus=bound`（已固定标定
  资产版本或 calibrationJson 内嵌版本）才允许，否则以 `robotTargetRequiresCalibration` 拒绝，禁止没有标定
  依据的位姿直接生成机器人目标。**升级注意**：原有 `pose+transform` 接线与 2D 输出保持兼容（默认
  poseSource=manual、ccw、signed180、像素中心、ROI 偏移 0、缩放 1、emitRobotTarget=false）；坐标位姿类型
  输出 `pose` 改为可选以支持 3D 模式。

- **像素点到坐标点变换增加显式标定管线（`coordinate.transformPoint`）**：`transform` 改为可选，新增
  `calibrationJson`、`extrinsics`（Transform3D）、`extrinsicsJson` 输入及 `pixelConvention`（center/corner）、
  `roiOffsetX/Y`、`imageScaleX/Y`、`distortionMode`（auto/brownConrady/fisheye/none）、`calibrationAsset`/
  `calibrationVersion`、`reprojectionRmsPx`、`calibrationWidth/Height`、`calibrationRegionJson` 参数。
  处理顺序：原始像素 → 像素中心/角点约定修正（corner 减 0.5）→ ROI 偏移与缩放补偿
  （calibrationPixel = roiOffset + centeredPixel / imageScale）→ 镜头畸变反演（Brown-Conrady 4/5/8/12/14 系数
  或 OpenCV fisheye 4 系数，迭代收敛校验）→ 平面 Transform2D（planar 模式，可叠加去畸变）或由
  calibrationJson 内参 + 平面→相机外参（Transform3D 或 extrinsicsJson 的 matrix/rvec+tvec/rotation+translation）
  解算去畸变射线与 Z=0 平面交点（intrinsicsExtrinsics 模式）。输出中间量 `calibrationPixelX/Y`、
  `undistortedPixelX/Y`、`transformMode`、`distortionModel`/`distortionApplied`；输出 `withinCalibrationRegion`/
  `calibrationRegionChecked`/`extrapolationWarning`（标定图像范围 `[-0.5,W-0.5]×[-0.5,H-0.5]` 与可选
  `calibrationRegionJson` 多边形/矩形）；输出 `physicalErrorEstimate`/`physicalErrorPx`/`physicalErrorKnown`/
  `physicalErrorUnit`/`physicalErrorSource`（RMS × 局部像素到目标尺度）；输出 `calibrationAsset`/
  `calibrationVersion`/`calibrationStatus`/`calibrationHash`，与 calibrationJson 内嵌 `assetId`/`version` 不一致报
  `assetMismatch`，配对缺失报 `calibrationAssetIncomplete`；新增告警码 `calibration-extrapolation`、
  `calibration-asset-unbound`。**升级注意**：原有 `point+transform` 接线、数值和输出保持兼容（默认像素中心、
  ROI 偏移 0、缩放 1、无畸变、无标定资产绑定）；原生 JLVision 镜头模型（area_scan_*）不支持在此直接做点
  去畸变，会报 `unsupportedDistortionModel`，请先用 image.undistort。

- **直线变换升级为 2D/3D、统一表示与求交（`coordinate.transformLine`）**：新增 `line3D`
  （CoordinateLine3D，新数据类型）+`transform3D`（Transform3D）与可选 `lineJson`，`line`/`transform`
  改为可选，必须且只能提供 `line+transform`、`line3D+transform3D` 或 `lineJson`+对应变换之一。
  新增参数 `lineKind`（auto/segment/infiniteLine）明确区分有限线段与无限直线，`otherLineKind` 指定
  线到线计算时另一条线的解释方式，`lineJson` 支持端点式、点方向式、2D 标准式 `{a,b,c}` 与 3D 双平面
  标准式 `{planes:[...]}`，`planeJson` 支持 `{a,b,c,d}`/`{nx,ny,nz,d}`/`{normal,point|d}`。变换后自动
  重新归一化方向向量并检查方向向量长度；输出 `lineFormJson`（统一点方向+标准形式）、
  `standardFormJson`、`effectiveIntervalJson`/`intervalKind`（finite/unbounded/splitAtPole）、
  `pointX/Y/Z`、`directionX/Y/Z`、`directionLength`/`inputDirectionLength`/`directionNormalized`、
  `length`/`lengthValue`/`outputLength`/`lengthScale`/`lengthChanged`（无限直线不输出长度与端点）、
  `angleDeg`/`inputAngleDeg`/`angleChangeDeg`/`directionAngleChangeDeg`（3D 为
  `azimuthDeg`/`elevationDeg`/`inputAzimuthDeg`/`inputElevationDeg`）。可选 `otherLine`/`otherLine3D`
  输出 `lineDistance` 与线线交点；`circle`/`contour`（源坐标系）输出线圆/线轮廓交点；`planeJson`（目标
  坐标系）输出线面交点与 `planeDistance`；汇总为 `intersectionRequested`/`intersectionStatus`/
  `intersectionCount`/`intersectionsJson`。非刚体仿射/投影变换显式输出 `nonRigidTransform`、
  `nonRigidLineDistortion`、`directionChanged`/`lengthChanged` 与 `distortionNote` 诊断，并新增告警码
  `non-rigid-line-distortion`/`line-direction-changed`/`line-length-changed`。新增数据类型
  `CoordinateLine3D` 已接入调度器/插件编解码/前端类型与目录快照。**升级注意**：原有 2D 线段输入/输出
  保持兼容；目录输出端口 `length`/`angleDeg` 改为可选以支持无限直线。

- **坐标系间位姿变换扩展为 2D/3D 并增加机器人引导输出（`coordinate.transformCoordinatePose`）**：
  输入新增 `pose3D`（CoordinatePose3D）+ `transform3D`（Transform3D）与可选 `tree`（FrameTree2D），
  `pose`/`transform` 改为可选，必须且只能连接 `pose+transform` 或 `pose3D+transform3D` 其中一组
  （冲突报 `conflictingInputs`，缺失报 `poseRequired`/`transformRequired`）。3D 变换要求刚体矩阵
  （正交、行列式 +1、齐次末行正确，否则 `invalidRigidTransform`），姿态显式按 `transformAfterPose`
  组合 `R_target = R_transform * R_pose`（`q_target = q_transform ⊗ q_pose`），输出规范四元数（`qw≥0`）、
  `quaternionJson`、`rotationMatrixJson` 及带 `eulerOrder`/`eulerConvention`/`eulerComposition` 的欧拉角；
  2D 保留 Jacobian 局部 X 轴映射并明确 `angleUnit=deg`、`angleDirection=CCW-positive`。新增 `poseType`、
  `path`/`pathNodes`/`hopCount`/`resolvedFromTree`、`comparisonJson`（`positionError*`、2D
  `signedAngleErrorDeg`、测地 `orientationErrorDeg`）、`determinant`，以及机器人引导字段：`robotTarget`
  （2D）或 `robotTargetJson`、`robotTcpX/Y/Z`、`robotTargetRDeg`、`baseFrame`/`toolFrame`（`baseFrame` 非空
  必须等于目标坐标系）、`tcpOffsetX/Y/Z`（工具局部轴，按输出姿态旋转）、成对 `calibrationAsset`/
  `calibrationVersion`（`calibrationStatus`，单填报 `calibrationAssetIncomplete`）与可选闭区间工作空间
  校验（`enforceWorkspace`，越界报 `workspaceOutOfBounds`）。诊断信封新增 `rotationRepresentation`、
  `handedness`、`angleDirection`、`rotationCompositionOrder`/`rotationComposition` 等字段；新增参数
  `eulerOrder`、`eulerConvention`、`baseFrame`、`toolFrame`、`robot`、`guidanceMode`、`tcpOffset*`、
  `calibrationAsset`、`calibrationVersion`、`enforceWorkspace`、`workspaceMin/MaxX/Y/Z`。**升级注意**：2D
  原有输入/输出保持兼容，但新增输出端口需前端重新生成目录（节点数仍为 263）。

- **坐标系树强校验与可追溯快照（`coordinate.frameTree`）**：按 sourceFrame（子）→ targetFrame（父）校验父子关系，
  每帧至多一个父节点；新增环路检测（`camera -> fixture -> robot -> camera` 一律报 `cycleDetected` 并给出完整环路径，
  包括 `A -> B -> A` 反向边对，构建期即失败而非运行时才发现）、多根检测（默认要求单一根，`allowMultipleRoots=true`
  仅用于显式森林）、大小写不敏感的重复坐标系名称检测（`duplicateFrameName`）。每条变换支持
  `transformKind`（static 默认 / dynamic）区分及 `validFrom`/`validUntil` 有效期（ISO-8601 UTC；`asOf` 提供时
  执行边界包含校验，过期/未生效分别报 `transformExpired` / `transformNotYetValid`）。新增参数
  `frameTreeVersion`（默认 "1"）、`timestamp`、`allowMultipleRoots`、`asOf`，新增输出 `roots`/`rootCount`、
  `frameTreeVersion`、`timestamp`/`asOf`、`staticTransformCount`/`dynamicTransformCount`/`hasDynamicTransforms`、
  `validityChecked`、`snapshotJson` 与确定性 `treeHash`（SHA-256，忽略输入顺序与相同重复边）、
  `visualizationJson`（按深度排列的节点/父子/边可视化数据）、`deletionImpactJson`（逐帧删除影响：被删变换、
  保留根、脱离帧）。**升级注意**：精确互逆的双向边对（`A->B` 与 `B->A`）过去被接受，现在按闭环拒绝，
  依赖该写法的流程需删除一条反向边；断开的多个分量需设置 `allowMultipleRoots=true` 或补齐连接；其余参数/输出向后兼容。

- **光照不均缺陷检测节点契约升级（`defect.unevenLight`）**：局部均值/背景模型
  （`backgroundMode=localMean|fixedBaseline`）；暗/亮/双向缺陷（`polarity`）；
  多尺度背景估计（`multiScaleBackground`）；背景图输出（`backgroundImage`）；
  光照不均匀度（`illuminationUnevenness`）；缺陷区域（原有 image）；
  固定照明基准（`fixedIlluminationBaseline`）；平场校正联动（`flatFieldLinked`）；
  大面积渐变 vs 真实缺陷区分（`gradientGuard`，低梯度=光照、高梯度=缺陷）；
  判别依据输出（`discriminationBasis`：threshold/bgStd/unevenness/lightingPixels/defectPixels）。
  **升级注意**：默认 localMean + both 行为兼容旧版。

- **区域灰度统计节点契约升级（`measure.regionIntensity`）**：均值/标准差/最小/最大（原有）
  + 分位数（`p1`/`p5`/`p50`/`p95`/`p99`）；多通道与 8/16/浮点位深（原有支持）；
  有效像素数（`validPixelCount`）；饱和比例（`saturationRatio`）；局部亮度均匀性
  （`uniformity` = 1−std/range）；良品基准比较（`baselineMean`/`baselineStd` →
  `grayDifference`/`snr`）；灰度差、对比度（`contrast`）、信噪比（`snr`）；
  空区域/小区域置信度警告（`confidenceWarnings`，<30px 强警告、<100px 谨慎）。
  **升级注意**：默认行为不变；新端口为附加端口。

- **参考图缺陷对比节点契约升级（`defect.referenceCompare`）**：参考图配准（原有
  translation/euclidean/affine/homography/features/edges）；多张良品参考图（1–5 端口 +
  package）；平均/中位/**最小差异**参考（`referenceAggregation=mean|median|minDiff`）；
  光照/亮度归一化（原有 meanStd/histogramMatch/gamma/flatField）；差异区域（原有）；
  参考图数量（`referenceSampleCount`/`referenceCount`）；相似度（`similarity`=`globalScore`）；
  参考图版本（`referenceVersion`）；产品型号与配方绑定（`productModel`/`recipeId`/`recipeVersion`）；
  参考图失效阻断（`requireValidReference`）；单参考警告（避免单图把正常个体差异判为缺陷）。
  **升级注意**：默认 mean 聚合行为不变；minDiff 为新增选项；推荐 2+ 张良品参考。

- **局部纹理异常节点契约升级（`defect.localTexture`）**：特征模式
  `featureMode=entropy|variance|lbp|gabor`；良品纹理基准（`baselineEntropy`/`baselineStd`）；
  局部窗口（`window`，原有）；异常分数图（`anomalyScoreMap`）；异常区域数量
  （`anomalyCount`/`count`）；方向纹理（`textureDirectionDeg`，gabor 用）；
  多尺度纹理（`multiScale`，window/2 × window × 2 取最大异常度）；
  背景纹理稳定性（`backgroundStability`）；边界与光照防护（`edgeMarginPx`/
  `illuminationGuard`，防止边界和光照变化被误判）。
  **升级注意**：默认 entropy + 单尺度行为兼容旧版。

- **划痕检测节点契约升级（`defect.scratch`）**：亮背景暗划痕/暗背景亮划痕（`polarity`）；
  黑帽/顶帽/方向滤波（`enhanceMethod=hessian|tophat|log|blackhat`，新增 blackhat）；
  不同方向划痕（`orientationMode`）；长度/宽度/方向（原有）；连续性（`continuity`）；
  断裂划痕合并（`bridgeGapPx`）；纹理背景抑制（`textureDirectionDeg`）；
  划痕骨架（`skeletonImage`）；区分划痕/裂纹/边缘噪声（`scratchCount`/`crackCount`/`edgeNoiseCount`）；
  局部对比度评分（`localContrastScore`/`maxContrastScore`）。
  **升级注意**：默认 hessian 行为不变；blackhat 为新增选项。

- **图像差分缺陷节点契约升级（`image.difference`）**：绝对/符号/归一化差（原有）；
  亮度对齐（`brightnessAlign`，均值/标准差匹配）；几何配准（原有 `registrationTolerance`）；
  mask 端口；阈值与形态学后处理（`morphologyOpen`/`morphologyClose`）；
  差异区域面积（`differenceArea`）与差异强度（`differenceIntensity`）；
  多参考图（`reference2`/`reference3`/`reference4` 取平均）；
  防轻微位移误判（`displacementTolerancePx`，容差内视为无位移）；
  配准误差输出（`registrationError`/`shiftX`/`shiftY`）。
  **升级注意**：默认模式/配准行为不变；新端口为附加端口。

- **胶路连续性节点契约升级（`defect.glueBead`）**：开环/闭环；断胶/分叉/堆胶/溢胶
  （`brokenGlue`/`branches`/`pileUp`/`overflow`）；骨架图输出；路径长度（`pathLength`）；
  宽度均值/最小/最大（`widthMean`/`widthMin`/`widthMax`）；端点位置
  （`endpointPositionsJson`）；分支数量；参考路径（`referencePathJson`，覆盖率
  `pathCoverage`）；局部缺失（`localMissingCount`）；多段胶路编号（`segmentCount`）。
  **拓扑/尺寸/路径/连续性四路分开判定**：`topologyPassed`/`widthPassed`/
  `pathPassed`/`continuityPassed`，`passed` = 四者 AND。
  **升级注意**：默认开环行为兼容旧版；`minWidth`/`maxWidth`/`referencePathJson` 为新增可选。

- **平场校正节点契约升级（`image.flatFieldCorrect`）**：暗场/亮场校正
  （`referenceMode=gainOffset|gain|offset`）；固定参考图（`fixedDarkPath`/`fixedBrightPath`）；
  参考图版本管理（`flatFieldVersion`/`expectedFlatFieldVersion`/`requireValidCorrection`，
  版本失效拒绝继续运行）；尺寸/曝光/位深检查（`sourceBitDepth`/`referenceBitDepth` +
  `exposureMismatchPolicy`）；校正残差（`correctionResidual`）；有效区域
  （`validMask`/`validRatio`/`validPixelCount`）；温度与相机参数关联
  （`calibrationTemperatureC`/`currentTemperatureC` + `cameraId`/`cameraModel`/`lensModel`）；
  过曝区域警告（`overexposureWarning`/`saturatedRatio`）。
  **升级注意**：默认行为不变；`requireValidCorrection` 默认关闭，开启后版本不匹配直接失败。

- **误报过滤节点契约升级（`defect.filter`）**：面积/长度/宽度/圆度/方向/位置过滤；
  多级规则（`rulesJson` 含 priority/field/op/value/classId 范围）与规则优先级；
  按缺陷类别过滤（`minClassId`/`maxClassId`）；逐规则剔除数量（`ruleRejectCountsJson`）
  与剔除原因（`rejectionReasons`）；白名单区域（`whitelistRegion` 端口，命中直接保留）；
  边界缺陷保留策略（`boundaryPolicy=drop|keep|flag`）；过滤规则变更审计
  （`filterAuditJson` + `rulesHash` + `operatorName`/`changeNote`）。
  统一输出 `inputCount`/`keptCount`/`rejectedCount`/`rejectionReasons`——
  不再只返回过滤后列表，可分析漏检风险。
  **升级注意**：默认门限行为不变；新端口为附加端口；旧 `removedByJson`/`removedCount` 保留。

- **边缘缺陷节点契约升级（`defect.edgeDefect`）**：缺陷五分类
  `chip`（崩缺）/`burr`（毛刺）/`notch`（缺口）/`crack`（裂纹）/`roughEdge`（粗糙边），
  不再把所有边缘异常归为一类；类型专用量 chipDepth/burrHeight/notchLength；
  缺陷起止位置（start/end）；缺陷剖面（profileJson/edgeProfileJson）；
  边缘方向约束（`edgeDirectionDeg`+`edgeDirectionToleranceDeg`）；
  多段缺陷合并（`mergeGapPx`，原有）；最大缺陷深度与面积（`maxDepth`/`maxArea`/`typeCounts`）。
  ClassId 映射：chip=1,burr=2,notch=3,crack=4,roughEdge=5（旧 dent/protrusion/missingEdge 兼容）。
  **升级注意**：默认 referenceMode=nominal 行为不变；旧 classification 字符串 dent/protrusion 仍可读。

- **动态阈值缺陷检测节点契约升级（`image.dynamicThreshold`）**：背景估计
  `backgroundMode=mean|median|model` + `backgroundSourceMode=realtime|fixed`（固定背景走
  background 端口或 `modelBackgroundPath`）；亮/暗/双向缺陷（`polarity`，原有）；
  窗口大小自动建议（`autoWindowSize` + `suggestedWindowSize`，约 minDim/8 奇数）；
  输出背景图（`backgroundImage`）与局部阈值图（`thresholdMap`=bg+offset）；
  缺陷像素数量（`defectPixelCount`）；分区阈值（`regionThresholdsJson`）；
  目标尺寸接近窗口警告（`windowTargetWarning`，自吸收风险）。
  **升级注意**：默认 mean + realtime 与旧版一致；新端口为附加端口。

- **缺陷趋势与 SPC 节点契约升级（`defect.trend`）**：按时间/批次/设备/型号分组
  （`batchId`/`deviceId`/`productModel`/`lineId`/`timestamp`/`groupBy`）；缺陷率趋势
  （`useDefectRate` + `sampleSizes`）；控制图 `chartType=individuals|p|np|c|u`（p/u 用率与
  理论限，np/c 用计数限）；均值/σ/移动极差（`movingRange` = MR̄，`sigmaFromMR`）；
  报警原因（`alarmReasons`：超限/同侧连跑/2σ 2-of-3/3σ/连升/换线换批）；
  连续上升趋势（`risingRunLength` 默认 6）；异常点规则（`enableNelsonRules`）；
  换线/换批标记（`changeoverJson`）；设备/材料/工艺异常归因（`category`）。
  同时输出 `cl`/`chartType`/`lastRate`/`risingTrend`/`groupSummary`。
  **升级注意**：默认 `chartType=individuals` 行为与旧版一致；p/u 需接 `sampleSizes`
  或设 `sampleSize`；旧输出 mean/sigma/ucl/lcl/slope/outOfControl 保留。

- **缺陷样本导出节点契约升级（`defect.dataset`）**：保存原图/预处理图/mask/轮廓与 JSON 元数据；
  良品/缺陷/不确定样本（`sampleKind=good|defect|uncertain`）；配方版本（`recipeVersion`/`recipeName`/
  `nodeParametersJson`）；相机曝光增益镜头（`cameraId`/`cameraModel`/`lensModel`/`exposureUs`/`gainDb`，
  可从图像元数据兜底）；设备路径自动脱敏（`desensitizePaths`，`/Users/<user>`）；样本哈希
  （SHA-256 + `skipDuplicateHash` 防同一图像重复保存）；数据集版本（`datasetVersion`）；
  人工标注状态（`annotationStatus=unlabeled|labeled|reviewed|rejected`）。
  样本 bundle 结构：`image / mask / annotation / recipe / camera / result / datasetVersion`。
  index.json schema 升到 2（可读 1）。
  **升级注意**：新端口为附加端口；默认 `desensitizePaths=true` 会脱敏导出路径；
  `skipDuplicateHash=true` 会跳过与索引哈希重复的裁剪；旧 index 可继续追加。

- **缺陷热力图节点契约升级（`defect.heatmap`）**：缺陷密度图（densityRows）+ 位置分区统计
  （`regionStatistics`，partitionRows×Cols）+ 固定坐标系叠加（`useFixedFrame`/`fixedOriginX/Y`/
  `coordinateFrame`）+ 批次/时间/型号（`batchId`/`productModel`/`timestamp`/`shift`）+
  热点区域（`hotspotsJson`，阈值默认 mean+1σ）+ 密度与严重度（`maxDensity`/`meanDensity`/
  逐格 severity）+ 归一化（`normalizationMethod=count|density|perSample|log|zscore|max`）+
  防样本数误导（`sampleCount` + perSample/zscore/max，颜色按归一化密度而非原始计数）+
  工艺分析导出（`exportJson`，schema=defect-heatmap-export-v1）。
  同时输出 `hotspotCount/maxDensity/meanDensity/regionStatistics/normalizationMethod`。
  **升级注意**：颜色从“原始计数/max”改为“归一化密度/max”；跨批对比请用 perSample 或 zscore，
  并设 `sampleCount`；旧 `hotspotX/Y/concentration/countsJson` 保留。

- **缺陷几何特征节点契约升级（`defect.geometry`）**：逐缺陷输出面积、周长、长宽、长宽比、
  圆度、矩形度、凸度、主方向、骨架长度、最大内接圆与最小外接矩形；像素/毫米/微米/英寸单位
  （`measurementUnit` + `scale`，像素原生值保留 `*Px` 键）；几何不确定度
  （lengthSigma/widthSigma/angleSigmaDeg/areaSigma，轮廓=亚像素、包围盒=量化误差）；
  类型专用特征（scratch-like 线性度 / blob-like 紧凑度 / edge-like 边界距）；
  边界接触缺陷单独标记（`boundaryTouching` + `boundaryTouchingCount` + `edgeDistancePx`，
  画布 `canvasWidth/Height` + `edgeMarginPx`）。新增汇总端口
  `totalPerimeter/maxCircularity/maxRectangularity/maxConvexity/maxSkeletonLength/
  maxInscribedRadius/scratchLikeCount/blobLikeCount`。
  **升级注意**：`geometryJson` 内 `length/width/area` 改为物理单位（`scale=1` 时与旧值一致），
  旧像素值迁移到 `lengthPx/widthPx/areaPx`；`maxLength/maxWidth/totalArea` 标量同步按 scale 输出。

- **缺陷聚类节点契约升级（`defect.cluster`）**：多特征聚类（位置/面积/颜色/纹理/形状，
  color/texture 走可选 `featuresJson`）；三种算法 `clusterMode=connected|dbscan|hierarchical`
  （connected 保持历史 union-find + 外接矩形间隙口径；dbscan 带 `minPts`，噪声点单独成簇不丢；
  hierarchical 支持 single/complete/average 连接并在 `mergeDistancePx` 处剪枝）；
  距离度量 `distanceMetric=boundingBoxGap|centroid|hybrid`。防误合并门限：`maxAreaRatio`、
  `requireSameClass`、`colorTolerance`/`textureTolerance`/`shapeTolerance`——相邻但特征差异大
  的独立缺陷不并簇，计入 `rejectedByFeatureGuard`。`minClusterSize`/`minClusterArea` 过小簇
  拆回单例（不静默丢弃）。统一输出簇边界（`clusterBoundsJson`）、簇内数量（`memberCountsJson`/
  `memberCount`/`maxMemberCount`）、簇间距（`min/max/meanInterClusterDistance` +
  `interClusterDistancesJson`）与聚类前后数量变化（`inputCount`/`outputCount`/`countReduction`/
  `countChanged`）。
  **升级注意**：默认 `clusterMode=connected` + `linkDistancePx` 行为与旧版一致；新参数均为可选附加；
  旧输出 `mergedCount`/`clustersJson` 保留。

- **缺陷分类节点契约升级（`defect.classify`）**：支持规则分类 / 模型分类 / 混合三路
  （`classificationMode=rules|scores|hybrid`），模型分数经 `classScoresJson` 端口或参数输入；
  多标签（`multiLabel` + `multiLabelThreshold`）；未知类别（`classId=0` / `className=unknown`）；
  拒识阈值（`rejectThreshold`）；缺陷等级（规则 `classLevel=minor/major/critical`）；
  小样本与类别不平衡（`classWeightsJson` / `minClassSamples` / `classBalanceJson`）；
  分类依据（`rationaleJson`）；人工复核回流（`humanReviewJson` 覆盖自动结果，可回流训练）；
  模型与训练数据版本（`modelVersion` / `trainingDataVersion`）。统一输出
  `classId / className / classConfidence / unknownScore / modelVersion` 及
  `classConfidencesJson`（逐目标逐类置信度）。
  **硬约束**：`classConfidence < rejectThreshold` 时一律落未知类别，**低置信度结果绝不直接
  判定为具体缺陷类型**；规则置信度由边界余量构造，压线命中不会拿满分。
  **升级注意**：旧配方 `rulesJson` 字段兼容（新增 className/classLevel/weight 可选）；
  旧输出 `unclassifiedCount`/`classCountsJson` 保留；新增端口为附加端口。

- **缺陷节点统一契约（defect-contract-v1）**：所有 Category=Defect 节点统一输出
  `found` / `confirmed` / `passed` / `defectCount` / `defectType` / `defectLevel` / `confidence` /
  `totalArea` / `maxArea` / `maxLength` / `maxWidth` / `centroid` / `boundingBox` /
  `contours` / `mask` / `severity` / `quality` / `diagnosticsJson`，并统一支持 ROI/mask、
  最小缺陷面积（`minDefectArea`）、合并距离（`mergeDistancePx`）、边界排除（`edgeMarginPx`）、
  形态学后处理（`morphologyOpen`/`morphologyClose`/`fillHoles`）、像素→物理单位
  （`measurementUnit`/`scale`/`calibrationId`/`calibrationVersion`）、缺陷等级
  （`majorLevelThreshold`/`criticalLevelThreshold`）、置信度（`minConfidence`）、算法版本
  （`algorithmVersion`）、样本保存（`saveSamples`/`sampleDirectory`）与误报/漏报统计
  （`enableAccuracyStats`/`groundTruthJson`）。三个判定概念严格分开：
  **found=检测到候选缺陷，confirmed=经过规则或分类确认，passed=是否满足产品判定标准**；
  无确认阶段的节点 `confirmed ≡ found`，无产品门限的默认“无 confirmed 缺陷即合格”，
  口径写入 `diagnosticsJson.semantics`。节点自有的 `found`/`passed`/等级/严重度端口优先保留，
  既有 diagnostics 字段（evidence/配准/门限明细）合并保留，不被契约覆盖。
  目录注入由 `DefectCatalogContract` 完成，运行时由调度器 `DefectContract.PostProcess` 在
  输出校验前补齐；`DefectUnifiedContractTests` 锁定目录声明与三概念语义。
  **升级注意**：新增端口对旧配方为附加端口，无需改图；下游若曾用字符串 JSON 手工解析
  `diagnostics`，现统一为 `defect-contract-v1` 语义字段 + 节点自有字段合并，字段名保持兼容。

- **三维点（`coordinate.point3D`）手性、深度校验、点云批量、变换链与协方差传播**：新增显式 `handedness`
  （默认 `rightHanded`；`leftHanded` 对已知机器人坐标系报 `robotHandednessConflict`、与 `frameContractJson`
  冲突报 `handednessMismatch`，并附 `left-handed-frame` 告警）与输出 `handedness`。深度校验：新参数
  `invalidDepthValuesJson`（哨兵值数组）+ `invalidDepthPolicy`（`fail` 抛 `invalidDepth` / `markInvalid` 输出
  `depthValid=false`、坐标 `valid=false` 与 `invalid-depth` 告警）；`allowNegativeZ` 默认 false（负 Z 报
  `negativeDepth`）；`minZ`/`maxZ` 工作空间越界报 `outOfWorkspace`。新增 `depthQuality`/`confidence`
  输入与参数（`depthQuality` 0..1、`confidence` (0,1]，-1 未知）及输出与 `*Known` 标志。新增 `covarianceJson`
  （3×3 有限/对称/半正定协方差，非法报 `covarianceInvalid`；与显式非零 sigma 混用报 `conflictingInputs`）
  或由 `sigmaX/Y/Z` 展开对角协方差；输出 `covarianceKnown`/`covarianceJson`（3×3），沿变换链按
  `C' = R·C·Rᵀ` 传播且坐标 sigma 取结果对角线平方根（旋转后轴向 sigma 同步变化）。新增 `transformChainJson`
  （刚性 4×4 变换数组，严格校验右手/正交/行列式与相邻坐标系/单位，报 `invalidChain`/`chainFrameMismatch`/
  `chainUnitMismatch`），输出变换后的 `point/x/y/z/frame/unit`、`transformPath`、`chainApplied`/`chainStepCount`、
  `inputFrame` 及顺序应用与组合矩阵的探针 `residual`（`conditionNumber=1`）。新增 `pointsJson` 点云批次
  （`[x,y,z]` 或 `{x,y,z,depthQuality?,confidence?,valid?}`，非法报 `invalidCloud`）：逐点执行深度/工作空间
  校验、变换链与协方差传播，输出 `pointCloudJson`（统一 CoordinatePoint3D JSON 数组）、`pointCloudDetailsJson`
  与 `pointCount`（单点几何端口在批次模式省略，相关输出改为可选）。`valid/confidence/depthQuality/pointsJson/
  transformChainJson/covarianceJson` 均有同名可选输入端口覆盖参数。法向量、来源帧号、深度采集时间与点云
  索引留作后续扩展（未在本版实现）。
  **升级注意**：负 Z 默认拒绝（`allowNegativeZ=true` 方可通过）；`coordinate.point3D` 单点输出在非批次模式
  保持不变，`point/x/y/z/magnitude/azimuthDeg/.../coordinateJson` 改为可选输出以支持批次模式。
- **坐标点（`coordinate.point`）显式坐标空间、`valid/confidence/label` 输入、范围限制、批量点与检测/轮廓/区域生成**：
  新增可选输入 `valid`/`confidence`/`label`（覆盖同名参数）、`points`+`labels`（批量点列表）、`detections`、
  `contour`、`region`；`sourceMode` 支持 `manual`（默认）、`detection`（取 `detections[detectionIndex]` 中心，
  `label` 默认 `class:<ClassId>`，置信度取检测值）、`contour`（`contours[contourIndex]` 多边形质心，退化取点均值）、
  `region`（`regionIndex` 组件像素质心，`-1` 合并全部组件）、`points`（PointList → `pointsJson`，每项为统一坐标
  JSON 数组，`pointCount` 为数量，可附 `labels` 数量必须匹配，否则 `labelCountMismatch`）；模式外多余输入报
  `conflictingInputs`。`confidence` 必须位于 (0,1]（`-1`/缺省表示未知，0 拒绝），写入统一坐标不确定度并输出
  `confidence`/`confidenceKnown`；`label` 输出点标签。`coordinateSpace`（`auto`/`pixel`/`physical`）与输出
  `coordinateSpace` 明确区分像素坐标（要求 `unit=px`）和物理坐标；`detection/contour/region` 恒为像素坐标并拒绝
  `physical` 或非 px 的显式单位，`points` 必须显式选择 `pixel`/`physical`，手动模式 `auto` 按单位推断
  （`px`→pixel，其余→physical）；冲突报 `coordinateSpaceMismatch`，`unit` 选项新增 `px`。新增 `minX/maxX/minY/maxY`
  坐标范围限制，越界报 `outOfRange`（同时保留 ±1e9 硬上限）。**原点策略**：`(0,0)` 不再自动有效，未提供显式
  `valid` 字段（输入/参数）时报 `originValidityUnconfirmed`；批量点中未显式 valid 的 `(0,0)` 条目输出
  `valid=false` 并附 `origin-unconfirmed` 告警。单点输出新增 `label/confidence/confidenceKnown/coordinateSpace/
  sourceMode/pointCount`，批量模式仅输出 `pointsJson/labels/pointCount` 等并省略单点几何端口。
  **升级注意**：若旧流程以 (0,0) 作为占位并用默认 `valid=true` 输出，现在必须显式设置 `valid`；单点已有输出
  在非批量模式下保持不变，`point/x/y/frame/unit/frameValidation/coordinateJson` 改为可选输出以支持批量模式。
- **坐标距离（`coordinate.distance`）多度量、3D/点到线/点到平面、单位换算与不确定度**：`distanceMode`
  支持 `pointToPoint`（默认）、`pointToLine`（2D 点 + `line`）、`pointToPlane`（3D 点 + `planeJson`）。
  新增可选输入 `pointA3D`/`pointB3D`/`line`（`pointA`/`pointB` 改为可选）；2D/3D 混接报 `typeMismatch`，
  缺半对输入报 `missingInput`，模式外多余输入报 `conflictingInputs`。点对点度量新增 `x`/`y`/`z`
  方向距离（`metric` 仍支持 euclidean/manhattan），输出新增 `dz`、`signedDistance`、`distanceUncertainty`、
  `uncertaintyKnown`、`metric`、`dimension`、`frame`、`unit`、`projectionMode`、`projectionApplied`、
  `unitConversionApplied`、`projectedX/Y/Z`。点到线支持 `projectionMode=orthogonal`（无限直线垂直投影，
  默认）或 `segment`（投影到线段并夹取端点）；点到平面由 `planeJson`（normal/point/frame/unit）定义并做
  法向归一化；两者支持 `signed` 选项输出有符号距离（线：Start→End 左侧为正；平面：沿归一化法向为正；
  点对点传 `signed=true` 拒绝）。**坐标系检查**：不同坐标系一律拒绝（`frameMismatch`，绝不直接相减或
  自动换系）；同坐标系内机械单位 mm/cm/m/um/in 自动换算并置 `unitConversionApplied=true`，px 不与机械
  单位混算（`unitMismatch`）。`distanceUncertainty` 按一阶 1σ 传播（两点独立方差 A²+B² 相加；点到线/面按
  投影梯度；线与平面视为精确），全部 sigma 为 0 时 `uncertaintyKnown=false`。欧氏距离改用 hypot 保持
  极大/极小尺度下的数值稳定（原有数值稳定性测试保持通过）。
  **升级注意**：同坐标系内 mm↔cm 等原来直接报 `unitMismatch` 的组合现在自动换算成功，依赖旧拒绝行为的
  断言需改为跨坐标系或 px↔mm；`coincident` 以 `|signedDistance|` 与容差比较；点到线/点/平面未连接
  `line`/`planeJson` 缺失的错误码为 `missingInput`/`planeInvalid`。
- **常量变换（`coordinate.transformConstant`）资产化、有效期、哈希与矩阵导入导出**：新增 `version`、
  `calibrationAsset`、`validFrom`/`validUntil`（ISO-8601 UTC）字段与输出 `version`/`calibrationAsset`/
  `validFrom`/`validUntil`/`validityStatus`；未生效报 `notYetValid`、过期报 `expired`（到点及之后），
  有效期与版本/资产标识一并计入内容哈希。平移 `x`/`y`、旋转 `angleDeg`、缩放 `scaleX`/`scaleY`
  分别配置（默认 1,1 保持原刚体行为；0 缩放拒绝，负缩放触发 handedness 告警），另输出 `determinant`。
  新增 `matrixJson`（6 数 2×3 或 9 数 3×3 齐次，`matrixOrder` 声明行/列主序，3×3 齐次行仅在相反顺序
  成立报 `matrixOrderMismatch`）导入等价矩阵；含剪切以 `unsupportedMatrix` 拒绝（改用
  `coordinate.transformAffine`）；与分量参数混用报 `conflictingInputs`。输出规范 `matrixJson`（行主序 2×3）、
  `matrix3x3Json` 与 `exportJson` 发布件；`exportJson` 含 `hash`（SHA-256 `transformHash`，覆盖坐标系/单位/
  矩阵/版本/资产/有效期）。新增 `calibrationAssetJson` 可从导出的发布件（或同 schema 标定资产 JSON）加载
  变换定义并重算核对哈希（篡改报 `assetHashMismatch`，冲突的手动分量/帧参数报 `conflictingInputs`，
  版本/资产/有效期不一致报 `assetMismatch`）；新增 `expectedHash` 钉住已发布哈希，任何参数改动触发
  `hashMismatch`，防止运行期无审计修改。`hashVerified` 标明本次是否校验了钉住哈希，`assetSource`
  标明定义来自 inline 还是 assetJson，`residual` 为矩阵路舍入/重组残差。
  **升级注意**：旧参数与默认行为（刚体、无有效期、inline）结果不变；如工作流曾保存含 `x`/`y`
  等显式默认参数，启用 `calibrationAssetJson`/`matrixJson` 前需清除这些分量键（否则按防混用规则拒绝）。
  适用：固定相机外参、机械坐标偏置、工装坐标偏移、固定像素→毫米映射。
- **变换组合（`coordinate.transformCompose`）顺序链、相邻校验、缓存与矩阵对比**：可选新增
  `transformC`/`transformD` 输入，支持最多 4 段连续变换自动合并为单个 S→T 变换；`order=outerInner`
  （默认）按 transformA→transformB（→C→D）顺序执行，`order=innerOuter` 反向执行（B→A 或 D→C→B→A）。
  相邻段的坐标系与单位逐段严格校验：不匹配按步报错并给出 `step i (portA -> portB)`、期望/实际帧与单位、
  `frameMatch`/`unitMatch`（错误码 `frameMismatch` / `unitMismatch` / `frameUnitMismatch`），单位绝不自动换算。
  输出 `transformPath`（如 `camera -> fixture -> robot`）、`viaFrame`（多段为中间帧链 `M1 -> M2`）、
  `order`（规范化为 outerInner/innerOuter）、`stepCount`、`chainJson`（有序输入端口、帧链、逐段矩阵）、
  `matrixJson`（组合后规范行主序 2×3）、`inputMatricesJson`、`matrixComparisonJson`（组合前各输入矩阵
  vs 组合后矩阵、行列式乘积/比值/一致性误差、顺序作用与组合作用在 (0,0)/(1,0)/(0,1) 探针上的残差）与
  `cacheHit`。新增 `useCache`（默认 true）按有序输入的坐标系/单位/矩阵数值缓存组合结果（每节点上限 64 条），
  相同输入重复执行跳过重算并令 `cacheHit=true`；组合结果条件数 >1e12 拒绝。前端节点配置弹窗在参数页展示
  按当前 `order` 与已连线输入推导的“实际组合链”（输入点、逐次变换、输出点；相邻坐标系静态不匹配时告警；
  无法静态推导的帧显示 `?`）。`residual` 为顺序作用与组合矩阵的探针残差。
  **升级注意**：新增输入/参数均可选，旧两输入流程数值结果与既有两个输出（`viaFrame` 仍是单中间帧）不变；
  仅新增输出与 `innerOuter` 多段语义；`viaFrame` 在两段以上时为 `M1 -> M2` 拼接字符串。
- **仿射变换（`coordinate.transformAffine`）矩阵输入与防混用扩展**：新增 `matrixMode=matrix` 读取
  扁平矩阵 JSON（6 数 2×3 或 9 数 3×3 齐次，末行必须 `[0,0,1]`），`matrixOrder` 显式声明
  `rowMajor`（`[a,b,tx,c,d,ty]`）或 `columnMajor`（`[a,c,b,d,tx,ty]`）且嵌套数组一律拒绝；
  3×3 若仅在相反顺序下齐次行成立，以 `matrixOrderMismatch` 拒绝并指出应改的顺序，不再静默转置；
  `components` 模式下同时提供 `matrixJson`，或 `matrixMode=matrix` 下残留任何分量参数/端口，报
  `conflictingInputs`。输出规范行主序 `matrixJson`（含 order/rows/cols/values）、`matrixOrder`、
  `yAxisDirection`、`inverted` 与分解后的 `scaleX/scaleY/rotationDeg/translateX/translateY/shear`
  （矩阵模式按 `A=R(θ)·[[sx,shear·sy],[0,sy]]` 规范分解，scaleX≥0，scaleY 携带镜像符号）。
  新增 `yAxisDirection=down` 图像坐标约定（+Y 向下，正旋转角为屏幕顺时针，矩阵按 `R(-θ)` 构造；
  默认 `up` 保持原笛卡尔口径）；`invert=true` 输出逆变换并交换源/目标坐标系与单位（行列式取倒数，
  `residual` 报告往返闭合残差）；可选 `points` 输入批量输出 `transformedPoints`/`pointCount`；
  `sourceWidth`/`sourceHeight` 成对开启后输出 `validRegion`（轴对齐包围盒）、`validArea`、
  `validRegionJson`（源矩形四角变换后的四边形、面积、是否镜像、方向）。行列式/条件数继续按原阈值
  拒绝奇异与 >1e12；新增 `warnConditionNumber`（默认 10000，0 关闭）超过时输出 `near-singular-matrix`
  软告警。诊断补充 `matrixColumnMajor2x3`、`forwardDeterminant`、`rotationSense`、布局/剪切/矩阵口径说明
  与所有参数来源。
  **升级注意**：新参数均有默认值，旧流程与已保存配方行为不变（默认 `components`/`up`/不取逆）；
  但 `components` 模式下显式设置 `matrixOrder=columnMajor` 会被拒绝，`matrixMode=matrix` 下残留任何
  分量参数/端口也会被拒绝（防止两条路径混用）；`invert=true` 时 `sourceFrame`/`targetFrame`/`unit`/
  `determinant`/分量输出全部描述逆变换。
- **二维/三维位姿节点与显式姿态约定（`coordinate.pose` / `coordinate.pose3D`）**：`coordinate.pose` 明确为 2D 位姿节点
  （Pose2D，角度单位为度并规范到 (−180, 180]，由 `angleUnit` 标明），新增行优先 `rotationMatrixJson`（2×2）、
  `homogeneousMatrixJson`（3×3，[[R,t],[0,1]]）、`poseSource` / `provenanceJson` 位姿来源记录，以及可选
  `referencePose` 输入（同坐标系/同单位）输出 `positionError`、`positionErrorX/Y`、`angleErrorDeg`（0..180）与
  `signedAngleErrorDeg`。新增 `coordinate.pose3D`（独立数据端口类型 `CoordinatePose3D`，与 `CoordinatePose2D`
  区分）：平移 X/Y/Z + 姿态可由欧拉角（显式 `eulerOrder` 六种轴序 + `eulerConvention` intrinsic/extrinsic，
  角度为度并规范到 (−180, 180]）或四元数（`qw/qx/qy/qz`，Hamilton w 在前，自动归一化并取规范符号 w≥0）给出；
  始终同时输出规范四元数（`qw..qz`、`quaternionJson`）、按轴命名的欧拉角（`eulerXDeg/YDeg/ZDeg`）以及
  `eulerOrder`/`eulerConvention`/`eulerComposition`（如 `R = Rz * Ry * Rx (intrinsic ZYX)`）、
  `rotationMatrixJson`（3×3 行优先）、`homogeneousMatrixJson`（4×4 行优先）、`poseSource` / `provenanceJson` 与
  参考位姿误差（`positionError`、`positionErrorX/Y/Z`、`angleErrorDeg` 测地角 0..180）。`match.pose3d` 同步显式
  输出其欧拉角约定（`eulerOrder=ZYX`、`eulerConvention=intrinsic`、`eulerComposition`），不再有无标识的 RPY 约定。
  **升级注意**：现有 `coordinate.pose` 参数与旧输出语义不变，新增端口均为附加端口，旧配方无需修改；
  新增数据端口类型 `CoordinatePose3D` 追加在 `VisionDataType` 末尾，不改变既有枚举数值。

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

- **坐标节点统一异常与诊断输出（`coordinate.*`）**：所有坐标节点（含 `coordinate.transformAffine`
  及新增的 `coordinate.pose3D`）统一输出诊断信封端口：`valid`、`found`、`errorCode`、`warningCount`、
  `sourceFrame`、`targetFrame`、`unit`、`transformPath`、`conditionNumber`、`residual`、`diagnosticsJson`。
  - `valid` 继承统一坐标的 `Valid`（变换节点按输入传播，`valid=false` 会被标记而不是修正）；
    `found` 成功执行恒为 true；成功时 `errorCode=none`；`warningCount` 统计软告警
    （`unverified-frame` / `invalid-coordinate` / `non-rigid-transform` / `handedness-changed` /
    `provenance-incomplete` / `duplicate-edges-removed`，明细在 `diagnosticsJson.warnings`）。
  - `sourceFrame`/`targetFrame` 为本次跨越的起止坐标系（`coordinate.frameTree` 没有单一坐标系对，故不声明/不输出这两个端口）；
    `transformPath` 为实际路径（如 `Workpiece -> Fixture -> RobotBase`，单坐标系为坐标系名，`frameTree` 为空串）；
    `unit` 为输出单位（`frameTree` 多条边单位不一致时为 `mixed`）；`conditionNumber` 为所用线性映射的
    条件数（无线性映射的字面量节点为 0）；`residual` 为逆变换往返残差、三维刚体矩阵残差或坐标树反向边闭合残差（精确或不适用的节点为 0）。
  - `diagnosticsJson` 与既有 `diagnostics` 同内容：在节点原有诊断字段之上合并上述信封字段与 `warnings` 数组；
    **`diagnostics` 里的顶层 `valid` 现在反映实际有效性**（此前固定写 `true`），原有节点诊断字段全部保留。
  - 失败消息统一为 `{nodeType} errorCode={code}: {原说明} {结构化失败 JSON}`，仍抛出 `InvalidOperationException`；
    `code` 覆盖 `invalidFrame` / `unknownFrame` / `unverifiedFrame` / `frameMismatch` / `unitMismatch` /
    `frameUnitMismatch` / `invalidUnit` / `nonFinite` / `outOfRange` / `degenerateTransform` / `illConditioned` /
    `handednessChanged` / `implicitCoordinateGuess` / `projectivePoleCrossing` / `conflictingGraph` /
    `noPath` / `lengthBelowMinimum` / `invalidJson` / `invalidParameter` 等，未命中时回落 `invalidInput`。
  **升级注意**：新端口为增量输出，旧流程与已保存配方无需改动；按完整错误文本前缀或逐字匹配旧异常消息、
  或断言 `diagnostics.valid` 恒为 `true` 的脚本/测试需同步调整。frameTree 未提供 `sourceFrame`/`targetFrame`。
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
