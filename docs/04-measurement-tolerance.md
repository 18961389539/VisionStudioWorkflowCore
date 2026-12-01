# 04 测量与公差节点改进建议

覆盖 45 个节点。P0=正确性/安全/错误放行，P1=可靠性/性能/可诊断性，P2=体验/维护。路径相对于仓库根目录。影像法测量结果不应直接解释为标准计量或认证结果。
> **P1 收口状态（2026-11-30 复核）**：
> P1 68 条 → ✅ 已复核 68。
> 逐条状态与证据见 [07-p1-status-matrix.md](07-p1-status-matrix.md)。
> **P2 收口状态（2026-11-30）**：P2 8 条 → ✅ 已闭环 8；证据见 [08-p2-status-matrix.md](08-p2-status-matrix.md)。














## 边缘与拟合

### `jlvision.measure1d` — 一维边缘测量
- **P1｜建议**：统一单位契约，增加 valueKind/profileUnit/profileCoordinateOrder；顶层 px 不能概括灰度投影边。
- **P1｜建议**：部分非法原生行不要一律令全部 measurementValid=false；输出 validCount/invalidCount/partialValid。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionMeasure1dNode.cs:171,190,256`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionOperatorSurfaceMeasure1dTests.cs:17`。
- **验收**：投影单位与坐标契约固定；单行缺失时有效边可追溯，partialValid 与放行一致。

### `measure.arcFit` — 圆弧拟合
- **P1｜建议**：区分圆弧拟合与整圆拟合后推缺口；短弧/噪声弧增加弧约束拟合、分段诊断和拟合点集。
- **P1｜建议**：radiusUncertainty 应标为几何敏感度，或补充协方差/确定性重采样区间。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Profile.cs:117,153`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/P1RemainingAcceptanceTests.cs:111`。
- **验收**：10°/30°/90° 已知弧加噪声后偏差区间可复现；多段弧明确原因。

### `measure.bestFitAlign` — 最佳拟合对齐
- **P1｜建议**：增加残差放行门和双向残差；当前 found 不要求 RMS 合格，单向距离会漏掉参考侧缺失特征。
- **P1｜建议**：输出 nearestSegmentEvaluations/elapsedMs 并设操作数或耗时预算。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementAlignNodes.cs:210,238,372,402`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchMeasurementAlignTests.cs:149`。
- **验收**：单向遮挡用例最大偏差不被低估；大残差/超预算不得作为 GD&T 有效对齐。

### `measure.caliperArray` — 卡尺阵列测宽
- **P1｜建议**：覆盖率基于有效采样跨度而非站点编号，增加有效弧长、最长连续弧长和逐站有效采样比。
- **P1｜建议**：补位深归一化契约，ToGray8 当前未传 inputBitDepth。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CaliperArrayNode.cs:79,180-181`；对照 `backend/src/VisionStudio.Engine/Nodes/SubpixelNodes.Caliper.cs:431`。
- **验收**：仅端点有效而中间缺失时空间覆盖失败；10/12 bit 指定位深后行为一致。

### `measure.caliperCircle` — 卡尺找圆
- **P1｜建议**：分离候选搜索带与拟合公差，避免偏心圆在一侧被预先剔除；拟合后再判半径/圆心偏差。
- **P1｜建议**：明确角度方向和覆盖定义，区分采样点覆盖与含端点半步的物理覆盖。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/SubpixelNodes.Caliper.cs:458,582,835`；`backend/tests/VisionStudio.Engine.Tests/RoiCorrectionSafetyTests.cs:178`。
- **验收**：偏心圆不被搜索带削偏；均匀整圆与 minCoverageDeg=360 的语义一致。

### `measure.caliper` — 卡尺找边
- **P0｜建议**：歧义拒绝后 summary 不再发布被拒边缘的 position/x/y/strength，确保与 found=false 一致。
- **P1｜建议**：对比度限制到 0..255，并记录 UInt16 归一化、实际位深和对比度单位。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:401,502-510,548-557`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementContractBatchTests.cs:15`。
- **验收**：等强双边缘时 summary/outputs 均失败；10 bit 指定位深后阈值可复现。

