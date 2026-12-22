import { Button, Empty, Tag } from 'antd';
import type { AlarmRecord } from '../../domain/types';
import { alarmGuidance, localizeAlarmGuidance } from '../../domain/alarmGuidance';
import { useI18n } from '../../i18n/provider';
import type { OperatorConsoleSnapshot } from './productionConsole';

const severityColor: Record<string, string> = {
  Critical: 'red',
  Error: 'volcano',
  Warning: 'orange',
  Info: 'blue',
};

const text = (zh: string, en: string) => ({ zh, en });

const severityLabel: Record<string, { zh: string; en: string }> = {
  Critical: text('严重', 'Critical'),
  Error: text('错误', 'Error'),
  Warning: text('警告', 'Warning'),
  Info: text('信息', 'Info'),
};

function AlarmItem({ alarm, busy, onAck }: {
  alarm: AlarmRecord;
  busy?: boolean;
  onAck?: (id: string) => void;
}) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const guidance = localizeAlarmGuidance(alarmGuidance(alarm.code), lang);
  const severity = severityLabel[alarm.severity]?.[lang] ?? alarm.severity;
  return <li className="production-alarm-item" data-severity={alarm.severity}>
    <div className="production-alarm-head">
      <Tag color={severityColor[alarm.severity] ?? 'default'}>{severity}</Tag>
      <strong>{alarm.code}</strong>
      {alarm.acknowledged && <Tag>{text('已确认', 'Acknowledged')}</Tag>}
      <span className="production-muted">
        {new Date(alarm.lastRaisedAt ?? alarm.raisedAt).toLocaleTimeString(dateLocale)}
      </span>
      {!alarm.acknowledged && onAck && <Button size="small" loading={busy}
        onClick={() => onAck(alarm.id)}>{text('确认', 'Acknowledge')}</Button>}
    </div>
    <div className="production-alarm-message">
      <b>{text('原因', 'Cause')}</b>{alarm.message}
    </div>
    <div className="production-alarm-guidance">
      <span><b>{text('处理建议', 'Action')}</b>{guidance.action}</span>
      <span><b>{text('责任角色', 'Responsible')}</b>{guidance.role}</span>
    </div>
  </li>;
}

export function AlarmPanel({ snapshot, onAck, busyId }: {
  snapshot: OperatorConsoleSnapshot;
  onAck?: (id: string) => void;
  busyId?: string;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const alarms = snapshot.activeAlarms.slice(0, 8);
  return <section className="production-card production-alarm-card">
    <header className="production-card-head">
      <h3>{text('报警', 'Alarms')}</h3>
      <span className="production-muted">
        {text('活动', 'Active')} {snapshot.alarmSummary.activeCount} ·
        {text('待确认', 'Pending')} {snapshot.alarmSummary.pendingCount}
      </span>
    </header>
    {alarms.length === 0
      ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
        description={text('当前无活动报警。', 'No active alarms.')} />
      : <ul className="production-alarm-list">
        {alarms.map((alarm) => <AlarmItem key={alarm.id} alarm={alarm}
          busy={busyId === alarm.id} onAck={onAck} />)}
      </ul>}
    {snapshot.alarmSummary.activeCount > alarms.length && <div className="production-muted">
      {text(`仅显示最近 ${alarms.length} 条，共 ${snapshot.alarmSummary.activeCount} 条。`,
        `Showing latest ${alarms.length} of ${snapshot.alarmSummary.activeCount}.`)}
    </div>}
  </section>;
}
