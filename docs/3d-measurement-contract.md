# 4.6 3D 测量与点云契约规范（3D Measurement & Point Cloud Contract）

> 适用节点：`measure.pointCloudCompare3D`（`PointCloudCompare3DNode`）  
> 适用算法包：`VisionStudio.Algorithms.ThreeD`（`ThreeDAlgorithmPackage`、`PointCloudQualityAnalyzer`、`PointCloudRegistration3D`、`CadDeviationAnalyzer`）  
> 适用报告接口：`POST /api/metrology/3d/deviation-report`、`GET /api/metrology/studies/{id}/3d-report`

## 核心原则
**3D 测量结果必须同时给出可追溯的质量指标与完整偏差分布，严禁只输出单一尺寸或单一布尔结论。**

---

## 14 项强制规范要素

| # | 规范要素 | 参数 / 契约字段 | 说明与约束 |
|---|---|---|---|
| 1 | **长度单位** | `unit` | 显式声明并校验物理长度单位：`mm`（默认）、`um`、`cm`、`m`、`inch`；非法单位触发 `invalid_unit_or_frame` 失败。透传至偏差、密度、高度图与 GUM 不确定度报告。 |
| 2 | **坐标系** | `coordinateSystemJson` | 记录完整坐标系元数据（各帧名称、单位、右手坐标系 `RightHanded`），对齐 `VisionFrameContract`（`UnifiedCoordinates.cs`）。 |
| 3 | **相机坐标系** | `cameraFrame` | 默认 `Camera`，标识采集点云所处的相机传感器坐标系。 |
| 4 | **工件坐标系** | `workpieceFrame` | 默认 `Workpiece`，标识参考 CAD / 工件基准坐标系。 |
| 5 | **机器人坐标系** | `robotFrame` | 默认 `RobotBase`，标识手眼标定关联的机器人基座或末端坐标系。 |
| 6 | **标定版本** | `calibrationId`, `calibrationVersion` | 可由参数显式传入，或自动从输入端口 `calibrationJson`（含 `handEye3DAssetId` / `handEye3DAssetVersion`）提取并写入输出与 `diagnostics`。 |
| 7 | **点云质量** | `pointCloudQualityScore`, `densityReportJson` | 综合有效点比例、缺失点比例、离群点比例与局部密度评估（`0..1`），包含最近邻间距均值/中位数/P95 及局部密度。 |
| 8 | **缺失点比例** | `missingPointRatio`, `validPointRatio`, `invalidPointCount`, `occlusionCoverageRatio` | 统计解析阶段丢弃的 `NaN`/`Infinity`/格式无效点（`invalidPointCount`）与参考模型遮挡/缺失区域比例（`occlusionCoverageRatio`），支持 `maxMissingPointRatio` 门限。 |
| 9 | **离群点比例** | `outlierRatio`, `outlierCount` | 基于最近邻间距鲁棒 MAD 统计检测的离群点比例与数量（与超差点数 `outOfToleranceCount` 严格分离），支持 `maxOutlierRatio` 门限。 |
| 10 | **配准残差** | `registrationRmse`, `registrationMeanError`, `registrationMaxError`, `registrationInlierRatio`, `registrationQualityScore`, `registrationConverged` | 输出 ICP/RANSAC 配准均方根误差、平均误差、最大误差、内点比例、收敛状态与 4×4 刚体变换矩阵。 |
| 11 | **CAD 版本** | `cadVersion` | 显式记录参考 CAD 模型或参考点云的版本/修订号，写入节点输出、`diagnostics` 及 3D 偏差报告。 |
| 12 | **曲面偏差** | `maxDeviation`, `maxPositiveDeviation`, `maxNegativeDeviation`, `meanDeviation`, `meanAbsDeviation`, `rmsDeviation`, `stdDeviation`, `medianAbsDeviation`, `p95AbsDeviation`, `withinToleranceCount`, `outOfToleranceCount`, `passRate`, `anomalyRegionsJson` | 完整输出正/负最大偏差、均值、绝对均值、RMS、标准差、中位数、P95 分位、公差内/外点数、合格率及异常聚类区域。 |
| 13 | **高度图生成方式** | `heightMapMode`, `heightMapGridResolution`, `heightMapVoidFill`, `heightMapJson` | 支持三种生成方式：`cadNormalDeviation`（CAD 法向有符号偏差投影）、`orthographicZ`（正射 Z 投影）、`planeFitRelative`（最小二乘拟合平面相对高度）；支持 `none` / `nearest` / `idw` 空洞填充，输出网格分辨率与有效栅格比例 `validCellRatio`。 |
| 14 | **失败原因** | `failureCategory`, `reasonCode`, `reason` | 标准化机读分类（见下表）。 |

---

## 标准化失败原因分类（Failure Taxonomy）

| `failureCategory` | `reasonCode` | 触发条件 |
|---|---|---|
| `invalid_input` | `invalid_unit_or_frame` | 不支持的长度单位或坐标系名称为空 |
| `pointcloud_missing` | `pointcloud_parse_failed` | 实测点云内容/文件解析失败 |
| `pointcloud_missing` | `pointcloud_missing` | 实测点云为空或点数 `< 3` |
| `pointcloud_missing` | `reference_parse_failed` | 参考 CAD/点云解析失败 |
| `pointcloud_missing` | `reference_pointcloud_missing` | 参考 CAD/点云为空或点数 `< 3` |
| `registration_failed` | `registration_not_converged` | ICP 配准未在最大迭代次数内收敛 |
| `registration_failed` | `registration_low_inlier_ratio` | 配准内点比例低于 `minInlierRatio` |
| `registration_failed` | `registration_low_quality` | 综合配准质量分低于 `minRegistrationQualityScore` |
| `pointcloud_quality_failed` | `high_missing_point_ratio` | `missingPointRatio` 超过 `maxMissingPointRatio` |
| `pointcloud_quality_failed` | `high_outlier_ratio` | `outlierRatio` 超过 `maxOutlierRatio` |
| `pointcloud_quality_failed` | `low_pointcloud_density` | 点云密度或覆盖率低于 `minDensityRatio` |
| `tolerance_exceeded` | `tolerance_exceeded` | 曲面偏差超出 `tolerance` |
