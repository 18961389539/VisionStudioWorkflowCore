# 孔距测量

在两个 ROI 内分别定位左右孔的圆心 X，相减得到孔距（正常 220 px，异常 260 px），用于判断孔位偏移。

- 优先级：P0
- 目标客户：精密装配设备厂家
- 行业：精密装配 / 机加
- 像素当量示例：0.05 mm/px（现场以量块或标准件复校）
- 工作流文件：`hole-spacing-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `hole-spacing-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> left[左孔 X]
  threshold --> right[右孔 X]
  right --> diff[右X-左X]
  left --> diff
  diff --> range[孔距窗口]
  range --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 灰度阈值 80。 |
| `left-blobs` | `minArea` | `500` px² | 左孔 ROI 最小面积 500 px。 |
| `right-blobs` | `minArea` | `500` px² | 右孔 ROI 最小面积 500 px。 |
| `distance` | `op` | `"subtract"`  | arithmetic 使用 subtract：右孔 X - 左孔 X。 |
| `range-distance` | `min` | `205` px | 孔距下限 205 px（名义 220 px ± 15 px）。 |
| `range-distance` | `max` | `235` px | 孔距上限 235 px。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 两孔中心 X=190 与 X=410，孔距 220 px |
| abnormal | `images/ng.png` | NG | 右孔中心 X=450，孔距约 260 px |

## 调参向导

1. **确认左右 ROI 完整包住孔**（`left-blobs.roi`）：避免孔被裁切导致圆心偏移；范围 矩形 ROI；检查：分别只保留一个连通域；预期：left/right count 均为 1。
2. **检查圆心稳定性**（`right-blobs.minArea`）：避免反光碎点抢最大面积；范围 100–5000 px²；检查：连续运行 10 次观察 x 波动；预期：波动小于公差 1/5。
3. **标定孔距窗口**（`range-distance.min`）：把孔距公差换算为像素窗口；范围 像素范围；检查：用标准件验证中心值；预期：标准件测得 220±0.5 px。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-HOLE-SPACING-20261222
- 指标摘要：孔距 220 px ± 15 px（示例 11.0 ± 0.75 mm）；示例节拍 18 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **左右斑点串到同一 ROI**：ROI 重叠或间距设置错误 → 检查两个 ROI 的 x/width，确保互不包含对方孔
- **孔距波动大**：圆心取的是外接圆近似中心，边缘反光导致抖动 → 改善打光；生产环境改用 measure.caliperCircle 或 feature.circle 输出亚像素圆心
- **一个孔偶尔缺失**：孔位偏移出 ROI 或孔被遮挡 → 扩大 ROI 但不要包含其他孔，并增加 range-count 检查单孔存在

## 配套教学视频

- 孔距测量：双 ROI 圆心差与公差换算（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
