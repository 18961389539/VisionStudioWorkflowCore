# 装配完整性检测

检查装配后 4 个零件/卡扣是否齐全：正常 4 个全部检出，缺 1 个则数量为 3 判 NG；可按工位扩展为多区域模板。

- 优先级：P0
- 目标客户：3C装配厂家
- 行业：3C 装配
- 像素当量示例：0.03 mm/px（现场以量块或标准件复校）
- 工作流文件：`assembly-completeness-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `assembly-completeness-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> blobs[装配件斑点]
  blobs --> count[数量=4]
  count --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 装配件阈值 80。 |
| `blobs` | `minArea` | `1000` px² | 单个装配件最小面积 1000 px。 |
| `blobs` | `maxCount` | `16` 个 | 最多输出 16 个斑点。 |
| `blobs` | `roi` | `{"type": "Rectangle", "x": 0, "y": 0, "width": 640, "height": 480}` px | 装配件检测矩形 ROI（默认覆盖整个视野）。 |
| `range-count` | `min` | `4` 个 | 装配件数量下限 4。 |
| `range-count` | `max` | `4` 个 | 装配件数量上限 4。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 4 个装配件全部在位 |
| abnormal | `images/ng.png` | NG | 第 3 个装配件缺失，仅 3 个 |

## 调参向导

1. **配置工位 ROI**（`blobs.roi`）：只检查本工位装配区域；范围 矩形 ROI；检查：确认 ROI 不包含其他工位；预期：只统计本工位零件。
2. **设定单件面积**（`blobs.minArea`）：过滤小异物与反光；范围 px²；检查：单件面积与噪声对比；预期：正常件全部计数。
3. **锁定完整数量**（`range-count.min`）：按 BOM 设置应有数量；范围 个；检查：逐件拔除做漏装回归；预期：每缺一件均 NG。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（缺件）, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-ASSEMBLY-COMPLETENESS-20261222
- 指标摘要：装配件数量为 4 个；示例节拍 14 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **缺件仍判 OK**：range-count 窗口被放宽或 ROI 覆盖了别的工位 → 固定数量窗口 min=max 应有数量，并用单个工位 ROI
- **卡扣反光不计数**：卡扣表面颜色/反光与阈值不匹配 → 调整光源或按区域拆成多个检测分支，不同材质分别设阈值
- **已装配件被当成缺件**：卡扣颜色暗、落在阈值以下 → 提高对比度/背光，或改用模板匹配验证卡扣形状

## 配套教学视频

- 装配完整性检测：少装一件也逃不掉（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
