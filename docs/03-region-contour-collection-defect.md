# 03 区域处理、轮廓处理、集合处理与缺陷检测节点改进建议

覆盖 51 个节点。P0=正确性/安全/数据损坏，P1=可靠性/性能/可诊断性，P2=体验/维护。路径相对于仓库根目录。
> **P1 收口状态（2026-11-30 复核）**：
> P1 44 条 → ✅ 已复核 44。
> 逐条状态与证据见 [07-p1-status-matrix.md](07-p1-status-matrix.md)。
> **P2 收口状态（2026-11-30）**：P2 4 条 → ✅ 已闭环 4；证据见 [08-p2-status-matrix.md](08-p2-status-matrix.md)。














## 区域处理

### `jlvision.segmentation` — 高级区域分割
- **P1｜建议**：原生调用前检查画布总像素、标记对象数和坐标契约；诊断补主/次区域面积与空结果原因。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedNodes.cs:199-226`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:97-109`。
- **验收**：超大画布和错误坐标在调用前拒绝；空输入、空标记、正常空结果有不同状态。

### `region.connectedComponents` — 连通域拆分
- **P1｜建议**：增加画布总像素上限和 sourceMappings 诊断预算；单轴限制不能约束掩码与标签内存。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionNodes.cs:408-426`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/RegionNodeTests.cs:70-78`。
- **验收**：超预算在 Mask 前失败；4/8 邻域、空区域和大对象映射有回归。

### `region.fillHoles` — 填充区域孔洞
- **P1｜建议**：整幅标签统计增加像素预算；holesJson 限制条数并输出总数和 diagnosticsTruncated。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionNodes.cs:674-709`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/RegionNodeTests.cs:26-37`。
- **验收**：大量孔洞时 JSON 有界且总数准确；开放/超面积/封闭孔结论不变。

### `region.filter` — 区域属性筛选
- **P1｜建议**：校验托管测量与原生 SelectShape 结果一致，并保留 CoordinateSystem/SchemaVersion/SourceRegionId。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionNodes.cs:474-500`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/RegionNodeTests.cs:155-166`。
- **验收**：六种特征的 accepted 与输出对象完全一致；退化椭圆不造成诊断/结果分歧。

### `region.fromRange` — 范围分割（区间）
- **P1｜建议**：保留内层 areaRatio/largestComponentArea，并增加画布总像素预算。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionNodes.cs:204-212,240-291`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/RegionNodeTests.cs:41-67`。
- **验收**：最终诊断同时含阈值、像素类型、命中面积、面积比和最大对象面积；超预算提前失败。

### `region.fromRoi` — ROI 转像素区域
- **P1｜建议**：裁剪诊断覆盖所有 ROI 类型；光栅化前限制多边形/笔刷点数和操作数。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureRegionNodes.cs:224-264`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/FeatureRegionNodeTests.cs:85-105`。
- **验收**：完全越界返回 found=false 和告警；越界圆/多边形及高裁剪比可诊断。

### `image.reduceDomain` — 限定图像处理域
- **P0｜建议**：只有 image-pixel-center-v1 区域可附加到图像；尺寸相同但坐标语义不同应拒绝。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionNodes.cs:607-645`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/RegionNodeTests.cs:105-126`。
- **验收**：坐标契约不一致拒绝；重复缩减取交集；空 domain 的 passthrough 不退化全图。

### `region.boolean` — 区域交并差
- **P1｜建议**：复用一次并集计算 unionArea；桥接诊断同时检查 A、B 两侧来源。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionNodes.cs:145-159,534-542`。
- **验收**：四种运算面积和方向不变；B 侧多对象桥接可报告；union 只执行一次。

### `region.boundary` — 区域边界
- **P1｜建议**：明确并输出邻域和画布边缘约定，补单像素、对角接触、贴边区域黄金掩码测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureRegionNodes.cs:430-496`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/FeatureRegionNodeTests.cs:117-125`。
- **验收**：4/8 邻域夹具固定；贴边缺失数与 missingOutsidePixels 一致。

### `region.convexHull` — 区域凸包
- **P1｜建议**：为凸包外部轮廓点统计增加预算和超限诊断，避免复杂大画布无界提取。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureRegionNodes.cs:452-489,632-645`。
- **验收**：面积、孔洞填充和 unionFirst 桥接结论不变；超预算给阶段、候选数和上限。

