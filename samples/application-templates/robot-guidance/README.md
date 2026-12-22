# 机器人视觉引导

离线教学模板：提取目标中心 X/Y 并做可达范围检查，输出给机器人做 XY 偏移补偿；异常件（目标偏出窗口）判 NG。

- 优先级：P0
- 目标客户：机器人集成商
- 行业：机器人集成 / 装配
- 像素当量示例：0.05 mm/px（现场以量块或标准件复校）
- 工作流文件：`robot-guidance-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `robot-guidance-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> blobs[最大目标]
  blobs --> count[数量=1]
  blobs --> x[X 窗口]
  blobs --> y[Y 窗口]
  count --> judge[与]
  x --> judge
  y --> judge
  judge --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `80` gray | 目标阈值 80。 |
| `blobs` | `mode` | `"largest"`  | largest：只引导面积最大的目标。 |
| `blobs` | `minArea` | `2000` px² | 最小目标面积 2000 px。 |
| `range-x` | `min` | `280` px | 目标中心 X 下限 280 px。 |
| `range-x` | `max` | `360` px | 目标中心 X 上限 360 px。 |
| `range-y` | `min` | `200` px | 目标中心 Y 下限 200 px。 |
| `range-y` | `max` | `280` px | 目标中心 Y 上限 280 px。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 目标中心位于 (320,240) 附近 |
| abnormal | `images/ng.png` | NG | 目标中心位于 (520,240)，超出机器人可补偿窗口 |

## 调参向导

1. **确认引导特征**（`blobs.minArea`）：排除反光与背景干扰，只保留引导目标；范围 px²；检查：观察 blobs.count 与中心 X/Y；预期：单目标 count=1。
2. **标定像素到机器人坐标**（`range-x.min`）：把机械补偿范围换算为像素窗口；范围 像素范围；检查：手眼标定后走 9 点验证；预期：九个点误差在客户公差内。
3. **限制可补偿范围**（`range-x.max`）：超窗口目标禁止强行抓取；范围 像素范围；检查：放置超限目标验证 NG；预期：超限目标 result=NG。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（超窗口/无目标）, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-ROBOT-GUIDANCE-20261222
- 指标摘要：目标中心 (320,240) px，X/Y 窗口 ±40 px；示例节拍 18 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **机器人抓偏**：像素坐标未做手眼标定或相机安装松动 → 重新执行手眼标定并复测 9 点；检查相机支架刚度
- **引导目标跳变**：视野内出现多个反光斑，largest 选错目标 → 提高 minArea 或增加模板匹配定位；机器人侧校验坐标跳变阈值
- **目标超窗口仍下发**：PLC 未检查 ResultCode 或机器人未联锁 → 机器人只在 ResultCode=OK 时执行抓取；超窗口走报警/人工确认

## 配套教学视频

- 机器人视觉引导入门：从像素中心到抓取坐标（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
