# OCR字符识别

识别标签字符并把结果写入日志；OCR 放在 flow.try 保护分支中，语言包未配置时走告警路径不停线，标签缺失时由前级判定 NG。

- 优先级：P0
- 目标客户：包装、追溯设备厂家
- 行业：包装 / 追溯
- 像素当量示例：0.04 mm/px（现场以量块或标准件复校）
- 工作流文件：`ocr-text-workflow.json`

## 资产目录

| 资产 | 文件 | 说明 |
| --- | --- | --- |
| 可运行工作流 | `ocr-text-workflow.json` | 内置节点、无脚本、可直接编译运行 |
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
  threshold --> blobs[标签块]
  blobs --> count[数量=1]
  count --> guard[Try]
  guard --> ocr[OCR]
  guard --> logOk[记录文本]
  guard --> logErr[记录降级]
  ocr --> merge[汇合]
  logOk --> merge
  logErr --> merge
  merge --> result[OK/NG]
  count --> result
```

## 默认参数

| 节点 | 参数 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `threshold` | `threshold` | `100` gray | 标签块阈值 100。 |
| `blobs` | `minArea` | `5000` px² | 标签块最小面积 5000 px，忽略文字空洞。 |
| `range-count` | `min` | `1` 个 | 标签数量下限 1。 |
| `ocr` | `language` | `"eng"`  | Tesseract 语言包，默认 eng；中文标签改 chi_sim+eng。 |
| `ocr` | `psm` | `"singleline"`  | singleline：单行批号；整版标签改 auto。 |
| `ocr` | `minConfidence` | `0`  | 最低置信度过滤 0（关闭过滤，仅记录日志）。 |
| `guard` | `failurePolicy` | `"route"`  | route：OCR 失败进入错误分支记录日志，不中断产线。 |

## 样本与预期结果

| 样本 | 图片 | 判定 | 说明 |
| --- | --- | --- | --- |
| normal | `images/ok.png` | OK | 标签块存在，OCR 可识别或安全降级 |
| abnormal | `images/ng.png` | NG | 视野内没有标签 |

## 调参向导

1. **分割标签区域**（`threshold.threshold`）：让标签完整出现在阈值图；范围 0–255；检查：观察 blobs.count 与面积；预期：正常标签 count=1。
2. **配置 OCR 语言包**（`ocr.language`）：匹配现场字符集；范围 eng/chi_sim+eng；检查：配置 VISIONSTUDIO_TESSDATA 后运行；预期：log-ok 输出识别文本。
3. **调整版面模式**（`ocr.psm`）：单行批号与整版标签使用不同 psm；范围 singleline/auto/singleblock；检查：对比识别文本与置信度；预期：关键字段稳定识别。

## PLC 通信示例

- 协议：Modbus TCP（示例；S7 / MC / EtherNet-IP 按现场设备模板替换）
- 流程：PLC 上升沿触发拍照 → 视觉运行模板 → 写回 ResultCode / 测量值 / 心跳
- 结果寄存器：ResultCode（0=NG, 1=OK）；测量值：MeasureValue1（HR19，px）。
- 详见 [`plc-example.json`](plc-example.json)（含寄存器表、握手步骤与 ST 代码示意）。

## 验收报告示例

- 报告编号：AR-OCR-TEXT-20261222
- 指标摘要：标签块数量为 1，OCR 日志可追溯；示例节拍 24 ms（预算 2000 ms）。
- 结论：Pass（示例，仅用于说明验收报告格式）
- 详见 [`acceptance-report.json`](acceptance-report.json)。

## 常见故障处理

- **OCR 日志提示未就绪**：未设置 VISIONSTUDIO_TESSDATA 或节点 dataPath 为空 → 安装 Tesseract 语言包并设置环境变量/节点 dataPath；模板默认走 flow.try 降级路径
- **字符识别错位**：字符太小、倾斜或对比度不足 → 提高分辨率与对比度，调整 psm 与 whitelist，必要时改用 PP-OCR 插件
- **标签存在仍判 NG**：标签块被文字空洞切碎，blobs 数量不是 1 → 降低 threshold 或适当增大 minArea；确认文字没有与标签边缘连通

## 配套教学视频

- OCR 字符识别落地：语言包、try 保护与日志追溯（脚本见 [`teaching-video.md`](teaching-video.md)）。

## 使用前提

- 图片为可复现的合成样件，不是产线照片；落地时把 `image.load` 的 `path` 换成现场金样。
- 若需要由后端读取仓库外图片目录，请把目录加入 `VisionStudio:ReplayInputRoots`。
- 模板不包含设备写操作；正式产线请把 `flow.result` 的结果接入 `device.writeTag` 或原有 PLC 通信流程。
