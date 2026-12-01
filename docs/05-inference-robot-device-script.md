# 05 模型推理、机器人、设备通信与脚本节点改进建议

覆盖 20 个内置节点。P0=正确性/安全/设备误动作，P1=可靠性/性能/可诊断性，P2=体验/维护。路径相对于仓库根目录。
> **P1 收口状态（2026-11-30 复核）**：
> P1 34 条 → ✅ 已复核 33 · 🟡 未闭环 1。
> 逐条状态与证据见 [07-p1-status-matrix.md](07-p1-status-matrix.md)。
> **P2 收口状态（2026-11-30）**：P2 3 条 → ✅ 已闭环 3；证据见 [08-p2-status-matrix.md](08-p2-status-matrix.md)。














## 模型推理

### `inference.anomaly` — 图像异常检测
- **P1｜建议**：热图峰值逆映射复用 LetterboxMapping，扣除填充并明确峰值像素为单元格中心还是左上角。
- **P1｜建议**：逐帧 Otsu 只用于标定辅助；生产阈值绑定模型版本，并增加最小异常面积/分数裕量，避免常量正常图整图异常。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/InferenceNodes.PoseAnomaly.cs:309-319`；`backend/src/VisionStudio.Engine/Nodes/OnnxRuntimeInferenceCore.cs:140`；`backend/src/VisionStudio.Algorithms/InferenceStats.cs:159`。
- **验收**：640×480 letterbox 到 640×640 时峰值精确还原内容区；常量正常图不整图报警；阈值可复现。

### `inference.classification` — 图像分类
- **P1｜建议**：创建视图/输入张量前校验单一输入、float32、NCHW、3 通道和固定 H/W 与参数一致。
- **P1｜建议**：batch 输出不符合 [N,C] 或 [N,C,1,1] 时判定模型违约，不静默逐视图回退。
- **P2｜已闭环**：模型缓存键加入内容哈希或资产版本，避免同路径/长度/时间戳替换仍命中旧会话。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/OnnxRuntimeInferenceCore.cs:13,61,110`；`backend/src/VisionStudio.Engine/Nodes/InferenceNodes.cs:74-102`；`backend/tests/VisionStudio.Engine.Tests/Batch/Batch3RecognitionNodeTests.cs:236-257`。
- **验收**：NHWC、非 float32、固定尺寸冲突在分配前失败；错误 batch 输出不隐式回退；替换模型重新加载。

### `inference.detection` — 目标检测
- **P1｜建议**：增加 nmsMode=auto/on/off；端到端已 NMS 输出默认避免二次抑制，raw YOLO 开启。
- **P1｜建议**：高密度 raw head 使用候选预算和取消检查，输出 candidateBudgetExceeded/截断证据，不能静默丢候选。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/InferenceNodes.cs:342,369,475`；`backend/src/VisionStudio.Engine/InferenceNmsCap.cs:29`。
- **验收**：端到端重叠实例保持，raw 按类别/IoU 抑制；8400 候选取消/预算耗尽及时停止。

### `inference.instanceSegmentation` — 实例分割
- **P1｜建议**：增加稳定实例 ID 和逐实例 mask/runs 输出。composite mask 同类实例按最高分覆盖是已定义策略，但消费者需要逐实例证据。
- **P1｜建议**：mask 合成前检查框中心/宽高、系数和中间值有限正尺寸；取消检查下沉到全分辨率循环。
- **P2｜已闭环**：输出名无法按形状区分时要求显式命名，不仅依赖“前两个输出”。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/InferenceNodes.Segmentation.cs:246,264,306,347,369-419`；`backend/tests/VisionStudio.Engine.Tests/Vision/InferenceNodeOnnxTests.cs:59`。
- **验收**：两个同类实例可分别取得 mask/ID；NaN、负宽高和超限系数提前失败；4K 合成可取消。

