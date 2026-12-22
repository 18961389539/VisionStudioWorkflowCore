# 间隙测量

用水平卡尺在两条亮边之间测量暗间隙宽度：正常间隙 80 px，异常件 60 px 低于下限；适用于饰板/壳体装配缝隙检测。

- 优先级：P0
- 目标客户：汽车零部件厂家
- 行业：汽车零部件
- 像素当量示例：0.02 mm/px（现场以量块或标准件复校）
- 工作流文件：`gap-measurement-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `gap-measurement-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  load[读图] --> gap[卡尺测暗间隙]
  gap --> range[间隙窗口]
  range --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `gap` | `startX` | `50` px | 卡尺搜索线起点 X=50。 |
| `gap` | `startY` | `240` px | 卡尺搜索线 Y=240，穿过间隙中心。 |
| `gap` | `endX` | `590` px | 卡尺搜索线终点 X=590。 |
| `gap` | `sampleWidth` | `7` px | 采样投影宽度 7 px，抑制噪声。 |
| `gap` | `edgeThreshold` | `12` gray | 边缘梯度阈值 12。 |
| `gap` | `polarity` | `"dark"`  | dark：沿搜索线先亮后暗再亮，测量暗间隙。 |
| `gap` | `nominalWidth` | `80` px | 名义间隙 80 px。 |
| `range-gap` | `min` | `73` px | 间隙下限 73 px。 |
| `range-gap` | `max` | `87` px | 间隙上限 87 px。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 两块亮区之间暗间隙 80 px |
| abnormal | `images/ng.png` | NG | 右侧零件左移，间隙缩小到约 60 px |

## 调参向导

1. **把搜索线压在间隙上**（`gap.startY`）：让搜索线穿过间隙中点且避开倒角；范围 y 像素；检查：查看边缘得分曲线与两个边缘点；预期：找到一对清晰暗间隙边。
2. **设置极性**（`gap.polarity`）：暗间隙选 dark，亮条选 bright；范围 dark/bright/any；检查：看 found 与 edge1Quality/edge2Quality；预期：found=true 且质量稳定。
3. **设定名义宽度与窗口**（`gap.nominalWidth`）：direction=closestwidth 时锁定目标间隙；范围 像素值；检查：对标准件与极限件回归；预期：标准件落在窗口中心。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-GAP-MEASUREMENT-20261222
- 指标摘要：间隙 80 px ± 7 px（示例 1.60 ± 0.14 mm）；示例节拍 19 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **found=false 找不到边缘对**：搜索线没有穿过间隙、极性选反或边缘对比度不足 → 在图上确认搜索线位置；按亮暗顺序选 polarity；适当降低 edgeThreshold
- **测到旁边另一条缝**：搜索线跨过多个间隙，closestwidth 选错候选 → 缩短 startX/endX 只覆盖待测间隙，或缩小 minWidth/maxWidth
- **间隙值波动**：工件倾斜使搜索线不垂直间隙 → 使用定位节点先纠偏，或在现场加机械限位；卡尺线必须垂直于被测边

## 配套教学视频

- 间隙测量：卡尺搜索线、极性与名义宽度（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
