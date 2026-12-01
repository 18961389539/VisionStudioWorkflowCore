# 06 流程控制、数值运算、逻辑判定与结果输出节点改进建议

覆盖 31 个内置节点，另含 `module.call` 与 `math.offset` 两个目录外节点。P0=正确性/安全/数据损坏，P1=可靠性/性能/可诊断性，P2=体验/维护。路径相对于仓库根目录。
> **P1 收口状态（2026-11-30 复核）**：
> P1 30 条 → ✅ 已复核 30。
> 逐条状态与证据见 [07-p1-status-matrix.md](07-p1-status-matrix.md)。
> **P2 收口状态（2026-11-30）**：P2 4 条 → ✅ 已闭环 4；证据见 [08-p2-status-matrix.md](08-p2-status-matrix.md)。














## 流程控制

### `flow.ifBoolean` — 布尔条件分支
- **P2｜已闭环**：无论 strictLabels 是否开启都拒绝 C0/DEL 控制字符；strictLabels 只控制空白和唯一性，避免标签承担路由语义。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/UtilityFlowNodes.cs:84-101`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowP1ContractTests.cs:19-40`。
- **验收**：换行/ESC 标签编译失败；修改展示标签不改变 branchId=true/false 路由。

### `flow.break` — 跳出循环
- **P1｜建议**：按循环 ID+generation 保存中断原因，在 done 路径输出 breakReasonCode/reason，而非只有统一 break。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/LoopNodes.cs:151-173`；`backend/src/VisionStudio.Engine/Runtime/VisionLoopStep.cs:53-70`；`backend/src/VisionStudio.Engine/Runtime/VisionWorkflowData.cs:396,432-454`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/LoopNodeTests.cs:79-87`。
- **验收**：不同中断码可读；嵌套、下一轮和下一次运行不继承旧原因。

### `flow.delay` — 延时
- **P1｜建议**：随机抖动启用时不要声明 Deterministic=true；如需确定性回放，增加种子并记录实际抖动。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/UtilityFlowNodes.cs:19-21`；`backend/src/VisionStudio.Engine/Catalogs/Flow/Batch2UtilityCatalog.cs:14-21`；`backend/src/VisionStudio.Abstractions/GraphContracts.cs:149-153`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowP2ContractTests.cs:102-113`。
- **验收**：相同种子有效延时可复现；未播种能力声明不确定。

### `flow.fail` — 主动失败
- **P1｜建议**：消息和 details 进入报告/观察者前统一脱敏 URL token、Bearer、SMTP 口令等，同时保留稳定 failureCode。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FlowObservabilityNodes.cs:202-248`；`backend/src/VisionStudio.Engine/Runtime/VisionNodeRuntime.cs:518-527`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowFailureContractTests.cs:17-60`。
- **验收**：所有出口只见脱敏值，failureCode 不变。

### `flow.merge` — 多路汇合
- **P1｜建议**：duplicateToken 除标记外，建议调度层幂等完成并跳过 next，作为防重放保护。正常结构化编译保证分支互斥，因此不应夸大为常规必现 P0。
- **依据**：`backend/src/VisionStudio.Engine/Runtime/VisionNodeRuntime.cs:255-299`；`backend/src/VisionStudio.Engine/Runtime/VisionWorkflowData.cs:354-391`；`backend/src/VisionStudio.Engine/Catalogs/Flow/Batch2UtilityCatalog.cs:67-69`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowP1ContractTests.cs:196-218`。
- **验收**：注入重复 token 时第二次 duplicateToken=true，下游探针只执行一次。

### `flow.forEach` — 逐目标执行
- **P1｜建议**：每次 BeginLoop 按 invocation/generation 清空 ForEach 失败队列，避免外层循环重入继承旧失败。
- **P1｜建议**：processedCount 拆为 attempted/succeeded/failed；失败台账增加字节预算和摘要截断。
- **依据**：`backend/src/VisionStudio.Engine/Runtime/VisionWorkflowData.cs:217-232,286-331`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowP1ContractTests.cs:121-169`。
- **验收**：第二次进入失败数从零开始；3 项失败 1 项时 attempted=3/succeeded=2/failed=1；报告有界。