### `measure.caliperLine` — 卡尺找线
- **P1｜建议**：增加有界逐卡尺诊断，记录索引、状态、强度、拟合误差、裁剪长度和候选，而非只有聚合分类。
- **P1｜建议**：角度不确定度标注为条件估计，并在支撑退化时保持缺失。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/SubpixelNodes.Caliper.cs:119,280,302`。
- **验收**：局部遮挡/单站异常可定位；少量聚拢点不输出零不确定度。

### `measure.caliperWidth` — 双边缘卡尺测宽
- **P1｜建议**：原生边对按端点去重并验证次优对；重复 pair 不能成为 runner-up。
- **P1｜建议**：公开位深归一化证据，确保 edgeThreshold 在 10/12 bit 下含义一致。
- **依据**：`backend/src/VisionStudio.Algorithms/JLVisionPairMeasurement.cs:50-61`；`backend/src/VisionStudio.Engine/Nodes/CaliperWidthNode.cs:98`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/CaliperWidthTests.cs:17`。
- **验收**：同几何边对不重复；runner-up 来自不同端点；指定位深后诊断完整。

### `measure.fitEllipse` — 椭圆拟合
- **P1｜建议**：修正径向残差定义或改真实最近椭圆距离；当前近似直接用于 maxRadialError 门限。
- **P1｜建议**：增加角度覆盖、离心率上限和离群点剔除，5 点不足以保证可信椭圆。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/SubpixelNodes.Fit.cs:47,89,113`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/FitQualityGateTests.cs:144`。
- **验收**：高椭圆比和短弧对比精确距离；邻边点被识别或降低放行性。

### `measure.fitCircle` — 多点拟合圆
- **P0｜建议**：保证点集重排后结果一致；稳健圆种子按数组索引采样，重排会改变局部解。
- **P1｜建议**：公开种子容差、尝试次数和角度覆盖；当前硬编码 2 px 且无覆盖门。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ExtendedMeasurementNodes.cs:274,294-325`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementP2ContractTests.cs:525`。
- **验收**：含离群点点集打乱后圆心/半径在声明容差内；短弧即使低残差也不自动高置信。

### `measure.fitLine` — 多点拟合直线
- **P1｜建议**：审计重复点权重；当前只排序不去重，重复关键点会隐式增加权重。
- **P2｜已闭环**：输出有界内点/离群点索引和逐点残差，便于现场修正。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ExtendedMeasurementNodes.cs:171,195,475`。
- **验收**：重复点不静默改变结果或明确报告权重；离群点可映射原端口。

### `measure.fitCircleFixedRadius` — 固定半径拟合
- **P1｜建议**：增加最小弧覆盖和可观测性门；arcCoverageDeg 当前只输出不参与 found。
- **P1｜建议**：参数 maxRadialError 改名 maxAllowedRadialError，避免与输出实测误差同名。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementAlignNodes.cs:539,622,653`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchMeasurementAlignTests.cs:42`。
- **验收**：极小弧不自动放行；限值与实测值 schema 不再同名。

### `measure.fitRectangle` — 矩形轮廓拟合
- **P1｜建议**：边覆盖改用分边投影、稳健分位数和接触支撑数，避免单离群点拉长覆盖。
- **P1｜建议**：补原生部分输出契约：输入轮廓与返回矩形数量不一致时不能按列表错位绑定。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedNodes.cs:409,479,507`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:152`。
- **验收**：离群点不虚增覆盖；空/部分退化/失败/抽稀逐输入可追溯。

## 几何测量与公差

### `measure.concentricity` — 圆心偏移量
- **P1｜建议**：明确图像坐标 y 向下时 Atan2 的方向，输出 angleDirection 或统一数学坐标。
- **P1｜建议**：将圆拟合质量传播为圆心偏移不确定度，而不只分别检查 RMS/点数/覆盖。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryToleranceNodes.cs:230,254`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementQualityBatchTests.cs:106`。
- **验收**：四个 cardinal directions 固定方向；短弧/整圆不确定度包络与放行一致。

### `measure.circleSpacing` — 圆间距
- **P1｜建议**：相切分类容差与两圆拟合不确定度关联，并输出分类置信区间。
- **P2｜已闭环**：明确零半径圆语义，增加 allowPointCircle 或拒绝圆际间隙使用。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ExtendedMeasurementNodes.cs:100-107`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementContractBatchTests.cs:99`。
- **验收**：边界附近微扰时分类翻转落在声明不确定度内。

### `tolerance.runout` — 圆跳动/全跳动
- **P1｜建议**：增加独立 maxAngularGapDeg 和采样方向；当前只由总覆盖间接约束最大缺口。
- **P1｜建议**：输出角步长、峰值间距上界和近阈值加密复测状态，避免峰间漏采。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GdtNodes.cs:591,608,739`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/GdtNodeTests.cs:165`。
- **验收**：两次采样间窄峰不得直接放行；集中采样可被最大缺口独立拒绝。

### `measure.wallThickness` — 圆环壁厚测量
- **P1｜建议**：修正角度文字并输出方向；Cos/Sin 在 y 向下图像中为顺时针，而目录写逆时针。
- **P1｜建议**：所有门限进入 toleranceEnabled/evaluationState，包括 maxMeanApproximationError。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryToleranceNodes.cs:114,126,191`；`backend/src/VisionStudio.Engine/Catalogs/Geometry/GeometryToleranceCatalog.cs:31`。
- **验收**：仅密度门时状态完整；不同坐标系角度方向可自动核验。