### `region.fromContour` — 轮廓转区域
- **P0｜建议**：增加轮廓总点数和单轮廓点数预算；自交检测使用可取消、空间加速实现，避免最坏 O(n²)。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionGapNodes.cs:351-410,456-469`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/RegionGapNodeTests.cs:90-110`。
- **验收**：超点数在光栅化前拒绝；大轮廓可取消；合法轮廓/孔洞/expand 回归不变。

### `region.fromMask` — 掩码转区域
- **P1｜建议**：ConnectedComponents 前增加掩码总像素预算；当前组件/run 预算在原生标签图分配后才检查。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MaskToVisionNodes.cs:38-107`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Preprocess/MaskToVisionNodesTests.cs:58-110`。
- **验收**：超像素预算在标签分配前失败；10000 组件、100 万 run 边界保持有效。

### `region.morphology` — 区域形态学
- **P1｜建议**：增加画布总像素预算，并在输出保留来源元数据。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:230-254`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/AlignmentRegionNodeTests.cs:25-45`。
- **验收**：四种运算和 unionFirst 像素不变；超大画布提前拒绝；来源标识保留。

### `jlvision.regionOp` — JLVision 区域算子
- **P1｜建议**：结构元 size 越界应拒绝而非静默 Clamp；parametersJson 记录实际生效值，并按算子校验 count/min/max/percent。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionRegionOpNode.cs:58-63,104-122`；`backend/src/VisionStudio.Engine/Catalogs/JlVision/JlVisionOperatorCatalog.cs:87-96`。
- **验收**：size=0/512 明确失败；诊断与原生实参一致；倒置区间调用前拒绝。

### `region.properties` — 区域属性测量
- **P1｜建议**：原生几何量增加有限性和逐对象 geometryValid/invalidFields，避免单个退化对象破坏整个 JSON。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:329-350`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/AlignmentRegionNodeTests.cs:48-65`。
- **验收**：单像素/线状/对称退化对象保留面积和索引；非有限值不进入输出。

### `jlvision.regionAnalysis` — 区域关系与距离分析
- **P1｜建议**：校验原生 1 基索引范围；indexRange 报告实际索引范围而非关系条数范围。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedNodes.cs:338-368`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:132-142`。
- **验收**：稀疏关系范围正确；0/负/越界索引结构化拒绝；空关系 found=false。

### `region.skeleton` — 区域骨架
- **P1｜建议**：补剪枝前后对象数、完全删除对象数和 pruned-to-empty 告警，并测试环、Y 分支和长支路。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FeatureRegionNodes.cs:465-472`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchRaise70RegionMorphTests.cs:23-55`。
- **验收**：剪枝边界可复现；闭环不误删；主支删空有明确告警。

### `region.toDetections` — 区域转检测列表
- **P1｜建议**：用 SourceIndex 保留排序前索引，诊断明确 X/Y=质心；修正目录“不重排对象”的过时描述。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:443-454`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/AlignmentRegionCatalog.cs:51-56`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/AlignmentRegionNodeTests.cs:80-88`。
- **验收**：截断后可追溯原对象；默认面积排序和并列规则不变；消费者不把 X/Y 当左上角。

### `region.toMask` — 区域转掩码
- **P0｜建议**：普通掩码面积应按像素并集而非 run 累加；标签图明确跨组件重叠的确定性覆盖规则。
- **P1｜建议**：增加画布像素和缓冲分配预算。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionGapNodes.cs:513-540`；`backend/src/VisionStudio.Algorithms/JLVisionRegions.cs:63-68`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/RegionGapCatalog.cs:114-115`。
- **验收**：重叠像素面积只计一次；标签图提前拒绝重叠或输出稳定归属及诊断。

