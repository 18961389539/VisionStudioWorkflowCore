# OCR字符识别 · 常见故障处理

按“先确认成像与阈值，再检查参数，最后检查联锁条件”的顺序排查；每次修改参数后保存为新的配方版本。

| 现象 | 可能原因 | 处理步骤 |
| --- | --- | --- |
| OCR 日志提示未就绪 | 未设置 VISIONSTUDIO_TESSDATA 或节点 dataPath 为空 | 安装 Tesseract 语言包并设置环境变量/节点 dataPath；模板默认走 flow.try 降级路径 |
| 字符识别错位 | 字符太小、倾斜或对比度不足 | 提高分辨率与对比度，调整 psm 与 whitelist，必要时改用 PP-OCR 插件 |
| 标签存在仍判 NG | 标签块被文字空洞切碎，blobs 数量不是 1 | 降低 threshold 或适当增大 minArea；确认文字没有与标签边缘连通 |

## 通用排查清单

- 打开阈值节点叠加层，确认前景完整且没有背景噪声。
- 核对 `image.load` 路径（相对仓库根或绝对路径）以及 `VisionStudio:ReplayInputRoots` 是否包含图片目录。
- 每次只改一个参数，并用正常/异常两张样本回归；禁止同时放宽多个窗口。
- 若 NG 未触发 PLC 剔除，检查 `ResultCode` 寄存器、心跳翻转和 PLC 侧联锁逻辑。
