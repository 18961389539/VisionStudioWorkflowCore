# 电池壳体检测

壳体同时卡宽度、高度和面积。内部凹坑不一定改变外接矩形，所以面积窗口单独存在。

- 行业：电池
- 像素当量：0.05 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：battery-housing-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[壳体斑点]
  blobs --> width[宽度]
  blobs --> height[高度]
  blobs --> area[面积]
  width --> judge[与]
  height --> judge
  area --> judge
  judge --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `threshold` | `threshold` | 80。壳体约 210，背景约 22。 |
| `blobs` | `minArea` | 1000。只保留壳体本身。 |
| `range-width` | `min/max` | 390–410。名义宽度 400 px。 |
| `range-height` | `min/max` | 230–250。名义高度 240 px。 |
| `range-area` | `min/max` | 95500–96500。完整面积 96000。内部凹坑少 2000，外接矩形可以不变。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 400×240 的完整壳体，面积 96000。断言：blobs.width=400，blobs.height=240，blobs.area=96000 |
| ng-dent | load → `images/ng-dent.png` | NG | 内部凹坑 50×40，外宽仍是 400，面积 94000。断言：blobs.width=400，blobs.area=94000，result.disposition=NG |
| ng-warped | load → `images/ng-warped.png` | NG | 壳体宽 470 px，超出宽度窗口。断言：blobs.width=470，blobs.height=240，result.disposition=NG |

## 运行耗时

合格件稳态参考 **4 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 铝合金壳体高光会在边缘缺一块，面积和宽度一起漂。用偏振或穹顶光，让边缘是连续的。
- 凹坑若开在外轮廓上，外接矩形也会变，宽度窗口和面积窗口可能同时 NG。这是预期行为。
- 壳体贴着图像边时，宽度是被裁过的，不能拿去和图纸比。视场四边留出背景。
- 像素当量 0.05 mm/px 只对这组合成图有效。换相机或工作距离后用标准块重标，再换算三个窗口。
- 要检出壳口密封面的细划痕时，这条外形配方不够，另加五金件那种暗缺陷支路，不要把面积窗口收得比照明噪声还紧。