### `inference.obb` — 旋转框检测
- **P1｜建议**：修复目录/执行器端口漂移：目录声明必需 warningCount，执行器未输出；实现或移除/改可选。
- **P1｜建议**：越界框统一输出原始框、裁剪多边形、可见面积和 outsideImage，保证 JSON/DetectionList/overlay 同坐标空间。
- **依据**：`backend/src/VisionStudio.Engine/Catalogs/Recognition/Batch3RecognitionCatalog.cs:111-112`；`backend/src/VisionStudio.Engine/Nodes/InferenceNodes.cs:512,533,562-594`。
- **验收**：目录必需端口均有运行时值；部分越界几何一致且无异常绘制坐标。

### `inference.pose` — 关键点检测
- **P0｜建议**：端到端 classId 解码前拒绝负数、非有限值和非整数，不能直接 MathF.Round(1.5)=2。
- **P1｜建议**：关键点同时输出 confidence-visible 与 inBounds；骨架只连接可见且图内点。
- **P1｜建议**：补执行器未输出的 diagnostics 端口，或同步修改目录。
- **依据**：`backend/src/VisionStudio.Algorithms/InferenceStats.cs:551-573`；`backend/src/VisionStudio.Engine/Nodes/InferenceNodes.PoseAnomaly.cs:83-86,103-206`；`backend/src/VisionStudio.Engine/Catalogs/Recognition/Batch3RecognitionCatalog.cs:153-154`。
- **验收**：非整数 classId 失败；图外点不绘制/连接；diagnostics 目录与执行器一致。

### `inference.segmentation` — 语义分割
- **P1｜建议**：类别 0 叠加语义显式配置 backgroundClass；多分类类别 0 可能是真实类别，二值分割才默认背景。
- **P1｜建议**：多通道 logits 的 argmax 不能称置信度；逐像素 softmax 或明确标为 raw score。
- **P1｜建议**：校验 logits 输出分辨率与 letterbox 映射，不能按配置输入尺寸裁任意 H/W。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/InferenceNodes.Segmentation.cs:55-194`。
- **验收**：多分类类别 0 正确着色；置信度为概率或明确 logit；尺寸不匹配拒绝或按契约缩放。

## 机器人

### `robot.executeTarget` — 执行机器人目标
- **P0｜建议**：连接/派发前集中校验 X/Y/R 有限、帧/单位、目标机器人和动作能力，并应用工作空间安全边界。
- **P0｜建议**：生产默认禁止向模拟适配器派发，除非显式调试策略；输出 simulated/driver。
- **P1｜建议**：区分 accepted 与 completed，所有动作共享 traceId/commandOutcome。已有所有权、命令锁和停止清理应保留。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotRuntimeNodes.cs:137-175,206-237`；`backend/src/VisionStudio.Engine/Robot/RobotManager.cs:223-225,289-291`；`backend/src/VisionStudio.Engine/Robot/SimulatedHandshakeRobotAdapter.cs:389-395`。
- **验收**：NaN、空单位、跨机器人和不支持动作不触达适配器；虚拟机器人未授权不执行；非等待动作不误报到位。

### `robot.j4TcpCompensation` — J4/TCP 补偿
- **P1｜建议**：TCP/J4 偏心和零点绑定可追溯标定资产/版本，并限制命令平移幅度。
- **P1｜建议**：补正反变换、多角度、负偏移和度/弧度方向测试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:406-432`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchGCoordinateGeometryTests.cs:88`。
- **验收**：往返误差低于容差；缺失/过期标定拒绝；补偿后不突破特定安全边界。