### `roi.fromDetection` — 检测目标转 ROI
- **P0｜建议**：矩形直接用 BoundingBox，圆形用 Circle 中心/半径，不再假设 Detection.X/Y 始终为质心。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionGapNodes.cs:300-317`；`backend/src/VisionStudio.Engine/Nodes/ContourNodes.cs:420-430`；`backend/src/VisionStudio.Engine/Nodes/InferenceNodes.cs:415-423`；`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:453-454`。
- **验收**：区域、轮廓、实例分割生产同一几何时 ROI 一致；越界仍 found=false。

### `roi.fromGeometry` — 几何图形转 ROI
- **P1｜建议**：expand 后重新校验有限性、点数、自交和非零面积；负 expand 可能翻转凹多边形。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionGapNodes.cs:51-65,213-224`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/RegionGapNodeTests.cs:29-61`。
- **验收**：过度收缩被拒绝或修复；矩形外接框、圆和正常多边形结果不变。

### `region.transform` — 区域坐标变换
- **P1｜建议**：变换输出保留输入元数据；removedEmptyObjects 应表示真实对象映射或改名，而非仅组件数差。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:43-57`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/AlignmentRegionNodeTests.cs:119-141`。
- **验收**：坐标契约、SchemaVersion、SourceRegionId 保留；完全移出画布统计可解释。

## 轮廓处理

### `contour.convexity` — 轮廓凸性
- **P0｜建议**：缺陷分组按闭环合并跨索引 0 的连续超阈区间，避免一个缺口拆成两个。
- **P1｜建议**：点到凸包边界距离增加预算或空间加速。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RegionGapNodes.cs:114-126,600-625`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Region/RegionGapNodeTests.cs:148-172`。
- **验收**：同一缺口旋转到首尾接缝后 defectCount/maxDefectDepth 不变；大轮廓可取消。

### `contour.extract` — 轮廓提取
- **P1｜建议**：抽稀后输出 sourcePointCount/outputPointCount/sampled 和拓扑变化；面积/周长来自原始点而 Points 已抽稀。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ContourNodes.cs:74-109,184-189`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch5ContourRegressionTests.cs:11-44`。
- **验收**：明确标记抽稀及属性来源；检测抽稀导致的自交/孔洞变化。

### `contour.filter` — 轮廓筛选
- **P1｜建议**：增加与提取节点一致的 failOnTruncate，要求完整集合时超限原子失败。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ContourNodes.cs:184-189,293-340`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch5ContourRegressionTests.cs:65-90`。
- **验收**：默认截断不变；严格模式不输出部分轮廓；父索引和孔洞身份保持。

### `contour.fromMask` — 掩码转轮廓
- **P1｜建议**：增加保留轮廓总点数预算；totalPoints 只统计通过 minArea 的候选。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MaskToVisionNodes.cs:256-268`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Preprocess/MaskToVisionNodesTests.cs:181-189`。
- **验收**：总点数超限在托管构造前原子失败；候选/保留/总点数一致；孔洞层级不退化。

### `contour.fromPoints` — 点列生成轮廓
- **P1｜建议**：closed=true 且清理后仅两个不同点时返回 found=false/insufficient-points，不生成零面积闭合轮廓。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/GeometryToleranceNodes.cs:36-58`；`backend/src/VisionStudio.Algorithms/GeometryToleranceMath.cs:33-43`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Measurement/GeometryToleranceNodeTests.cs:20-44`。
- **验收**：开放两点折线可输出；闭合两点/重复点/空输入明确缺失。

### `jlvision.contourOp` — 通用轮廓算子
- **P1｜建议**：明确 contour2 是首条还是逐条配对，并对整次节点输出轮廓数和总点数设聚合预算。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionContourOpNode.cs:79-95,181-184`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionOperatorSurfaceContourTests.cs:17-27`。
- **验收**：第二列表多条语义有测试；聚合超限无部分输出；坐标契约不变。

### `contour.properties` — 轮廓属性
- **P1｜建议**：检查 Area/Perimeter/BoundingBox 与当前 Points 一致性，增加 geometrySource/metadataConsistent。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ContourNodes.cs:507-567`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:329-334`。
- **验收**：改点未更新元数据的轮廓被标记/拒绝；亚像素精度保持；无效几何不伪装合格。

### `contour.toPoints` — 轮廓转点列
- **P1｜建议**：stepUsed 报告实际等弧长步长；uniform 模式补源索引映射，兑现目录“保留源索引”。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/MeasurementGapNodes.Profile.cs:59-78`；`backend/src/VisionStudio.Engine/Nodes/ProfileMath.cs:22-35`；`backend/src/VisionStudio.Engine/Catalogs/Geometry/MeasurementGapCatalog.cs:53-66`。
- **验收**：长度不能整除时 stepUsed 等于实际间距；uniform 可追溯源点；预算测试保持。

### `jlvision.dxf` — DXF 轮廓读写
- **P2｜已闭环**：补 scale、flipY、offset、混合单位和空文件测试；原生状态文本与结构化导入摘要分开。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedImageNodes.cs:21-65`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:176-188`。
- **验收**：已知坐标按公式导入；未知单位导出拒绝；空/损坏 DXF 和混合单位有稳定结果。