### `measure.colorDifference` — 色差测量（ΔE76）
- **P0｜建议**：参考图配准需要同帧或实际变换证据；当前只信任 referenceRegistered 和手填残差。
- **P1｜建议**：明确直方图分位为桶上界，增加 overflow-aware 精确分位；全零差异应区分已测量但无色差。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ColorEnhancementNodes.cs:186-211,243,337`。
- **验收**：不同坐标框架但同尺寸参考拒绝；P99 不伪装精确值；零差异状态明确。

### `measure.curvature` — 轮廓曲率
- **P1｜建议**：windowUniformityOk 参与结果有效性；补 requested/fittedWindowCount 和 invalidWindowRatio。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Profile.cs:489,506,567`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/P1RemainingAcceptanceTests.cs:204`。
- **验收**：断口/密集簇导致窗口不均或有效比例不足时不放行；无效区间可定位。

### `measure.contourDistance` — 轮廓距离
- **P1｜建议**：采样误差参与判定；报告值接近 limit 时要求 dense resample 或按保守上界评价。
- **P1｜建议**：单向模式不执行反向全量扫描，并输出实际段比较次数/耗时。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Profile.cs:978,1001,1075`。
- **验收**：阈值附近粗采样不直接放行；aToB 不承担无用双向成本。

### `jlvision.contourFeature` — 轮廓特征提取
- **P1｜建议**：所有原生输出检查有限性；混合矩、方向、面积、长度时逐分量声明单位，而非顶层猜测。
- **P1｜建议**：distanceCc 审计与主结果使用同一 distanceDefinition。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionContourFeatureNode.cs:90-131`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionOperatorSurfaceContourFeatureTests.cs:16`。
- **验收**：点到线段模式主值与审计一致；NaN/Inf 或未知单位结构化失败。