### `robot.currentPose` — 读取机器人当前位姿
- **P1｜建议**：分别校验位姿和握手新鲜度，要求时间戳/序号不倒退；当前只检查描述符 UpdatedAt。
- **P1｜建议**：自动连接与只读采样解耦，生产默认不因读位姿建立运动连接；诊断输出模拟标识、驱动、能力和命令 ID。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotRuntimeNodes.cs:51-57`；`backend/src/VisionStudio.Engine/Robot/RobotContracts.cs:37,93`；`backend/tests/VisionStudio.Engine.Tests/Batch/BatchPThinNodeTests.cs:108`。
- **验收**：描述符新但位姿/握手旧时过期失败；只读不隐式控制连接；真机/模拟器可区分。

### `robot.guidance2d` — 二维机器人引导
- **P0｜建议**：取消空 poseSource 时用 guidanceMode 自动生成来源证明；要求显式来源和标定/变换资产依据。
- **P1｜建议**：增加机器人特定偏移幅度和最终工作空间边界；robot 自由文本与执行节点注册表统一解析。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/RobotGuidanceNodes.cs:352-372`；`backend/tests/VisionStudio.Engine.Tests/Devices/DeviceRobotP0SafetyTests.cs:147`。
- **验收**：EyeInHand 无独立来源证明拒绝；越界/未知机器人生成前失败；90° 局部偏移和归一化保持。

## 设备通信

### `device.readTag` — 读取设备标签
- **P1｜建议**：输出 fromCache、读取尝试次数和驱动往返时间，区分本次设备读取与缓存返回。
- **P1｜建议**：增加 hasValue/textValueValid，区分 null 与空字符串。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DeviceNodes.cs:32-92`；`backend/src/VisionStudio.Engine/Device/DeviceManager.cs:250`。
- **验收**：缓存/强制刷新可区分；null 不当真实空串；坏质量不输出看似有效的 false/0。

### `device.readTable` — 读取表格行
- **P0｜建议**：自动游标改原子行预留，避免并发“读—算—写回”重复或跳行。
- **P0｜建议**：严格拒绝损坏 CSV：非法 UTF-8、未闭合引号、重复/空表头给位置；当前替换解码和 EOF 容错会改写 SN。
- **P1｜建议**：统一 wrap 语义，区分单遍游标与真正循环及 generation 行为。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/TableReadNode.cs:82,112-128,265-304`；`backend/src/VisionStudio.Engine/Catalogs/Precision/P0CompletionCatalog.cs:119`；`backend/tests/VisionStudio.Engine.Tests/Nodes/Flow/P0CompletionNodeTests.cs:215`。
- **验收**：100 次并发自动取行恰好 100 个不同索引；非法字节/引号带位置失败；循环与目录一致。

### `device.serialPort` — 串口请求
- **P0｜建议**：修复读取任务生命周期；timeout token 不能取消已开始的同步 Read，超时后 using Dispose 可能与任务竞态。使用可隔离/终止 worker 或宽限期等待退出。
- **P1｜建议**：协议 profile 使用固定字段、长度、CRC/校验和及前后缀，而非回复任意位置包含序号。
- **P1｜建议**：补虚拟串口/硬件在环：半包、超时、取消、陈旧缓冲和 DTR/RTS。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CustomProtocolNodes.cs:52,628-644,695-739`；`backend/tests/VisionStudio.Engine.Tests/Devices/CustomProtocolNodeTests.cs:149`。
- **验收**：节点返回后无任务访问已释放端口；错误字段同序号拒绝；分块 CRLF 和取消稳定。

### `device.tcpRequest` — TCP 请求
- **P0｜建议**：序号使用精确相关字段定位，而非整包子串；加入会话随机数避免重启后旧序号复用。
- **P1｜建议**：untilTerminator 返回首个完整帧并报告尾随字节；当前只检查缓冲末尾，多帧会拼成一条。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CustomProtocolNodes.cs:52-62,163-175,380`；`backend/tests/VisionStudio.Engine.Tests/Devices/CustomProtocolNodeTests.cs:49-62`。
- **验收**：错误字段序号和旧会话响应拒绝；多帧粘连只消费约定帧并诊断尾随数据。

