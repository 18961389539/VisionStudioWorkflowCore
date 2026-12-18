// 从 catalog.zh.ts 按领域拆分（纯移动）。
export const nodeNames: Record<string, string> = {
 'robot.executeTarget': '执行机器人目标',
 'robot.j4TcpCompensation': 'J4 / TCP 补偿',
  'robot.currentPose': '读取机器人当前位姿',
 'robot.guidance2d': '二维机器人引导',
};

export const categories: Record<string, string> = {
};

export const parameterGroups: Record<string, string> = {
};

export const portNames: Record<string, string> = {
};

export const descriptions: Record<string, string> = {
  'robot.executeTarget': '通过通用二维机器人目标执行移动，支持标准工业握手、超时和重试策略。accepted 表示控制器已接受指令，completed 仅在动作/循环真正完成时为真（SendTarget 停在 accepted；Move 需等待到位；Handshake 需 Complete）；所有动作共享 traceId/commandOutcome/acknowledged 契约。默认拒绝向仿真适配器派发运动；动作必须由机器人能力声明支持；启用 enforceWorkspace 后目标必须位于显式基坐标矩形内。输出 simulated/driver/workspaceChecked 标明实际目标。',
  'robot.j4TcpCompensation': '补偿 J4 旋转中心或 TCP 偏心：tcpToPivot 把期望 TCP 位姿转换为 J4 枢轴指令，pivotToTcp 为其精确逆变换并减去零偏恢复 TCP 角。非零偏置必须绑定 calibrationAsset/calibrationVersion（可选有效期），可用 maxTranslation 限制实际平移量。输出补偿后的机器人目标，不会直接向硬件发送指令。',
  'robot.currentPose': '从机器人管理器读取当前平面位姿和通用握手状态。位姿与握手新鲜度分别校验，多次读取间指令号/握手时间戳不得倒退；autoConnect 默认关闭，读位姿不会建立运动连接。诊断包含模拟标识、驱动、能力与指令号。',
  'robot.guidance2d': '根据已转换到 RobotBase（或其他机器人坐标系）的位姿创建通用二维机器人目标。机器人标识会与执行节点注册表统一解析；可限制取料偏移幅度，并在启用 enforceWorkspace 时校验最终目标位于工作空间边界内。相机来源（EyeToHand/EyeInHand）的位姿必须绑定把位姿送入目标坐标系的标定/变换资产依据（transformAsset，或 calibrationAsset+calibrationVersion，可选有效期）；无依据时生成前拒绝。',
};

