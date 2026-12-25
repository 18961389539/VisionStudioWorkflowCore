import { Descriptions, Space, Table, Tag, Radio, Typography, Button, Popconfirm, Alert } from 'antd';
import type { AlarmRecord, ProductionRuntimeStatus } from '../domain/types';
import { alarmGuidance, canUndoAck, localizeAlarmGuidance } from '../domain/alarmGuidance';
import type { alarmText } from '../domain/alarmText';
import { localizeStatus, type MessageKey } from '../i18n';
import { ALARM_PAGE_SIZE } from '../hooks/useProductionMonitor';
import { severityLabelKeys } from './productionPanelSupport';
import type { Lang } from '../i18n/lang';

export function ProductionMonitorTab({
  status,
  statusFresh,
  locked,
  stateDetail,
  locale,
  t
}: {
  status?: ProductionRuntimeStatus;
  statusFresh: boolean;
  locked: boolean;
  stateDetail: string;
  locale: string;
  t: (key: MessageKey, params?: Record<string, string | number>) => string;
}) {
  return (
    <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
      <Alert
        type={locked ? 'warning' : 'info'}
        showIcon
        title={statusFresh && locked ? t('production.monitor.lockedTo', { jobId: status?.jobId ?? '-', version: status?.lockedJobVersion ?? '-' }) : stateDetail}
        description={locked ? t('production.monitor.lockedDescription', {
          workflow: status?.lockedWorkflowHash ?? '-',
          dependency: status?.lockedDependencyManifestHash?.slice(0, 12) ?? '-'
        }) : t('production.monitor.lockHint')}
      />

      {status?.ptpGuard?.enabled && (
        <Alert
          type={status.ptpGuard.healthy ? 'success' : 'error'}
          showIcon
          title={t('production.monitor.ptpTitle', { state: status.ptpGuard.healthy ? t('production.value.normal') : t('production.value.blockedFault') })}
          description={status.ptpGuard.summary ?? t('production.monitor.guardGroups', { count: status.ptpGuard.groups.length })}
        />
      )}

      {status?.synchronizationGuard?.enabled && (
        <Alert
          type={status.synchronizationGuard.healthy ? 'success' : status.synchronizationGuard.liveRecoverableOnly ? 'warning' : 'error'}
          showIcon
          title={t('production.monitor.syncTitle', {
            state: status.synchronizationGuard.healthy ? t('production.value.normal')
              : status.synchronizationGuard.liveRecoverableOnly ? t('production.value.recoverable') : t('production.value.degradedFault')
          })}
          description={status.synchronizationGuard.summary ?? t('production.monitor.syncGroups', { count: status.synchronizationGuard.groups.length })}
        />
      )}

      <Descriptions bordered size="small" column={4}>
        <Descriptions.Item label={t('production.desc.startedAt')}>{status?.startedAt ? new Date(status.startedAt).toLocaleString(locale) : '-'}</Descriptions.Item>
        <Descriptions.Item label={t('production.desc.lastCycle')}>{status?.lastCycleAt ? new Date(status.lastCycleAt).toLocaleString(locale) : '-'}</Descriptions.Item>
        <Descriptions.Item label={t('production.desc.errorCount')}>{status?.errorCount ?? 0}</Descriptions.Item>
        <Descriptions.Item label={t('production.desc.watchdogTrips')}>{status?.watchdogTrips ?? 0}</Descriptions.Item>
        <Descriptions.Item label={t('production.desc.consecutiveFailures')}>{status?.consecutiveFailures ?? 0}</Descriptions.Item>
        <Descriptions.Item label={t('production.desc.lastDisposition')}>{localizeStatus(status?.lastDisposition) ?? '-'}</Descriptions.Item>
        <Descriptions.Item label={t('production.desc.ptpGroups')}>{status?.ptpGuard?.groups?.length ?? 0}</Descriptions.Item>
        <Descriptions.Item label={t('production.desc.syncGroups')}>{status?.synchronizationGuard?.groups?.length ?? 0}</Descriptions.Item>
      </Descriptions>

      {status?.ptpGuard?.enabled && status.ptpGuard.groups.length > 0 && (
        <>
          <div className="panel-title">{t('production.monitor.ptpSection')}</div>
          <Table
            size="small" rowKey="groupId" pagination={false} dataSource={status.ptpGuard.groups}
            columns={[
              { title: t('production.col.group'), dataIndex: 'groupName' },
              { title: t('production.col.status'), width: 90, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['ptpGuard']>['groups'][number]) => <Tag color={g.healthy ? 'green' : 'red'}>{g.healthy ? t('production.value.normal') : t('production.value.fault')}</Tag> },
              { title: t('production.col.samples'), width: 95, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['ptpGuard']>['groups'][number]) => `${g.evidenceRuns}/${g.windowRuns}` },
              { title: t('production.col.readyRate'), width: 90, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['ptpGuard']>['groups'][number]) => g.ptpReadyRate == null ? '-' : `${(g.ptpReadyRate * 100).toFixed(1)}%` },
              { title: t('production.col.p95Offset'), width: 120, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['ptpGuard']>['groups'][number]) => g.p95MaxAbsOffsetNs == null ? '-' : `${g.p95MaxAbsOffsetNs.toFixed(0)} ns` },
              { title: t('production.col.masterClockChanges'), dataIndex: 'masterClockChanges', width: 115 },
              { title: t('production.col.reason'), dataIndex: 'reason' }
            ]}
          />
        </>
      )}

      {status?.synchronizationGuard?.enabled && status.synchronizationGuard.groups.length > 0 && (
        <>
          <div className="panel-title">{t('production.monitor.syncSection')}</div>
          <Table
            size="small" rowKey="groupId" pagination={false} dataSource={status.synchronizationGuard.groups}
            columns={[
              { title: t('production.col.group'), dataIndex: 'groupName' },
              { title: t('production.col.status'), width: 90, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['synchronizationGuard']>['groups'][number]) => <Tag color={g.healthy ? 'green' : g.liveReady ? 'orange' : 'red'}>{g.healthy ? t('production.value.normal') : g.liveReady ? t('production.value.degraded') : t('production.value.offline')}</Tag> },
              { title: t('production.col.completionRate'), width: 100, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['synchronizationGuard']>['groups'][number]) => `${(g.completionRate * 100).toFixed(1)}%` },
              { title: t('production.col.timeoutRate'), width: 90, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['synchronizationGuard']>['groups'][number]) => `${(g.frameTimeoutRate * 100).toFixed(1)}%` },
              { title: t('production.col.actionAckShortfall'), dataIndex: 'actionAckShortfallRuns', width: 90 },
              { title: t('production.col.consecutiveSkew'), dataIndex: 'consecutiveSkewViolations', width: 95 },
              { title: t('production.col.transportEvidence'), width: 135, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['synchronizationGuard']>['groups'][number]) => g.transport ? <Tag color={g.transport.evidenceMode === 'vendor-native' ? 'green' : g.transport.nativeCameras > 0 ? 'gold' : 'default'}>{g.transport.evidenceMode === 'vendor-native' ? t('production.transport.vendorNative') : t('production.transport.sequenceEstimate')}</Tag> : '-' },
              { title: t('production.col.nativeFrameLoss'), width: 100, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['synchronizationGuard']>['groups'][number]) => g.transport?.nativeFrameLossRate == null ? '-' : `${(g.transport.nativeFrameLossRate * 100).toFixed(3)}%` },
              { title: t('production.col.lostResend'), width: 115, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['synchronizationGuard']>['groups'][number]) => g.transport ? `${g.transport.lostPackets + g.transport.failedPackets} / ${g.transport.resendRequests}` : '-' },
              { title: t('production.col.sequenceGapRate'), width: 100, render: (_: unknown, g: NonNullable<ProductionRuntimeStatus['synchronizationGuard']>['groups'][number]) => `${(g.estimatedSequenceGapRate * 100).toFixed(2)}%` },
              { title: t('production.col.reason'), dataIndex: 'reason' }
            ]}
          />
        </>
      )}
    </Space>
  );
}

