/**
 * 告警处置界面的文案（2026-12-01）。
 *
 * 这些文字只被懒加载的生产面板与操作员告警队列使用，放在组件同块可以避免把
 * 十余条告警专用文案塞进首屏词表（bundle 预算按 gzip 计，首屏只增不降会失败）。
 * 用 `text(zh, en)` 内联双语，语言仍由 `useI18n().lang` 决定。
 */
import type { Lang } from '../i18n';

type Bilingual = { zh: string; en: string };
const text = (zh: string, en: string): Bilingual => ({ zh, en });

const entries = {
  queueTitle: text('最近待确认告警', 'Latest pending alarms'),
  queueViewAll: text('查看全部 {count} 条', 'View all {count}'),
  queueCollapse: text('收起', 'Collapse'),
  queueShowingTop: text('当前仅显示最近 {shown} 条，共 {total} 条。', 'Showing the latest {shown} of {total}.'),
  recentAcks: text('最近确认（2 分钟内可撤销）', 'Recently acknowledged (undo within 2 minutes)'),
  severityCritical: text('严重', 'Critical'),
  severityError: text('错误', 'Error'),
  severityWarning: text('警告', 'Warning'),
  severityInfo: text('信息', 'Info'),
  queueReadFailed: text('待确认告警读取失败', 'Pending alarms could not be read'),
  queueInvalid: text('待确认告警响应无效', 'Pending alarm response was invalid'),
  queueUnverified: text('待确认告警尚未核实', 'Pending alarms are unverified'),
  retryRead: text('重试读取', 'Retry'),
  ack: text('确认', 'Acknowledge'),
  cancel: text('取消', 'Cancel'),
  ackAria: text('确认告警 {message}', 'Acknowledge alarm {message}'),
  ackHint: text('确认会记录当前账号与时间，可在审计中追溯', 'Acknowledging records your account and time in the audit trail'),
  ackedAt: text('已确认 {time}', 'Acked {time}'),
  undoAck: text('撤销', 'Undo'),
  undoAckTitle: text('撤销这次确认？', 'Undo this acknowledgement?'),
  undoAckBody: text('撤销后告警会重新回到待确认列表；仅支持确认后 2 分钟内撤销。', 'The alarm returns to Pending; undo is only available for 2 minutes after acknowledgement.'),
  undoAckConfirm: text('撤销确认', 'Undo acknowledgement'),
  colGuidance: text('处置', 'Action'),
  viewGuidance: text('处置建议', 'Suggested action'),
  guidanceTitle: text('处置建议：', 'Suggested action: '),
  guidanceRole: text('责任角色：', 'Responsible: '),
  soundOn: text('声音提醒：开', 'Alarm sound: on'),
  soundOff: text('声音提醒：关', 'Alarm sound: off'),
  soundHint: text('新的严重告警出现时播放提示音；设置仅保存在本浏览器。', 'Play a tone when a new critical alarm appears; this setting is stored only in this browser.'),
  invalidUnackReceipt: text('告警撤销确认回执无效', 'Alarm acknowledgement undo receipt was invalid'),
  alarmUnacked: text('已撤销告警确认', 'Alarm acknowledgement undone')
};

export type AlarmText = ReturnType<typeof alarmText>;

export function alarmText(lang: Lang) {
  const pick = (value: Bilingual) => value[lang];
  return {
    queueTitle: pick(entries.queueTitle),
    queueViewAll: (count: number) => pick(entries.queueViewAll).replace('{count}', String(count)),
    queueCollapse: pick(entries.queueCollapse),
    queueShowingTop: (shown: number, total: number) => pick(entries.queueShowingTop)
      .replace('{shown}', String(shown)).replace('{total}', String(total)),
    recentAcks: pick(entries.recentAcks),
    severityCritical: pick(entries.severityCritical),
    severityError: pick(entries.severityError),
    severityWarning: pick(entries.severityWarning),
    severityInfo: pick(entries.severityInfo),
    queueReadFailed: pick(entries.queueReadFailed),
    queueInvalid: pick(entries.queueInvalid),
    queueUnverified: pick(entries.queueUnverified),
    retryRead: pick(entries.retryRead),
    ack: pick(entries.ack),
    cancel: pick(entries.cancel),
    ackAria: (message: string) => pick(entries.ackAria).replace('{message}', message),
    ackHint: pick(entries.ackHint),
    ackedAt: (time: string) => pick(entries.ackedAt).replace('{time}', time),
    undoAck: pick(entries.undoAck),
    undoAckTitle: pick(entries.undoAckTitle),
    undoAckBody: pick(entries.undoAckBody),
    undoAckConfirm: pick(entries.undoAckConfirm),
    colGuidance: pick(entries.colGuidance),
    viewGuidance: pick(entries.viewGuidance),
    guidanceTitle: pick(entries.guidanceTitle),
    guidanceRole: pick(entries.guidanceRole),
    soundOn: pick(entries.soundOn),
    soundOff: pick(entries.soundOff),
    soundHint: pick(entries.soundHint),
    invalidUnackReceipt: pick(entries.invalidUnackReceipt),
    alarmUnacked: pick(entries.alarmUnacked)
  };
}
