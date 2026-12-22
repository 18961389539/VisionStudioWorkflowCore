# 统一视觉工站握手机制（第 14 项）

## 协议时序

```
PLC/机器人                          VisionStudio 工站握手服务
    │ Trigger + CycleId ───────────────▶│ Ready → Busy（返回 Ack）
    │◀────────────────── Busy + Ack ─────│
    │   （相机采集；超时 RecordCameraTimeout / Poll）
    │ FrameAcquired(CycleId, FrameId) ──▶│ Busy → Inspecting（帧号绑定票据，错帧拒绝）
    │   （执行视觉流程）
    │ CompleteInspection(CycleId, Result)▶│ Inspecting → ResultReady（Done + Result + CycleId）
    │   （写入结果寄存器 / 机器人读取）
    │ MarkResultPublishedToPlc(CycleId)─▶│ ResultReady → AwaitingResultAck
    │ ResultAck(CycleId, ResultId?) ────▶│ AwaitingResultAck → Ready
    │◀──────────────────── Ready ─────────│
```

- 机器人/下游读取当前结果：`ReadResult(CycleId)` 仅当 `CycleId` 等于当前周期且状态为 `ResultReady/AwaitingResultAck` 时返回结果；
  旧 `CycleId` 返回 `STALE_CYCLE` 且 `Result=null`，当前周期之外不会返回结果。
- 实现为纯状态机 `VisionStudio.Engine.Device.VisionStationHandshakeSession`（无设备/文件依赖，可确定性仿真），
  API 层 `StationHandshakeService` 负责按工站隔离、持久化与故障闭合。

## 状态与显式信号

| 状态 | Busy | Ack | Done | Ready | 说明 |
| --- | --- | --- | --- | --- | --- |
| `Ready` | 0 | 0 | 0 | 1（且 Connected） | 可接收新 `CycleId` 触发 |
| `Busy` | 1 | 1 | 0 | 0 | 已接受 Trigger+CycleId；等待相机帧绑定 |
| `Inspecting` | 1 | 1 | 0 | 0 | 帧号已绑定，视觉流程执行中 |
| `ResultReady` | 0 | 1 | 1 | 0 | Done+Result+CycleId 就绪，尚未确认写入 PLC |
| `AwaitingResultAck` | 0 | 1 | 1 | 0 | 已写 PLC/已发布，等待 ResultAck |
| `Faulted` | 0 | 0 | 0 | 0 | 超时/持久化失败等需人工 Reset；保留故障码 |

`Connected=false`（断线或软件重启刚恢复）时所有外部动作返回 `DISCONNECTED`，但不会丢弃当前周期/待确认结果；
`Reconnect()` 返回 `RECONNECTED_RESYNC` 并携带完整快照（状态、CycleId、Done/Result），用于通信恢复后重新确认状态。

## 稳定状态码（节选）

| 场景 | 状态码 | 行为 |
| --- | --- | --- |
| Trigger 受理 | `ACCEPTED_TRIGGER` | Ready→Busy，记录 CycleId 与配方票据 |
| PLC 重复触发同一 CycleId | `DUPLICATE_CYCLE` | 无论 Busy/ResultReady/AwaitingAck/Ready、断线重连或软件重启后均拒绝，不再次执行生产动作 |
| 不同新 CycleId 在周期未关闭时触发 | `CYCLE_IN_PROGRESS` | 不覆盖当前周期，不返回旧结果 |
| 帧号与票据不一致 | `FRAME_MISMATCH` | 保持 Busy，不进入 Inspecting |
| 配方切换后旧配方触发 | `RECIPE_MISMATCH` | 当前周期继续使用其捕获的旧配方完成；新周期必须使用新配方 |
| 相机采集超时（显式或 Poll） | `CAMERA_TIMEOUT` | 生成 `Outcome=ERROR, Code=CAMERA_TIMEOUT` 的 Result 进入 ResultReady，供 PLC 写回并 ACK |
| 流程超时 / 取消 / 异常 | `CYCLE_TIMEOUT` / `CANCELLED` / `EXCEPTION` | 生成对应 ERROR Result，绑定原 CycleId，后续 ACK 关闭周期 |
| 未写 PLC 就 ACK | `PUBLISH_REQUIRED` | 拒绝 ACK，保留结果 |
| 结果写入后 ACK 丢失、重复发布 | `ALREADY_PUBLISHED` | 幂等返回 AwaitingResultAck，保留 Done/Result 供重新确认 |
| ResultId 不匹配 | `RESULT_ID_MISMATCH` | 拒绝 ACK/发布，保留待确认结果 |
| PLC 重启/断线重连后 Resync | `RECONNECTED_RESYNC` / `RESYNCED` | 返回当前状态与待确认 CycleId/Result |
| 旧周期读取结果 | `STALE_CYCLE`（或 `CYCLE_MISMATCH`） | `Result=null`，旧结果绝不会当作新周期结果返回 |
| 已确认周期重复 ACK | `ALREADY_ACKNOWLEDGED` | 幂等接受，状态保持 Ready |
| 结果发布超时 / ACK 超时 | `RESULT_WRITE_TIMEOUT` / `RESULT_ACK_TIMEOUT` | 进入 Faulted，禁止新周期，需操作员核对后 Reset |
| 视觉软件重启时周期未完成 | `SOFTWARE_RESTART` | 恢复时自动生成 ERROR Result 进入 ResultReady（初始断开），避免同一 CycleId 重跑 |
| 持久化失败 | `FAULTED` | 状态机会话立即置 Faulted，阻止静默设备动作 |