### `jlvision.featureExtract` — 亚像素特征提取
- **P2｜已闭环**：Förstner 协方差 details 增加版本化 schema；明确曲线算子无关 selectedIndex 参数策略。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JLVisionAdvancedNodes.cs:102-112,149-186`；`backend/tests/VisionStudio.Engine.Tests/Vision/JlVisionAdvancedIntegrationTests.cs:35-94`。
- **验收**：协方差排列可机器解析；八种算子无关参数策略一致；空角点有明确错误。

## 集合处理

### `collection.detections.count` — 目标计数
- **P2｜已闭环**：现有空策略和有限几何校验合理；补属性化边界测试，并在目录明确 count 会做 O(n) 全量校验。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CollectionNodes.cs:15-32,177-196`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch3GeometryNodeTests.cs:169-188`。
- **验收**：zero/fail、单元素、大列表和任一非有限字段行为固定。

### `collection.detections.at` — 按索引提取目标
- **P1｜建议**：明确 x/y 与 centerX/centerY 的锚点；上游 X/Y 可能是质心或左上角。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CollectionNodes.cs:169-173`；`backend/src/VisionStudio.Engine/Nodes/AlignmentRegionNodes.cs:453-454`；`backend/src/VisionStudio.Engine/Nodes/ContourNodes.cs:420-430`。
- **验收**：非对称检测可分别取得包围盒位置和几何中心；越界省略几何端口。

### `collection.detectionNumbers` — 检测数值列
- **P1｜建议**：可选字段跳过时输出 sourceIndicesJson，并明确 x/y 锚点，避免数值列表与检测下标失去对应。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueListNodes.cs:89-129`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/ListTypeNodesTests.cs:48-59`。
- **验收**：混合 confidence 列表可还原每个值来源；未知字段仍失败。

### `collection.detectionPoints` — 检测点集
- **P0｜建议**：改为从 Detection.Circle.X/Y 取中心，或增加显式中心端口；当前声称 center 却用 detection.X/Y。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueListNodes.cs:298-314`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/ListTypeNodesTests.cs:134-143`。
- **验收**：X/Y 为左上角、Circle 为真实中心时输出 Circle；跨区域/轮廓/实例分割生产者测试。

### `collection.detections.filter` — 筛选检测目标
- **P1｜建议**：筛选和重编号时填 SourceIndex，并保留规则拒绝明细或至少原索引。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CollectionNodes.cs:56-67`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/TruncationVisibilityTests.cs:113-130`。
- **验收**：筛选后可映射原检测；等值保持输入顺序；空结果和可选字段规则不变。

### `collection.detections.sort` — 目标排序
- **P1｜建议**：保持稳定排序并填 SourceIndex；诊断增加完全并列键数量。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CollectionNodes.cs:99-139`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/TruncationVisibilityTests.cs:113-130`。
- **验收**：主/次/第三键和缺失值规则不变；topN 可追溯；并列项不静默重排。

## 缺陷检测

### `defect.classify` — 缺陷分级
- **P1｜建议**：补 min/maxAspect、min/maxCircularity 的范围和倒置校验，并限制检测数和诊断总量。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectClassifyNodes.cs:338-395`；`backend/src/VisionStudio.Engine/Catalogs/Precision/P1CompletionCatalog.cs:43-51`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/P1CompletionNodeTests.cs:60-107`。
- **验收**：圆度>1、区间倒置调用前拒绝；大列表诊断有界；规则哈希和首条命中不变。

### `defect.cluster` — 缺陷聚类
- **P1｜建议**：结果按包围盒和成员源索引规范排序，增加候选对预算；修正目录“空间桶网格/顺序无关”的描述。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectClassifyNodes.cs:79-175`；`backend/src/VisionStudio.Engine/Catalogs/Precision/P1CompletionCatalog.cs:31`。
- **验收**：输入置换后簇集合和顺序稳定；高密度重叠达到预算明确失败；面积/周长和不变。

### `defect.geometry` — 缺陷几何测量
- **P1｜建议**：增加轮廓总点预算和稳定索引匹配；contourOffset 按列表位置配对在上游重排后会错测。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectAnalysisNodes.cs:219-262`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchDefectAnalysisTests.cs:77-138`。
- **验收**：上游重排不静默错配；超总点提前拒绝；最大/最小外接矩形和角度汇总不变。

### `defect.heatmap` — 缺陷热力图
- **P1｜建议**：拒绝或报告重复 Detection.Index，统一半开画布边界；当前 DistinctBy 静默丢样本而 count 仍报输入总数。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectAnalysisNodes.Heatmap.cs:302-319`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchDefectAnalysisTests.cs:194-214`。
- **验收**：重复索引有诊断；边界归属固定；count/total/hotspotCount 一致。

### `defect.dataset` — 缺陷样本导出
- **P1｜建议**：增加数据集总字节/样本配额和保留策略；已有索引改流式哈希，避免每次读取全部历史样本。
- **P1｜建议**：提供上下文裁剪/脱敏策略和来源元数据；仅限制相对路径不能解决样本隐私。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectAnalysisNodes.Trend.cs:193-223,396-451`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchDefectAnalysisTests.cs:237-340`。
- **验收**：校验内存不随历史总字节线性增长；超配额停止；失败恢复不破坏旧索引；来源可追溯。

### `defect.trend` — 缺陷趋势（SPC）
- **P0｜建议**：outOfControl 只评价最新样本；零方差分支不应因基线历史异常让当前状态持续报警。
- **P1｜建议**：斜率/均值累加增加溢出保护，并明确负值序列；LCL 截零不适合通用数值。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectAnalysisNodes.Trend.cs:52-81`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/DefectAnalysisCatalog.cs:202`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchDefectAnalysisTests.cs:216-235`。
- **验收**：历史异常与当前回归正常分别报告；有限大值不产 NaN；缺陷计数拒绝负值或明确模式。

