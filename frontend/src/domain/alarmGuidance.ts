/**
 * 告警处置建议（2026-12-01）。
 *
 * 告警表此前只有代码和英文运行消息，操作员看到 `PROD-FAULTED` 仍不知道下一步做什么。
 * 这里按告警代码给出"处置建议 + 责任角色"，未知代码按前缀回落到通用建议，
 * 保证任何一条告警都能直接回答"现在该做什么、找谁"。
 *
 * 文案与组件同块懒加载（ProductionPanel / OperatorAlarmQueue），不进入首屏词表；
 * 用 `text(zh, en)` 内联双语，英文模式不回落中文。
 */
import type { Lang } from '../i18n';

export type Bilingual = { zh: string; en: string };
export type AlarmGuidance = { action: Bilingual; role: Bilingual };

const text = (zh: string, en: string): Bilingual => ({ zh, en });

/** 误确认撤销窗口：只允许确认后 2 分钟内撤销，避免事后改写历史确认记录。 */
export const ACK_UNDO_WINDOW_MS = 2 * 60_000;

const role = {
  operator: text('操作员', 'Operator'),
  equipment: text('设备工程师', 'Equipment engineer'),
  process: text('工艺工程师', 'Process engineer'),
  it: text('IT 运维', 'IT operations'),
  operatorAndEquipment: text('操作员 + 设备工程师', 'Operator + equipment engineer')
};

const fallback: AlarmGuidance = {
  action: text('记录告警代码与发生时间，先确认设备与人员安全，再联系设备工程师处理。', 'Record the alarm code and time, confirm equipment and personnel safety, then contact the equipment engineer.'),
  role: role.operatorAndEquipment
};

const syncGeneric: AlarmGuidance = {
  action: text('多相机同步异常。检查触发线、交换机、相机状态与时间同步。', 'Multi-camera synchronization error. Check trigger wiring, the switch, camera state, and time synchronization.'),
  role: role.equipment
};
const ptpGeneric: AlarmGuidance = {
  action: text('PTP 时间同步异常。检查主时钟、交换机与相机 PTP 配置。', 'PTP time synchronization error. Check the master clock, switch, and camera PTP settings.'),
  role: role.equipment
};
const storageGeneric: AlarmGuidance = {
  action: text('存储容量告警。清理旧数据或扩容，并确认留证仍可写入。', 'Storage capacity alarm. Clean up old data or expand storage, and confirm traces can still be written.'),
  role: role.it
};
const prodGeneric: AlarmGuidance = {
  action: text('产线运行异常。先确认设备与人员安全，再查看告警详情与最近一次追溯，联系设备工程师处理。', 'Production runtime error. Confirm equipment and personnel safety, review alarm details and the latest trace, and contact the equipment engineer.'),
  role: role.equipment
};

