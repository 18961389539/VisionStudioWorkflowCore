# 标准视觉应用模板库

面向缺少专职视觉工程师的小型非标自动化公司：每个模板都提供可直接运行的工作流、正常/异常样本图、默认参数、参数调整向导、PLC 通信示例、验收报告示例、常见故障处理与教学视频脚本，目标是把“安装软件 → 跑通第一个检测项目”的路径缩短到一次模板应用。

模板图片均为固定几何生成的合成样件，与 `recipe.json` 中的预期结果一一对应；导入后请替换为现场金样并确认图片目录已加入 `VisionStudio:ReplayInputRoots`。

| 优先级 | 模板 | 目标客户 | 行业 | 目录 |
| --- | --- | --- | --- | --- |
| P0 | [有无检测](presence/README.md) | 装配设备厂家 | 装配 / 自动上料 | `presence` |
| P0 | [正反检测](orientation/README.md) | 自动上料设备厂家 | 自动上料 / 装配 | `orientation` |
| P0 | [孔径测量](hole-diameter/README.md) | 机加工检测设备厂家 | 机加工 / 零件检测 | `hole-diameter` |
| P0 | [孔距测量](hole-spacing/README.md) | 精密装配设备厂家 | 精密装配 / 机加 | `hole-spacing` |
| P0 | [间隙测量](gap-measurement/README.md) | 汽车零部件厂家 | 汽车零部件 | `gap-measurement` |
| P1 | [高度差测量](height-difference/README.md) | 3D检测设备厂家 | 3D 检测 / 汽车零部件 | `height-difference` |
| P0 | [OCR字符识别](ocr-text/README.md) | 包装、追溯设备厂家 | 包装 / 追溯 | `ocr-text` |
| P0 | [条码防错](barcode-poka-yoke/README.md) | 自动化产线 | 自动化产线 / 追溯 | `barcode-poka-yoke` |
| P0 | [机器人视觉引导](robot-guidance/README.md) | 机器人集成商 | 机器人集成 / 装配 | `robot-guidance` |
| P1 | [表面划痕检测](surface-scratch/README.md) | 金属加工厂家 | 金属加工 / 五金 | `surface-scratch` |
| P1 | [胶路检测](glue-bead/README.md) | 点胶设备厂家 | 点胶 / 3C 装配 | `glue-bead` |
| P1 | [焊缝检测](weld-seam/README.md) | 焊接设备厂家 | 焊接 / 金属加工 | `weld-seam` |
| P1 | [零件计数](part-count/README.md) | 包装设备厂家 | 包装 / 计数 | `part-count` |
| P0 | [装配完整性检测](assembly-completeness/README.md) | 3C装配厂家 | 3C 装配 | `assembly-completeness` |
| P1 | [连接器 PIN 针检测](connector-pins/README.md) | 连接器设备厂家 | 连接器 | `connector-pins` |

## 每个模板包含

- `*-workflow.json`：可直接编译运行的工作流。
- `images/ok.png`、`images/ng.png`：正常与异常样本图。
- `recipe.json`：默认参数、样本预期、参数调整向导、常见故障、视频元数据。
- `plc-example.json`：PLC 寄存器映射、握手步骤与代码示意。
- `acceptance-report.json`：验收报告示例（示例数据，非实测）。
- `troubleshooting.md`、`teaching-video.md`、`README.md`。

## 重新生成

```bash
python scripts/application-templates/generate.py
```

在仓库根目录执行。生成器会重建 `samples/application-templates`，并校验每张图片、工作流与文档字段。
