# 一、通用区域数据结构（`region-data-v1`）

本文档定义所有“区域”类数据的统一对象模型、字段语义与跨节点约定，适用于阈值区域、连通域、
轮廓栅格化、形态学、区域筛选、区域属性等全部产生或消费 Region 的节点。

约定版本：`schemaVersion = 1`；图像像素坐标口径：`image-pixel-center-v1`
（与 `VisionStudio.Abstractions` 中 `VisionRegion.ImagePixelCenterContract` 一致）。

---

## 1. 对象模型

一个**区域对象**由两部分组成：

1. **元数据信封**：下文 17 个字段，所有区域对象同构，始终全部输出（不适用时为 `null`）。
2. **几何负载**：按 `regionId` 关联的像素集合（runs / mask）或物理几何（多边形含孔洞）。
   负载格式由产生节点在结果信封中声明，不混入这 17 个字段。

派生数字（`pixelArea`、`physicalArea`、`boundingBox`、`centroid`）必须由同一份负载经同一套
规范化公式计算后填入，不允许手工填写或由不同来源拼装；回读校验不一致即判 `isValid = false`。

区域对象分为两层：

| 角色 | `parentId` | `componentIndex` | 说明 |
|---|---|---|---|
| 属主区域（owner） | `null` | `null` | 代表一个源对象或整块区域，承载身份、汇总度量与分组 |
| 分量区域（component） | 属主 `regionId` | `0..n-1` | 代表属主内一个连通分量，承载自身像素与度量 |

- 不拆分连通分量时：一条记录同时充当属主，`parentId = null`、`componentIndex = null`。
- 拆分连通分量时：必须保留属主记录；属主 = 各分量像素的并集，分量之间互斥且按
  `(最小行, 最小列)` 升序编号（该排序键对互斥分量唯一，保证可复现）。

---

## 2. 字段定义（17 项，JSON 使用 camelCase）

