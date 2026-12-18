# 螺纹检测

背光轮廓里每个牙顶是一块独立亮斑。少牙和压溃牙顶都会让数量低于 12。

- 行业：紧固件
- 像素当量：0.015 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：thread-inspection-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读图] --> threshold[背光阈值]
  threshold --> blobs[牙顶斑点]
  blobs --> count[数量必须为 12]
  count --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `threshold` | `threshold` | 80。背光下牙顶约 235，背景约 25。 |
| `blobs` | `minArea` | 100。正常牙顶 18×28=504。压溃牙顶 4×6=24 会被滤掉，数量因此少 1。 |
| `range-count` | `min/max` | 12–12。少牙和烂牙都表现为牙顶数量不足。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 12 个完整牙顶。断言：blobs.count=12，blobs.height=28，result.disposition=OK |
| ng-missing-tooth | load → `images/ng-missing-tooth.png` | NG | 第 7 牙缺失，数量 11。断言：blobs.count=11，result.disposition=NG |
| ng-damaged-crest | load → `images/ng-damaged-crest.png` | NG | 第 7 牙只剩 4×6，被 minArea 滤掉，数量 11。断言：blobs.count=11，blobs.filteredOutCount=1，result.disposition=NG |

## 运行耗时

合格件稳态参考 **9 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 配方假设背光已把牙顶分成互不粘连的亮斑。正光或油膜会把相邻牙顶连成一块，数量立刻失真。
- 压溃牙顶靠 minArea 滤掉，所以烂牙和少牙的判定都是数量不足。要区分时看被滤掉的 filteredOutCount。
- 螺距没有在这条配方里测量。数量稳定后，用牙顶中心点做 measure 点距，窗口按螺距公差换算像素。
- 螺栓转过一个角度，可见牙侧会变。固定旋转工装，或者先做外形定位再数牙。
- 牙顶贴到图像上下边时高度会被裁切，可能被 minArea 误删。视场要包住完整牙型再留一圈背景。
