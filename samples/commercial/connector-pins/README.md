# 连接器检测

数针，并用最小高度把弯针、短针滤掉。缺针和短针的放行结果都是数量不为 8。

- 行业：连接器
- 像素当量：0.02 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：connector-pins-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[针脚斑点]
  blobs --> count[针数 8]
  blobs --> height[针高窗口]
  count --> judge[与]
  height --> judge
  judge --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `threshold` | `threshold` | 80。针约 240，塑壳背景约 26。 |
| `blobs` | `minArea` | 50。短针面积仍可能超过此值，不能单靠面积剔除。 |
| `blobs` | `minHeight` | 40。正常针高 48。弯针/短针高 16，会被滤掉，数量少 1。 |
| `range-count` | `min/max` | 8–8。缺针和短针都是数量不足，用叠加层区分是哪一根。 |
| `range-height` | `min/max` | 44–52。最大针的高度。全部偏短时即使数量被滤成 0 也会在这里失败。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 8 根高度 48 的针。断言：blobs.count=8，blobs.height=48，result.disposition=OK |
| ng-missing-pin | load → `images/ng-missing-pin.png` | NG | 缺第 5 根针，数量 7。断言：blobs.count=7，blobs.height=48，result.disposition=NG |
| ng-bent-pin | load → `images/ng-bent-pin.png` | NG | 第 4 根针高只有 16，被 minHeight 滤掉。断言：blobs.count=7，blobs.height=48，result.disposition=NG |

## 运行耗时

合格件稳态参考 **7 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 针和塑壳的对比要稳定。塑壳被打亮时针会和壳体粘成一块，数量变成 1。
- minHeight 40 会把 16 px 的短针滤掉。缺针和短针因此都是 count=7，操作员要看叠加层才知道是缺还是短。
- 针距没有测量。数量稳定后，按从左到右的中心点检查节距，弯针往往节距变而高度还在。
- 金属针的反光可能把一根针切成两截。先把光改成偏振，不要靠提高 minArea 把半截针藏起来。
- 不同孔位数是不同配方或不同窗口，不要在 8 针窗口里“兼容”6 针。