| 字段 | 类型 | 空值规则 | 语义与计算规则 |
|---|---|---|---|
| `regionId` | string | 禁止空 | 区域对象标识，同一结果内唯一；同输入同参数可复现，不得用内存地址、句柄或随机数。跨结果引用需带生产者作用域（结果信封/节点 ID）。不作为跨帧跟踪 ID。 |
| `sourceId` | string | 禁止空，未知写 `"unknown"` | 直接上游对象标识（源图像 ID、上游 `regionId`、检测对象序号等），回答“从哪来”；不表达分组，完整溯源链放 `diagnosticsJson`。 |
| `componentIndex` | int? | 属主为 `null` | 同一 `parentId` 下的 0 基序号，连续、无重复；分量必填，且与规范排序一致。 |
| `parentId` | string? | 属主为 `null` | 所属属主区域的 `regionId`。只允许结果内引用；层级固定为“属主→分量”一层，禁止成环。 |
| `pixelArea` | long? | 空区域为 `0`；无效或纯物理几何对象为 `null` | 像素集合的**像素个数**（整数计数，不是几何面积）。= Σ(`endColumn − startColumn + 1`)；孔洞像素不属于集合，不计入。 |
| `physicalArea` | double? | 未标定、`unit = "px"` 或无效时为 `null`；已标定的空区域为 `0` | 标定后的物理面积，单位 = `unit²`。仅当 `unit` 为物理长度单位时可非空；=∑像素 \|det J\|，均匀比例标定时 = `pixelArea × sx × sy`。缺少标定或映射不可计算时置 `null` 并在 `diagnosticsJson` 记原因，不得写 `0` 或猜测。 |
| `boundingBox` | `{x, y, width, height}`? | 空、无效为 `null` | 轴对齐包围盒，单位与 `coordinateFrame`/`unit` 一致。像素帧：`x` = 最小列、`y` = 最小行（像素中心坐标），`width = maxCol − minCol + 1`、`height = maxRow − minRow + 1`；几何外沿为 `[x−0.5, x+width−0.5] × [y−0.5, y+height−0.5]`。 |
| `centroid` | `{x, y}`? | 空、无效为 `null` | 前景像素中心的算术平均（按像素等权，不按灰度加权，不是包围盒中心）：`(Σcol/N, Σrow/N)`。物理帧为映射后区域面积的一阶矩/面积。允许落在区域外或孔洞内。 |
| `coordinateFrame` | string | 禁止空 | 坐标系标识。图像像素帧固定 `"image"`（多源并存时可用 `"image:<sourceId>"`），遵循 `image-pixel-center-v1`：原点为左上像素中心、+X 向右、+Y 向下、像素中心为整数坐标。物理/世界帧使用标定契约中的帧名。`boundingBox`、`centroid` 均在此帧。 |
| `unit` | string | 禁止空 | `boundingBox` / `centroid` 的长度单位，也是 `physicalArea` 的面积单位来源（`unit²`）。像素帧为 `"px"`；物理帧为 `"mm" \| "cm" \| "m" \| "um" \| "in"`，必须与 `coordinateFrame` 的帧契约一致。`pixelArea` 永远是像素个数，不参与单位换算。 |
| `connectivity` | `4 \| 8`（整数） | 禁止空 | 生成分量时的前景邻接口径，默认 `8`。`4` = 仅共享边；`8` = 共享边或角。生成后固定不变；同一属主的所有分量共享该值。 |
| `isEmpty` | bool | 必填 | 仅在 `isValid = true` 且计算确认零前景像素时为 `true`，表示“可靠地没有区域”，不是失败。与 `isTruncated` 互斥。 |
| `isValid` | bool | 必填 | 记录通过契约校验、负载可信时为 `true`；`false` 表示失败或不可信，**不得当作空区域消费**。为 `false` 时 `pixelArea`、`physicalArea`、`boundingBox`、`centroid`、`quality` 必须为 `null`，且 `diagnosticsJson` 必含 `errorCode`。 |
| `isTruncated` | bool | 必填 | 因显式预算（`maxComponents` / `maxRuns` / `maxPixels` 等）只保留部分区域时为 `true`；保留部分仍合法（`isValid = true`），但所有度量只描述保留部分，不得当作完整结果。为 `true` 时 `isEmpty` 必须为 `false`。 |
| `sourceImageSize` | `{width, height}`? | 无栅格来源的物理对象可为 `null` | 生成区域时源图像/画布的像素尺寸（正整数）。像素帧对象必填；所有像素坐标必须落在 `[0, width) × [0, height)`。它把区域坐标锚定到原图像素栅格。 |
| `quality` | double?，范围 `[0, 1]` | 无效为 `null` | 区域提取/分割质量的归一化值：`1` = 理想，`0` = 不可用。确定性无损操作默认 `1.0`；不是缺陷概率，也不是 OK/NG 判定。分项依据写入 `diagnosticsJson`。禁止 `NaN` / `Infinity`。 |
| `diagnosticsJson` | string（JSON 对象文本） | 必填，默认 `"{}"` | 诊断信息：`errorCode` / `message`、`warnings`、预算与截断明细、标定来源、变换来源、上游溯源等。不得包含原生句柄、凭据或大块像素数据。 |

> 版本号 `schemaVersion`、结果计数等放在**结果信封**上，不在每条区域对象里重复。
> 图像像素口径固定为 `image-pixel-center-v1`，属于 `coordinateFrame = "image"` 的固有约定。

---

## 3. 八项统一语义约定

### 3.1 4 连通与 8 连通

- **4 连通**：两个前景像素共享一条边（上下左右，曼哈顿距离 1）才算同一分量。
- **8 连通**：共享边或角（切比雪夫距离 1）都算同一分量。
- 判别字段是每个对象上的 `connectivity`（`4` 或 `8`，默认 `8`）。分量的划分在对象生成时
  一次完成并固定；同一属主的所有分量必须使用同一连通口径。
- 示例：像素 `(0,0)` 与 `(1,1)` 斜向相邻：`connectivity = 4` 时为 2 个分量；
  `connectivity = 8` 时为 1 个分量，`pixelArea = 2`。
- `connectivity` 只约束**前景像素**；孔洞/背景的连通口径不由此字段声明。需要背景连通信息时，
  由单独的记录或轮廓层级负载表达，不得暗示“前景 8 连通即背景 4 连通”。
- 更换连通口径必须重新标记连通分量，生成新的 `regionId`，并在 `diagnosticsJson` 记录
  `relabeledFrom` 与新旧 `connectivity`；不得原地改写已有分量划分。

### 3.2 像素中心与像素边界

- 统一采用 `image-pixel-center-v1`：像素 `(col, row)` 占据方格
  `[col−0.5, col+0.5] × [row−0.5, row+0.5]`，其**中心坐标为整数 `(col, row)`**；
  原点在左上像素中心，+X 向右，+Y 向下。
