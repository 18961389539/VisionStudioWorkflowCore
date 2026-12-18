# 电子元件尺寸检测

背光或同轴光下测量片式元件本体的宽高，并确认两侧焊盘都在。尺寸用最大斑点的外接矩形，数量用来抓缺焊盘。

- 行业：SMT / 电子组装
- 像素当量：0.02 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：electronic-dimension-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[斑点]
  blobs --> width[宽度窗口]
  blobs --> height[高度窗口]
  blobs --> count[数量窗口]
  width --> judge[与]
  height --> judge
  count --> judge
  judge --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `load` | `path` | 仓库根目录下的相对路径。从其他工作目录启动时改成绝对路径。 |
| `threshold` | `threshold` | 80。背景约 32，本体和焊盘高于 200，中间留出光照余量。 |
| `blobs` | `minArea` | 200。滤掉阈值噪声，保留焊盘（约 36×60）。 |
| `range-width` | `min/max` | 175–185 px。按 0.02 mm/px，本体名义 3.60 mm，公差 ±0.10 mm。 |
| `range-height` | `min/max` | 95–105 px。名义高度 2.00 mm。 |
| `range-count` | `min/max` | 3–3。本体加两侧焊盘。缺一颗焊盘数量变成 2。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 本体 180×100，左右焊盘都在。断言：blobs.count=3，blobs.width=180，blobs.height=100，blobs.area=18000 |
| ng-oversized | load → `images/ng-oversized.png` | NG | 本体宽 250 px，约 5.00 mm，超出 ±0.10 mm。断言：blobs.width=250，blobs.count=3，result.disposition=NG |
| ng-missing-pad | load → `images/ng-missing-pad.png` | NG | 右侧焊盘缺失，尺寸仍合格但数量为 2。断言：blobs.count=2，blobs.width=180，result.disposition=NG |

## 运行耗时

合格件稳态参考 **6 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 用远心或低畸变镜头，本体边缘不要被焊盘反光吞掉。焊盘和本体在二值图里必须断开，否则数量会从 3 变成 1，宽度也会把焊盘算进去。
- 公差紧于 1 像素时，把宽度窗口换成 measure.caliper，不要继续用外接矩形。
- 元件不能贴着视场边缘，贴边的斑点会被标成 touchesDomainBoundary，尺寸不可信。
- 换料号只改三个窗口和像素当量，不要改分割阈值，除非照明变了。
- 示例图没有丝印和基板纹理。基板反光多时在阈值前加 image.filter，method=median，核不要大于焊盘间隙。