### `device.udpMessage` — UDP 报文
- **P0｜建议**：sequenceFormat=none 不应声称响应已关联；默认关联号，none 仅显式旧协议模式并警告。
- **P1｜建议**：按地址族限制请求大小，IPv4 UDP 最大载荷 65507，而非统一允许 65536。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CustomProtocolNodes.cs:19,52-55,467,498-507`；`backend/tests/VisionStudio.Engine.Tests/Devices/DeviceRobotP0SafetyTests.cs:15`。
- **验收**：none 标记非关联；错误序号持续丢弃；65507/65508 边界发送前有确定结果。

### `device.waitTag` — 等待设备标签
- **P1｜建议**：质量中断重置边沿基线或要求重新武装，避免 false→Bad→true 跨空洞形成 rising。
- **P1｜建议**：约束驱动读取超时并记录尝试、队列等待、最后读取耗时和超时阶段；驱动忽略取消时节点不能无限挂起。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DeviceNodes.cs:301-367`。
- **验收**：质量空洞不意外触发；超时可诊断到连接/读取/稳定保持阶段。

### `device.writeTag` — 写入设备标签
- **P1｜建议**：写后读回放入同一设备命令临界区，避免竞争写插入验证窗口。
- **P1｜建议**：增加 writeOutcome，并允许“必须确认否则失败”；当前 confirmed=false 仍可能作为正常节点成功。节点已 retryAllowed=false，不应误报为自动重试。
- **P2｜已闭环**：为需要恢复的非幂等写入提供显式幂等键或人工核对，不进入自动重试。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DeviceNodes.cs:164-208`；`backend/src/VisionStudio.Engine/Device/DeviceManager.cs:250-282`；`backend/tests/VisionStudio.Engine.Tests/Devices/DeviceRobotP0SafetyTests.cs:65`。
- **验收**：竞争写不插入验证；未确认有显式分支/失败；手动重放有审计身份。

### `device.writeVisionResult` — 写入视觉结果
- **P0｜建议**：发布前等待上一帧 Ready 降下/ACK，超时则不写 payload；当前会先 Ready=0 再覆盖未消费结果。
- **P0｜建议**：使用持久化序号和幂等键；当前序号可为上游可选输入，重复执行可重发。
- **P1｜建议**：补偿后读回确认，尤其 Ready=1 写入结果未知时输出未确认状态。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/DeviceNodes.cs:558-566,568-625,683`；`backend/tests/VisionStudio.Engine.Tests/Devices/DeviceManagerTests.cs:41`。
- **验收**：上一帧未消费时本次不写 payload；重复操作去重且序号不倒退；未知结果读回状态。

## 脚本

### `script.csharp` — C# 脚本
- **P0｜建议**：审批改为服务端独立记录，绑定脚本哈希、审批人/角色、时间和撤销；工作流不能自设 scriptApproved 自签。
- **P0｜建议**：不可信脚本进入低权限 OS 隔离，限制文件、网络、环境变量和子进程；语法树 denylist 与普通 WorkerProcess 不是沙箱。
- **P1｜建议**：克隆输入图前检查像素上限；跟踪脚本创建的 Mat 并在异常/超时释放；限制列表、编译资源、Result 字符串和数值。
- **依据**：`backend/src/VisionStudio.Engine/Nodes/CSharpScriptNode.cs:12-16,40-50,64,97`；`backend/src/VisionStudio.Scripting/CSharpScriptRunner.cs:21,176,202`；`backend/src/VisionStudio.Api/Plugin/PluginManager.cs:9-11`；`backend/src/VisionStudio.Api/appsettings.json:137`；`backend/src/VisionStudio.Api/appsettings.Production.json:60`；`backend/tests/VisionStudio.Engine.Tests/Scripting/CSharpScriptNodeTests.cs:63,103`。
- **验收**：工作流不能签发审批；InProcess 不执行不可信脚本；超大输入克隆前拒绝；超时/异常后 Mat 全释放；Result 无 NaN/Inf 或超限字符串。

## 本组覆盖

20/20，每个节点恰好一个条目。推理、机器人和设备条目结合运行时与适配器实现审查；安全与设备误动作相关 P0 已单独复核。