export function ProductionAlarmsTab({
  alarms,
  alarmTotal,
  alarmPage,
  alarmFilter,
  alarmsLoading,
  alarmsError,
  expandedAlarmIds,
  setExpandedAlarmIds,
  setAlarmPage,
  setAlarmFilter,
  busy,
  acknowledgeAlarm,
  undoAcknowledgeAlarm,
  alarmCopy,
  lang,
  locale,
  t
}: {
  alarms: AlarmRecord[];
  alarmTotal: number;
  alarmPage: number;
  alarmFilter: 'all' | 'active' | 'pending';
  alarmsLoading: boolean;
  alarmsError?: string;
  expandedAlarmIds: string[];
  setExpandedAlarmIds: (updater: string[] | ((previous: string[]) => string[])) => void;
  setAlarmPage: (page: number) => void;
  setAlarmFilter: (filter: 'all' | 'active' | 'pending') => void;
  busy: ReadonlySet<string>;
  acknowledgeAlarm: (id: string) => void;
  undoAcknowledgeAlarm: (id: string) => void;
  alarmCopy: ReturnType<typeof alarmText>;
  lang: Lang;
  locale: string;
  t: (key: MessageKey, params?: Record<string, string | number>) => string;
}) {
  const toggleAlarmGuidance = (id: string) => setExpandedAlarmIds((previous) =>
    previous.includes(id) ? previous.filter((value) => value !== id) : [...previous, id]);

  return (
    <>
      <Radio.Group data-testid="production-alarms-filter" aria-label={t('production.alarms.filter')} value={alarmFilter} onChange={(event) => setAlarmFilter(event.target.value)}>
        <Radio.Button data-testid="production-alarms-filter-all" value="all"><span data-testid="production-alarms-filter-all-btn">{t('production.alarms.filterAll')}</span></Radio.Button>
        <Radio.Button data-testid="production-alarms-filter-active" value="active"><span data-testid="production-alarms-filter-active-btn">{t('production.alarms.filterActive')}</span></Radio.Button>
        <Radio.Button data-testid="production-alarms-filter-pending" value="pending"><span data-testid="production-alarms-filter-pending-btn">{t('production.alarms.filterPending')}</span></Radio.Button>
      </Radio.Group>
      <Typography.Text type="secondary" style={{ display: 'block', marginBottom: 8, fontSize: 12 }}>
        {t('production.alarms.retention')}
      </Typography.Text>
      <Table
        data-testid="production-alarms-table"
        size="small"
        rowKey="id"
        loading={alarmsLoading && alarms.length === 0}
        locale={{ emptyText: <span data-testid="production-alarms-empty">{alarmsError ? t('production.alarms.emptyUnavailable')
          : alarmFilter === 'pending' ? t('production.alarms.emptyPending')
            : alarmFilter === 'active' ? t('production.alarms.emptyActive') : t('production.alarms.empty')}</span> }}
        pagination={{ current: alarmPage, pageSize: ALARM_PAGE_SIZE, total: alarmTotal, showSizeChanger: false, onChange: setAlarmPage }}
        dataSource={alarms}
        expandable={{
          expandedRowKeys: expandedAlarmIds,
          onExpandedRowsChange: (keys) => setExpandedAlarmIds(keys.map(String)),
          expandedRowRender: (alarm: AlarmRecord) => {
            const guidance = localizeAlarmGuidance(alarmGuidance(alarm.code), lang);
            return <div style={{ display: 'grid', gap: 4 }}>
              <div><strong>{alarmCopy.guidanceTitle}</strong>{guidance.action}</div>
              <div><strong>{alarmCopy.guidanceRole}</strong>{guidance.role}</div>
              {alarm.acknowledgedAt && <div className="station-secondary">
                {alarmCopy.ackedAt(new Date(alarm.acknowledgedAt).toLocaleString(locale))}
              </div>}
            </div>;
          }
        }}
        columns={[
          { title: t('production.alarms.col.status'), width: 90, render: (_: unknown, a: AlarmRecord) => <Tag color={a.active ? 'red' : 'green'}>{a.active ? t('production.alarms.active') : t('production.alarms.recovered')}</Tag> },
          { title: t('production.alarms.col.severity'), dataIndex: 'severity', width: 90, render: (v: string) => (severityLabelKeys as Record<string, MessageKey | undefined>)[v] ? t((severityLabelKeys as Record<string, MessageKey>)[v]) : v },
          { title: t('production.alarms.col.code'), dataIndex: 'code', width: 150 },
          { title: t('production.alarms.col.message'), dataIndex: 'message' },
          { title: alarmCopy.colGuidance, width: 104, render: (_: unknown, a: AlarmRecord) => (
            <Button size="small" type="link" aria-expanded={expandedAlarmIds.includes(a.id)} onClick={() => toggleAlarmGuidance(a.id)}>
              {alarmCopy.viewGuidance}
            </Button>
          ) },
          { title: t('production.alarms.col.lastRaised'), width: 180, render: (_: unknown, a: AlarmRecord) => new Date(a.lastRaisedAt ?? a.raisedAt).toLocaleString(locale) },
          { title: t('production.alarms.col.count'), dataIndex: 'occurrenceCount', width: 72, render: (value: AlarmRecord['occurrenceCount']) => value ?? 1 },
          { title: t('production.alarms.col.ack'), width: 190, render: (_: unknown, a: AlarmRecord) => a.acknowledged ? (
            <Space size={4} wrap>
              <Tag data-testid={`production-alarm-acked-${a.id}`}>{t('production.alarms.acked')}</Tag>
              {a.acknowledgedAt && <span className="station-secondary">
                {alarmCopy.ackedAt(new Date(a.acknowledgedAt).toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit' }))}
              </span>}
              {canUndoAck(a) && <Popconfirm title={alarmCopy.undoAckTitle} description={alarmCopy.undoAckBody}
                okText={alarmCopy.undoAckConfirm} cancelText={t('production.action.cancel')}
                onConfirm={() => undoAcknowledgeAlarm(a.id)}>
                <Button data-testid={`production-alarm-unack-${a.id}`} size="small" type="link" loading={busy.has(`unack:${a.id}`)}>{alarmCopy.undoAck}</Button>
              </Popconfirm>}
            </Space>
          ) : <Button data-testid={`production-alarm-ack-${a.id}`} size="small" title={alarmCopy.ackHint} loading={busy.has(`ack:${a.id}`)}
            onClick={() => acknowledgeAlarm(a.id)}>{t('production.alarms.ack')}</Button> }
        ]}
      />
    </>
  );
}