### `flow.if` — 数值条件分支
- **P1｜建议**：校验滞回宽度与区间宽度关系；hysteresis 大于半宽时进入/保持条件可能矛盾。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ControlNodes.cs:8-15,141-148`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowP2ContractTests.cs:13-29`。
- **验收**：覆盖 0、恰好半宽、大于半宽及 previous 两种状态；非法配置运行设备前拒绝。

### `flow.join` — 分支汇合
- **P0｜建议**：BeginRegionRun 清空 branch disposition，避免第二轮 Parallel 继承上一轮 NG。
- **P0｜建议**：分支贡献同时携带 Pass/Review/Fail 语义和展示标签；合并不能只识别字面 OK/NG，自定义 FAIL 也不能被当未评估。
- **依据**：`backend/src/VisionStudio.Engine/Runtime/ParallelDispositionTracker.cs:251-266,374-403`；`backend/src/VisionStudio.Engine/Nodes/ControlNodes.cs:289-301`；`backend/tests/VisionStudio.Engine.Tests/Runtime/ParallelBranchContractTests.cs:190-213`。
- **验收**：第一轮 NG、第二轮全 OK 独立；自定义 FAIL 参与 any-NG；REVIEW 合并策略明确。

### `flow.log` — 流程日志
- **P0｜建议**：脱敏覆盖 `Authorization: Bearer xxx` 的令牌值、裸 Bearer、URL userinfo/query 和 loggerError；当前可能只遮蔽 Bearer 单词。
- **P1｜建议**：区分 hostLogWritten 与 reportRecorded，logger 缺失时 logged 不应暗示已写宿主日志。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/FlowObservabilityNodes.cs:28-31,51-118,145`；`backend/src/VisionStudio.Engine/Nodes/NotifyNode.cs:276-328`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowP1ContractTests.cs:60-85`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowObservabilityTests.cs:16-25`。
- **验收**：Bearer/URL token 全出口遮蔽；logger 缺失时宿主写入 false、报告 true。

### `flow.loopEnd` — 循环体结束
- **P1｜建议**：循环 begin 阶段签发预期 token，由体首节点携带，LoopEnd 只核验消费，避免重放先执行副作用再报重复。
- **依据**：`backend/src/VisionStudio.Engine/Runtime/VisionNodeRuntime.cs:145-163`；`backend/src/VisionStudio.Engine/Runtime/VisionWorkflowData.cs:259-265`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowP1ContractTests.cs:221-272`。
- **验收**：重复调度时体首不执行；正常嵌套每轮 token 唯一且恰好消费一次。

### `flow.parallel` — 并行执行
- **P0｜建议**：顺序退化实现同样分支预算/取消，或在配置 branchTimeoutMs/要求真并发时编译失败；当前退化 Sequence 绕过超时。
- **P1｜建议**：拒绝重复分支标签，并同时输出稳定 branch1/branch2 ID。
- **依据**：`backend/src/VisionStudio.Engine/Runtime/VisionWorkflowCompiler.Structured.cs:319-361`；`backend/src/VisionStudio.Engine/Runtime/VisionPipelineExecutor.cs:44-95`；`backend/src/VisionStudio.Engine/Nodes/ControlNodes.cs:163-184`；`backend/tests/VisionStudio.Engine.Tests/Runtime/ParallelBranchContractTests.cs:60-87`；`backend/tests/VisionStudio.Engine.Tests/Runtime/CompileWarningTests.cs:14-37,58-80`。
- **验收**：顺序退化超时仍生效；重复标签编译失败。

