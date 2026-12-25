import { useEffect, useState } from 'react';
import { Alert, Button, Popconfirm, Tag } from 'antd';
import type { AlarmRecord } from '../domain/types';
import { apiFetch, readJsonResponse } from '../services/apiClient';
import { alarms } from '../services/endpoints';
import { alarmGuidance, canUndoAck, localizeAlarmGuidance } from '../domain/alarmGuidance';
import { alarmText, type AlarmText } from '../domain/alarmText';
import { useI18n } from '../i18n/provider';
import { useProductionPoll } from '../hooks/useProductionPoll';

const initialQueueSize = 3;
const expandedQueueSize = 50;
const severityKeys = {
  Critical: 'severityCritical',
  Error: 'severityError',
  Warning: 'severityWarning',
  Info: 'severityInfo'
} as const;

type PendingPage = { items: AlarmRecord[]; total: number };

async function readPendingAlarms(signal: AbortSignal, copy: AlarmText, stationId: string | undefined, take: number): Promise<PendingPage> {
  const response = await apiFetch(alarms.page(0, take, 'pending', stationId), { signal });
  const data = await readJsonResponse<unknown>(response, { errorLabel: copy.queueReadFailed });
  if (!Array.isArray(data) || !data.every((record) => record && typeof record.id === 'string'
    && typeof record.message === 'string' && typeof record.severity === 'string' && typeof record.code === 'string'
    && typeof record.raisedAt === 'string' && typeof record.active === 'boolean' && typeof record.acknowledged === 'boolean')) {
    throw new Error(copy.queueInvalid);
  }
  const items = (data as AlarmRecord[]).filter((record) => record.active && !record.acknowledged);
  const headerTotal = Number(response.headers?.get('X-Total-Count'));
  return { items: items.slice(0, take), total: Number.isFinite(headerTotal) && headerTotal >= items.length ? headerTotal : items.length };
}

