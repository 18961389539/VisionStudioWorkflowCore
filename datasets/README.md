# VisionStudio 算法样本级验收数据集

每个算法大类按 `datasets/<category>/<version>/` 组织：
- `images/`：固定测试图像（不随被测代码动态修改）
- `labels/`：逐样本真值标注 JSON
- `expected.json`：期望误差范围、Windows/Linux 基线结果、运行时间范围、内存上限与验收指标阈值
- `metadata.json`：算法族、覆盖节点类型与 8 类工况声明（良品/缺陷/边界/光照/模糊/噪声/尺寸/相机镜头）

## 包含数据集
- `caliper/v1`：**Caliper 2.0 固定基准集**（位置误差、重复性、漏检率、误检率）
- `fitting/v1`：直线、圆、椭圆拟合（几何误差、离群点比例、拟合失败率）
- `scratch/v1`：划痕检测（Precision、Recall、F1、误报率）
- `defect/v1`：参考比对缺陷检测（Precision、Recall、F1、误报率）
- `calibration/v1`：标定（重投影误差、尺度误差、留出集误差）
- `ocr/v1`：OCR 识别（字符准确率、整行准确率）
- `3d/v1`：3D 深度测量（高度误差、体积误差、点云缺失率）
- `inference/v1`：ONNX 推理节点（单张耗时、吞吐量、峰值内存）

## 生成与运行
```powershell
py scripts/generate-acceptance-datasets.py
pwsh scripts/run-dataset-acceptance.ps1
```