### `flow.repeat` — 定次循环
- **P1｜建议**：动态 count 先要求有限且整数值再转换，2.5 不应静默四舍五入。
- **P1｜建议**：明确 maxWallClockMs 是软边界还是硬截止；硬截止需迭代前检查和可取消 deadline。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/LoopNodes.cs:84-88`；`backend/src/VisionStudio.Engine/Runtime/VisionLoopStep.cs:64-71`；`backend/tests/VisionStudio.Engine.Tests/Runtime/FlowP2ContractTests.cs:147-169`。
- **验收**：2.5/NaN/Inf 失败；硬预算取消慢节点，软预算明确超限。

### `flow.result` — 检测判定（OK/NG）
- **P0｜建议**：ForEach 使用按 scope 的处置状态，进入时保存父状态，退出时按显式策略合并；当前仍读写全局 QualityDisposition，循环外 NG 会污染或循环内 reset 清空整个 run。
- **依据**：`backend/src/VisionStudio.Engine/Runtime/VisionWorkflowData.cs:637-666`；`backend/src/VisionStudio.Engine/NodeCatalog.ValueFlow.cs:246`。
- **验收**：循环外 NG 与循环内全 OK 可分别表示；两个连续 ForEach 不污染；reset 只影响当前 scope。

### `flow.switch` — 多路分支
- **P1｜建议**：casesJson 解析前限制字节，label 限长，对象形式拒绝未知 schema，并给 invalidCases 稳定诊断。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/UtilityFlowNodes.cs:124-174`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch2ControlRuntimeTests.cs:35-66`。
- **验收**：超大 JSON/超长标签提前失败；未知字段拒绝；1–16 case 和稳定端口不变。

### `flow.try` — 异常分支/重试
- **P0｜建议**：Try 体只有每个节点都 Executed 才算成功；Skipped 目前只 break 后仍可能以 !Halted 进入 success，在 continueOnError ForEach 中可消费部分输出。
- **依据**：`backend/src/VisionStudio.Engine/Runtime/VisionNodeRuntime.cs:305-344,428-446`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch2TryRuntimeTests.cs:12-117`。
- **验收**：Try 内失败走 error 或显式跳过，绝不走 success；部分输出不进入 recovery。

### `flow.while` — 条件循环
- **P1｜建议**：增加与 Repeat 一致的总 deadline、迭代前检查和 timeBudgetExceeded。
- **P1｜建议**：条件源位于循环体内条件分支时也告警，并显示最近采样 iteration，避免旧值复用。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/LoopNodes.cs:33-35`；`backend/src/VisionStudio.Engine/Runtime/VisionLoopStep.cs:97-103`；`backend/src/VisionStudio.Engine/Runtime/VisionWorkflowCompiler.Structured.cs:220-228`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/LoopNodeTests.cs:170-203`。
- **验收**：墙钟超限可取消当前等待；跳过分支中的条件源有编译警告和新鲜度诊断。

## 数值运算

### `value.arithmetic` — 数值运算
- **P1｜建议**：onNonFinite=zero 时增加 warningCount 和原始结果类型，避免真实测量 0 与溢出替代值混淆，并使 Try failOnWarning 可捕获。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueNodes.cs:103-124`；`backend/tests/VisionStudio.Engine.Tests/Nodes/ValueP0ImprovementTests.cs:24-33`。
- **验收**：零策略溢出 warningCount=1；Try 可捕获；除零/定义域错误仍 invalidInput。

### `value.jsonBuild` — JSON 组包
- **P1｜建议**：改有界 writer，逐字段累计预算；当前先完整序列化再计算大小，峰值内存不受 maxBytes 约束。内嵌 VisionJson 复用深度/重复键契约。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JsonNodes.cs:84-114,135-148`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/P0CompletionNodeTests.cs:17-104`。
- **验收**：超大字符串/深层 JSON 超预算尽早失败，不产生完整中间 payload；正常输出不变。

### `value.number` — 数值常量
- **P1｜建议**：补 Double→Int64 在 ±2^53、Int64 边界、中点舍入和越界的属性测试。
- **P2｜已闭环**：bounds 记录“用户是否确认区间”，避免 UI 默认 min/max 被物化为显式参数后只允许 0。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueNodes.cs:23-46`；`backend/src/VisionStudio.Engine/NodeCatalog.ValueFlow.cs:14-18`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch1NodeTests.cs:430-435`。
- **验收**：边界属性测试通过；开启 bounds 未确认时作者工具提示并显示有效区间。

### `value.numberList` — 数值列表
- **P1｜建议**：静态接线数量与 expectedCount 不匹配时编译期 warning/error，保留运行时检查覆盖条件分支。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueListNodes.cs:45-49`；`backend/src/VisionStudio.Engine/NodeCatalog.ValueFlow.cs:142-143`。
- **验收**：静态 2 端口/expected=3 编译提示；分支缺失运行时给端口 mask 和明确错误。

