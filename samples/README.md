# 示例与测试数据

本目录包含可直接导入 VisionStudio 的示例工作流、接口请求样例，以及测试图片数据集。

## 目录约定

- `*-workflow.json`：工作流定义。`SampleWorkflowCompilationTests` 会自动编译本目录顶层的此类文件，以及 `commercial/` 下的工序配方。新增顶层示例无需额外登记。
- `commercial/`：可直接导入的完整行业工序（图像、配方、参数、连接图、预期结果、耗时、错误样本、现场注意事项）。说明见 [`commercial/README.md`](commercial/README.md)。
- `plugins/`：依赖插件节点的示例。**不参与**内置目录编译测试——插件未安装时这些流程本就无法编译，放子目录可避免把"没装插件"误报成"内置目录漏节点"。
- `experimental/`：实验性草稿工作流（如依赖实验性 AI 插件、模型权重、数据集与外部推理服务的 `visual-ai-cascaded-review-workflow.json`），**不参与**正式样例编译与 CI 稳定门禁；前提说明见 [`experimental/README.md`](experimental/README.md)。
- 其余 `*.json`：接口请求体、设备注册或运行时配置样例，不参与工作流编译测试。
- `test_images/`：测试图片数据集，期望结果记录在 `test_images/manifest.json`。

## 运行前提

- **相对路径**：使用 `image.load` 的示例以仓库根目录为工作目录（例如 `samples/test_images/...`）。从其他目录启动时，请在 UI 中改为绝对路径。
- **插件**：`plugin-workflow.json` 需要先在仓库根目录运行 `install-sample-plugin.ps1`，安装 `sample.math` 示例插件；`plugins/ppocr-workflow.json` 需要运行 `scripts/install-ppocr-plugin.ps1` 安装 PP-OCR 插件（自带模型，无需 Tesseract 语言包）。
- **OCR**：`barcode-ocr-workflow.json` 需要可用的 Tesseract 语言包（环境变量 `VISIONSTUDIO_TESSDATA` 或节点参数 `dataPath`）。
- **数据库**：`database-record-workflow.json` 需要为目标数据集配置 `output.database` 连接；未配置时只能验证图结构。
- **C# 脚本**：`script-csharp-workflow.json` 受脚本执行策略、超时和输出上限约束。
- **硬件**：`camera-*`、`device-*`、`robot-*`、`synchronized-frameset-*` 示例需要对应相机、PLC、机器人或仿真适配器；没有硬件时可用于查看节点连接方式。

## 工作流示例

### 流程控制

| 文件 | 覆盖要点 |
| --- | --- |
| `linear-workflow.json` | 线性执行：合成图 → 阈值 → blob |
| `if-workflow.json` | `flow.if` 条件分支 |
| `if-boolean-workflow.json` | `flow.if` 布尔分支（mode=boolean） |
| `switch-workflow.json` | `flow.switch` 多路分支 |
| `try-catch-workflow.json` | `flow.try` 异常捕获与合并 |
| `while-loop-workflow.json` | `flow.while` 条件循环 |
| `repeat-loop-workflow.json` | `flow.repeat` 固定次数循环 |
| `parallel-workflow.json` | `flow.parallel` 并行分支 |
| `nested-structured-workflow.json` | 嵌套条件与合并 |
| `foreach-detections-workflow.json` | `flow.forEach` 遍历检测结果 |

### 图像与区域

| 文件 | 覆盖要点 |
| --- | --- |
| `alignment-region-workflow.json` | 图像配准 + 区域变换 |
| `region-processing-workflow.json` | 区域阈值、形态学、连通域、填充 |
| `region-shape-workflow.json` | 区域轮廓、凸包、骨架 |
| `roi-workflow.json` | ROI 裁剪与 blob 分析 |
| `color-enhancement-workflow.json` | 颜色转换、对比度、光照归一化、锐化 |
| `expanded-inspection-workflow.json` | 通道拆分、滤波、形态学组合 |
| `small-feature-workflow.json` | 小特征增强与灰度直方图 |
| `save-image-workflow.json` | 保存图像与导出结果 |

### 识别

| 文件 | 覆盖要点 |
| --- | --- |
| `barcode-ocr-workflow.json` | DataMatrix 解码 + OCR（引用测试图片） |
| `feature-match-workflow.json` | 特征匹配定位（引用测试图片） |

### 标定

| 文件 | 覆盖要点 |
| --- | --- |
| `calibration-workflow.json` | 平面标定、坐标变换、距离测量 |
| `detect-board-workflow.json` | 标定板检测（引用测试图片） |
| `charuco-board-workflow.json` | ChArUco 板检测（引用测试图片） |
| `aruco-markers-workflow.json` | ArUco 标记识别（引用测试图片） |