### `image.dynamicThreshold` — 动态阈值分割
- **P1｜建议**：修正 median 模式仍标 localMean 的诊断；补有效域像素数、背景估计器和窗口污染统计。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectNodes.cs:124-168`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/DefectNodeTests.cs:65-83`。
- **验收**：mean/median 诊断与实参一致；大缺陷自吸收可观察；domain/invert 不变。

### `defect.edgeDefect` — 边缘缺陷（崩边/毛刺）
- **P0｜建议**：样本和名义几何先做有限性校验；不要将弧长写入 Area，应使用专门长度字段。
- **P1｜建议**：落实或移除 canvasWidth/canvasHeight 参数；补跨闭环接缝、重复点和跳点测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectAnalysisNodes.Heatmap.cs:60-100,179-185`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/DefectAnalysisCatalog.cs:127-133`。
- **验收**：NaN/Inf 提前失败；面积不冒充长度；跨首尾只计一次；非法跳点不造伪缺陷。

### `defect.filter` — 误检抑制
- **P1｜建议**：allowMissingRequiredGates 时输出 skippedGates，并复用集合节点完整 Detection 校验器。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectAnalysisNodes.cs:13-24,104-116`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchDefectAnalysisTests.cs:28-74`。
- **验收**：缺图像/画布时明确列出未执行门；畸形几何不能绕过 edge/region；拒绝原因可加总。

### `image.flatFieldCorrect` — 明暗场校正
- **P1｜建议**：百分位裁剪改直方图或选择算法，避免完整排序；排序前后支持取消和大数组预算。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FlatFieldCorrection.cs:131-142`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/DefectNodeTests.cs:24-62`。
- **验收**：大图结果与排序一致；取消不留部分输出；增益保护、饱和比例和 real/byte 回归不变。

### `image.difference` — 图像差分
- **P1｜建议**：SSIM 使用对齐后参考图，或分别输出 similarity 与 unalignedSimilarity；修正目录“不自动对齐”描述。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectNodes.cs:198-214,266-275`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/DefectCatalog.cs:52-57`。
- **验收**：平移样本的差分与 SSIM 使用同一参考；signed/byte/valueDomain 阈值语义不变。

### `defect.referenceCompare` — 标准图缺陷比对
- **P1｜建议**：限制参考图数量和总像素，流式累积均方/方差；输出每像素有效参考数或支持掩膜。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectNodes.cs:335-356,425-464`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/DefectNodeTests.cs:111-180`。
- **验收**：参考包超预算在加载阶段拒绝；内存不随数量无界增长；插值边缘有有效样本证据。

### `measure.regionIntensity` — 区域灰度统计
- **P2｜已闭环**：现有重叠去重、空域和 CV 未定义处理较完整；补 16 位、实数、彩色灰度及来源坐标契约测试，诊断记录像素类型和转换方式。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DefectNodes.cs:696-758`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Recognition/DefectNodeTests.cs:248-268`。
- **验收**：不同类型不隐式缩放；彩色口径固定；零均值非零方差仍 cvDefined=false；门限原因可追溯。

## 本组覆盖

51/51，每个节点恰好一个条目。审查覆盖区域/轮廓数据契约、掩码转换、集合输入、缺陷分析与导出实现，以及对应目录和测试；P0 结论已经源码复核。