/** 与后端 `AlarmStore.RaiseAsync` 的代码一一对应；新增代码时同步补在这里。 */
const exact: Record<string, AlarmGuidance> = {
  'PROD-FAULTED': {
    action: text('产线已进入故障保护。先确认设备与人员安全，再查看最近失败节点与相机触发；排除后执行恢复，并观察连续运行是否稳定。', 'Production entered fault protection. Confirm equipment and personnel safety, inspect the last failed node and camera trigger, then recover and verify stable cycles.'),
    role: role.operatorAndEquipment
  },
  'PROD-START': {
    action: text('启动失败。检查配方是否已发布并通过验证、设备是否在线、依赖清单是否一致，修正后重新启动。', 'Start failed. Check that the recipe is published and validated, devices are online, and the dependency manifest matches; fix and start again.'),
    role: role.equipment
  },
  'PROD-RUNTIME': {
    action: text('运行时异常。先停止产线，保留错误信息与运行 ID，联系设备工程师排查后再恢复。', 'Runtime exception. Stop production, keep the error message and run ID, and contact the equipment engineer before recovering.'),
    role: role.equipment
  },
  'PROD-RUN-FAILURE': {
    action: text('单个周期失败。打开最近一次运行的失败节点与追溯图；偶发可继续观察，连续失败需停机排查。', 'One cycle failed. Open the failed node and trace of the latest run; observe sporadic failures but stop and investigate repeated ones.'),
    role: role.operatorAndEquipment
  },
  'PROD-WATCHDOG': {
    action: text('周期超时（看门狗触发）。检查相机触发、PLC 节拍与网络延迟，确认无卡死后恢复。', 'Cycle watchdog timeout. Check camera trigger, PLC cycle timing, and network latency; recover only after confirming nothing is stuck.'),
    role: role.equipment
  },
  'PROD-STOP-TIMEOUT': {
    action: text('停机超时。确认设备是否仍在动作；必要时断开使能并联系设备工程师，禁止直接重启。', 'Stop timeout. Check whether equipment is still moving; disable drives if needed and contact the equipment engineer. Do not restart directly.'),
    role: role.equipment
  },
  'PROD-TRACE-TIMEOUT': {
    action: text('留证写入超时。检查数据盘空间与磁盘 IO，清理或扩容后确认追溯可用。', 'Trace write timeout. Check data disk space and I/O; clean up or expand storage, then verify traceability is available.'),
    role: role.it
  },
  'PROD-RECOVERY-BUDGET': {
    action: text('自动恢复次数已耗尽。需人工定位根因（相机、触发、网络、配方）后手动恢复，不要反复重启。', 'Automatic recovery attempts are exhausted. Find the root cause (camera, trigger, network, recipe) before manual recovery; do not restart repeatedly.'),
    role: role.equipment
  },
  'PROD-DEPENDENCY-DRIFT': {
    action: text('运行时依赖发生变化。停止产线，核对依赖清单并按流程重新发布或校验配方。', 'Runtime dependencies changed. Stop production, review the dependency manifest, and republish or revalidate the recipe.'),
    role: role.process
  },
  'PROD-SYNC-RECOVERING': {
    action: text('多相机同步正在恢复。观察是否自行恢复；持续出现时检查触发线与交换机。', 'Multi-camera synchronization is recovering. Watch for automatic recovery; if it persists, check trigger wiring and the switch.'),
    role: role.equipment
  },
  'PROD-SYNC-CAMERA-NOT-READY': {
    action: text('同步组内有相机未就绪。检查相机供电、连接与采集状态，必要时重新打开相机。', 'A camera in the sync group is not ready. Check camera power, connection, and acquisition state; reopen the camera if needed.'),
    role: role.equipment
  },
  'PROD-SYNC-ACTION': {
    action: text('动作命令未按预期覆盖全部相机。检查触发广播、相机时间同步与网络分组。', 'The action command did not reach every camera. Check trigger broadcast, camera time synchronization, and network grouping.'),
    role: role.equipment
  },
  'PROD-SYNC-ACTION-ACK': {
    action: text('动作命令确认数量不足。检查相机是否收到触发、是否掉线或时间窗过窄。', 'Fewer cameras acknowledged the action command. Check whether cameras received the trigger, dropped offline, or the time window is too narrow.'),
    role: role.equipment
  },
  'PROD-SYNC-FRAME-TIMEOUT': {
    action: text('等待同步帧超时。检查相机触发与网络延迟，确认没有相机卡死。', 'Timed out waiting for synchronized frames. Check camera triggers and network latency, and confirm no camera is stuck.'),
    role: role.equipment
  },
  'PROD-SYNC-FRAME-LOSS': {
    action: text('同步帧丢失。检查网线、交换机负载与相机丢包统计。', 'Synchronized frames were lost. Check cabling, switch load, and camera packet-loss counters.'),
    role: role.equipment
  },
  'PROD-SYNC-SKEW': {
    action: text('相机间时间偏差超限。检查 PTP 主时钟与交换机时间同步状态。', 'Camera time skew exceeded the limit. Check the PTP master clock and switch time synchronization.'),
    role: role.equipment
  },
  'PROD-SYNC-TRANSPORT': {
    action: text('同步传输异常。检查网卡、交换机端口与相机连接。', 'Synchronization transport error. Check the network adapter, switch ports, and camera connections.'),
    role: role.equipment
  },
  'PROD-PTP-NOT-READY': {
    action: text('PTP 未就绪。确认主时钟、交换机与相机 PTP 配置，等待同步稳定。', 'PTP is not ready. Verify the master clock, switch, and camera PTP settings, then wait for synchronization.'),
    role: role.equipment
  },
  'PROD-PTP-DRIFT': {
    action: text('PTP 时间漂移超限。检查主时钟稳定性与网络负载，必要时重新同步。', 'PTP drift exceeded the limit. Check master clock stability and network load; resynchronize if needed.'),
    role: role.equipment
  },
  'PROD-PTP-MASTER-CLOCK': {
    action: text('PTP 主时钟发生变化。确认是否为计划切换；非计划变更需停机核对。', 'The PTP master clock changed. Confirm whether the switch was planned; unplanned changes require stopping production for review.'),
    role: role.equipment
  },
  'STORAGE-DISK-CRITICAL': {
    action: text('存储空间严重不足。立即清理旧数据或扩容，避免追溯与留证中断；通知 IT 运维。', 'Storage is critically low. Clean up old data or expand storage immediately to avoid trace gaps; notify IT operations.'),
    role: role.it
  },
  'STORAGE-DISK-WARNING': {
    action: text('存储空间偏低。尽快清理或扩容，并观察剩余空间趋势。', 'Storage is running low. Clean up or expand storage soon, and monitor the remaining-space trend.'),
    role: role.it
  },
  'RUN_COUNTER_PERSIST_DEGRADED': {
    action: text('运行计数持久化降级。检查数据盘权限、空间与数据库状态，联系 IT 运维；恢复前计数可能不准确。', 'Run counter persistence is degraded. Check data disk permissions, space, and database state, and contact IT operations; counters may be inaccurate until recovered.'),
    role: role.it
  }
};

