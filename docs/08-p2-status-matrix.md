# 08 P2 收口状态矩阵（2026-11-30 核验）

本文档是 `docs/01`–`06` 中 **22 条 P2 建议**的逐条状态台账。P2 闭环口径为：运行时行为、目录契约、聚焦回归测试、生成目录和中文本地化同时具备；仅修改文档或仅补测试不计为闭环。

## 总览

| 章 | 主题 | P2 条数 | 状态分布 |
|---|---|---:|---|
| 01 | 图像采集、图像处理与标定 | 1 | ✅ 1 |
| 02 | 坐标变换、特征检测、定位匹配、识别与几何计算 | 2 | ✅ 2 |
| 03 | 区域处理、轮廓处理、集合处理与缺陷检测 | 4 | ✅ 4 |
| 04 | 测量与公差 | 8 | ✅ 8 |
| 05 | 模型推理、机器人、设备通信与脚本 | 3 | ✅ 3 |
| 06 | 流程控制、数值运算、逻辑判定与结果输出 | 4 | ✅ 4 |
| **合计** | — | **22** | **✅ 22** |

## 公共证据

- 生成目录：[catalog.generated.json](../frontend/src/generated/catalog.generated.json)，本轮导出 `schema=1`、`nodes=242`，内容哈希 `a1a0bf25e6d4d555348799d94ba7079e4c2cc75673fefea34e63ac17e3bc57ec`。
- 参数使用索引：[OperatorParameterUsage.generated.cs](../backend/src/VisionStudio.Engine/OperatorParameterUsage.generated.cs)，已由 `scripts/generate-operator-forms.py` 重新生成并通过 `--check`。
- 中文节点描述、参数说明和端口名：[catalog.zh.ts](../frontend/src/i18n/catalog.zh.ts)、[catalogLabels.ts](../frontend/src/i18n/catalogLabels.ts)。
- 目录契约回归同时检查执行器与 `BuiltInNodeCatalog`，避免必需端口在条件输出路径上误声明。

## 01 图像采集、图像处理与标定

来源：[01-acquisition-image-calibration.md](01-acquisition-image-calibration.md)　P2 1 条　✅ 1

| # | 节点 | 闭环内容 | 运行时与目录证据 | 回归测试 |
|---:|---|---|---|---|
| 1 | `image.flip` | 统一空图策略：`passthrough` 输出目录声明的 1×1、8 位、单通道哨兵图，不再保留源类型而造成契约漂移。 | `Nodes/ImageGeometryNodes.cs:66,98-102`；`Catalogs/ImageProcessing/ImageGeometryCatalog.cs:35` | `BatchImageGeometryTests.cs:74` `Flip_EmptyPassthroughEmitsCatalogued8BitSingleChannelSentinel` |

## 02 坐标变换、特征检测、定位匹配、识别与几何计算

来源：[02-coordinate-feature-matching-recognition-geometry.md](02-coordinate-feature-matching-recognition-geometry.md)　P2 2 条　✅ 2

| # | 节点 | 闭环内容 | 运行时与目录证据 | 回归测试 |
|---:|---|---|---|---|
| 1 | `jlvision.homMat` | 删除集合初始化器中重复的 `compose` 项，补静态构造与全算子枚举测试，消除不可见覆盖。 | `VisionStudio.Algorithms/JlHomMatOperations.cs:29,96-102`；`Catalogs/JlVision/JlVisionOperatorCatalog.cs:178` | `JlVisionOperatorSurfaceHomMatTests.cs:18,39` |
| 2 | `geometry.intersection` | 将 `tA`、`tB`、端点到交点距离和有限线段成员关系提升为可选端口，区分延伸交点、端点接触与线段内交点。 | `Nodes/GeometryNodes.cs:904`；`NodeCatalog.ImageProcessing.cs:478` | `GeometryNumericStabilityTests.cs:97,148` |

## 03 区域处理、轮廓处理、集合处理与缺陷检测

来源：[03-region-contour-collection-defect.md](03-region-contour-collection-defect.md)　P2 4 条　✅ 4

