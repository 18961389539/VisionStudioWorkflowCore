# 焊缝检测

检测焊缝连续性与成形宽度：正常焊缝 1 段、宽度 16 px；异常件焊缝中断为 2 段，直接判 NG。

- 优先级：P1
- 目标客户：焊接设备厂家
- 行业：焊接 / 金属加工
- 像素当量示例：0.05 mm/px（现场以量块或标准件复校）
- 工作流文件：`weld-seam-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `weld-seam-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> blobs[焊缝斑点]
  blobs --> count[段数=1]
  blobs --> width[宽度窗口]
  count --> judge[与]
  width --> judge
  judge --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 焊缝阈值 80。 |
| `blobs` | `minArea` | `80` px² | 焊缝段最小面积 80 px。 |
| `range-count` | `min` | `1` 段 | 焊缝段数下限 1。 |
| `range-count` | `max` | `1` 段 | 焊缝段数上限 1。 |
| `range-height` | `min` | `12` px | 焊缝宽度下限 12 px。 |
| `range-height` | `max` | `20` px | 焊缝宽度上限 20 px。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 连续焊缝 380×16 px |
| abnormal | `images/ng.png` | NG | 焊缝中间断弧，变成 2 段 |

## 调参向导

1. **设定焊缝亮度阈值**（`threshold.threshold`）：焊缝与母材/背景分离；范围 0–255；检查：观察阈值图连续性；预期：正常焊缝连续。
2. **设定最小焊缝段面积**（`blobs.minArea`）：保留微小断弧段；范围 20–500 px²；检查：断弧样件 count>1；预期：断弧被检出。
3. **设定成形宽度窗口**（`range-height.min`）：控制焊缝过窄或过宽；范围 像素范围；检查：窄焊/宽焊样件回归；预期：窄焊宽焊均 NG。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（断弧/宽度超差）, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-WELD-SEAM-20261222
- 指标摘要：焊缝段数 1 且宽度 16 px ± 4 px；示例节拍 17 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **正常焊缝被判断开**：焊缝表面氧化/反光使局部灰度低于阈值 → 调整光源角度或降低阈值；必要时在阈值前加滤波
- **宽度测量包含弧坑**：焊缝余高导致外接高度变大 → 使用卡尺/轮廓测量有效宽度；模板仅作为连续性入门方案
- **飞溅被判为焊缝**：飞溅斑点面积超过 minArea 且与焊缝分离 → 提高 minArea 或加形态学开运算；区分主焊缝与飞溅

## 配套教学视频

- 焊缝检测入门：连续性、宽度与飞溅干扰（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
