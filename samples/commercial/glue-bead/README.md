# 胶路检测

水平胶路用连通域数量判断是否断开，用外接高度判断胶宽。过细和过宽走同一个高度窗口。

- 行业：点胶
- 像素当量：0.02 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：glue-bead-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[胶路斑点]
  blobs --> count[必须一段]
  blobs --> height[胶宽窗口]
  count --> judge[与]
  height --> judge
  judge --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `threshold` | `threshold` | 80。胶路约 235，背景约 30。 |
| `blobs` | `minArea` | 80。断胶后每一段仍要能留下。 |
| `range-count` | `min/max` | 1–1。两段及以上就是断胶。 |
| `range-height` | `min/max` | 16–20 px。水平胶路的外接高度就是胶宽，名义 18 px。过细、过宽都出这个窗口。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 一段 520×18 的胶。断言：blobs.count=1，blobs.height=18，blobs.width=520 |
| ng-break | load → `images/ng-break.png` | NG | 中间断开，变成两段。断言：blobs.count=2，result.disposition=NG |
| ng-thin | load → `images/ng-thin.png` | NG | 胶宽只剩 6 px。断言：blobs.count=1，blobs.height=6，result.disposition=NG |

## 运行耗时

合格件稳态参考 **4 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 示例胶路是水平直线，外接高度等于胶宽。弯胶、折线胶不能用外接矩形当胶宽，应沿骨架或卡尺法向取样。
- 断胶的间隙必须在二值图里断开。照明把间隙补亮时，数量仍是 1，漏检。
- 胶宽窗口 16–20 对应名义 18 px、约 0.36 mm。换针头后重做像素当量，不要只改窗口。
- 透明胶在浅色件上对比会反转。先确认胶是亮是暗，再决定要不要反相。
- 节拍紧时不要加很大的闭运算去“补”断胶，那会把真断胶补成合格。
