# 有无检测

判断视野内是否存在目标零件：二值化后统计合格面积的连通域数量，数量为 1 判 OK、0 判 NG。

- 优先级：P0
- 目标客户：装配设备厂家
- 行业：装配 / 自动上料
- 像素当量示例：0.05 mm/px（现场以量块或标准件复校）
- 工作流文件：`presence-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `presence-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> blobs[斑点数量]
  blobs --> count[数量=1]
  count --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 灰度阈值 80：背景约 24，零件约 230。 |
| `blobs` | `minArea` | `1000` px² | 最小面积 1000 px，过滤阈值噪声。 |
| `range-count` | `min` | `1` 个 | 数量下限 1。 |
| `range-count` | `max` | `1` 个 | 数量上限 1，多放一件也判 NG。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 视野内有 1 个 220×140 的零件 |
| abnormal | `images/ng.png` | NG | 视野内没有零件 |

## 调参向导

1. **确认光源与极性**（`threshold.threshold`）：让零件明显亮于背景且无过曝；范围 0–255；检查：观察阈值图的 foregroundRatio 与叠加层；预期：零件完整、背景干净。
2. **设定最小面积**（`blobs.minArea`）：过滤灰尘和反光点；范围 100–5000 px²；检查：统计空视野与单件视野的 blobs.count；预期：空视野 0、单件 1。
3. **锁定数量窗口**（`range-count.min`）：防止漏放与多放；范围 0–8；检查：用空图、单件图、双件图回归；预期：仅单件通过。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-PRESENCE-20261222
- 指标摘要：目标数量为 1（mm 换算仅作示例）；示例节拍 12 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **空视野也报 OK**：阈值过低把背景噪声当作目标，或 minArea 太小 → 先看阈值图 foregroundRatio；提高阈值或把 minArea 调到噪声面积以上
- **零件反光导致碎成多个斑点**：表面镜面反射被阈值切碎 → 改用低角度环形光或同轴光，必要时加形态学闭运算后再计数
- **零件偶尔漏检**：零件位置偏移出视野或压住视野边界 → 检查机械定位与 ROI；边界连通域会被 touchesDomainBoundary 标记，应扩视野而不是放大 minArea

## 配套教学视频

- 5 分钟做出有无检测：从模板到 PLC 输出（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
