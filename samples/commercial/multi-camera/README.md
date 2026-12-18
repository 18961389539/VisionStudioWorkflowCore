# 多相机联合检测

顶视看宽度，侧视看高度，两路都在窗口内才放行。离线图像代替两台相机，连接顺序与现场同步采集后的处理一致。

- 行业：多工位 / 多相机
- 像素当量：0.05 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：multi-camera-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  top[顶视读图] --> topTh[顶视阈值]
  topTh --> topBlobs[顶视斑点]
  topBlobs --> width[宽度窗口]
  width --> side[侧视读图]
  side --> sideTh[侧视阈值]
  sideTh --> sideBlobs[侧视斑点]
  sideBlobs --> height[高度窗口]
  width --> judge[与]
  height --> judge
  judge --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `load-top` | `path` | 顶视离线图，代替顶视相机。现场改成 camera.syncCapture 加 frameset.image。 |
| `load-side` | `path` | 侧视离线图。两路像素当量不要混用。 |
| `threshold-top` | `threshold` | 80。顶视零件约 220，背景约 30。 |
| `threshold-side` | `threshold` | 80。侧视与顶视分开设，侧光往往更暗。 |
| `range-width` | `min/max` | 310–330。顶视名义宽度 320 px。 |
| `range-height` | `min/max` | 270–290。侧视名义高度 280 px。 |
| `judge` | `op` | and。任一路 NG，整件 NG。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load-top → `images/top-ok.png`；load-side → `images/side-ok.png` | OK | 顶视宽 320，侧视高 280。断言：blobs-top.width=320，blobs-side.height=280，result.disposition=OK |
| ng-top-wide | load-top → `images/top-wide.png`；load-side → `images/side-ok.png` | NG | 顶视宽 400，侧视仍合格。断言：blobs-top.width=400，blobs-side.height=280，result.disposition=NG |
| ng-side-short | load-top → `images/top-ok.png`；load-side → `images/side-short.png` | NG | 侧视高 180，顶视仍合格。断言：blobs-top.width=320，blobs-side.height=180，result.disposition=NG |

## 运行耗时

合格件稳态参考 **9 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 现场把两个 image.load 换成 camera.syncCapture 和 frameset.image，相机号与组号要和同步组配置一致。处理节点和窗口可以不动。
- 顶视和侧视各自标定。这个示例顶视名义宽 320 px、侧视名义高 280 px，不能共用一个毫米当量去解释两个数。
- 任一路 NG 整件 NG。不要因为顶视合格就把侧视短料放行。
- 同步触发的时间差要进同步组的容差。离线示例没有触发等待，测得的耗时不含曝光和传输。
- 两路照明独立。侧视往往更暗，阈值不要复制顶视后就不再看前景比例。