- 所有点、`centroid`、像素帧 `boundingBox` 的坐标均按**像素中心坐标**存储。
- `boundingBox` 采用“左上覆盖像素中心 + 覆盖列/行数”编码：例如 `(3,4)` 处单个像素的包围盒为
  `{x:3, y:4, width:1, height:1}`，其几何外沿是 `[2.5,3.5] × [3.5,4.5]`。需要与边界坐标
  或几何库对接时统一做 ±0.5 偏移，不得在数据里混用两种锚点。
- 像素个数不是多边形面积：以像素中心点为顶点的轮廓多边形做鞋带公式时，单像素面积极小甚至为 0。
  物理面积只能由 `pixelArea × 像素物理面积`（或像素单元雅可比行列式求和）得到。

### 3.3 是否允许重叠

- **同一对象内**：各分量由连通标记产生，互斥、无重复像素。
- **不同对象之间**：允许重叠，包括完全重合、嵌套、部分相交。列表中的先后顺序、同一来源列表
  都不隐含互斥；不得默认对多个对象的面积求和（会重复计数）。
- 只有产生方明确声明为划分（如标签图，`diagnosticsJson.partition = "disjoint"`）时，才可
  把结果视为像素级不重叠的划分；该声明是提示性质，消费方需要互斥语义时必须自行校验或去重。
- 属主与分量之间是包含关系：分量 ⊆ 属主；不同属主之间仍可重叠。

### 3.4 是否包含孔洞

- 区域是任意像素集合，**允许带孔洞（多连通）**。
- 默认**保留孔洞、不填充**：孔洞像素属于背景，不在像素集合内，不计入 `pixelArea` 与 `centroid`，
  但 `boundingBox` 仍跨越孔洞。环状区域是 1 个连通分量，其 `pixelArea` 只数环上的像素。
- `centroid` 可能落在孔洞内或区域外，这是合法结果，不表示数据错误。
- 孔洞边界不进入分量列表：以轮廓负载表达时，内孔轮廓有独立的轮廓标识，其 `parentId`
  指向包含它的外轮廓（沿用轮廓层级契约），不作为区域分量、也不作为属主子记录，从而保持
  “属主 = 各分量并集”的不变量。确需把孔洞作为正区域输出时，单独成记录并在
  `diagnosticsJson` 标注 `role = "hole"`，不得混入属主的 `component` 列表。
- 填孔（fill holes）是显式操作：生成新记录/新 `regionId`，`diagnosticsJson` 记录
  `filledFrom` 与 `holesFilled` 数量；填充后的 `pixelArea`、`centroid` 按填充后的集合重算。

### 3.5 是否保留对象分组

- **保留**，且分组只由身份字段显式表达：属主 `regionId` ← 分量 `parentId`，分量顺序由
  `componentIndex` 表达。不得从数组顺序、`sourceId` 或坐标邻近性推断分组。
- 属主度量由分量汇总并与负载一致：`pixelArea` = Σ 分量 `pixelArea`；
  `boundingBox` = 各分量包围盒并集；`centroid` = Σ(`分量 pixelArea` × `分量 centroid`) / Σ`分量 pixelArea`；
  `physicalArea` = Σ 分量 `physicalArea`（同一标定）。
- 任一子分量 `isValid = false` 则属主 `isValid = false`；任一子分量 `isTruncated = true` 则属主
  `isTruncated = true`。
- 截断按规范顺序整分量保留，不把单个分量切成两半；截断时在 `diagnosticsJson` 写出预算类型、
  上限与已保留/省略数量。
- 只需要单个对象时直接输出单条属主记录（`parentId = null`），不构造只有 1 个分量的层级。

### 3.6 坐标是否绑定原图

- **是**。像素帧区域绑定到唯一源图像的像素栅格，由 `coordinateFrame = "image"` 与
  `sourceImageSize` 共同锚定；`(col, row)` 只在生成它的那张原图（及其原始尺寸）上有效，
  不能默认为对缩放、裁剪、旋转、畸变校正后的图像仍然成立。
- 任何图像几何操作（裁剪、缩放、旋转、仿射/透视变换、重栅格化）都必须生成**新记录**：
  使用目标画布的 `sourceImageSize` 与映射后的坐标，并在 `diagnosticsJson` 记录
  `derivedFrom`、操作名与变换矩阵/帧信息。不得只改图像而沿用旧坐标。
