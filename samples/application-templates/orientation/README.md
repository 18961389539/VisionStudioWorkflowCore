# 正反检测

工件主体尺寸一致但方向相反；通过右侧 ROI 内的方向标记数量区分正面与反面，避免反料流入下道工序。

- 优先级：P0
- 目标客户：自动上料设备厂家
- 行业：自动上料 / 装配
- 像素当量示例：0.05 mm/px（现场以量块或标准件复校）
- 工作流文件：`orientation-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `orientation-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> body[本体数量]
  threshold --> key[右侧标记数量]
  body --> judge[与]
  key --> judge
  judge --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 灰度阈值 80：背景约 24，工件约 230。 |
| `body-blobs` | `minArea` | `5000` px² | 本体最小面积 5000 px，只保留工件主体。 |
| `key-blobs` | `minArea` | `800` px² | 方向标记最小面积 800 px。 |
| `key-blobs` | `roi` | `{"type": "Rectangle", "x": 380, "y": 160, "width": 100, "height": 100}` px | 只检查右侧方向标记区域 (380,160,100,100)。 |
| `range-body` | `min` | `1` 个 | 本体数量下限 1。 |
| `range-key` | `min` | `1` 个 | 右侧方向标记数量下限 1。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 工件主体 + 右上角方向标记 |
| abnormal | `images/ng.png` | NG | 方向标记在左侧，判定为反面/反料 |

## 调参向导

1. **确认主体稳定检出**（`body-blobs.minArea`）：排除背景噪声并保留主体；范围 1000–30000 px²；检查：观察 body-blobs.count 与面积；预期：正反面均为 1。
2. **框定方向标记 ROI**（`key-blobs.roi`）：只覆盖正面时标记应出现的位置；范围 矩形 ROI；检查：用正面样件确认 ROI 内 count=1；预期：ROI 不包含本体与其他特征。
3. **验证反面拒收**（`range-key.min`）：保证反面件一定被拦截；范围 1–1；检查：把反面样件放进视野运行；预期：key-blobs.count=0 且 result=NG。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（反面/反料）, 1=OK（正面））；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-ORIENTATION-20261222
- 指标摘要：方向标记数量为 1；示例节拍 15 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **正反面都判 NG**：方向标记 ROI 画偏或工件旋转角度超出定位范围 → 先在画面上显示 ROI 与阈值叠加层，确认正面标记完全落入 ROI；必要时增加旋转定位节点
- **正反面都判 OK**：ROI 框得太大，把本体边缘或其他亮斑也算进方向标记 → 缩小 ROI 或提高 key-blobs.minArea 至接近标记面积
- **反光造成标记分裂**：标记表面镜面反射导致面积变小 → 改用漫射光并复测 key-blobs.count；不要用形态学过度膨胀把相邻本体粘连

## 配套教学视频

- 正反检测怎么做：ROI + 方向标记，不靠玄学调参（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