### `value.jsonParse` — JSON 解析
- **P0｜建议**：建立请求 type 的严格矩阵；原生 number/bool 当前可能无视请求 text/boolean 并 valid=true，而字符串可强制转换，契约不对称。
- **P1｜建议**：路径语法预检拒绝空段、尾随点和非法 bracket；RemoveEmptyEntries 会把 a..b 当 a.b。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/JsonNodes.cs:361-465`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/P0CompletionNodeTests.cs:109-157`。
- **验收**：原生 number 请求 text 按契约失败；a..b/a./a[x] 不意外读字段。

### `value.range` — 数值区间判断
- **P2｜已闭环**：统一非有限输入契约；目录称 valid=false 且不产生 pass，实现却抛异常，测试也锁定异常。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueNodes.cs:154-156`；`backend/src/VisionStudio.Engine/NodeCatalog.ValueFlow.cs:62`；`backend/tests/VisionStudio.Engine.Tests/Nodes/ValueP0ImprovementTests.cs:35-44`。
- **验收**：目录、运行时和测试对 NaN/Inf 完全一致。

### `value.counter` — 跨轮计数
- **P0｜建议**：FlushAsync 返回明确持久化确认；当前宿主吞 IO/未授权异常并返回内存 count，节点会更新“已持久化”计数。
- **P1｜建议**：workflow scope 缺少稳定身份时快速失败，不以 local 回退导致不同工作流共享计数器。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CounterNodes.cs:96-126`；`backend/src/VisionStudio.Api/Hosting/RunCounterPersistence.cs:329-353,462-472`；`backend/src/VisionStudio.Engine/Catalogs/Precision/P0CompletionCatalog.cs:216`。
- **验收**：磁盘满不报告 flush 成功；无 scope workflow 拒绝；durable event 重试语义保持。

### `value.statistics` — 数值统计
- **P1｜建议**：未启用 limits 时不要输出固定 0 的 outOfSpecCount，或增加 specsConfigured/valid，避免被误读为全部合格。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueListNodes.cs:217-229`；`backend/src/VisionStudio.Engine/NodeCatalog.ValueFlow.cs:150-156`。
- **验收**：关闭 limits 不产生可误判计数；开启后越界数与 allSamples 一致。

### `value.string` — 字符串加工
- **P1｜建议**：maxLength 约束峰值内存而非只检查最终字符串；使用有界 StringBuilder/流式替换，限制 Expansion，并周期检查取消。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/StringNodes.cs:63-107,171-180,244-245`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/StringNodeTests.cs:147-152`。
- **验收**：超大输入/替换在预算内尽早失败；取消可中断长模板/替换。

## 逻辑判定

### `logic.boolean` — 布尔运算
- **P2｜已闭环**：op=not 与 invertResult=true 双重取反时给可化简 warning，并输出规范化表达式，避免 operationApplied=NOT(not) 歧义。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ValueNodes.cs:213-224`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch1NodeTests.cs:493-509`。
- **验收**：双重取反结果不变，warning 和语义明确。

## 结果输出

### `output.exportResult` — 导出结果
- **P1｜建议**：临时文件 atomic rename 前 Flush(true)，支持时刷新目录项，并区分已发布与已持久化。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ResultFileWriter.cs:54-79`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch2UtilityNodeTests.cs:87-100`。
- **验收**：写入后/rename 前故障旧目标完整；成功无临时文件；断电模型不发布半页内容。

### `output.httpRequest` — HTTP 请求
- **P0｜建议**：注入 egress 目的地策略，对动态 URL 和每跳重定向解析 DNS 并拒绝 loopback、链路本地、内网和元数据地址，防 SSRF。
- **P1｜建议**：增加总 deadline，429 使用有界 Retry-After；当前 timeout 是每次尝试预算。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/OutputNodes.cs:65-67,114-149,202-249`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch2UtilityNodeTests.cs:103-118`。
- **验收**：重定向到内网和 DNS rebinding 均拒绝；总 deadline 后不开始新尝试。

### `output.saveImage` — 保存图像
- **P0｜建议**：动态路径复用了词法相对路径检查但未解析 junction/symlink；使用 WorkspacePathSecurity 并在发布前再次校验。
- **P1｜建议**：临时文件 atomic move 前持久写入，区分发布与持久化。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/ImageFileWriter.cs:63-76,101-165`；`backend/src/VisionStudio.Abstractions/WorkspacePathSecurity.cs:18-27,54-91`；`backend/tests/VisionStudio.Engine.Tests/Nodes/OutputP0SafetyTests.cs:105-175`。
- **验收**：归档目录内外链被拒绝；断电模型不留下已发布但内容不完整图像。