export const parameterDescriptions: Record<string, string> = {
  'robot.executeTarget.timeoutMs': '动作超时（毫秒）：等待机器人到位信号的最长时间。',
  'robot.executeTarget.maxRetries': '失败重试次数：超时或未到位时最多重试几次。',
  'robot.executeTarget.retryDelayMs': '重试间隔（毫秒）：两次重试之间的等待时间。',
  'robot.executeTarget.waitForInPosition': '等待机器人到位信号后才继续下一步；关闭则发出指令即通过。',
  'robot.executeTarget.autoAck': '自动应答握手确认：关闭时需要 PLC 侧参与确认握手。',
  'robot.currentPose.robotId': '机器人 ID（非空，≤128）。',
  'robot.currentPose.autoConnect': '默认关闭：读取位姿不应在生产中建立运动连接；仅只读诊断需要连接时开启。',
  'robot.currentPose.maxDataAgeMs': '描述符/位姿时间戳缺失、超前或超过该毫秒数时失败；0 关闭年龄门限，但仍校验时间戳有效。',
  'robot.currentPose.maxPoseAgeMs': '位姿快照的独立年龄门限；0 继承 Max Data Age。握手新鲜度单独检查。',
  'robot.currentPose.maxHandshakeAgeMs': '握手信号的独立年龄门限；0 继承 Max Data Age。多次读取间指令号与握手时间戳不得倒退。',
  'robot.currentPose.timeoutMs': '读取机器人位姿的总超时时间（毫秒，含重试）。',
  'robot.currentPose.retryPolicy': '读取机器人位姿时遇到瞬时适配器连接/读取故障的重试策略。',
  'robot.currentPose.requireInPosition': '机器人未上报 InPosition 时节点失败。',
  'robot.currentPose.requireNoError': '机器人上报握手/设备错误时节点失败。',
  'robot.j4TcpCompensation.tcpOffsetX': 'TCP 相对 J4 回转中心的 X 偏置。',
  'robot.j4TcpCompensation.tcpOffsetY': 'TCP 相对 J4 回转中心的 Y 偏置。',
  'robot.j4TcpCompensation.j4PivotOffsetX': 'J4 枢轴 X 偏置（与目标同帧/单位）。',
  'robot.j4TcpCompensation.j4PivotOffsetY': 'J4 枢轴 Y 偏置（与目标同帧/单位）。',
  'robot.j4TcpCompensation.angleZeroOffsetDeg': '补偿前叠加到期望 TCP 转角的零偏（度）；反向变换时从指令角中减去。',
  'robot.guidance2d.robot': '目标所面向的机器人标识。执行注册表可用时必须能解析到已注册的 id/名称/厂商/型号。',
  'robot.guidance2d.robotId': '可选的已注册机器人 ID；优先于自由文本 Robot，并把规范 ID 写入目标。',
  'robot.guidance2d.poseSource': '输入位姿来源声明，必须显式选择（guidanceMode 不能自我证明），且需与 guidanceMode 匹配（RobotFrame 仅用于 Manual）。',
  'robot.guidance2d.guidanceMode': '偏置应用前输入位姿的解释方式。',
  'robot.guidance2d.expectedFrame': '输入位姿须已解析到的帧；不符拒绝。',
  'robot.guidance2d.offsetX': '目标帧/单位下的 X 偏置。',
  'robot.guidance2d.offsetY': '目标帧/单位下的 Y 偏置。',
  'robot.guidance2d.angleOffsetDeg': '叠加到位姿角的旋转偏置（度）。',
  'robot.guidance2d.maxOffsetDistance': '取料偏移模长超过该值时失败；0 关闭。',
  'robot.guidance2d.enforceWorkspace': '启用后最终 X/Y 必须位于配置矩形内；已注册机器人还要求引导帧/单位与其基坐标/单位一致。',
  'robot.guidance2d.workspaceMinX': '工作空间 X 下限（含），必须小于 X 上限。',
  'robot.guidance2d.workspaceMaxX': '工作空间 X 上限（含），必须大于 X 下限。',
  'robot.guidance2d.workspaceMinY': '工作空间 Y 下限（含），必须小于 Y 上限。',
  'robot.guidance2d.workspaceMaxY': '工作空间 Y 上限（含），必须大于 Y 下限。',
  'robot.guidance2d.calibrationAsset': '产出相机到目标坐标系映射的标定资产 ID。EyeToHand/EyeInHand 来源必须与 calibrationVersion 一起绑定（或改绑 transformAsset），否则生成前拒绝。',
  'robot.guidance2d.calibrationVersion': '标定资产版本；与 calibrationAsset 同时绑定才构成可追溯依据。',
  'robot.guidance2d.calibrationValidUntil': '可选 ISO-8601 过期时间；过期或无法解析的标定在生成目标前拒绝。',
  'robot.guidance2d.transformAsset': '把位姿解析进 expectedFrame 的变换资产（如坐标系树边）。可替代 calibrationAsset+calibrationVersion 作为依据。',
  'robot.j4TcpCompensation.maxEccentricity': 'TCP-枢轴偏心超过该值时失败；0 关闭。',
  'robot.j4TcpCompensation.maxTranslation': '实际应用的 TCP/枢轴平移量超过该值时失败；0 关闭。',
  'robot.j4TcpCompensation.calibrationAsset': '产生 TCP/枢轴/零偏的标定资产 ID；任一偏置非零时必填。',
  'robot.j4TcpCompensation.calibrationVersion': '标定资产版本；任一偏置非零时必填。',
  'robot.j4TcpCompensation.calibrationValidUntil': '可选有效期时间戳；过期或无法解析会在补偿前失败。',
  'robot.j4TcpCompensation.offsetFrame': '所有 TCP/J4 偏置的坐标系；留空继承目标坐标系，不匹配则拒绝。',
  'robot.j4TcpCompensation.offsetUnit': '所有 TCP/J4 偏置的长度单位；留空继承目标单位，不匹配则拒绝。',
  'robot.j4TcpCompensation.compensationMode': 'tcpToPivot：期望 TCP→J4 枢轴指令；pivotToTcp：精确逆变换并减去零偏恢复 TCP 角。',
  'robot.currentPose.expectedFrame': '非空时要求上报位姿帧名精确匹配。',
  'robot.j4TcpCompensation.handedness': 'J4 旋转映射到 TCP 偏置时的坐标系约定。',
  'robot.j4TcpCompensation.outputMode': '输出完整补偿位姿或仅增量。',
  'robot.currentPose.requireFinite': '拒绝驱动返回的非有限位姿分量。',
  'robot.currentPose.maxAgeMs': '位姿时间戳陈旧超过该毫秒数时失败；0 关闭。',
  'robot.currentPose.frame': '驱动未提供帧名时写入诊断的可选帧标签。',
  'robot.currentPose.unit': '平移分量在诊断中的单位标注。',
  'robot.guidance2d.requireFinite': '拒绝非有限引导输出。',
  'robot.guidance2d.maxTranslation': '引导平移模长超过该值时失败；0 关闭。',
  'robot.executeTarget.requireFinite': '拒绝非有限目标位姿分量。',
  'robot.j4TcpCompensation.requireFinite': '拒绝非有限 J4/TCP 补偿输入。',
  'robot.executeTarget.robotId': '机器人设备标识。',
  'robot.executeTarget.action': '机器人运动/动作动词。',
  'robot.executeTarget.allowSimulatedRobot': '默认关闭：向仿真适配器派发运动会在触达驱动前失败。只在明确的调试工位开启；生产配方必须驱动真实硬件。',
  'robot.executeTarget.enforceWorkspace': '启用后，目标必须使用机器人基坐标系与机器人单位，且 X/Y 位于配置矩形内，否则在派发前失败。',
  'robot.executeTarget.workspaceMinX': '机器人基坐标/单位下的 X 下限（含）。必须小于 X 上限。',
  'robot.executeTarget.workspaceMaxX': '机器人基坐标/单位下的 X 上限（含）。必须大于 X 下限。',
  'robot.executeTarget.workspaceMinY': '机器人基坐标/单位下的 Y 下限（含）。必须小于 Y 上限。',
  'robot.executeTarget.workspaceMaxY': '机器人基坐标/单位下的 Y 上限（含）。必须大于 Y 下限。',
  'robot.executeTarget.autoConnect': '需要时自动连接设备/机器人。',
  'robot.j4TcpCompensation.angleUnit': '统一角度单位：target.RDeg 与 angleZeroOffsetDeg 一律使用度（deg）；隐式按弧度重解释会被拒绝。',
  'robot.j4TcpCompensation.maxAngleDeg': '原始指令角幅值的可选门限，0 为关闭。',
  'robot.guidance2d.frame': '写入诊断的可选坐标系标签。',
  "robot.guidance2d.offsetUnit": "执行器读取该参数，用于调优与追溯。原文：Unit of offsetX/offsetY. Empty inherits the input pose unit; a non-empty mismatch is rejected instead of mixing units.",
};

export const statusNames: Record<string, string> = {
};
