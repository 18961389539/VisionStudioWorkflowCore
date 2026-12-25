import type { MutableRefObject } from 'react';
import { Alert, Button, Form, Input, Modal, Popconfirm, Space, Tag } from 'antd';
import type { FormInstance } from 'antd';
import type { ProductionRuntimeStatus } from '../domain/types';
import { parseProblemMessage } from '../services/apiErrors';
import type { alarmText } from '../domain/alarmText';
import { localizeStatus, type MessageKey } from '../i18n';
import type { DeviceActionPendingState, useProductionMonitor } from '../hooks/useProductionMonitor';
import type { ProductionConfigMerge } from '../hooks/useProductionConfigDraft';
import { ProductionConfigConflict } from './productionPanelSupport';
import ProblemAlert from './ProblemAlert';
import { useNetworkStatus } from '../hooks/useNetworkStatus';
import { reconnectMonitorStream, useMonitorConnectionState } from '../hooks/monitorConnectionStore';
import { ConnectionStatusBanner, SignalRStatusBadge } from './ConnectionStatusBanner';

export type ResolveTarget =
  | { kind: 'production'; pending: DeviceActionPendingState }
  | { kind: 'manual'; runId: string; action: string };

export function ProductionStatusAndGuards({
  status,
  statusFresh,
  state,
  stateColor,
  stateDetail,
  locked,
  jobLabel,
  jobVersion,
  activeTab,
  lastUpdatedAt,
  locale,
  listSeparator,
  startBlockedReason,
  busy,
  dirty,
  conflict,
  configReady,
  configLocked,
  merge,
  operationError,
  errors,
  canReconcile,
  pendingActions,
  resolveOpen,
  setResolveOpen,
  resolveTarget,
  setResolveTarget,
  resolveSubmitting,
  setResolveSubmitting,
  resolveRequest,
  resolveForm,
  resolveActionUrl,
  activeAlarmCount,
  criticalAlarmCount,
  pendingAlarmCount,
  latestActiveMessage,
  criticalGuidance,
  alarmCopy,
  kiosk,
  onStart,
  onStop,
  onRecover,
  onRefresh,
  onCall,
  onAcceptStatus,
  onStaleMerge,
  onViewPendingAlarms,
  t
}: {
  status?: ProductionRuntimeStatus;
  statusFresh: boolean;
  state: string;
  stateColor: string;
  stateDetail: string;
  locked: boolean;
  jobLabel: string;
  jobVersion: number | null;
  activeTab: string;
  lastUpdatedAt?: Date;
  locale: string;
  listSeparator: string;
  startBlockedReason?: string;
  busy: ReadonlySet<string>;
  dirty: boolean;
  conflict: boolean;
  configReady: boolean;
  configLocked: boolean;
  merge?: ProductionConfigMerge;
  operationError?: string;
  errors: ReturnType<typeof useProductionMonitor>['errors'];
  canReconcile: boolean;
  pendingActions?: DeviceActionPendingState;
  resolveOpen: boolean;
  setResolveOpen: (open: boolean) => void;
  resolveTarget: ResolveTarget;
  setResolveTarget: (target: ResolveTarget) => void;
  resolveSubmitting: boolean;
  setResolveSubmitting: (submitting: boolean) => void;
  resolveRequest: MutableRefObject<object | undefined>;
  resolveForm: FormInstance<{ evidence: string; identityEvidence: string; reason?: string }>;
  resolveActionUrl: string;
  activeAlarmCount: number;
  criticalAlarmCount: number;
  pendingAlarmCount: number;
  latestActiveMessage?: string | null;
  criticalGuidance?: { action: string };
  alarmCopy: ReturnType<typeof alarmText>;
  kiosk: boolean;
  onStart: () => void;
  onStop: () => void;
  onRecover: () => void;
  onRefresh: () => void;
  onCall: (options: { url: string; action: string; successMessage: string; body?: unknown; onSuccess?: (data: unknown) => void }) => Promise<{ ok: boolean }>;
  onAcceptStatus: (data: unknown) => void;
  onStaleMerge: () => void;
  onViewPendingAlarms: () => void;
  t: (key: MessageKey, params?: Record<string, string | number>) => string;
}) {
  const network = useNetworkStatus();
  const signalrConnection = useMonitorConnectionState();
  return (
    <>
      <ConnectionStatusBanner
        network={network}
        signalr={signalrConnection}
        stale={false}
        onReconnect={reconnectMonitorStream}
      />
      <div className="production-hero" data-testid="production-hero" data-status-fresh={statusFresh ? 'true' : 'false'}>
        <div className="production-hero-state">
          <Tag data-testid="production-hero-state" color={!status || !statusFresh ? 'default' : stateColor}>{status ? localizeStatus(state) : t('production.hero.reading')}</Tag>
          <span className="production-hero-sub" data-testid="production-hero-detail">{stateDetail}</span>
        </div>
        <div className="production-hero-metrics">
          <div className="production-hero-metric"><b title={jobLabel}>{jobLabel}</b><span>{t('production.hero.jobRecipe')}</span></div>
          <div className="production-hero-metric"><b>{jobVersion != null ? `V${jobVersion}` : '-'}</b><span>{locked ? t('production.hero.runningVersion') : t('production.hero.publishedVersion')}</span></div>
          {activeTab !== 'operator' && <>
            <div className="production-hero-metric"><b>{status?.cycleCount ?? 0}</b><span>{t('production.hero.cycles')}</span></div>
            <div className="production-hero-metric"><b>{status?.okCount ?? 0}</b><span>{t('production.hero.ok')}</span></div>
            <div className="production-hero-metric"><b>{status?.ngCount ?? 0}</b><span>{t('production.hero.ng')}</span></div>
            <div className="production-hero-metric"><b>{(status?.lastDurationMs ?? 0).toFixed(1)}</b><span>{t('production.hero.lastDuration')}</span></div>
          </>}
        </div>
        <span className={`production-hero-updated${!statusFresh ? ' stale' : ''}`} data-testid="production-hero-updated">
          <Space size={6} wrap>
            <SignalRStatusBadge connection={signalrConnection} onReconnect={reconnectMonitorStream} />
            <span>
              {!statusFresh
                ? t('production.hero.stale', {
                  time: lastUpdatedAt?.toLocaleTimeString(locale) ?? '—',
                  error: errors.status ? ` · ${errors.status}` : ''
                })
                : t('production.hero.updatedAt', { time: lastUpdatedAt?.toLocaleTimeString(locale) ?? '-' })}
            </span>
          </Space>
        </span>
      </div>

      <div className="production-actions" data-testid="production-actions">
        <Button data-testid="production-start-btn" type="primary" disabled={Boolean(startBlockedReason) || busy.size > 0} loading={busy.has('start')} onClick={onStart}>{t('production.action.start')}</Button>
        <Popconfirm
          title={t('production.action.stopConfirmTitle')}
          description={t('production.action.stopConfirmBody', { jobId: status?.jobId ?? '-', version: status?.lockedJobVersion ?? '-' })}
          okText={t('production.action.stop')} cancelText={t('production.action.cancel')} okButtonProps={{ danger: true, 'data-testid': 'production-stop-confirm-btn' }}
          onConfirm={onStop}
          disabled={!locked && statusFresh}>
          <Button data-testid="production-stop-btn" danger disabled={!locked && statusFresh} loading={busy.has('stop')}>{t('production.action.stop')}</Button>
        </Popconfirm>
        <Button data-testid="production-recover-btn" disabled={state !== 'Faulted' || !statusFresh || dirty || !configReady || busy.size > 0} loading={busy.has('recover')} onClick={onRecover}>{t('production.action.recover')}</Button>
        {startBlockedReason && <span className="production-actions-hint" data-testid="production-start-blocked-hint">{startBlockedReason}</span>}
      </div>

      {canReconcile && errors.pending && (
        <Alert
          type="warning"
          showIcon
          title={t('production.reconcile.pendingUnavailable')}
          description={t('production.reconcile.pendingUnavailableBody', { error: errors.pending })}
        />
      )}
      {canReconcile && pendingActions && (
        <Alert
          type="error"
          showIcon
          title={t('production.reconcile.pendingTitle')}
          description={
            <Space orientation="vertical" size={4}>
              <span>{t('production.label.reason')}{pendingActions.reason ?? t('production.reconcile.reasonFallback')}{pendingActions.unreadable ? t('production.reconcile.unreadable') : ''}</span>
              {pendingActions.runId && <span>{t('production.reconcile.runLabel')}{pendingActions.runId}</span>}
              {(pendingActions.deviceIds?.length ?? 0) > 0 && <span>{t('production.reconcile.devicesLabel')}{(pendingActions.deviceIds ?? []).join(listSeparator)}</span>}
              {(pendingActions.robotIds?.length ?? 0) > 0 && <span>{t('production.reconcile.robotsLabel')}{(pendingActions.robotIds ?? []).join(listSeparator)}</span>}
              {(pendingActions.manualIntents ?? []).map((intent) => (
                <span key={intent.runId}>
                  {t('production.reconcile.openIntent')}<b>{intent.action}</b>（{intent.state}{intent.closedReason ? ` · ${intent.closedReason}` : ''}）
                  {intent.deviceIds.length > 0 ? t('production.reconcile.deviceSuffix', { ids: intent.deviceIds.join(listSeparator) }) : ''}
                  {intent.robotIds.length > 0 ? t('production.reconcile.robotSuffix', { ids: intent.robotIds.join(listSeparator) }) : ''}
                  {' '}
                  <Button danger size="small" onClick={() => { setResolveTarget({ kind: 'manual', runId: intent.runId, action: intent.action }); setResolveOpen(true); }}>
                    {t('production.reconcile.resolveThis')}
                  </Button>
                </span>
              ))}
              <span>{t('production.reconcile.steps')}</span>
              <Button danger size="small" onClick={() => { setResolveTarget({ kind: 'production', pending: pendingActions }); setResolveOpen(true); }}>{t('production.reconcile.submit')}</Button>
            </Space>
          }
        />
      )}
      <Modal
        open={canReconcile && resolveOpen}
        onCancel={() => { if (!resolveRequest.current) setResolveOpen(false); }}
        closable={!resolveSubmitting} keyboard={!resolveSubmitting} maskClosable={!resolveSubmitting}
        confirmLoading={resolveSubmitting} cancelButtonProps={{ disabled: resolveSubmitting }}
        title={resolveTarget.kind === 'manual' ? t('production.reconcile.manualTitle', { action: resolveTarget.action }) : t('production.reconcile.modalTitle')}
        okText={t('production.reconcile.ok')} cancelText={t('production.action.cancel')}
        okButtonProps={{ danger: true }}
        onOk={async () => {
          if (resolveRequest.current) return;
          const request = {};
          resolveRequest.current = request;
          const owns = () => resolveRequest.current === request;
          setResolveSubmitting(true);
          try {
            const values = await resolveForm.validateFields();
            if (!owns()) return;
            const result = await onCall({ url: resolveActionUrl, action: 'resolve', successMessage: t('production.toast.reconcileSubmitted'), body: {
              runId: resolveTarget.kind === 'production' ? (resolveTarget.pending.runId ?? '') : '',
              manifestHash: resolveTarget.kind === 'production' ? (resolveTarget.pending.manifestHash ?? '') : '',
              deviceIds: resolveTarget.kind === 'production' ? (resolveTarget.pending.deviceIds ?? []) : [],
              robotIds: resolveTarget.kind === 'production' ? (resolveTarget.pending.robotIds ?? []) : [],
              reason: values.reason ?? 'manual reconciliation', evidence: values.evidence,
              deviceIdentityEvidence: values.identityEvidence,
              manualIntentId: resolveTarget.kind === 'manual' ? resolveTarget.runId : null,
            }, onSuccess: onAcceptStatus });
            if (owns() && result.ok) { setResolveOpen(false); resolveForm.resetFields(); }
          } catch { /* 字段校验错误由 Form 显示，后端错误由操作区保留。 */ }
          finally { if (owns()) { resolveRequest.current = undefined; setResolveSubmitting(false); } }
        }}
      >
        <div>{t('production.reconcile.target')}{resolveTarget.kind === 'manual' ? resolveTarget.runId : resolveTarget.pending.runId ?? t('production.reconcile.targetFallback')}</div>
        <Form form={resolveForm} layout="vertical" disabled={resolveSubmitting}>
          <Form.Item name="evidence" label={t('production.reconcile.evidenceLabel')} rules={[{ required: true, message: t('production.reconcile.evidenceRequired') }]}>
            <Input.TextArea rows={3} placeholder={t('production.reconcile.evidencePlaceholder')} />
          </Form.Item>
          <Form.Item name="identityEvidence" label={t('production.reconcile.identityLabel')} rules={[{ required: true, message: t('production.reconcile.identityRequired') }]}>
            <Input.TextArea rows={2} placeholder={t('production.reconcile.identityPlaceholder')} />
          </Form.Item>
          <Form.Item name="reason" label={t('production.reconcile.reasonInputLabel')}>
            <Input placeholder={t('production.reconcile.reasonPlaceholder')} />
          </Form.Item>
        </Form>
      </Modal>
      {state === 'Faulted' && (
        <Alert
          type="error"
          showIcon
          title={status?.consecutiveFailures
            ? t('production.fault.titleWithFailures', { count: status.consecutiveFailures })
            : t('production.fault.title')}
          description={<>
            <div>{t('production.label.reason')}{status?.lastError ?? t('production.fault.reasonFallback')}</div>
            <div>{t('production.fault.nextStep')}</div>
          </>}
        />
      )}
      {operationError && <ProblemAlert title={t('production.alert.operationFailed')} problem={parseProblemMessage(operationError)} />}
      {errors.config && <ProblemAlert type="warning" title={t('production.alert.configUnavailable')} problem={parseProblemMessage(errors.config)} onRetry={onRefresh} />}
      {errors.jobs && <ProblemAlert type="warning" title={t('production.alert.jobsStale')} problem={parseProblemMessage(errors.jobs)} />}
      {errors.alarms && <ProblemAlert type="warning" title={t('production.alert.alarmsStale')} problem={parseProblemMessage(errors.alarms)} />}
      {errors.alarmSummary && <ProblemAlert type="warning" title={t('production.alert.alarmSummaryStale')} problem={parseProblemMessage(errors.alarmSummary)} />}
      {merge && <ProductionConfigConflict key={JSON.stringify(merge.fields)} merge={merge} disabled={configLocked || busy.size > 0}
        onStale={onStaleMerge} />}
      {dirty && !conflict && <Alert type="info" showIcon title={t('production.alert.dirtyTitle')} description={t('production.alert.dirtyBody')} />}
      {status?.ptpGuard?.enabled && !status.ptpGuard.healthy && (
        <Alert type="error" showIcon title={t('production.alert.ptpBlocked')} description={status.ptpGuard.summary ?? t('production.alert.ptpBlockedBody', { count: status.ptpGuard.groups.length })} />
      )}
      {status?.synchronizationGuard?.enabled && !status.synchronizationGuard.healthy && (
        <Alert
          type={status.synchronizationGuard.liveRecoverableOnly ? 'warning' : 'error'}
          showIcon
          title={t('production.alert.syncDegraded')}
          description={status.synchronizationGuard.summary ?? t('production.alert.syncDegradedBody', { count: status.synchronizationGuard.groups.length })}
        />
      )}
      {activeAlarmCount > 0 && (
        <Alert
          data-testid="production-active-alarms-alert"
          type="warning"
          showIcon
          title={criticalAlarmCount
            ? t('production.alert.activeAlarmsWithCritical', { count: activeAlarmCount, critical: criticalAlarmCount })
            : t('production.alert.activeAlarms', { count: activeAlarmCount })}
          description={<>
            {latestActiveMessage && <div>{t('production.alert.latest', { message: latestActiveMessage })}</div>}
            {criticalGuidance && <div>{alarmCopy.guidanceTitle}{criticalGuidance.action}</div>}
          </>}
          action={!kiosk && pendingAlarmCount > 0 && <Button data-testid="production-view-pending-alarms-btn" size="small" onClick={onViewPendingAlarms}>
            {t('production.alert.viewPending', { count: pendingAlarmCount })}
          </Button>}
        />
      )}
    </>
  );
}
