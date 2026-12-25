import { useState } from 'react';
import { Button, Empty, Modal, Tag } from 'antd';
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

export function AlarmPanel({ snapshot, onAck, onBatchAck, busyId, batchBusy }: {
  snapshot: OperatorConsoleSnapshot;
  onAck?: (id: string) => void;
  onBatchAck?: (ids: string[]) => void;
  busyId?: string;
  batchBusy?: boolean;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [allOpen, setAllOpen] = useState(false);
  const alarms = snapshot.activeAlarms.slice(0, 8);
  const nonCriticalPendingIds = snapshot.activeAlarms
    .filter((alarm) => !alarm.acknowledged && alarm.severity !== 'Critical')
    .map((alarm) => alarm.id);

  return <section className="production-card production-alarm-card">
    <header className="production-card-head">
      <h3>{text('报警', 'Alarms')}</h3>
      <div className="production-card-head-tools">
        <span className="production-muted">
          {text('活动', 'Active')} {snapshot.alarmSummary.activeCount} ·
          {text('待确认', 'Pending')} {snapshot.alarmSummary.pendingCount}
        </span>
        {onBatchAck && nonCriticalPendingIds.length > 0 && (
          <Button size="small" loading={batchBusy}
            onClick={() => onBatchAck(nonCriticalPendingIds)}>
            {text(`批量确认(${nonCriticalPendingIds.length})`, `Ack non-critical (${nonCriticalPendingIds.length})`)}
          </Button>
        )}
        {snapshot.activeAlarms.length > alarms.length && (
          <Button size="small" type="link" onClick={() => setAllOpen(true)}>
            {text('查看全部', 'View all')}
          </Button>
        )}
      </div>
    </header>
    {alarms.length === 0
      ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
        description={text('当前无活动报警。', 'No active alarms.')} />
      : <ul className="production-alarm-list">
        {alarms.map((alarm) => <AlarmItem key={alarm.id} alarm={alarm}
          busy={busyId === alarm.id} onAck={onAck} />)}
      </ul>}
    {snapshot.activeAlarms.length > alarms.length && <div className="production-muted" style={{ marginTop: 6 }}>
      {text(`仅显示最近 ${alarms.length} 条，共 ${snapshot.activeAlarms.length} 条。`,
        `Showing latest ${alarms.length} of ${snapshot.activeAlarms.length}.`)}
    </div>}
    <Modal open={allOpen} onCancel={() => setAllOpen(false)} footer={null}
      width="min(760px, calc(100vw - 32px))"
      title={text(`全部活动报警（${snapshot.activeAlarms.length}）`, `All active alarms (${snapshot.activeAlarms.length})`)}>
      <ul className="production-alarm-list" style={{ maxHeight: '65vh' }}>
        {snapshot.activeAlarms.map((alarm) => <AlarmItem key={alarm.id} alarm={alarm}
          busy={busyId === alarm.id} onAck={onAck} />)}
      </ul>
    </Modal>
  </section>;
}
