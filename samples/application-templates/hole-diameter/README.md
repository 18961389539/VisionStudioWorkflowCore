# 孔径测量

背光下提取圆形特征并测量外接宽高，用像素当量换算成孔径；正常件 80 px，异常件 96 px 超出公差窗口。

- 优先级：P0
- 目标客户：机加工检测设备厂家
- 行业：机加工 / 零件检测
- 像素当量示例：0.05 mm/px（现场以量块或标准件复校）
- 工作流文件：`hole-diameter-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `hole-diameter-workflow.json` | 内置节点、无脚本、可直接编译运行 |
| 正常样本 | `images/ok.png` | 合成样本，对应 `runs[normal]` 的 OK 预期 |
| 异常样本 | `images/ng.png` | 合成样本，对应 `runs[abnormal]` 的 NG 预期 |
| 默认参数 | `recipe.json` 的 `defaultParameters` | 每个参数都来自工作流节点的实际配置 |
| 调参向导 | `recipe.json` 的 `tuningWizard` | 按步骤调整并验证 |
| PLC 通信示例 | `plc-example.json` | 寄存器映射、握手时序与代码示意 |
| 验收报告示例 | `acceptance-report.json` | 样件统计、指标、检查表与签署栏 |
| 常见故障处理 | `troubleshooting.md` | 现象-原因-处理步骤 |
| 教学视频脚本 | `teaching-video.md` | B 站视频分镜与拍摄清单 |

## 工作流

```mermaid
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[最大斑点]
  blobs --> width[宽度窗口]
  blobs --> height[高度窗口]
  width --> judge[与]
  height --> judge
  judge --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 灰度阈值 80：背景 24，圆形目标 230。 |
| `blobs` | `mode` | `"largest"`  | largest 只取面积最大的目标。 |
| `blobs` | `minArea` | `1000` px² | 最小面积 1000 px，排除噪声。 |
| `range-width` | `min` | `75` px | 直径宽度下限 75 px（示例公差 ±6 px）。 |
| `range-width` | `max` | `87` px | 直径宽度上限 87 px。 |
| `range-height` | `min` | `75` px | 直径高度下限 75 px。 |
| `range-height` | `max` | `87` px | 直径高度上限 87 px。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 圆形目标直径约 80 px |
| abnormal | `images/ng.png` | NG | 圆形目标直径约 96 px，超出上限 |

## 调参向导

1. **稳定分割圆形**（`threshold.threshold`）：让圆边缘不缺失、不粘连；范围 0–255；检查：观察阈值图圆形完整性；预期：圆形边界连续。
2. **设定最小面积**（`blobs.minArea`）：只保留待测孔；范围 100–10000 px²；检查：空图与单孔图对比 count；预期：空图 0、单孔 1。
3. **标定像素当量**（`range-width.min`）：把图纸公差换算成像素；范围 像素范围；检查：用标准件或量块复校 mm/px；预期：标准件测量值落在窗口中心。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-HOLE-DIAMETER-20261222
- 指标摘要：孔径宽度 80 px ± 6 px（示例 4.0 ± 0.3 mm）；示例节拍 16 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **孔径整体偏大/偏小**：像素当量未按实际镜头工作距离标定 → 用标准量块或已知孔径标准件重新标定 mm/px，再更新公差窗口
- **圆边缘缺边导致宽度变小**：阈值过高或打光不均 → 降低阈值并检查光源均匀性；生产环境建议改用 measure.caliperCircle 做亚像素拟合
- **污渍被当孔**：minArea 太小或表面脏污反光 → 清洁工件/吹气，并提高 minArea 或将 blobs.mode 设为 largest

## 配套教学视频

- 孔径测量入门：阈值、斑点外接尺寸与像素当量（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
