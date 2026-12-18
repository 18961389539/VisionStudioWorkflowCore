# 吸尘器零部件检测

叶轮按轮毂加 6 片叶片计数。少叶片和视场里的碎屑都会让数量离开 7，轮毂宽度用来确认没有粘连。

- 行业：小家电
- 像素当量：0.04 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：vacuum-part-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读图] --> threshold[阈值]
  threshold --> blobs[叶片斑点]
  blobs --> count[数量为 7]
  blobs --> width[轮毂宽度]
  count --> judge[与]
  width --> judge
  judge --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `threshold` | `threshold` | 80。叶片和轮毂约 230，背景约 24。 |
| `blobs` | `minArea` | 200。滤掉灰尘，保留最小叶片（40×40）。 |
| `range-count` | `min/max` | 7–7。轮毂加 6 片叶片。少片是 6，多一块碎屑是 8。 |
| `range-width` | `min/max` | 76–84。最大斑点是轮毂，宽度 80。叶片粘连到轮毂时宽度会突然变大。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 轮毂加 6 片叶片。断言：blobs.count=7，blobs.width=80，result.disposition=OK |
| ng-missing-blade | load → `images/ng-missing-blade.png` | NG | 少一片叶片，数量 6。断言：blobs.count=6，blobs.width=80，result.disposition=NG |
| ng-debris | load → `images/ng-debris.png` | NG | 视场里多一块碎屑，数量 8。断言：blobs.count=8，blobs.width=80，result.disposition=NG |

## 运行耗时

合格件稳态参考 **8 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 叶片必须在二值图里和轮毂断开。背光不足时叶片根部会连上轮毂，数量变少、最大宽度变大，两个窗口会一起 NG。
- 滤网孔检测是相反极性：孔是暗斑，不要把这套亮叶片参数直接套到滤网。
- 碎屑只要大于 minArea 就会让数量变成 8。现场灰尘多时提高 minArea，但不要高过最小叶片。
- 这个示例不看叶片角度。缺的是固定位置的一片时，改用模板位置或分区 ROI，而不是只看总数。
- 塑料件反光会把一片叶子切成两块。优先改照明，再考虑 3×3 闭运算，闭完要重新数合格件的数量。
