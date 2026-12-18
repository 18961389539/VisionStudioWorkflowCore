# 商业化示例配方

这里是完整工序，不是单节点演示。每个目录都可以单独导入：配方 JSON、合成图像、参数、节点连接、预期结果、耗时预算、错误样本和现场注意事项。

图像用固定几何生成，和配方里的窗口对齐。它们不是产线照片。导入后把 `image.load` 的路径换成现场金样，并把目录加入 `VisionStudio:ReplayInputRoots`。

| 配方 | 行业 | 目录 |
| --- | --- | --- |
| [电子元件尺寸检测](electronic-dimension/README.md) | SMT / 电子组装 | `electronic-dimension` |
| [注塑件外观检测](injection-appearance/README.md) | 注塑 | `injection-appearance` |
| [五金件缺陷检测](hardware-defect/README.md) | 冲压 / 机加 | `hardware-defect` |
| [螺纹检测](thread-inspection/README.md) | 紧固件 | `thread-inspection` |
| [胶路检测](glue-bead/README.md) | 点胶 | `glue-bead` |
| [吸尘器零部件检测](vacuum-part/README.md) | 小家电 | `vacuum-part` |
| [电池壳体检测](battery-housing/README.md) | 电池 | `battery-housing` |
| [连接器检测](connector-pins/README.md) | 连接器 | `connector-pins` |
| [OCR 和条码追溯](traceability/README.md) | 追溯 | `traceability` |
| [多相机联合检测](multi-camera/README.md) | 多工位 / 多相机 | `multi-camera` |

重新生成：

```powershell
powershell -NoProfile -File scripts/commercial-recipes/generate.ps1
```

在仓库根目录执行。生成器会先清空 `samples/commercial`。
