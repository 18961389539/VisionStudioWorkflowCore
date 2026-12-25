# Experimental Samples (实验性草稿样例)

本目录存放依赖实验性插件、外部 AI 服务、专用模型权重或未纳入内置稳定节点目录的工作流草稿。**不参与**正式内置样例编译与 CI 稳定门禁；仅供研发验证、离线评估与特性预览使用。

## `visual-ai-cascaded-review-workflow.json`

- **状态**：实验性草稿（Experimental Draft）
- **依赖节点**（由进程外实验性插件 `VisionStudio.Plugin.VisualAi` 提供）：
  - `ai.anomalyDetection`（ONNX Runtime 异常热图评分）
  - `ai.vlmSemanticReview`（离线 / 低节拍 VLM 语义复核）
- **运行前提**：
  1. **实验性插件**：编译并安装 `backend/src/VisionStudio.Plugin.VisualAi` 到运行目录 `plugins/`（WorkerProcess 隔离模式）。
  2. **AI 模型**：准备异常检测 ONNX 模型文件（默认路径 `models/anomaly_padim.onnx`）；未配置或缺失模型时，节点将返回结构化失败诊断（`success = false`, `errorCode = "E_MODEL_NOT_FOUND"`），不会伪造通过结果。
  3. **数据集 / 测试图像**：默认以 `image.synthetic` 生成合成图用于流程连线验证；实际效果评估需接入产线正常/缺陷图像数据集（Golden / Defect 样本集）。
  4. **外部服务**：`ai.vlmSemanticReview` 需要本地回环 VLM HTTP 服务（默认 `http://127.0.0.1:8080/v1/review`，且 `allowRemoteUpload = false` 禁止未授权外传图像）；服务未启动时节点安全降级为 `reviewStatus = "Skipped"`。
