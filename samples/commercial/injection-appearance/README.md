# 注塑件外观检测

先确认视场里只有一个零件轮廓，再用面积抓内部缩痕。飞边是轮廓外的第二块亮斑。

- 行业：注塑
- 像素当量：0.05 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：injection-appearance-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[斑点]
  blobs --> count[数量窗口]
  blobs --> area[面积窗口]
  count --> judge[与]
  area --> judge
  judge --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `threshold` | `threshold` | 100。零件约 200，背景和缩痕约 28。 |
| `blobs` | `minArea` | 200。飞边约 40×70，低于此值的反光点不计数。 |
| `range-count` | `min/max` | 1–1。多一块亮斑就是飞边或异物。 |
| `range-area` | `min/max` | 140700–140900。完整外形 440×320=140800。内部缩痕少 1200，落到窗口外。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 单个完整轮廓，面积 140800。断言：blobs.count=1，blobs.area=140800，blobs.width=440 |
| ng-sink | load → `images/ng-sink.png` | NG | 内部缩痕 40×30，外接矩形不变，面积少 1200。断言：blobs.count=1，blobs.area=139600，result.disposition=NG |
| ng-flash | load → `images/ng-flash.png` | NG | 轮廓外多一块飞边，数量为 2。断言：blobs.count=2，blobs.width=440，result.disposition=NG |

## 运行耗时

合格件稳态参考 **4 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 高光塑料用穹顶光或偏振，避免把反光当成飞边。阈值 100 是按哑光件给的，换料后先看前景比例再动窗口。
- 缩痕若与背景不同色，面积窗口会失效，改成第二路暗缺陷阈值，做法与五金件配方相同。
- 零件必须完整落在视场内。被裁切的轮廓面积会掉出窗口，看起来像缩痕。
- 飞边贴在轮廓上时两块斑点会粘成一块，数量仍是 1。间隙要留在二值图里，必要时把开运算核从无改为 3，但要同步放宽面积窗口。
- 彩色件先走 image.channel 取饱和度或明度，不要直接对 BGR 原图阈值。
