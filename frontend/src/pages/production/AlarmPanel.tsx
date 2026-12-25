import { useState } from 'react';
import { Alert, Button, Empty, Input, Modal, Popconfirm, Segmented, Spin, Tag } from 'antd';
import type { AlarmRecord } from '../../domain/types';
import { alarmGuidance, localizeAlarmGuidance } from '../../domain/alarmGuidance';
import { useI18n } from '../../i18n/provider';
import { apiJson } from '../../services/apiClient';
import { ai } from '../../services/endpoints';
import type { OperatorConsoleSnapshot } from './productionConsole';

type NotificationChannelKind = 'webhook' | 'dingtalk' | 'wecom' | 'email';
type DraftFormat = 'markdown' | 'plain';

type NotificationSummarizeResponse = {
  summaryId: string;
  rawAlarmCount: number;
  uniqueCodeCount: number;
  highestSeverity: string | number;
  title: string;
  markdownMessage: string;
  plainTextMessage: string;
  keyActions: string[];
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

type AlarmCorrelationGroup = {
  groupId: string;
  groupKey: string;
  clusterReason: string;
  primaryCode: string;
  normalizedSource: string;
  maxSeverity: string;
  rawAlarmCount: number;
  totalOccurrences: number;
  activeCount: number;
  unacknowledgedCount: number;
  firstRaisedAt: string;
  lastRaisedAt: string;
  sampleMessage: string;
  rootCauseSuggestion: string;
  alarmIds: string[];
  codes: string[];
  sources: string[];
};

type AlarmCorrelateResponse = {
  correlationId: string;
  rawAlarmCount: number;
  groupCount: number;
  compressionRatio: number;
  compressionSummary: string;
  groups: AlarmCorrelationGroup[];
  narrative: string;
};

const severityColor: Record<string, string> = {
  Critical: 'red',
  Error: 'volcano',
  Warning: 'orange',
  Info: 'blue',
};

const severityMeta: Record<string, { icon: string; code: string }> = {
  Critical: { icon: '⚠', code: 'P1' },
  Error: { icon: '✕', code: 'P2' },
  Warning: { icon: '!', code: 'P3' },
  Info: { icon: 'i', code: 'P4' },
};

function getSeverityText(severity: string, lang: string): string {
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  switch (severity) {
    case 'Critical':
      return text('严重', 'Critical');
    case 'Error':
      return text('错误', 'Error');
    case 'Warning':
      return text('警告', 'Warning');
    case 'Info':
      return text('信息', 'Info');
    default:
      return severity;
  }
}

function normalizeSeverity(value: string | number | undefined): string {
  if (typeof value === 'string') return value;
  switch (value) {
    case 3:
      return 'Critical';
    case 2:
      return 'Error';
    case 1:
      return 'Warning';
    case 0:
      return 'Info';
    default:
      return String(value ?? 'Info');
  }
}

async function copyDraftText(value: string): Promise<boolean> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(value);
      return true;
    }
  } catch {
    // Fallback when Clipboard API is unavailable or denied.
  }
  try {
    const textarea = document.createElement('textarea');
    textarea.value = value;
    textarea.setAttribute('readonly', '');
    textarea.style.position = 'fixed';
    textarea.style.opacity = '0';
    document.body.appendChild(textarea);
    textarea.select();
    const ok = document.execCommand('copy');
    document.body.removeChild(textarea);
    return ok;
  } catch {
    return false;
  }
}