- ROI/域裁剪是取交集：被裁掉的像素不属于新记录，`diagnosticsJson` 记录裁剪量；这属于预期裁剪，
  不算 `isTruncated`（`isTruncated` 只表示预算截断）。
- 像素帧到物理/世界帧的换算：坐标经标定映射后更新 `coordinateFrame` 与 `unit`，形成物理帧记录；
  需要栅格时在声明的画布上重新栅格化。**一条记录内不得混用坐标空间**：`boundingBox` 在 px 时
  `physicalArea` 必须为 `null`，不能出现“像素包围盒 + mm² 物理面积”的混合对象。
- 源图像身份建议记入 `diagnosticsJson.sourceImageId`；`sourceId` 表达的是直接上游对象（可以是
  图像、检测对象或上游区域）。

### 3.7 面积是像素数量还是几何面积

- 两者**分字段、分口径**，不互相替代：
  - `pixelArea`：像素**数量**（整数），由负载直接计数，孔洞不计，截断时只计保留像素；
  - `physicalArea`：标定后的**几何面积**（double，单位 `unit²`），只在有可靠标定映射时可填。
- `unit = "px"` 时 `physicalArea` 必须为 `null`；未标定、标定失败或非均匀映射无法积分时同样为
  `null` 并记录原因，不得拿包围盒面积、轮廓鞋带面积或猜测比例代替。
- 有效空区域：`pixelArea = 0`；若为已标定的物理帧记录则 `physicalArea = 0`，否则 `null`。
- 数值精度：全精度存储，不提前四舍五入；序列化可无损回读，仅展示层做舍入。

### 3.8 空区域与无效区域的区别

四态互斥，判定优先级：先看 `isValid`，再看 `isTruncated`，最后看 `isEmpty`。

| 状态 | `isValid` | `isEmpty` | `isTruncated` | 度量字段 | 下游处理 |
|---|---|---|---|---|---|
| 有效空区域 | `true` | `true` | `false` | `pixelArea = 0`；`physicalArea = 0`（已标定物理帧）或 `null`；`boundingBox` / `centroid` = `null` | 正常业务分支：“确实没有区域”，可返回 0 个对象；不得报错，也不得与失败混淆 |
| 有效完整非空 | `true` | `false` | `false` | 按完整负载计算 | 正常消费 |
| 有效但截断 | `true` | `false` | `true` | 仅描述保留部分 | 必须显式暴露截断；不得声称完整数量/面积/覆盖 |
| 无效 | `false` | `false` | `false` | `pixelArea` / `physicalArea` / `boundingBox` / `centroid` / `quality` 全为 `null` | 失败或隔离：按 `diagnosticsJson.errorCode` 处理，**不得当作空区域或 0 面积** |

约束：

- `isEmpty = true` ⇒ `isValid = true` 且 `isTruncated = false`；
- `isTruncated = true` ⇒ `isValid = true` 且 `isEmpty = false`；
- `isValid = false` ⇒ `isEmpty = false` 且 `isTruncated = false`。
- “结果里有 0 个区域对象”与“有一个 `isEmpty = true` 的区域对象”是不同层次的事实，均合法；
  结果信封应分别统计 `totalCount / validCount / invalidCount / truncatedCount`，不得把无效记录
  吞掉后只报 `count = 0`。

---

## 4. 规范化校验清单（写入时自检）

1. 所有像素 run 满足 `0 ≤ row < sourceImageSize.height`、`0 ≤ startColumn ≤ endColumn < width`，
   否则 `isValid = false`（`errorCode = "outOfBounds"`）。
2. `pixelArea` 与负载逐 run 计数一致；属主 `pixelArea` 等于各分量之和。
3. `boundingBox`、`centroid` 能由负载按 §3.2 公式重算并一致（整数精确，浮点相对误差 ≤ 1e-9）。
4. `unit = "px"` 时 `physicalArea` 为 `null`；`physicalArea` 非负有限；`quality ∈ [0,1]`。
5. `parentId` 指向同一结果内存在的属主，且 `sourceImageSize`、`coordinateFrame`、`unit`、
   `connectivity` 与属主一致；`componentIndex` 连续且符合规范排序；不同属主的记录之间无环。
6. `isEmpty = true` ⇒ 无分量、`pixelArea = 0`、`boundingBox/centroid = null`。
7. `isValid = false` ⇒ 度量与 `quality` 全为 `null`，`diagnosticsJson` 可解析为 JSON 对象且含 `errorCode`。
8. `regionId` 在结果内唯一；`diagnosticsJson` 可解析为 JSON 对象、不含原生句柄或凭据。

