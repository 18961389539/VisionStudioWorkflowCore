# 高度差测量

离线 2D 教学版：在上下两个 ROI 内分别测出投影高度，再做高度差；正常差 40 px，异常差 20 px。现场可替换为 3D 轮廓/点云高度节点。

- 优先级：P1
- 目标客户：3D检测设备厂家
- 行业：3D 检测 / 汽车零部件
- 像素当量示例：0.05 mm/px（现场以量块或标准件复校）
- 工作流文件：`height-difference-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `height-difference-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> top[上表面高度]
  threshold --> bottom[下表面高度]
  top --> diff[上-下]
  bottom --> diff
  diff --> range[高度差窗口]
  range --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 灰度阈值 80。 |
| `top-blobs` | `roi` | `{"type": "Rectangle", "x": 240, "y": 70, "width": 180, "height": 130}` px | 上表面 ROI (240,70,180,130)。 |
| `bottom-blobs` | `roi` | `{"type": "Rectangle", "x": 240, "y": 270, "width": 180, "height": 120}` px | 下表面 ROI (240,270,180,120)。 |
| `height-diff` | `op` | `"subtract"`  | arithmetic 使用 subtract：上高度 - 下高度。 |
| `range-height` | `min` | `35` px | 高度差下限 35 px。 |
| `range-height` | `max` | `45` px | 高度差上限 45 px。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 上表面高 90 px，下表面高 50 px，高度差 40 px |
| abnormal | `images/ng.png` | NG | 下表面高 70 px，高度差只有 20 px |

## 调参向导

1. **校准上下 ROI**（`top-blobs.roi`）：分别只包住一个被测表面；范围 矩形 ROI；检查：观察 top/bottom 的 height 输出；预期：高度与标准件一致。
2. **换算高度比例**（`range-height.min`）：将像素高度差换算为实际高度差；范围 像素范围；检查：用标准台阶件标定比例；预期：标准台阶测得 40 px。
3. **确认上下顺序**（`height-diff.op`）：固定 subtract 方向，避免负值；范围 subtract；检查：交换上下件验证符号；预期：上减下始终为正。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-HEIGHT-DIFFERENCE-20261222
- 指标摘要：高度差 40 px ± 5 px（示例 2.0 ± 0.25 mm）；示例节拍 20 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **高度差为负数**：上下表面 ROI 放反，或 arithmetic 的 a/b 接反 → 检查 height-diff 的 a 接上表面、b 接下表面
- **高度差跳变**：ROI 同时包含两个表面或反光边缘 → 缩小 ROI 到单一平面；3D 场景改用深度图/点云拟合平面
- **测量值与实际比例不符**：镜头透视或标定系数错误 → 使用已知高度的台阶标准件重新标定像素当量

## 配套教学视频

- 高度差测量：2D 教学版与 3D 升级路线（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