### `measure.contourThickness` — 真实轮廓壁厚
- **P1｜建议**：失败时保留有界部分样本、无效索引和 pairing 原因，标量测量仍保持缺失。
- **P1｜建议**：将 coverageComplete 拆为 samplingPlanComplete 与 extremaGuaranteed，避免把采样完成当极值证明。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ContourThicknessNode.cs:47-59`；`backend/src/VisionStudio.Algorithms/ContourThicknessMeasurement.cs:63,80`。
- **验收**：法向配对失败可定位；覆盖字段不再被解释为严格极值保证。

### `tolerance.datum` — 基准坐标系（A+B 投影）
- **P0｜建议**：增加 datumValid/releaseAllowed，让质量不足默认阻止下游发布，即使 pose 保留供诊断。
- **P1｜建议**：输出 B→A 投影的 projectionT/outsideSupport 和原点不确定度。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GdtNodes.cs:157,178-182,215-225`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementP2ContractTests.cs:273`。
- **验收**：质量未知/不足或投影远离支撑段时 datumValid=false；下游默认拒绝。

### `tolerance.drf` — 基准坐标系（A、B 交点）
- **P1｜建议**：即使距离门关闭也报告并限制原点外推；输出 originWithinMeasuredSegments。
- **P1｜建议**：明确 primary=A/secondary=B、严格 90° 假设和 fit-quality 来源，避免把普通拟合线称完整 DRF。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.ThreadGear.cs:525,561,569`。
- **验收**：关闭门限但交点远离支撑段时不可发布；优先级和正交假设可读。

### `measure.grayHistogram` — 灰度直方图与百分位
- **P1｜建议**：明确线性分位定义；当前 percent/100×count 不是 (count-1) 插值口径。
- **P2｜已闭环**：评估 16 位支持，增加源位深、bin 范围和缩放模式，而非隐式截断。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureRegionNodes.cs:118,196`；`backend/src/VisionStudio.Engine/Nodes/ColorEnhancementNodes.cs:16`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/FeatureRegionNodeTests.cs:54`。
- **验收**：0/100%、空域、单 bin 可复算；16 位明确支持或拒绝。

### `measure.parallelism` — 平行度/垂直度
- **P1｜建议**：评价长度从 B 线段长度解耦，增加独立 evaluationLength；当前 zoneWidth 随 B 表示范围变化。
- **P1｜建议**：输出基准/评价平面和坐标系，禁止把图像平面 endpoint spread 直接当完整 GD&T 公差带。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryToleranceNodes.cs:683-700`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/P1RemainingAcceptanceTests.cs:30`。
- **验收**：改变 B 范围但方向不变时角度误差不变；zone width 只随显式评价长度变化。

### `measure.lineSpacing` — 线段间距测量
- **P1｜建议**：保留有符号距离并增加重叠跨度、最大缺口和斜率；当前只存绝对距离，覆盖率可被端点聚集欺骗。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:519-545`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementQualityBatchTests.cs:16`。
- **验收**：有效样本聚一端不得判完整覆盖；交叉线可显示符号翻转。

### `measure.pointLineDistance` — 点线距离
- **P1｜建议**：补 sourceFrame/sourceUnit，防止像素距离进入标定流程后被当作毫米。
- **P2｜已闭环**：明确有符号距离为 Start→End 左法向，并输出 convention。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ExtendedMeasurementNodes.cs:31-59`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementP2ContractTests.cs:48`。
- **验收**：px 进入标定帧给警告/拒绝；反转端点后距离不变、符号按约定翻转。

### `measure.mzCircle` — 最小区域圆
- **P1｜建议**：不要把五起点一致当全局最优证明；增加确定性全局算法、下界或接触点验证，修正目录过强表述。
- **P1｜建议**：检查接触点角度分布和采样覆盖，避免短弧得到过小 zone width。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Profile.cs:284,311,319`；`backend/src/VisionStudio.Engine/Catalogs/Geometry/MeasurementGapCatalog.cs:129`。
- **验收**：多峰/短弧/强离群点与独立全局参考解对比；证据不足不宣称最小区域。

### `measure.blobs` — 多斑点分析
- **P1｜建议**：明确圆度口径；面积排除孔洞而周长/外框来自填孔轮廓，建议输出 holeCount/eulerNumber 或改名 outerContourCircularity。
- **P2｜已闭环**：增加 touchesDomainBoundary 和阈值稳定性诊断，不将其称为标准置信度。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DetectionNodes.cs:63-91`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/BlobAnalysisTests.cs:37`。
- **验收**：环形与同外框实心斑点可区分；触边目标有显式状态。

### `measure.rotatedRect` — 最小外接旋转矩形
- **P0｜建议**：物理单位放行必须基于真实 calibrationScale/calibrationId；当前 unit≠px 即可 dimensionalUseAllowed=true，但宽度仍是像素。
- **P1｜建议**：非矩形 ROI 按真实边界判断触边，不用轴对齐包络近似。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryNodes.cs:621-624,690-696,718`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementP2ContractTests.cs:241`。
- **验收**：手填 mm 不开放物理放行；圆形 ROI 对角外包络不造成虚假触边。

### `measure.contourDeviation` — 轮廓偏差（采样）
- **P0｜建议**：screeningOnly 必须阻止发布；当前相位敏感结果仍可能 withinTolerance=true。
- **P1｜建议**：有符号距离和相位复测增加比较次数/耗时预算，超限明确降级。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryToleranceNodes.cs:812-818,830-859,883`。
- **验收**：起始相位显著改变最大偏差时 withinTolerance=false；大输入降级原因可解释。

