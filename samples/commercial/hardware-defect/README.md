# 五金件缺陷检测

明场下金属板面应是一整块亮区域，暗划痕和凹坑走反相阈值。两路都通过才放行。

- 行业：冲压 / 机加
- 像素当量：0.03 mm/px（示例标定，现场以量块或标准件复校）
- 配方文件：hardware-defect-workflow.json
- 图像是可复现的合成件，几何和缺陷与下面的预期结果一一对应。导入后把路径换成产线金样，并确认图像目录已加入 `VisionStudio:ReplayInputRoots`。

## 节点连接

```mermaid
flowchart LR
  load[读图] --> plate[板面阈值]
  plate --> plateBlobs[板面斑点]
  plateBlobs --> plateOk[板面数量]
  load --> defect[暗缺陷阈值]
  defect --> defectBlobs[缺陷斑点]
  defectBlobs --> noDefect[缺陷数量为 0]
  plateOk --> judge[与]
  noDefect --> judge
  judge --> result[OK/NG]
```

## 参数

| 节点 | 参数 | 说明 |
| --- | --- | --- |
| `plate-threshold` | `threshold` | 90，不反相。金属约 180，成为一块连通域。 |
| `range-plate` | `min/max` | 1–1。视场里必须有板面。全黑或过曝会变成 0 或碎裂。 |
| `defect-threshold` | `threshold` | 90，反相。只有低于 90 的暗划痕、凹坑成为前景。 |
| `defect-blobs` | `minArea` | 20。4 px 宽的划痕仍能留下，单像素噪声去掉。 |
| `range-defect` | `min/max` | 0–0。有任意一块暗缺陷即 NG。 |

## 图像、预期结果与错误示例

| 样本 | 图像 | 判定 | 说明 |
| --- | --- | --- | --- |
| ok | load → `images/ok.png` | OK | 均匀板面，暗缺陷数量 0。断言：plate-blobs.count=1，defect-blobs.count=0，result.disposition=OK |
| ng-scratch | load → `images/ng-scratch.png` | NG | 一条 360×4 的暗划痕。断言：plate-blobs.count=1，defect-blobs.count=1，result.disposition=NG |
| ng-pit | load → `images/ng-pit.png` | NG | 一个 36×36 的暗凹坑。断言：defect-blobs.count=1，defect-blobs.area=1296，result.disposition=NG |

## 运行耗时

合格件稳态参考 **8 ms**。自动化测试预算 **5000 ms**。参考值是开发机上合格件的第二次运行（避开冷启动）。测试只要求单次低于预算。产线节拍还要加上曝光、传输和触发等待，工控机请用同一配方复测后再写入节拍。

## 现场部署

- 这个示例是明场：缺陷比板面暗。拉丝、油污和刀纹会在反相阈值里变成假缺陷，现场先加 image.filter bilateral，再把缺陷 minArea 提到真实缺陷的下限。
- 低角度暗场把划痕打成亮线时，关掉反相，改测亮缺陷。不要两套极性共用一个阈值。
- 划痕如果横贯整张图，板面会被切成两块，板面数量窗口也会 NG。那是裁切到了视场边缘，不是算法把一条划痕数成两块。
- 凹坑和划痕在这条配方里都是 NG，不区分类型。要分类时把缺陷斑点送进 flow.forEach，再量圆度。
- 板面必须铺满标定过的区域。空工位是板面数量 0，应判 NG 或单独走空料分支，不要让它变成合格。