### 测量

| 文件 | 覆盖要点 |
| --- | --- |
| `measurement-workflow.json` | 线、圆、边缘、角度、距离、卡尺、旋转矩形 |
| `caliper-edge-diagnostics-workflow.json` | 卡尺边缘诊断 |
| `circular-tolerance-workflow.json` | 同心度、圆度、壁厚 |
| `contour-thickness-workflow.json` | 轮廓厚度 |
| `edge-tolerance-workflow.json` | 直线度、平行度、垂直度、轮廓偏差 |
| `shape-locate-measure-workflow.json` | 形状定位后卡尺圆测量与结果导出 |

### 缺陷检测

| 文件 | 覆盖要点 |
| --- | --- |
| `defect-detection-workflow.json` | 参考比对、差分、动态阈值、平场校正 |
| `reference-diff-workflow.json` | 金样差分 + 布尔判定（引用测试图片） |

### 图像质量、深度与拼接

| 文件 | 覆盖要点 |
| --- | --- |
| `image-quality-workflow.json` | 清晰度等质量指标（引用测试图片） |
| `depth-scale-workflow.json` | 16 位深度图缩放（引用测试图片） |
| `flat-field-correction-workflow.json` | 平场校正（引用测试图片） |
| `stitch-panorama-workflow.json` | 图像拼接（引用测试图片） |

### 数据与脚本

| 文件 | 覆盖要点 |
| --- | --- |
| `script-csharp-workflow.json` | C# 脚本节点 |
| `database-record-workflow.json` | 结果写入数据库 |
| `spc-statistics-workflow.json` | 统计量计算 |
| `text-validation-workflow.json` | 文本校验 |

### 采集、设备与机器人

| 文件 | 覆盖要点 |
| --- | --- |
| `camera-workflow.json` | 相机采集 + blob 分析 |
| `software-trigger-workflow.json` | 软触发采集 |
| `synchronized-frameset-workflow.json` | 同步帧集采集 |
| `device-plc-workflow.json` | PLC 标签读写与视觉结果回写 |
| `robot-eye-in-hand-workflow.json` | 手眼标定（眼在手上） |
| `robot-eye-to-hand-workflow.json` | 手眼标定（眼在手外） |
| `robot-plc-handshake-workflow.json` | 机器人、视觉与 PLC 握手 |
| `robot-runtime-workflow.json` | 机器人运行期引导 |
| `robot-tcp-handshake-workflow.json` | 机器人 TCP 握手 |
| `plugin-workflow.json` | 示例插件 `math.offset` |
| `plugins/ppocr-workflow.json` | PP-OCR 插件 `recognition.ppocr`（AI 文字识别，自带模型） |

## 请求与配置样例

以下文件不是工作流，不参与编译测试，按需作为 API 调用或配置模板使用：

`calibration-asset-create.json`、`calibration-workspace-request.json`、`device-batch-write-request.json`、`device-tag-write-request.json`、`frame-resolve-request.json`、`job-create-request.json`、`modbus-tcp-registration.json`、`production-runtime-config.json`、`robot-target-request.json`、`s7-registration.json`。

## 测试图片数据集

`test_images/` 按功能分为 `calibration`、`codes-and-ocr`、`defect-inspection`、`measurement`、`shape-matching`、`stitching`、`quality`、`flat-field`、`depth` 等目录；`defect-inspection` 下再按 `OK`/`NG` 分组。

- `Unlabeled` 表示该目录不区分 OK/NG 标签，并非机器学习意义上的“未标注数据”。
- `manifest.json` 记录每张图片的类别与期望结果（码制、OK/NG、棋盘格内角点数、拼接重叠宽度、清晰度等），由 `TestImageDatasetTests` 自动校验。
- `charuco-replay-manifest.json` 是 ChArUco 边界回放样本（镜面反光 / 局部遮挡 / 倾斜小板）的录制清单，逐张记录 SHA-256；可作为 `image.load` 在 `pathMode=manifest` 下的 `manifestJson` 来源按顺序回放并核验素材未被替换。对应图片同样登记在 `manifest.json`，其中 `charuco` 期望包含角点/标记数范围、未覆盖板区下限与必现的弱视图失败项。
- 新增、删除或重命名图片时必须同步更新 `manifest.json`，否则数据集测试会失败。
- 生成脚本位于 `scripts/test-images/`，仅覆盖后续追加的合成图片；第一批基础夹具作为固定素材保留。

运行数据集测试：

```powershell
dotnet test backend/tests/VisionStudio.Engine.Tests/VisionStudio.Engine.Tests.csproj --filter "FullyQualifiedName~TestImageDatasetTests"
```
