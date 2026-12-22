# 条码防错

解码 Code 128 批号并与配方期望值严格比对：批号一致才放行，错批号或漏码立即 NG，防止混料。

- 优先级：P0
- 目标客户：自动化产线
- 行业：自动化产线 / 追溯
- 像素当量示例：0.04 mm/px（现场以量块或标准件复校）
- 工作流文件：`barcode-poka-yoke-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `barcode-poka-yoke-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  load[读标签] --> barcode[条码解码]
  barcode --> validate[批号 equals]
  validate --> result[OK/NG]
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `barcode` | `mode` | `"1d"`  | 1d：Code 128；二维码工位改 2d 或 all。 |
| `barcode` | `preprocess` | `"none"`  | none：干净打印省节拍；激光刻印改 auto。 |
| `validate` | `mode` | `"equals"`  | equals：必须与期望批号完全一致。 |
| `validate` | `expected` | `"VS-LOT-20261218"`  | 期望批号 VS-LOT-20261218，请按工单更新。 |
| `validate` | `allowEmpty` | `false`  | false：未读到码直接判 NG。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 条码文本为 VS-LOT-20261218 |
| abnormal | `images/ng.png` | NG | 条码文本为 VS-LOT-REJECTED，属于另一批号 |

## 调参向导

1. **验证码制与分辨率**（`barcode.mode`）：确保所用码制被识别；范围 1d/2d/all；检查：看 barcode.count 与 text；预期：正常码 count=1 且文本正确。
2. **设置预处理**（`barcode.preprocess`）：低质量刻印增强识别率；范围 none/auto；检查：对比 tryDenoise 前后的解码率；预期：产线样本解码率 100%。
3. **更新期望批号**（`validate.expected`）：换批时同步配方版本；范围 文本；检查：用错批样品回归；预期：错批 validate.pass=false。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG（错码/漏码）, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-BARCODE-POKA-YOKE-20261222
- 指标摘要：条码文本等于 VS-LOT-20261218；示例节拍 22 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **条码读不到**：对比度低、码面反光或条码太小 → 改用低角度光/偏振片，提高码面与背景对比；必要时开启 auto 预处理与 tryDenoise
- **读到旧批号**：配方中的 expected 未随工单切换 → 把批号纳入配方参数或由 MES 下发；换型后执行首件确认
- **错批仍判 OK**：validate.mode 被设为 contains 或 expected 为空 → 固定为 equals 且 allowEmpty=false，并在配方发布前检查参数

## 配套教学视频

- 条码防错：一行 expected 拦住混料事故（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
