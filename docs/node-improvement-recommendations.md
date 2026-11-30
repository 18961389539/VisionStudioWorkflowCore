# VisionStudio Workflow Core 节点改进建议

> 审查日期：2026-11-29  
> 审查对象：当前工作树中的 242 个内置节点，另含宿主特殊节点 `module.call` 与示例插件 `math.offset`。  
> 审查方式：静态阅读节点实现、目录契约、相关算法和测试；未执行构建或测试，也未修改业务代码。  
> 目录基准：[catalog.generated.json](../frontend/src/generated/catalog.generated.json)。当前工作树存在未提交修改，本报告反映的是磁盘当前状态，不保证与任一已发布版本完全一致。

## 如何使用本报告

- **P0**：可能造成错误放行、越权访问、设备误动作、数据损坏或审计失真，应优先处理。
- **P1**：影响可靠性、性能、可诊断性、确定性或边界正确性，建议纳入近期迭代。
- **P2**：体验、维护性、文档一致性和测试补强。
- 每条建议都给出实现或测试依据与验收方式。标为“公开实现审查范围内未发现明确缺陷”的条目，建议重点是补黄金数值测试或契约守卫，不代表节点已经完美。
- 本报告是改进 backlog，不是漏洞利用说明，也不替代现场安全评估、计量认证或真实模型/硬件验证。

## P1 收口状态（2026-11-30 核验）

本报告是 backlog，不带状态。已对 **267 条 P1** 逐条核验并落表：[07-p1-status-matrix.md](07-p1-status-matrix.md)。

**终态：267 条全部闭环（✅ 267）。** 其中 148 条在 `af2ad89..c128dc7` 的新增代码里直接找到字段/门限/诊断名；其余 119 条此前只有“节点有改动”的弱证据，本轮逐条读码确认，并对确实缺失的 6 处补了实现、对 15 条“补黄金测试”补了数值夹具：

| 补齐项 | 位置 |
|---|---|
| `image.clahe` 常量图被推到 255（平场饱和） | `PreprocessEnhancementAlgorithms.cs` 常量即恒等 |
| `image.whiteBalance` `roiMode=estimateOnly` 仍整幅应用增益 | 同上，estimateOnly 直接返回副本 |
| `feature.gaborBank` `energyMode=sum` 输出恒 0 伪方向图 | 改用逐像素能量最大方向 |
| `measure.blobs` 只声明 `holeCountAvailable=false` | 新增逐斑点 `holeCountsJson`/`eulerNumbersJson` |
| `measure.colorDifference` p99 一律钳到 100 | `[100,300)` 改 1.0 分辨率分桶 |
| `flow.delay` 随机抖动仍宣称 Deterministic | 目录补 `Deterministic:false` |
| 15 条“补黄金/属性测试” | `Doc01GoldenFixtureTests(2).cs`、`RemainingGoldenFixtureTests.cs`（11+4+8 项） |

| 章 | 主题 | P1 | 闭环 | 其中关键词证据 |
|---|---|---:|---:|---:|
| 01 | 图像采集、图像处理与标定 | 51 | 51 | 19 |
| 02 | 坐标变换、特征检测、定位匹配、识别与几何计算 | 40 | 40 | 9 |
| 03 | 区域处理、轮廓处理、集合处理与缺陷检测 | 44 | 44 | 8 |
| 04 | 测量与公差 | 68 | 68 | 11 |
| 05 | 模型推理、机器人、设备通信与脚本 | 34 | 34 | 9 |
| 06 | 流程控制、数值运算、逻辑判定与结果输出 | 30 | 30 | 1 |
| **合计** | — | **267** | **267** | **57** |

证据强度：证据列写明 `字段/夹具/复核` 的为逐条确认；“关键词证据”为同文件命中相关实现但未出现建议原名，仍可读码复核，不再是待办。

## 覆盖范围