| # | 节点 | 闭环内容 | 运行时与目录证据 | 回归测试 |
|---:|---|---|---|---|
| 1 | `jlvision.dxf` | 覆盖 scale、flipY、offset、混合单位和空文件；原生状态文本与结构化 `importSummary` 分离。 | `Nodes/JLVisionAdvancedImageNodes.cs:10`；`Catalogs/JlVision/JlVisionAdvancedCatalog.cs:135` | `JlVisionAdvancedIntegrationTests.cs:177,192,218,237,271` |
| 2 | `jlvision.featureExtract` | Förstner 协方差 details 使用版本化 schema；曲线算子统一无关 `selectedIndex` 策略。 | `Nodes/JLVisionAdvancedNodes.cs:88,152-168`；`Catalogs/JlVision/JlVisionAdvancedCatalog.cs:53` | `JlVisionAdvancedIntegrationTests.cs:280,298,317,333` |
| 3 | `collection.detections.count` | 补齐空集合（zero/fail）、单元素、大列表和任一非有限字段的边界测试；目录明确 count 执行 O(n) 全量几何校验。 | `Nodes/CollectionNodes.cs:219,235`；`Catalogs/Geometry/Batch3GeometryCatalog.cs:77` | `Batch3GeometryNodeTests.cs:196,213,238,265` |
| 4 | `measure.regionIntensity` | 覆盖 16 位、实数、彩色转灰和来源坐标契约；诊断记录像素类型及转换方式。 | `Nodes/DefectNodes.cs:715,775-781`；`Catalogs/Recognition/DefectCatalog.cs:81` | `Nodes/Recognition/DefectNodeTests.cs:327` |

## 04 测量与公差

来源：[04-measurement-tolerance.md](04-measurement-tolerance.md)　P2 8 条　✅ 8

| # | 节点 | 闭环内容 | 运行时与目录证据 | 回归测试 |
|---:|---|---|---|---|
| 1 | `measure.fitLine` | 输出有界内点/离群点索引和逐点残差，诊断包含截断状态，便于现场修正。 | `Nodes/ExtendedMeasurementNodes.cs:251,530`；`Catalogs/ImageProcessing/Batch2ImageCatalog.cs:80` | `MeasurementP2ContractTests.cs:823` |
| 2 | `measure.circleSpacing` | 明确零半径圆的点圆语义，输出间隙有效性、定义和是否允许点圆，避免隐式几何解释。 | `Nodes/ExtendedMeasurementNodes.cs:112,138-154`；`Catalogs/ImageProcessing/Batch2ImageCatalog.cs:60` | `MeasurementP2ContractTests.cs:854` |
| 3 | `measure.grayHistogram` | 公开源位深、bin 范围和缩放模式，拒绝隐式截断；百分位方法使用显式契约。 | `Nodes/FeatureRegionNodes.cs:109,126-128`；`Catalogs/Recognition/FeatureRegionCatalog.cs:21` | `MeasurementP2ContractTests.cs:910` |
| 4 | `measure.pointLineDistance` | 明确有符号距离为 Start→End 左法向，并输出约定、原始投影参数和钳制状态。 | `Nodes/ExtendedMeasurementNodes.cs:6,31`；`Catalogs/ImageProcessing/Batch2ImageCatalog.cs:42` | `MeasurementP2ContractTests.cs:958` |
| 5 | `measure.blobs` | 增加 `touchesDomainBoundary`、触边计数和阈值稳定诊断，并明确其不是标准置信度。 | `Nodes/DetectionNodes.cs:139-238`；`NodeCatalog.ImageProcessing.cs:142-171` | `BlobAnalysisTests.cs:55-79,147-180` |
| 6 | `measure.metrologyResult` | `resultsJson` 增加 schema 版本和失败原因，保留 add failure、quality unknown、residual-exceeded 等状态。 | `Nodes/MetrologyResultNode.cs:3,127-168`；`Catalogs/Geometry/MetrologyCatalog.cs:66` | `MetrologyResultNodeTests.cs:221` |
| 7 | `measure.gear` | 理论跨棒距输出改名为 `calculatedMeasurementOverPins`，并输出 `overPinsIsMeasured`、尺寸结论可用性和逆解收敛诊断；不收敛时两个理论输出为可选端口。 | `Nodes/MeasurementGapNodes.ThreadGear.cs:261,429-451`；`Catalogs/Geometry/MeasurementGapCatalog.cs:388` | `MeasurementGapNodeTests.cs:353,374` 及目录必需端口回归 |
| 8 | `tolerance.stackup` | 强制非空单位，输出 contribution schema 版本、RSS 中心和假设声明，避免贡献项口径漂移。 | `Nodes/MeasurementGapNodes.ThreadGear.cs:455,550-575`；`Catalogs/Geometry/MeasurementGapCatalog.cs:435` | `MeasurementGapNodeTests.cs:416` |

## 05 模型推理、机器人、设备通信与脚本

来源：[05-inference-robot-device-script.md](05-inference-robot-device-script.md)　P2 3 条　✅ 3

