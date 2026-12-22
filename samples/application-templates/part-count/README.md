# 零件计数

视野内平铺小零件的数量统计：正常 5 件、异常 4 件；统计面积大于阈值的连通域数量，适用于包装缺件检测。

- 优先级：P1
- 目标客户：包装设备厂家
- 行业：包装 / 计数
- 像素当量示例：0.05 mm/px（现场以量块或标准件复校）
- 工作流文件：`part-count-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `part-count-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> blobs[斑点计数]
  blobs --> count[数量=5]
  count --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 零件阈值 80。 |
| `blobs` | `minArea` | `300` px² | 单个零件最小面积 300 px。 |
| `blobs` | `maxArea` | `20000` px² | 单个零件最大面积 20000 px，用于拒绝粘连件。 |
| `blobs` | `maxCount` | `32` 个 | 最多输出 32 个斑点。 |
| `range-count` | `min` | `5` 个 | 零件数量下限 5。 |
| `range-count` | `max` | `5` 个 | 零件数量上限 5。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 视野内 5 个零件 |
| abnormal | `images/ng.png` | NG | 视野内 4 个零件，缺 1 件 |

## 调参向导

1. **滤除噪声**（`blobs.minArea`）：只统计真实零件；范围 100–2000 px²；检查：空视野 count=0；预期：空视野无计数。
2. **防止粘连**（`blobs.maxArea`）：粘连件面积异常可设上限；范围 px²；检查：观察粘连件面积；预期：粘连件被拒或报警。
3. **锁定数量窗口**（`range-count.min`）：设定包装规格数量；范围 个；检查：用少件/多件样件回归；预期：只有目标数量通过。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（数量不符）, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-PART-COUNT-20261222
- 指标摘要：零件数量为 5 个；示例节拍 13 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **零件粘连少计**：两颗零件接触形成连通域 → 增加振动/分散机构；使用 maxArea 标记异常，必要时用分水岭/轮廓分割
- **反光小点被计数**：minArea 太小 → 提高 minArea 或使用更均匀的光源
- **计数少 1**：零件压住视野边界 → 扩大视野/ROI 或调整料盘位置

## 配套教学视频

- 零件计数：从连通域数量到包装缺件检测（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
