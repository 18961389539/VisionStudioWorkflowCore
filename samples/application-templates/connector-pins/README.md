# 连接器 PIN 针检测

统计针脚数量并检查最小针高：正常 8 根、高 48 px；缺针或短针被 minHeight 滤掉后数量不足，判 NG。

- 优先级：P1
- 目标客户：连接器设备厂家
- 行业：连接器
- 像素当量示例：0.02 mm/px（现场以量块或标准件复校）
- 工作流文件：`connector-pins-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `connector-pins-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> blobs[针脚斑点]
  blobs --> count[针数=8]
  blobs --> height[针高窗口]
  count --> judge[与]
  height --> judge
  judge --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 针脚阈值 80。 |
| `blobs` | `minArea` | `50` px² | 针脚最小面积 50 px。 |
| `blobs` | `minHeight` | `40` px | 最小针高 40 px，滤掉短针/弯针。 |
| `range-count` | `min` | `8` 根 | 针数下限 8。 |
| `range-count` | `max` | `8` 根 | 针数上限 8。 |
| `range-height` | `min` | `44` px | 最大针高下限 44 px。 |
| `range-height` | `max` | `52` px | 最大针高上限 52 px。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 8 根高度 48 px 的针 |
| abnormal | `images/ng.png` | NG | 缺第 5 根针，仅 7 根 |

## 调参向导

1. **确认针脚分割**（`threshold.threshold`）：金属针明显亮于塑壳；范围 0–255；检查：观察针脚数量与叠加层；预期：8 根齐全。
2. **设定最小针高**（`blobs.minHeight`）：过滤弯针/短针；范围 像素值；检查：短针与正常针高度对比；预期：短针被过滤掉。
3. **设定针数窗口**（`range-count.min`）：按连接器规格设置针数；范围 根；检查：逐根缺失回归；预期：缺针即 count 不足。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（缺针/短针）, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-CONNECTOR-PINS-20261222
- 指标摘要：针数 8 根且针高 48 px ± 4 px；示例节拍 16 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **缺针和短针分不清**：两者都表现为数量不足 → 在叠加层/斑点列表看位置；若需区分可增加每根针的 ROI 或高度输出
- **针反光断裂成两截**：金属针镜面反射 → 使用偏振光或低角度光；不要靠提高 minArea 隐藏半截针
- **相邻针粘连**：曝光过高或光源角度不当 → 降低曝光/调整打光，使针间塑壳保持暗背景

## 配套教学视频

- 连接器 PIN 针检测：数量 + 针高双保险（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