### `measure.roundness` — 轮廓圆度（采样）
- **P1｜建议**：增加 toleranceEnabled/evaluationState；maxDeviation=0 关闭门时不应输出看似通过。
- **P1｜建议**：区分采样点覆盖与含端点支持覆盖，并明确影像采样径向极差不是标准圆度仪。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryToleranceNodes.cs:357,391,438`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/GeometryToleranceNodeTests.cs:89`。
- **验收**：关闭公差为 not-evaluated；均匀整圆与 360° 门限关系符合声明。

### `measure.straightness` — 轮廓直线度（采样）
- **P1｜建议**：限制最小区域带 O(H×N) 工作量并支持取消；20000 点密集凸包可接近 4 亿次投影。
- **P1｜建议**：大坐标先去原点再计算凸包/投影；非有限宽度返回失败而非 0。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryToleranceNodes.cs:626,643,651`。
- **验收**：大偏移小形状与平移前一致；超预算可取消；数值失败不输出零偏差。

## 剖面、专用几何与计量模型

### `measure.profileFilter` — 轮廓滤波
- **P1｜建议**：reflect 模式核截断也应显式处理，当前强制压到剖面四分之一后仍成功。
- **P1｜建议**：统一物理量输出；residualPeak/RMS/usableLength 仍只有像素值。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ProfileMath.cs:149-154`；`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Profile.cs:674-680`。
- **验收**：短剖面截断有明确策略；physical 模式下载荷和单位一一对应。

### `tolerance.profile` — 轮廓度
- **P0｜建议**：非 px 标签不能证明已标定；接真实标定来源、尺度和坐标系，未标定只允许 measurement-only。
- **P1｜建议**：验证样本顺序和理论要素范围；乱序样本会降低相邻间距，直线段外样本需标记。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ProfileToleranceNode.cs:65,137,177`。
- **验收**：乱序不降低采样误差；无标定证据不发布；理论段外样本明确拒绝/标记。

### `measure.roughness` — 轮廓粗糙度
- **P1｜建议**：gateEnabled 同时考虑 maxRa/maxRz；仅 Rz 门当前会显示关闭。
- **P1｜建议**：输出 Nyquist/欠采样不可分辨声明，避免把影像 Ra 当完整表面粗糙度。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Profile.cs:821,877,911`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementGapNodeTests.cs:280`。
- **验收**：仅 maxRz 时门状态正确；提高欠采样频率必须提示不可分辨。

### `measure.metrology` — 计量模型（多对象测量）
- **P0｜建议**：统一 Pose2D 角度约定；metrology 正角度为图像顺时针，而 roi.transform 为逆时针，同 pose 直连方向相反。
- **P1｜建议**：避免先四舍五入再算残差，并传递 ellipse/rectangle2 的 qualityStatus。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MetrologyNodes.cs:345,398,512`；`backend/src/VisionStudio.Engine/Nodes/ShapeMatchNodes.cs:354`；`backend/src/VisionStudio.Abstractions/VisionData.cs:203`。
- **验收**：30° pose 下 ROI 与 metrology 落在同一物理位置；微米阈值不受 0.0001px 量化影响。