| 分类 | 节点数 | 明细文档 |
|---|---:|---|
| 图像采集、图像处理、标定 | 47 | [01-acquisition-image-calibration.md](01-acquisition-image-calibration.md) |
| 坐标变换、特征检测、定位匹配、识别、几何计算 | 48 | [02-coordinate-feature-matching-recognition-geometry.md](02-coordinate-feature-matching-recognition-geometry.md) |
| 区域处理、轮廓处理、集合处理、缺陷检测 | 51 | [03-region-contour-collection-defect.md](03-region-contour-collection-defect.md) |
| 测量与公差 | 45 | [04-measurement-tolerance.md](04-measurement-tolerance.md) |
| 模型推理、机器人、设备通信、脚本 | 20 | [05-inference-robot-device-script.md](05-inference-robot-device-script.md) |
| 流程控制、数值运算、逻辑判定、结果输出 | 31 | [06-flow-value-logic-output.md](06-flow-value-logic-output.md) |
| **内置节点合计** | **242** | 每个节点恰好一个条目 |
| 目录外节点 | 2 | `module.call`、`math.offset`，见第 06 篇 |

成熟度现状为 Stable 223、Preview 16、Experimental 3。Preview/Experimental 已实现，但适用边界或真实场景验证仍有限；成熟度定义见 [NodeMaturityCatalog.cs](../backend/src/VisionStudio.Engine/NodeMaturityCatalog.cs)。

## 优先处理的共性问题

### 1. 先修“错误结果仍可放行”的链路

重点不是增加更多算法，而是让质量状态贯穿节点：

- 标定未收敛、质量不足、筛选-only、单位仅靠手填时，不应被下游当作可发布判定。
- 计量结果需要显式 `releaseAllowed/evaluationState`，把“算出了数值”与“可用于公差判定”分开。
- 设备与机器人需要区分 accepted、completed、confirmed、simulated 和 result-unknown。

相关条目集中在标定、GD&T、机器人、设备通信和流程控制明细中。

### 2. 为图像与几何计算建立统一资源预算

当前不少节点限制单轴尺寸或单张图像像素，但帧组、参考包、轮廓点总数、区域组件、JSON、字符串和中间数组仍可能成倍放大内存。建议统一实现：

- 输入总像素、输出像素、原生 Mat 数量、点/边/组件总数和诊断字节数五类预算；
- 在原生分配前检查，而不是分配后再拒绝；
- 超限时给出阶段、实际用量、上限和稳定原因码；
- 长计算支持取消，并避免取消后继续访问已释放资源。

### 3. 收敛坐标、单位和来源契约

- 明确图像坐标 y 向下时的角度方向，以及像素到物理单位的转换来源。
- 坐标变换需检查坐标契约、条件数、帧/单位一致性和投影退化。
- `Detection.X/Y` 在上游并不统一表示质心或左上角；增加显式锚点字段，避免 ROI、点集和测量节点各自猜测。
- 参考图、ROI、标定和模块版本应绑定内容哈希或资产版本，而不只依赖路径、尺寸和修改时间。

### 4. 收敛副作用安全与幂等

- HTTP、通知、设备写入、机器人动作和数据库导出需要统一目的地策略、凭据引用、幂等键和审计状态。
- 文件输出需处理链接/junction 逃逸，并区分“已发布”和“已持久化”。
- 工作流重试不得重复覆盖未消费的 PLC 结果，不得把 accepted 误报为 completed。
- C# 脚本审批不能由工作流自签；不可信代码需要低权限 OS 隔离，普通 WorkerProcess 不等同于沙箱。

### 5. 用契约测试防止目录与执行器漂移

优先建立以下自动守卫：

- 目录端口、执行器输出、参数范围、默认值和诊断 schema 一致；
- 同输入置换、并发和跨进程下，声明 Deterministic 的节点结果稳定；
- 空图、空集合、单像素、极小/极大坐标、NaN/Infinity、超预算和取消路径有统一测试矩阵；
- 原生库升级时，关键算法使用黄金数值夹具，而不只断言“非空”或“有限”。

## 建议实施顺序

1. **安全与放行闸门**：脚本审批、出站目的地策略、文件链接逃逸、设备/机器人误动作、计量 releaseAllowed。
2. **正确性回归**：零交点、跨首尾缺陷、中心点语义、循环/并行作用域、计数器持久化确认、数据库审计哈希。
3. **资源与取消**：像素/点/JSON 总预算、长计算取消、原生资源生命周期。
4. **确定性与诊断**：稳定排序、可复现随机性、结构化 reasonCode、质量状态和端口漂移守卫。
5. **黄金测试与文档**：数值参考夹具、硬件在环/真实模型包验证，并据此调整 Preview/Experimental 成熟度。

每项实施应先补一个会失败的回归测试，再修改实现；涉及真实机器人、PLC、串口或生产网络的验收必须在隔离环境进行。
