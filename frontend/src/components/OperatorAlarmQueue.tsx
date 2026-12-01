import { useState } from 'react';
import { Alert, Button, Tag } from 'antd';
import type { AlarmRecord } from '../types';
import { apiFetch } from '../apiClient';
import { responseErrorMessage } from '../apiErrors';
import { alarms } from '../endpoints';
import { alarmGuidance, localizeAlarmGuidance } from '../alarmGuidance';
import { alarmText, type AlarmText } from '../alarmText';
import { useI18n } from '../i18n/provider';
import { useProductionPoll } from '../useProductionPoll';

const queueSize = 3;
const severityKeys = {
  Critical: 'severityCritical',
  Error: 'severityError',
  Warning: 'severityWarning',
  Info: 'severityInfo'
} as const;

async function readPendingAlarms(signal: AbortSignal, copy: AlarmText, stationId?: string) {
  const response = await apiFetch(alarms.page(0, queueSize, 'pending', stationId), { signal });
  if (!response.ok) throw new Error(await responseErrorMessage(response, copy.queueReadFailed));
  const data: unknown = await response.json();
  if (!Array.isArray(data) || !data.every((record) => record && typeof record.id === 'string'
    && typeof record.message === 'string' && typeof record.severity === 'string' && typeof record.code === 'string'
    && typeof record.raisedAt === 'string' && record.active === true && record.acknowledged === false)) {
    throw new Error(copy.queueInvalid);
  }
  return (data as AlarmRecord[]).slice(0, queueSize);
}

export default function OperatorAlarmQueue({ onAcknowledge, busy, stationId }: {
  onAcknowledge: (alarmId: string) => Promise<{ ok: boolean }>;
  busy: ReadonlySet<string>;
  stationId?: string;
}) {
  const { lang, dateLocale } = useI18n();
  const copy = alarmText(lang);
  const { data, error, refreshing, refresh } = useProductionPoll((signal) => readPendingAlarms(signal, copy, stationId));
  const [hidden, setHidden] = useState<string[]>([]);
  const visible = data?.filter((alarm) => (!refreshing && !error) || !hidden.includes(alarm.id)) ?? [];
  if (visible.length === 0 && !error) return null;

  return <section className="operator-alarm-queue" aria-label={copy.queueTitle}>
    <h3>{copy.queueTitle}</h3>
    {error && <Alert type="warning" showIcon title={copy.queueUnverified} description={error}
      action={<Button size="small" loading={refreshing} onClick={refresh}>{copy.retryRead}</Button>} />}
    {visible.length > 0 && <ul>
      {visible.map((alarm) => {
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
          <Button aria-label={copy.ackAria(alarm.message)} title={copy.ackHint}
            disabled={Boolean(error) || refreshing}
            loading={busy.has('ack:' + alarm.id)} onClick={() => {
              void onAcknowledge(alarm.id).then((result) => {
                if (result.ok) setHidden((previous) => [...previous, alarm.id].slice(-queueSize));
                refresh();
              });
            }}>{copy.ack}</Button>
        </li>;
      })}
    </ul>}
  </section>;
}
