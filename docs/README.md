# 文档索引

按"我要干什么"分组，不按时间。带日期的文件是那一天的审计/整改记录，结论已落到代码与测试里，
不要在实现时把过期结论当现状——有冲突时以代码 + `scripts/static-audit.py` 的断言为准。

> 2026-12 起 `docs/` 只保留与当前代码同步的文档。早期设计稿、一次性审计记录与概念图
> 已从工作树移除，需要追溯时用 git 历史取回（`git show 41805f7^:docs/<文件名>`），
> 本索引不再为它们保留链接，避免死链。

## 0. 先看这几份

| 文档 | 什么时候看 |
|---|---|
| [`../README.md`](../README.md) | 第一次进仓库：目录结构、本地开发、发布、现场配置要点 |
| [`quality-gates.md`](quality-gates.md) | 门禁红了 / 要加检查 / 想知道某个阈值怎么来的 |
| [`node-improvement-recommendations.md`](node-improvement-recommendations.md) | 节点实现审查结论（P0/P1 台账与证据） |

## 1. 节点与流程能力

| 文档 | 内容 |
|---|---|
| [`01-acquisition-image-calibration.md`](01-acquisition-image-calibration.md) | 图像采集、图像处理与标定节点改进建议 |
| [`02-coordinate-feature-matching-recognition-geometry.md`](02-coordinate-feature-matching-recognition-geometry.md) | 坐标变换、特征检测、定位匹配、识别与几何计算 |
| [`03-region-contour-collection-defect.md`](03-region-contour-collection-defect.md) | 区域、轮廓、集合处理与缺陷检测 |
| [`04-measurement-tolerance.md`](04-measurement-tolerance.md) | 测量与公差 |
| [`05-inference-robot-device-script.md`](05-inference-robot-device-script.md) | 模型推理、机器人、设备通信与脚本节点 |
| [`06-flow-value-logic-output.md`](06-flow-value-logic-output.md) | 流程控制、数值运算、逻辑判定与结果输出 |
| [`07-p1-status-matrix.md`](07-p1-status-matrix.md) | P1 收口状态矩阵（逐条证据） |
| [`08-p2-status-matrix.md`](08-p2-status-matrix.md) | P2 收口状态矩阵（逐条证据） |

## 2. 运维、安全与可观测性

| 文档 | 内容 |
|---|---|
| [`diagnostic-bundle.md`](diagnostic-bundle.md) | 一键诊断包：打包什么、**刻意不打包什么**、日志尾部截断 |
| [`auto-backup.md`](auto-backup.md) | 每日自动备份、`/api/health` 新鲜度字段、为什么"备份陈旧"不阻断就绪 |
| [`security-headers.md`](security-headers.md) | CSP/HSTS/XFO 等响应头：取值理由、antd/SignalR/blob 预览的放宽边界 |
| [`service-tokens.md`](service-tokens.md) | MES/上位机服务令牌：作用域、哈希存储、轮换/吊销、调用审计 |
| [`audit-integrity.md`](audit-integrity.md) | 审计哈希链：能发现哪些篡改、**不能发现哪些**、校验端点与外部锚点 |
| [`windows-service.md`](windows-service.md) | Windows 服务安装/卸载/升级、`UseWindowsService` 取舍、WER 崩溃转储与敏感材料处理 |
| [`login-lockout.md`](login-lockout.md) | 登录失败计数与账号锁定（429 而非 401）、按 IP 限流与按账号锁定的分工 |
| [`engine-telemetry.md`](engine-telemetry.md) | 节点级 `ActivitySource` 遥测：标签口径、span 建在校验之后的原因 |
| [`frame-mat-pool.md`](frame-mat-pool.md) | 相机帧 `Mat` 复用池：归还点、容量上限、不清零的安全前提、`/api/health` 计数 |

## 3. 审计、性能与工程治理

| 文档 | 内容 |
|---|---|
| [`quality-gates.md`](quality-gates.md) | 门禁口径与棘轮 |
| [`engine-benchmark.md`](engine-benchmark.md) | 引擎算法微基准：固定夹具、夜间固定机器、25% 中位耗时容差 |
| [`golden-regression.md`](golden-regression.md) | 流程级金样回归：固定 PNG 夹具、容差口径、重新生成后要改什么 |

## 4. 写文档的约定

- 日期落在文件名上：`*-audit-YYYY-MM-DD.md` 是一次性记录，结论要落到代码/测试，别让它成为唯一出处；
- 能力边界（"只支持子集""近似口径"）必须与 `NodeMaturityCatalog` 的定级一致，不一致时先改目录声明；
- 新增门禁检查时同步更新 `quality-gates.md`，否则下一个人只能在红叉面前猜。
