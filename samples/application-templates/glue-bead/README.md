# 胶路检测

检测连续胶路：正常胶路为 1 条且外接高度（胶宽）18 px；断胶变成 2 段或胶宽超差都会判 NG。

- 优先级：P1
- 目标客户：点胶设备厂家
- 行业：点胶 / 3C 装配
- 像素当量示例：0.02 mm/px（现场以量块或标准件复校）
- 工作流文件：`glue-bead-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `glue-bead-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> blobs[胶段斑点]
  blobs --> count[段数=1]
  blobs --> width[胶宽窗口]
  count --> judge[与]
  width --> judge
  judge --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 胶路阈值 80：背景 24，胶路 230。 |
| `blobs` | `minArea` | `80` px² | 胶段最小面积 80 px，断胶后每段仍需保留。 |
| `range-count` | `min` | `1` 段 | 胶段数量下限 1。 |
| `range-count` | `max` | `1` 段 | 胶段数量上限 1，>=2 段视为断胶。 |
| `range-height` | `min` | `16` px | 胶宽下限 16 px（外接高度）。 |
| `range-height` | `max` | `20` px | 胶宽上限 20 px。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 连续胶路 360×18 px，1 段、胶宽 18 px |
| abnormal | `images/ng.png` | NG | 胶路在中间断开，变成 2 段 |

## 调参向导

1. **稳定分割胶路**（`threshold.threshold`）：胶路与基材对比明显；范围 0–255；检查：观察阈值图 foregroundRatio；预期：胶路连续、无背景噪声。
2. **设定胶段面积**（`blobs.minArea`）：细小断胶段仍能保留；范围 20–500 px²；检查：用断胶样件观察 count；预期：断胶 count>=2。
3. **设定胶宽窗口**（`range-height.min`）：控制胶宽上下限；范围 像素范围；检查：用细胶/粗胶样件回归；预期：细/粗胶均判 NG。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（断胶/胶宽超差）, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-GLUE-BEAD-20261222
- 指标摘要：胶段数量 1 且胶宽 18 px ± 2 px；示例节拍 17 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **正常胶路被判断胶**：胶路表面反光导致阈值中断 → 改用漫射光或提高曝光；适当降低阈值并用闭合形态学连接小间隙
- **断胶漏判**：minArea 设得过大，短胶段被过滤 → 降低 minArea，并确认断胶处面积仍大于阈值
- **胶宽波动**：胶路倾斜使外接高度包含倾角 → 先做定位纠偏，生产环境改用卡尺/轮廓宽度测量真实胶宽

## 配套教学视频

- 胶路检测：连续性与胶宽一网打尽（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
