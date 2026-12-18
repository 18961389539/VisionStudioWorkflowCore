# OCR 和条码追溯

Code 128 批号等于 VS-LOT-20261218 才放行，并把批号拼成追溯字符串。OCR 放在 flow.try 里：语言包没配好只记警告，不把工站打成故障。

- 行业：追溯
- 像素当量：0.04 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：traceability-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读标签] --> barcode[一维码]
  barcode --> validate[批号校验]
  validate --> trace[拼追溯号]
  trace --> guard[Try]
  guard --> ocr[OCR]
  guard --> logOk[记录识别文本]
  guard --> logErr[记录未就绪]
  ocr --> merge[汇合]
  logOk --> merge
  logErr --> merge
  merge --> result[OK/NG]
  validate --> result
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `barcode` | `mode` | 1d。这张标签是 Code 128。二维码工位改成 2d 或 all。 |
| `barcode` | `preprocess` | none。干净打印用 none 省节拍；激光刻印改 auto，并打开 tryDenoise。 |
| `validate` | `expected` | VS-LOT-20261218。放行只认这个批号，空文本和错号都是 NG。 |
| `trace` | `template` | LOT={a}。用条码文本拼追溯号，不要在日志节点里再写一套模板。 |
| `ocr` | `dataPath` | 留空时语言包缺失会进入 flow.try 的错误分支，只记警告，不把工站打成故障。现场填入 tessdata 目录（或设置 VISIONSTUDIO_TESSDATA 对应的目录）后，成功分支会记下识别文本。 |
| `ocr` | `psm` | singleline。人读行是一行批号。整版标签改成 auto 或 singleblock。 |
| `guard` | `failurePolicy` | route。OCR 失败走错误分支。改成 rethrow 会在语言包缺失时停线。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 码文为 VS-LOT-20261218，追溯号 LOT=VS-LOT-20261218。断言：barcode.count=1，barcode.text=VS-LOT-20261218，validate.pass=True，trace.textValue=LOT=VS-LOT-20261218，result.disposition=OK |
| ng-wrong-lot | load → `images/ng-wrong-lot.png` | NG | 码文是另一个批号。断言：barcode.text=VS-LOT-REJECTED，validate.pass=False，result.disposition=NG |
| ng-no-code | load → `images/ng-no-code.png` | NG | 标签上没有条码。断言：barcode.count=0，barcode.found=False，result.disposition=NG |

## 运行耗时

合格件稳态参考 **7 ms**。自动化测试预算 **15000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 示例的放行条件是条码文本，不是 OCR。人读行也必须一致时，把 OCR 成功分支里的文本再送进 text.validate，并和条码结果做与，然后再接到 flow.result。
- ocr.dataPath 留空是为了让没装语言包的环境也能跑通条码。现场要填 tessdata 目录，语言用 eng 或 eng+chi_sim，并确认 eng.traineddata 在该目录。
- 条码四周要留静区。ROI 不能裁进条码。预处理 none 只适合干净打印；DPM 改 preprocess=auto，并打开 tryDenoise。
- 错号、无码都是 NG，工站应继续运行并出站 NG，不要把“没读到”做成异常停机。停机留给 flow.try 捕获不到的程序错误。
- 追溯字符串不要拼客户隐私字段。这个示例只有批号。若标签上有序列号以外的个人信息，日志节点保持 redactSensitive。