### `output.notify` — 发送告警通知
- **P0｜建议**：webhook/wecom 共享 HTTP egress 策略并逐跳检查重定向。
- **P0｜建议**：SMTP 口令和 webhook token 改凭据引用，配方只保存 secret ID，导出/读取不返回明文；SSL 不应可静默关闭。
- **P1｜建议**：响应体增加字节上限；重试使用 notificationId 去重，避免超时后重复告警。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/NotifyNode.cs:73,114-167,361-368`；`backend/src/VisionStudio.Engine/Catalogs/Precision/P0CompletionCatalog.cs:181`；`backend/tests/VisionStudio.Engine.Tests/Nodes/OutputP0SafetyTests.cs:51-91`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/P0CompletionNodeTests.cs:303-327`。
- **验收**：内网目的地拒绝；导出配方无明文；超大响应受限；同通知 ID 重试不重复业务告警。

### `output.database` — 结果落库
- **P0｜建议**：幂等复用旧记录时，节点输出本次 requested hash 却配旧 recordId/payloadBytes；宿主返回 committed key/hash，节点分别输出 requested/committed。
- **P1｜建议**：payload 大小检查前改有界序列化，显式 MaxDepth；存储异常对外脱敏。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DatabaseWriteNode.cs:55-61,77-90,108-126`；`backend/src/VisionStudio.Api/Production/ResultRecords.cs:54-64`。
- **验收**：reuse 时 requested/committed 哈希可区分；超限不产生完整中间对象；连接失败不泄漏凭据。

## 目录外节点

### `module.call` — 模块调用（宿主特殊节点）
- **P0｜建议**：展开 ID 不用可碰撞的 `instanceId::innerId` 裸拼接，使用长度前缀/转义并检查节点/边 ID 唯一。
- **P0｜建议**：新增模块版本提交前编译完整展开图；当前只做接口引用检查和展开，坏版本可能发布后才失败。
- **P1｜建议**：除 12 层深度外增加全局节点/边预算，并在单次展开缓存 (moduleId,version) 快照。
- **依据**：`backend/src/VisionStudio.Api/Workflow/WorkflowModules.cs:274-321,343-366,400-428`；`backend/src/VisionStudio.Engine/Runtime/VisionWorkflowCompiler.cs:83-89`；`backend/tests/VisionStudio.Api.Tests/Workflow/WorkflowModuleTests.cs:61-89`。
- **验收**：ID 碰撞和指数嵌套明确失败；坏版本发布前拒绝；重复实例只读一次版本快照。

### `math.offset` — Add Offset（示例插件）
- **P0｜建议**：执行器增加取消、输入/offset/结果有限值和溢出校验，避免 NaN/Inf 下游。
- **P1｜建议**：现有测试主要验证加载/生命周期；补普通加法、非有限、溢出、取消和并发算术契约，并输出 isFinite 诊断。
- **依据**：`backend/src/VisionStudio.Plugin.Sample/SampleMathPlugin.cs:41-51`；`backend/tests/VisionStudio.Engine.Tests/PluginLifetimeTests.cs:122-130`；`backend/tests/VisionStudio.Api.Tests/Plugin/PluginSdkV2Tests.cs:12-31`。
- **验收**：NaN/Inf/溢出不进入下游；取消立即；并发无共享状态污染。

## 本组覆盖

31/31 个内置节点，每个恰好一个条目；另 2/2 个目录外节点。审查覆盖节点实现、结构化运行时、并行/循环状态、持久化、文件/网络/数据库输出和模块展开；P0 结论已单独复核。