---

## 5. `diagnosticsJson` 约定键（按需出现，均为可选）

| 键 | 说明 |
|---|---|
| `errorCode` / `message` | 无效记录的稳定错误码与说明（`isValid = false` 时必填） |
| `warnings` | 字符串数组 |
| `budget` | 截断预算：`{kind, limit, omitted}`；`kind` 如 `components` / `runs` / `pixels` |
| `emptyReason` | 空区域原因，如 `noForeground` |
| `sourceImageId` | 源图像身份 |
| `derivedFrom` | 上游 `regionId`（变换、裁剪、填充、重标号等） |
| `transform` | 几何变换来源：帧名、矩阵或变换引用 |
| `calibration` | 标定来源标识（`physicalArea` 的依据） |
| `physicalAreaUnavailable` | `physicalArea` 为 `null` 的原因 |
| `holesFilled` / `filledFrom` | 填孔操作的数量与来源 |
| `relabeledFrom` / `connectivityFrom` | 连通口径重标号来源 |
| `role` | 特殊角色标记，如 `hole` |
| `partition` | 产生方声明，如 `disjoint`（仅提示，不构成强制保证） |

---

## 6. JSON 示例

有效非空（属主、单对象，L 形 6 像素，`unit = "px"`）：

```json
{
  "regionId": "region-12",
  "sourceId": "image-3",
  "componentIndex": null,
  "parentId": null,
  "pixelArea": 6,
  "physicalArea": null,
  "boundingBox": { "x": 10, "y": 20, "width": 3, "height": 3 },
  "centroid": { "x": 10.666666666666666, "y": 20.666666666666668 },
  "coordinateFrame": "image",
  "unit": "px",
  "connectivity": 4,
  "isEmpty": false,
  "isValid": true,
  "isTruncated": false,
  "sourceImageSize": { "width": 2592, "height": 1944 },
  "quality": 1.0,
  "diagnosticsJson": "{}"
}
```

有效空区域：

```json
{
  "regionId": "region-13",
  "sourceId": "image-3",
  "componentIndex": null,
  "parentId": null,
  "pixelArea": 0,
  "physicalArea": null,
  "boundingBox": null,
  "centroid": null,
  "coordinateFrame": "image",
  "unit": "px",
  "connectivity": 8,
  "isEmpty": true,
  "isValid": true,
  "isTruncated": false,
  "sourceImageSize": { "width": 2592, "height": 1944 },
  "quality": 1.0,
  "diagnosticsJson": "{\"emptyReason\":\"noForeground\"}"
}
```

无效记录（关键字段形态）：

```json
{
  "pixelArea": null,
  "physicalArea": null,
  "boundingBox": null,
  "centroid": null,
  "isEmpty": false,
  "isValid": false,
  "isTruncated": false,
  "quality": null,
  "diagnosticsJson": "{\"errorCode\":\"pixelBudgetExceeded\",\"message\":\"region canvas exceeds maxPixels\"}"
}
```

---

## 7. 与现有代码的对应关系

现有 `backend/src/VisionStudio.Abstractions/VisionRegion.cs` 中的 `VisionRegion` 已经具备：

- `Width` / `Height` → `sourceImageSize`；
- `Components`（`VisionRegionComponent` 的 inclusive runs）→ 像素几何负载与分量来源；
- `ImagePixelCenterContract = "image-pixel-center-v1"` → §3.2 的像素中心口径；
- `SourceRegionId` → `sourceId` 的前身（溯源）；
- `SchemaVersion` → 结果信封的契约版本；
- `MaxComponents = 10000`、`MaxRuns = 1000000` → `isTruncated` 判定的预算来源。

尚缺、需要在落地时补齐的字段与行为：

- `regionId`（目前仅是数组隐含下标）、`componentIndex` / `parentId` 显式分组；
- `connectivity`、`boundingBox`、`centroid`、`pixelArea`、`physicalArea`、`unit`、`coordinateFrame`、
  `isEmpty`、`isValid`、`isTruncated`、`quality`、`diagnosticsJson`；
- 现状构造器会静默丢弃空分量、预算超限直接抛异常，而非产出 `isEmpty` / `isTruncated` / `isValid`
  标记的记录——落地时需明确：编程性误用仍抛异常，运行期可预期的空结果/预算截断/校验失败应产出
  带状态的记录（或由上层统一信封承接），不得静默吞掉。
