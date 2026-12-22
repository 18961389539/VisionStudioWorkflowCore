# 表面划痕检测

先确认板材存在，再反相分割暗划痕；正常件 0 个暗缺陷，异常件检出 1 条划痕即 NG。

- 优先级：P1
- 目标客户：金属加工厂家
- 行业：金属加工 / 五金
- 像素当量示例：0.02 mm/px（现场以量块或标准件复校）
- 工作流文件：`surface-scratch-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `surface-scratch-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  load[读图] --> plateThr[板材阈值]
  plateThr --> plate[板材数量=1]
  load --> defectThr[缺陷反相阈值]
  defectThr --> defect[缺陷数量=0]
  plate --> judge[与]
  defect --> judge
  judge --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `plate-threshold` | `threshold` | `150` gray | 板材阈值 150：背景约 120，板材约 200。 |
| `plate-blobs` | `minArea` | `1000` px² | 板材最小面积 1000 px。 |
| `defect-threshold` | `threshold` | `90` gray | 缺陷阈值 90；invert=true 只保留低于 90 的暗划痕。 |
| `defect-blobs` | `minArea` | `20` px² | 划痕最小面积 20 px，过滤单像素噪声。 |
| `range-plate` | `min` | `1` 个 | 板材数量下限 1。 |
| `range-defect` | `min` | `0` 个 | 缺陷数量下限 0。 |
| `range-defect` | `max` | `0` 个 | 缺陷数量上限 0，有任意暗缺陷即 NG。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 板材干净，无暗划痕 |
| abnormal | `images/ng.png` | NG | 板材上有 90×6 px 暗划痕 |

## 调参向导

1. **确认板材分割**（`plate-threshold.threshold`）：把板材与背景分开；范围 0–255；检查：观察 plate-blobs.count 与面积；预期：正常板材 count=1。
2. **设置暗缺陷极性**（`defect-threshold.threshold`）：只让划痕、凹坑等暗缺陷进入前景；范围 0–255；检查：观察缺陷图是否干净；预期：干净件 defect-blobs.count=0。
3. **设定缺陷面积下限**（`defect-blobs.minArea`）：过滤灰尘与噪点；范围 5–200 px²；检查：用脏污样件与真缺陷对比；预期：脏污 0、划痕 >=1。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（有划痕）, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-SURFACE-SCRATCH-20261222
- 指标摘要：暗缺陷数量为 0；示例节拍 21 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **整张图都被判缺陷**：背景灰度低于 defect-threshold 且未用 ROI 限制 → 确认背景灰度高于缺陷阈值，或给 defect-threshold 加板材内部 ROI
- **细小划痕漏检**：defect-threshold 过低或划痕对比度不足 → 调整打光使划痕变暗；降低阈值并减小 minArea，但需用脏污样件确认不误报
- **反光亮点被判缺陷**：反相阈值只抓暗缺陷，亮点一般不会进入；若误报说明光源变化或阈值过高 → 锁定光源亮度并定期用标准件点检

## 配套教学视频

- 表面划痕检测：亮场反相分割与误报控制（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