export default function OperatorAlarmQueue({ onAcknowledge, onUndoAcknowledge, busy, stationId, active = true }: {
  onAcknowledge: (alarmId: string) => Promise<{ ok: boolean }>;
  /** 误确认撤销：只在最近 2 分钟内可用。未提供时只显示确认结果，不显示撤销入口。 */
  onUndoAcknowledge?: (alarmId: string) => Promise<{ ok: boolean }>;
  busy: ReadonlySet<string>;
  stationId?: string;
  /** 当前是否仍有待确认告警；为 false 时停止轮询，但保留已确认未过期的撤销入口。 */
  active?: boolean;
}) {
  const { lang, dateLocale } = useI18n();
  const copy = alarmText(lang);
  const [expanded, setExpanded] = useState(false);
  const [hidden, setHidden] = useState<string[]>([]);
  const [recentAcks, setRecentAcks] = useState<AlarmRecord[]>([]);
  const [now, setNow] = useState(() => Date.now());
  const { data, error, refreshing, refresh } = useProductionPoll(
    (signal) => readPendingAlarms(signal, copy, stationId, expanded ? expandedQueueSize : initialQueueSize),
    active
  );

  // 确认窗口结束需要重渲染才能把"撤销"按钮收起来；有最近确认记录时才跑定时器。
  useEffect(() => {
    if (recentAcks.length === 0) return;
    const timer = window.setInterval(() => {
      const current = Date.now();
      setNow(current);
      // 过窗的记录直接移除，避免定时器在无撤销项时继续跑。
      setRecentAcks((previous) => previous.filter((alarm) => canUndoAck(alarm, current)));
    }, 15_000);
    return () => window.clearInterval(timer);
  }, [recentAcks.length]);

  const pending = data?.items ?? [];
  const total = data?.total ?? pending.length;
  const visible = pending.filter((alarm) => !hidden.includes(alarm.id));
  const shown = expanded ? visible : visible.slice(0, initialQueueSize);
  const undoable = recentAcks.filter((alarm) => canUndoAck(alarm, now));

  if (visible.length === 0 && undoable.length === 0 && !error) return null;

  const acknowledge = (alarm: AlarmRecord) => {
    void onAcknowledge(alarm.id).then((result) => {
      if (!result.ok) return;
      setHidden((previous) => [...previous, alarm.id].slice(-expandedQueueSize));
      const acknowledgedAt = new Date().toISOString();
      setRecentAcks((previous) => [
        { ...alarm, acknowledged: true, acknowledgedAt },
        ...previous.filter((item) => item.id !== alarm.id)
      ].slice(0, 5));
      setNow(Date.now());
      refresh();
    });
  };

  const undo = (alarmId: string) => {
    if (!onUndoAcknowledge) return;
    void onUndoAcknowledge(alarmId).then((result) => {
      if (!result.ok) return;
      setRecentAcks((previous) => previous.filter((item) => item.id !== alarmId));
      setHidden((previous) => previous.filter((id) => id !== alarmId));
      refresh();
    });
  };

  const hasPending = visible.length > 0 || Boolean(error);
  return <>
    {hasPending && <section className="operator-alarm-queue" data-testid="operator-alarm-queue" aria-label={copy.queueTitle}>
      <h3>{copy.queueTitle}</h3>
      {error && <Alert data-testid="operator-alarm-queue-error" type="warning" showIcon title={copy.queueUnverified} description={error}
        action={<Button data-testid="operator-alarm-queue-retry-btn" size="small" loading={refreshing} onClick={refresh}>{copy.retryRead}</Button>} />}
      {visible.length > 0 && <>
        <ul>
          {shown.map((alarm) => {
            const guidance = localizeAlarmGuidance(alarmGuidance(alarm.code), lang);
            return <li key={alarm.id}>
              <div>
                <div className="operator-alarm-message">
                  <Tag color={alarm.severity === 'Critical' || alarm.severity === 'Error' ? 'red' : 'orange'}>{copy[severityKeys[alarm.severity as keyof typeof severityKeys] ?? 'severityInfo']}</Tag>
                  <strong>{alarm.message}</strong>
                </div>
                <span className="station-secondary">{alarm.code} · {new Date(alarm.lastRaisedAt ?? alarm.raisedAt).toLocaleString(dateLocale)}</span>
                <div className="station-secondary" style={{ marginTop: 2 }}>
                  <div>{copy.guidanceTitle}{guidance.action}</div>
                  <div>{copy.guidanceRole}{guidance.role}</div>
                </div>
              </div>
              <Button data-testid={`operator-alarm-ack-${alarm.id}`} aria-label={copy.ackAria(alarm.message)} title={copy.ackHint}
                disabled={Boolean(error) || refreshing}
                loading={busy.has('ack:' + alarm.id)} onClick={() => acknowledge(alarm)}>{copy.ack}</Button>
            </li>;
          })}
        </ul>
        {(total > initialQueueSize || expanded) && <div className="operator-alarm-queue-more">
          {!expanded && <span className="station-secondary">{copy.queueShowingTop(shown.length, total)}</span>}
          <Button size="small" type="link" onClick={() => { setExpanded((value) => !value); refresh(); }}>
            {expanded ? copy.queueCollapse : copy.queueViewAll(total)}
          </Button>
        </div>}
      </>}
    </section>}
    {undoable.length > 0 && <div className="operator-alarm-recent" role="group" aria-label={copy.recentAcks}>
      <strong>{copy.recentAcks}</strong>
      <ul>
        {undoable.map((alarm) => <li key={alarm.id}>
          <span className="operator-alarm-message">{alarm.message}</span>
          <span className="station-secondary">{alarm.acknowledgedAt
            ? copy.ackedAt(new Date(alarm.acknowledgedAt).toLocaleTimeString(dateLocale, { hour: '2-digit', minute: '2-digit' }))
            : copy.ack}</span>
          {onUndoAcknowledge && <Popconfirm title={copy.undoAckTitle} description={copy.undoAckBody}
            okText={copy.undoAckConfirm} cancelText={copy.cancel}
            onConfirm={() => undo(alarm.id)}>
            <Button size="small" loading={busy.has('unack:' + alarm.id)}>{copy.undoAck}</Button>
          </Popconfirm>}
        </li>)}
      </ul>
    </div>}
  </>;
}