/** 已知错误/告警代码列表：供命令面板检索复用，避免再维护一份会漂移的静态表。 */
export const ALARM_GUIDANCE_CODES = Object.keys(exact);

/** 精确匹配 → 前缀兜底 → 通用建议；大小写与首尾空白不敏感。 */
export function alarmGuidance(code: string): AlarmGuidance {
  const normalized = code.trim().toUpperCase();
  const direct = exact[normalized];
  if (direct) return direct;
  if (normalized.startsWith('PROD-SYNC-')) return syncGeneric;
  if (normalized.startsWith('PROD-PTP-')) return ptpGeneric;
  if (normalized.startsWith('STORAGE-DISK-')) return storageGeneric;
  if (normalized.startsWith('PROD-')) return prodGeneric;
  return fallback;
}

/** 按当前语言取出可直接渲染的两行文字。 */
export function localizeAlarmGuidance(guidance: AlarmGuidance, lang: Lang): { action: string; role: string } {
  return { action: guidance.action[lang], role: guidance.role[lang] };
}

/** 是否仍允许撤销这次确认（窗口由客户端限制，服务端仍按权限接受请求）。 */
export function canUndoAck(
  alarm: { acknowledged: boolean; acknowledgedAt?: string | null },
  now = Date.now()
): boolean {
  if (!alarm.acknowledged || !alarm.acknowledgedAt) return false;
  const acknowledgedAt = Date.parse(alarm.acknowledgedAt);
  if (!Number.isFinite(acknowledgedAt)) return false;
  const elapsed = now - acknowledgedAt;
  return elapsed >= 0 && elapsed <= ACK_UNDO_WINDOW_MS;
}