### `roi.transform` — 定位修正 ROI
- **P1｜建议**：参考完整性校验图像哈希、base pose 和 ROI 版本，而不只检查图存在及尺寸。
- **P1｜建议**：输出修正后 ROI 图内覆盖；完全出画仍 poseValid=true 不合理；reference base64 不长期留在 summary。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ShapeMatchNodes.cs:264,308,545`；`backend/tests/VisionStudio.Engine.Tests/RoiCorrectionSafetyTests.cs:74`。
- **验收**：篡改任一参考字段拒绝；零覆盖有原因；大参考不膨胀运行摘要。

### `measure.metrologyResult` — 提取计量结果
- **P1｜建议**：VisionMetrologyResult 携带 qualityStatus/qualityKnown；当前只验几何和残差，无法区分质量未知。
- **P2｜已闭环**：resultsJson 增加 schema 版本和失败原因，保留 add failure/quality unknown/residual-exceeded。
- **依据**：`backend/src/VisionStudio.Abstractions/VisionData.cs:203`；`backend/src/VisionStudio.Engine/Nodes/MetrologyResultNode.cs:121,145`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MetrologyResultNodeTests.cs:25`。
- **验收**：ellipse 未知质量传到选择结果；失败对象保留原因；geometryValid 不被当质量通过。

### `jlvision.regionFeature` — 区域特征提取
- **P0｜建议**：拒绝区域画布与图像尺寸不一致，避免在未对齐画布上计算灰度特征。
- **P1｜建议**：混合面积、长度、矩和比值时逐分量输出 {value,unit,kind}，并检查原生值有限。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionRegionFeatureNode.cs:34-39,98-111,143`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionOperatorSurfaceRegionFeatureTests.cs:19`。
- **验收**：尺寸不一致调用前失败；分量单位可机器读取；NaN/Inf 不输出。

### `measure.gear` — 直齿圆柱齿轮几何
- **P2｜已闭环**：避免把理论计算命名实测；measurementOverPins 改 calculatedMeasurementOverPins，或增加实测输入/偏差。
- **P1｜建议**：验证渐开线 Newton 逆解收敛，输出 residual/converged 并检查定义域和压力角范围。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.ThreadGear.cs:245,286,314`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementGapNodeTests.cs:351`。
- **验收**：理论输出明确标记；边界组合不收敛必须失败。

### `measure.thread` — 螺纹测量
- **P0｜建议**：取消仅凭影像图案开启的认证语义；pitchDiameter 只是大小径平均估计，不能 certifiedUseAllowed=true。
- **P1｜建议**：crest 增加亚像素峰细化，输出每 interval 源索引和采样不确定度。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.ThreadGear.cs:68,94,143-163`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementGapNodeTests.cs:321`。
- **验收**：影像模式不输出认证节径；改变 sampleStep 时节距在声明误差内稳定。

### `tolerance.stackup` — 公差累叠
- **P0｜建议**：非对称贡献不能按 (plus+minus)/6 后输出 nominal±3σ；应明确拒绝或按分布偏移计算。
- **P2｜已闭环**：统一非空单位和 contribution schema 版本。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.ThreadGear.cs:347,387-405`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/MeasurementGapNodeTests.cs:380`。
- **验收**：非对称 RSS 要么拒绝要么正确偏移；空单位和旧 JSON 有确定契约。

### `tolerance.position` — 真实位置度
- **P0｜建议**：增加 releaseAllowed；默认要求真实 datum、datumValid、标定来源和单位一致，未接 datum/px 仍 withinTolerance=true 不合理。
- **P1｜建议**：overlay 按 datum 角度绘制旋转矩形，而非图像轴对齐。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GdtNodes.cs:381-401,430-444,495`。
- **验收**：identity datum 或仅改单位标签不能发布；45° datum 下 overlay 与 X/Y 判定一致。

## 本组覆盖

45/45，每个节点恰好一个条目。审查覆盖卡尺、拟合、几何公差、剖面、齿轮/螺纹、计量模型和结果选择实现；重点复核了单位标签、质量放行、坐标角度和采样覆盖问题。