function AlarmItem({ alarm, busy, onAck }: {
  alarm: AlarmRecord;
  busy?: boolean;
  onAck?: (id: string) => void;
}) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const guidance = localizeAlarmGuidance(alarmGuidance(alarm.code), lang);
  const severityLabels: Record<string, string> = {
    Critical: text('严重', 'Critical'),
    Error: text('错误', 'Error'),
    Warning: text('警告', 'Warning'),
    Info: text('信息', 'Info'),
  };
  const meta = severityMeta[alarm.severity];
  const severityText = severityLabels[alarm.severity] ?? alarm.severity;
  const severityPrefix = meta ? `${meta.icon} [${meta.code}] ` : '';
  return <li className="production-alarm-item" data-severity={alarm.severity}>
    <div className="production-alarm-head">
      <Tag color={severityColor[alarm.severity] ?? 'default'}>
        <span aria-hidden="true">{severityPrefix}</span>
        {severityText}
      </Tag>
      <strong>{alarm.code}</strong>
      <Tag>{alarm.acknowledged ? text('状态：已确认', 'Status: Acknowledged') : text('状态：未确认', 'Status: Unacknowledged')}</Tag>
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
  const [correlateOpen, setCorrelateOpen] = useState(false);
  const [correlateLoading, setCorrelateLoading] = useState(false);
  const [correlateError, setCorrelateError] = useState<string>();
  const [correlateResult, setCorrelateResult] = useState<AlarmCorrelateResponse>();
  const [notifyOpen, setNotifyOpen] = useState(false);
  const [notifyChannel, setNotifyChannel] = useState<NotificationChannelKind>('webhook');
  const [notifyFormat, setNotifyFormat] = useState<DraftFormat>('markdown');
  const [notifyLoading, setNotifyLoading] = useState(false);
  const [notifyError, setNotifyError] = useState<string>();
  const [notifyResult, setNotifyResult] = useState<NotificationSummarizeResponse>();
  const [notifyCopied, setNotifyCopied] = useState(false);
  const alarms = snapshot.activeAlarms.slice(0, 8);
  const nonCriticalPendingIds = snapshot.activeAlarms
    .filter((alarm) => !alarm.acknowledged && alarm.severity !== 'Critical')
    .map((alarm) => alarm.id);

  const fetchNotificationSummary = async (channel: NotificationChannelKind) => {
    setNotifyLoading(true);
    setNotifyError(undefined);
    setNotifyCopied(false);
    try {
      const result = await apiJson<NotificationSummarizeResponse>(ai.notificationsSummarize, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          windowMinutes: 30,
          maxAlarms: 200,
          activeOnly: true,
          channelKind: channel
        }),
        errorLabel: text('AI 告警通知摘要生成失败', 'Failed to generate AI notification summary')
      });
      setNotifyResult(result);
    } catch (reason) {
      setNotifyError(reason instanceof Error ? reason.message : text('AI 告警通知摘要生成失败', 'Failed to generate AI notification summary'));
    } finally {
      setNotifyLoading(false);
    }
  };

  const openNotifyModal = async () => {
    setNotifyOpen(true);
    await fetchNotificationSummary(notifyChannel);
  };

  const handleNotifyChannelChange = (nextChannel: NotificationChannelKind) => {
    setNotifyChannel(nextChannel);
    void fetchNotificationSummary(nextChannel);
  };

  const activeDraftText = notifyResult
    ? (notifyFormat === 'markdown' ? notifyResult.markdownMessage : notifyResult.plainTextMessage)
    : '';

  const handleCopyDraft = async () => {
    if (!activeDraftText) return;
    const ok = await copyDraftText(activeDraftText);
    if (ok) {
      setNotifyCopied(true);
    }
  };

  const openCorrelateModal = async () => {
    setCorrelateOpen(true);
    setCorrelateLoading(true);
    setCorrelateError(undefined);
    try {
      const result = await apiJson<AlarmCorrelateResponse>(ai.operationsAlarmsCorrelate, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ activeOnly: true, maxAlarms: 200, windowMinutes: 15 }),
        errorLabel: text('AI 告警聚合降噪失败', 'Failed to correlate alarms with AI')
      });
      setCorrelateResult(result);
    } catch (reason) {
      setCorrelateError(reason instanceof Error ? reason.message : text('AI 告警聚合降噪失败', 'Failed to correlate alarms with AI'));
    } finally {
      setCorrelateLoading(false);
    }
  };

  return <section className="production-card production-alarm-card">
    <header className="production-card-head">
      <h3>{text('报警', 'Alarms')}</h3>
      <div className="production-card-head-tools">
        <span className="production-muted">
          {text('活动', 'Active')} {snapshot.alarmSummary.activeCount} ·
          {text('待确认', 'Pending')} {snapshot.alarmSummary.pendingCount}
        </span>
        {onBatchAck && nonCriticalPendingIds.length > 0 && (
          <Popconfirm
            title={text(`确认批量确认 ${nonCriticalPendingIds.length} 条非严重告警？`, `Acknowledge ${nonCriticalPendingIds.length} non-critical alarms?`)}
            description={text('仅确认非严重告警，严重告警仍需逐条核对处置。', 'Only non-critical alarms will be acknowledged; critical alarms require individual handling.')}
            okText={text('确认', 'Confirm')}
            cancelText={text('取消', 'Cancel')}
            onConfirm={() => onBatchAck(nonCriticalPendingIds)}
          >
            <Button size="small" loading={batchBusy}>
              {text(`批量确认(${nonCriticalPendingIds.length})`, `Ack non-critical (${nonCriticalPendingIds.length})`)}
            </Button>
          </Popconfirm>
        )}
        <Button size="small" loading={correlateLoading} onClick={() => void openCorrelateModal()}>
          {text('AI 聚合降噪', 'AI Correlate')}
        </Button>
        <Button size="small" loading={notifyLoading} onClick={() => void openNotifyModal()}>
          {text('AI 推送摘要', 'AI Notify Draft')}
        </Button>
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
    <Modal open={correlateOpen} onCancel={() => setCorrelateOpen(false)} footer={null}
      width="min(820px, calc(100vw - 32px))"
      title={text('AI 告警聚合降噪（只读分析）', 'AI Alarm Correlation (Read-only)')}>
      {correlateLoading && <div style={{ padding: '24px 0', textAlign: 'center' }}><Spin /></div>}
      {correlateError && <Alert type="error" showIcon title={correlateError} />}
      {!correlateLoading && !correlateError && correlateResult && (
        <div style={{ display: 'flex', flexDirection: 'column', gap: 12 }}>
          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'center' }}>
            <Tag color="blue">{`${correlateResult.rawAlarmCount} → ${correlateResult.groupCount}`}</Tag>
            <Tag color="green">{text(`压缩率 ${Math.round(correlateResult.compressionRatio * 1000) / 10}%`, `Compression ${Math.round(correlateResult.compressionRatio * 1000) / 10}%`)}</Tag>
            {correlateResult.compressionSummary && <span className="production-muted">{correlateResult.compressionSummary}</span>}
          </div>
          {correlateResult.narrative && (
            <Alert type="info" showIcon title={text('AI 总结', 'AI Summary')} description={correlateResult.narrative} />
          )}
          {correlateResult.groups.length === 0
            ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('暂无可聚合的告警记录。', 'No alarm groups to correlate.')} />
            : (
              <ul className="production-alarm-list" style={{ maxHeight: '55vh' }}>
                {correlateResult.groups.map((group) => (
                  <li key={group.groupId} className="production-alarm-item" data-severity={group.maxSeverity}>
                    <div className="production-alarm-head">
                      <Tag color={severityColor[group.maxSeverity] ?? 'default'}>
                        {severityMeta[group.maxSeverity] ? `${severityMeta[group.maxSeverity].icon} [${severityMeta[group.maxSeverity].code}] ` : ''}
                        {getSeverityText(group.maxSeverity, lang)}
                      </Tag>
                      <strong>{group.primaryCode}</strong>
                      <Tag>{group.normalizedSource}</Tag>
                      <Tag color="processing">{text(`${group.rawAlarmCount} 条`, `${group.rawAlarmCount} raw`)}</Tag>
                    </div>
                    <div className="production-alarm-message">
                      <b>{text('根因建议', 'Root cause')}</b>{group.rootCauseSuggestion}
                    </div>
                  </li>
                ))}
              </ul>
            )}
        </div>
      )}
    </Modal>
    <Modal open={notifyOpen} onCancel={() => setNotifyOpen(false)} footer={null}
      width="min(820px, calc(100vw - 32px))"
      title={text('AI 告警通知聚合摘要（只读草稿）', 'AI Notification Summary (Read-only Draft)')}>
      <div style={{ display: 'flex', flexDirection: 'column', gap: 12 }}>
        <Alert
          type="info"
          showIcon
          title={text(
            '严格只读预览：仅生成去重聚合消息草稿供人工复制，绝不自动外发通知。',
            'Read-only preview: generates a deduplicated draft for manual copy only and never sends external notifications automatically.'
          )}
        />
        <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 8 }}>
          <Segmented
            value={notifyChannel}
            onChange={(value) => handleNotifyChannelChange(value as NotificationChannelKind)}
            options={[
              { label: 'Webhook', value: 'webhook' },
              { label: text('钉钉 (DingTalk)', 'DingTalk'), value: 'dingtalk' },
              { label: text('企业微信 (WeCom)', 'WeCom'), value: 'wecom' },
              { label: text('邮件 (Email)', 'Email'), value: 'email' },
            ]}
          />
          <Segmented
            value={notifyFormat}
            onChange={(value) => {
              setNotifyFormat(value as DraftFormat);
              setNotifyCopied(false);
            }}
            options={[
              { label: 'Markdown', value: 'markdown' },
              { label: text('纯文本', 'Plain Text'), value: 'plain' },
            ]}
          />
        </div>
        {notifyLoading && <div style={{ padding: '24px 0', textAlign: 'center' }}><Spin /></div>}
        {notifyError && <Alert type="error" showIcon title={notifyError} />}
        {!notifyLoading && !notifyError && notifyResult && (
          <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
            <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap', alignItems: 'center' }}>
              {(() => {
                const sev = normalizeSeverity(notifyResult.highestSeverity);
                return (
                  <Tag color={severityColor[sev] ?? 'default'}>
                    {severityMeta[sev] ? `${severityMeta[sev].icon} [${severityMeta[sev].code}] ` : ''}
                    {getSeverityText(sev, lang)}
                  </Tag>
                );
              })()}
              <Tag color="blue">{text(`原始 ${notifyResult.rawAlarmCount} 条`, `${notifyResult.rawAlarmCount} raw`)}</Tag>
              <Tag color="purple">{text(`聚合 ${notifyResult.uniqueCodeCount} 类`, `${notifyResult.uniqueCodeCount} unique`)}</Tag>
              <span className="production-muted">{notifyResult.title}</span>
            </div>
            <Input.TextArea
              readOnly
              value={activeDraftText}
              autoSize={{ minRows: 8, maxRows: 16 }}
              aria-label={text('AI 推送消息草稿', 'AI Notification Draft')}
            />
            <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 8 }}>
              <span className="production-muted">
                {notifyResult.providerId} · {notifyResult.modelVersion}
              </span>
              <Button type="primary" onClick={() => void handleCopyDraft()} disabled={!activeDraftText}>
                {notifyCopied ? text('已复制', 'Copied') : text('一键复制', 'Copy Draft')}
              </Button>
            </div>
          </div>
        )}
      </div>
    </Modal>
  </section>;
}