| # | 节点 | 闭环内容 | 运行时与目录证据 | 回归测试 |
|---:|---|---|---|---|
| 1 | `inference.classification` | 模型缓存键加入内容哈希或资产版本，避免同路径、长度和时间戳替换仍命中旧会话。 | `Nodes/OnnxRuntimeInferenceCore.cs:13-22`；`Catalogs/Recognition/Batch3RecognitionCatalog.cs:85` | `Batch3RecognitionNodeTests.cs:247` |
| 2 | `inference.instanceSegmentation` | 多输出无法按形状唯一选择时要求显式 `outputName` 与 `protoOutputName`；目录说明与执行器一致。 | `Nodes/InferenceNodes.Segmentation.cs:488-515`；`Catalogs/Recognition/Batch3RecognitionCatalog.cs:137` | `InferenceNodeOnnxTests.cs:171,193` 及目录说明回归 |
| 3 | `device.writeTag` | 禁止自动重试；未知结果进入审计与人工核对流程，输出 `retryAllowed`、`reconciliationRequired` 和恢复动作。 | `Nodes/DeviceNodes.cs:145,208-242`；`NodeCatalog.Device.cs:59` | `DeviceRobotP0SafetyTests.cs:151` |

## 06 流程控制、数值运算、逻辑判定与结果输出

来源：[06-flow-value-logic-output.md](06-flow-value-logic-output.md)　P2 4 条　✅ 4

| # | 节点 | 闭环内容 | 运行时与目录证据 | 回归测试 |
|---:|---|---|---|---|
| 1 | `flow.ifBoolean` | 无论 `strictLabels` 是否开启都拒绝 C0/DEL 控制字符；`strictLabels` 只控制空白和唯一性。 | `Nodes/UtilityFlowNodes.cs:83-135`；`Catalogs/Flow/Batch2UtilityCatalog.cs:52-58` | `FlowP1ContractTests.cs:19-94`；`FlowP2ContractTests.cs:32` |
| 2 | `value.number` | 输出 bounds 是否由用户显式确认，避免 UI 默认 min/max 被物化为显式参数后误约束为 0。 | `Nodes/ValueNodes.cs:12,48-65`；`NodeCatalog.ValueFlow.cs:9` | `Batch1NodeTests.cs:431,469` |
| 3 | `value.range` | 目录、运行时和测试统一非有限输入契约：稳定返回无效结果，不产生 pass。 | `Nodes/ValueNodes.cs:169,178-198`；`NodeCatalog.ValueFlow.cs:51` | `ValueP0ImprovementTests.cs:60` |
| 4 | `logic.boolean` | `not` 与 `invertResult` 形成双重取反时给出可化简 warning，并输出规范化表达式。 | `Nodes/ValueNodes.cs:226,263-273`；`NodeCatalog.ValueFlow.cs:175` | `Batch1NodeTests.cs:606` |

## 验证记录

- 聚焦回归：489 passed，0 failed，0 skipped，覆盖 22 条 P2 所在执行器、目录与边界契约。
- 完整后端回归：Engine 2945 passed、API 724 passed，0 failed；合并行覆盖率 86.58%、分支覆盖率 64.69%，均超过门限。
- 前端 i18n、theme tokens、lint、依赖审计：通过；`npm audit` 为 0 vulnerabilities。
- 前端生产构建：通过。
- 前端单测：144 个文件、1458 个测试全部通过；全局覆盖率门禁未通过（lines 72.05% < 74%、functions 58.88% < 60%、statements 68.11% < 69%、branches 63.48% < 65%），低覆盖项集中在 Camera、Calibration、Editor 等非 P2 组件。
- 生成目录与参数使用索引新鲜度检查：通过。
- 发布数据分离、数据迁移与 bash publish regression：通过（23 passed，0 failed）。
- 编译器告警基线：通过，0 warning；NuGet 高风险漏洞：0。
- `git diff --check`：通过。
- Playwright E2E：25 passed、4 failed、4 skipped。失败项为脚本编辑器懒加载、命令面板最近节点、语言切换按钮定位和手眼向导设备菜单定位，均不涉及 22 条 P2 节点契约。
- 仓库级静态审计：未通过。失败项为当前工作树中的目录默认值漂移、路由/文档基线缺失和节点层 OpenCV 调用等，不属于 22 条 P2 的验收契约；本轮未修改这些无关项。
- 源码 size budget：未通过。超限文件为 `SchemaMigrations.cs`、`MediaLibraryService.cs`、`MeasurementGapNodes.Profile.cs`、`VisionWorkflowData.cs`、`frontend/src/types.ts` 和 `CameraPanel.tsx`，均非本轮 P2 新增文件。
- 前端 bundle budget：未通过。当前 `catalog.generated` 224 kB、`catalog.zh` 217 kB 等产物超过记录预算；构建本身成功，但完整质量门禁不能标绿。