## HTTP API 与持久化

基础路径：`/api/station-handshake`（读取用 `StationRead`，控制用 `StationControl`）。

| 方法/路径 | 作用 |
| --- | --- |
| `GET /api/station-handshake` / `GET /{stationId}` | 工站握手视图（含 Poll 超时推进） |
| `POST /{stationId}/trigger` | 提交 `{cycleId, recipeVersion, cameraSerialNumber, expectedFrameId?, partId?}` |
| `POST /{stationId}/frame-acquired` | 绑定采集帧 `{cycleId, frameId}` |
| `POST /{stationId}/complete` | 提交结果 `{cycleId, result:{resultId,outcome,code?,message?,data?,score?}}` |
| `POST /{stationId}/publish` / `ack` | 标记已发布（幂等）/ ResultAck（幂等） |
| `POST /{stationId}/read-result` | 机器人/下游按 `cycleId` 读取当前结果 |
| `POST /{stationId}/fail` / `cancel` / `exception` | 记录显式失败码 |
| `POST /{stationId}/recipe` | 生产中切换配方（仅影响后续周期） |
| `POST /{stationId}/disconnect` / `reconnect` / `resync` | 断线保留现场、重连重同步 |
| `POST /{stationId}/fault` / `reset` | 人工故障置位 / 核对后复位 |

持久化文件默认位于数据根 `runtime/station-handshake-sessions.json`（`StationHandshake:Path` 可覆盖），每次已落地的关键状态变化
原子写入；配置项 `StationHandshake:HistoryCapacity`（默认 16384，可调大以覆盖更长去重窗口）、`CameraTimeoutMs`（默认 5000）、
`CycleTimeoutMs`（默认 30000）、`ResultWriteTimeoutMs`（默认 5000）、`ResultAckTimeoutMs`（默认 10000）。文件损坏时服务拒绝启动
而不是遗忘历史 CycleId。

## 验证结果

- `VisionStationHandshakeTests`：覆盖正常握手、重复触发、旧周期/跨周期结果读取、断线重连/PLC 重启、相机超时/周期超时/
  取消/异常、结果写入成功但 ACK 丢失、软件重启恢复（Busy/Inspecting 与 AwaitingAck 两种快照）、生产中切换配方。
- `VisionStationHandshakeSimulationTests`：确定性模拟 **100,000** 个周期（混合重复触发、断线重连、旧周期读取、重复发布、
  错误/重复 ACK、生产中切换配方），断言无周期错乱、无重复执行、无旧结果泄漏，最终全部回到 Ready。
- `StationHandshakeServiceTests` + `StationHandshakeEndpointTests`：跨进程/重启持久化、损坏文件 fail-closed、HTTP 端点与
  显式状态码。

## 边界

- 该服务是视觉工站的协议状态机与唯一事实源；真实 PLC 线圈/寄存器读写与机器人 RAPID 程序仍由现场适配层/驱动完成，
  适配层应按上表映射信号和状态码并保留 CycleId/ResultId；不提供控制器安全、运动规划或急停替代。
- 视觉软件重启时处于 Busy/Inspecting 的周期不会自动重跑，而是以 `SOFTWARE_RESTART` ERROR 结果等待 ACK；
  如需灰度/重检必须由 PLC 使用新的 CycleId 触发。
- 旧的 `PlcHandshakeSession`（PartId+FrameId+TriggerId 口径）保留给既有单元测试/兼容调用；新工站接入统一使用
  `VisionStationHandshakeSession` 与 `/api/station-handshake`。
