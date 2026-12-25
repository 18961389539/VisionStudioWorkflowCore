import { lazy, Suspense, useEffect, useRef, useState, type ReactNode } from 'react';
import { Button, Form, message, Modal, Segmented, Space, Tabs } from 'antd';
import type { AlarmRecord } from '../domain/types';
import { alarmGuidance, localizeAlarmGuidance } from '../domain/alarmGuidance';
import { alarmText } from '../domain/alarmText';
import { useI18n } from '../i18n/provider';
import { isProductionConfig, isProductionStatus } from '../domain/productionConfig';
import { useProductionMonitor } from '../hooks/useProductionMonitor';
import { useProductionConfigDraft } from '../hooks/useProductionConfigDraft';
import { maxStopTimeoutMs } from './productionPanelSupport';
import { useProductionActions } from '../hooks/useProductionActions';
import { alarms as alarmEndpoints, production } from '../services/endpoints';
import { useSecurityAccount } from '../services/security';
import { OperatorDashboard } from './OperatorDashboard';
import { ProductionStatusAndGuards, type ResolveTarget } from './ProductionStatusAndGuards';
import { ProductionAlarmsTab, ProductionMonitorTab } from './ProductionMonitorAndAlarmsTabs';
import { ProductionConfigTab, ProductionPtpTab, ProductionSyncTab } from './ProductionConfigTabs';
import './ProductionWorkstation.css';

const ProductionStations = lazy(() => import('./ProductionStations'));
const LocalParallelRuntimes = lazy(() => import('./LocalParallelRuntimes'));
const OperatorAlarmQueue = lazy(() => import('./OperatorAlarmQueue'));
const OperatorHandoffBar = lazy(() => import('./OperatorHandoffBar'));
const OperatorLayoutDialog = lazy(() => import('./OperatorLayoutDialog'));
const RecipeDeliveryInbox = lazy(() => import('./ProductionRecipeRollouts').then((module) => ({ default: module.RecipeDeliveryInbox })));

export type { DeviceActionPendingState } from '../hooks/useProductionMonitor';

type Props = {
  open: boolean;
  onClose: () => void;
  embedded?: boolean;
  runtimeOnly?: boolean;
  initialView?: 'operator' | 'stations' | 'deliveries' | 'monitor' | 'alarms' | 'parallel';
  initialJobId?: string;
  stationId?: string;
  /** 嵌入式生产页顶栏右侧操作区（账号徽标、诊断、管理按钮等），纳入文档流避免固定定位遮挡 */
  headerActions?: ReactNode;
  /** Kiosk 大屏模式下的只读状态条（不影响 `.runtime-only-header` 隐藏约定） */
  kioskStatus?: ReactNode;
  /** 车间大屏形态：只渲染操作员工作台，隐藏标签栏与工程师入口（`?view=operator&kiosk=1`）。 */
  kiosk?: boolean;
};

export default function ProductionPanel({ open, onClose, embedded = false, runtimeOnly = false, initialView, initialJobId, kiosk = false, stationId, headerActions, kioskStatus }: Props) {
  const [messageApi, contextHolder] = message.useMessage();
  const { t, lang, dateLocale: locale } = useI18n();
  const alarmCopy = alarmText(lang);
  const listSeparator = locale.startsWith('zh') ? '、' : ', ';
  const { enabled: securityEnabled, user } = useSecurityAccount();
  const canReconcile = !securityEnabled || user?.role === 'Administrator';
  const canEngineer = !securityEnabled || user?.role === 'Engineer' || user?.role === 'Administrator';
  const canConfigure = !runtimeOnly && canEngineer;
  const monitor = useProductionMonitor(open, canReconcile, stationId);
  const { status, jobs, alarms, alarmSummary, alarmTotal, alarmPage, alarmFilter, alarmsLoading, setAlarmPage, setAlarmFilter,
    pending: pendingActions, errors, lastUpdatedAt, statusFresh, configReady } = monitor;
  const { config, dirty, conflict, merge, changeConfig, beginSave, acceptSaved, discard, readCurrent } = useProductionConfigDraft(monitor.config, open);
  const { busy, error: operationError, call } = useProductionActions(open, messageApi, monitor.refresh);
  const [activeTab, setActiveTab] = useState<string>(kiosk ? 'operator' : initialView ?? 'monitor');
  const [tabGroup, setTabGroup] = useState<'run' | 'configure'>('run');
  const [layoutEditorOpen, setLayoutEditorOpen] = useState(false);
  const [layoutRevision, setLayoutRevision] = useState(0);
  const [expandedAlarmIds, setExpandedAlarmIds] = useState<string[]>([]);
  const [resolveOpen, setResolveOpen] = useState(false);
  const [resolveTarget, setResolveTarget] = useState<ResolveTarget>({ kind: 'production', pending: {} });
  const [resolveSubmitting, setResolveSubmitting] = useState(false);
  const resolveRequest = useRef<object | undefined>(undefined);
  const initialJobAppliedRef = useRef<string | undefined>(undefined);
  const [resolveForm] = Form.useForm<{ evidence: string; identityEvidence: string; reason?: string }>();
  const stationScoped = Boolean(stationId && stationId.toLowerCase() !== 'default');
  const actionStationId = stationId ?? 'default';
  const stationActionUrl = {
    start: stationScoped ? production.runtimeStart(actionStationId) : production.start,
    stop: stationScoped ? production.runtimeStop(actionStationId) : production.stop,
    recover: stationScoped ? production.runtimeRecover(actionStationId) : production.recover,
    config: stationScoped ? production.runtimeConfig(actionStationId) : production.config,
    resolve: stationScoped ? production.runtimeResolveAction(actionStationId) : production.resolveAction,
  };

  useEffect(() => {
    if (!open) { setResolveOpen(false); setResolveSubmitting(false); setLayoutEditorOpen(false); setExpandedAlarmIds([]); }
    return () => { resolveRequest.current = undefined; };
  }, [open]);

  const applyStatus = (data: unknown) => {
    if (!isProductionStatus(data)) throw new Error(t('production.error.invalidStatus'));
    monitor.acceptStatus(data);
    return data;
  };
  const acceptStatus = (data: unknown) => { applyStatus(data); };
  const stopProduction = () => {
    void call({
      url: stationActionUrl.stop, action: 'stop', timeoutMs: maxStopTimeoutMs + 10_000, successMessage: t('production.toast.stopped'),
      onSuccess: (data) => {
        const next = applyStatus(data);
        if (next.state === 'Stopped' && !next.productionLocked) return;
        return { error: typeof next.lastError === 'string' && next.lastError
          ? next.lastError : t('production.error.stopIncomplete') };
      },
    });
  };
  const startProduction = () => {
    const current = readCurrent();
    if (!statusFresh || !configReady || locked || current.dirty || current.conflict || !current.config?.jobId) return;
    void call({ url: stationActionUrl.start, body: { jobId: current.config.jobId }, successMessage: t('production.toast.started'), action: 'start', onSuccess: acceptStatus });
  };
  const saveConfig = async () => {
    const current = readCurrent();
    if (!statusFresh || !configReady || locked || !current.dirty || current.conflict || !current.config || !monitor.configRevision) return;
    const submitted = current.config;
    const finishSave = beginSave();
    if (!finishSave) return;
    try {
      await call({ url: stationActionUrl.config, method: 'PUT', body: submitted, headers: { 'If-Match': monitor.configRevision },
        successMessage: t('production.toast.configSaved'), action: 'save', onSuccess: (data, response) => {
        if (!isProductionConfig(data)) throw new Error(t('production.error.invalidConfig'));
        const revision = response.headers.get('ETag');
        if (!revision) throw new Error(t('production.error.missingRevision'));
        acceptSaved(submitted, data);
        monitor.acceptConfig(data, revision);
      } });
    } finally { finishSave(); }
  };

  const locked = Boolean(status?.productionLocked);
  const state = status?.state ?? 'Stopped';
  const configLocked = !canConfigure || locked || !configReady || !statusFresh;
  const stateColor = state === 'Running' ? 'green' : state === 'Faulted' ? 'red' : state === 'Recovering' ? 'orange' : state === 'Starting' || state === 'Stopping' ? 'processing' : 'default';
  const selectedJobId = status?.jobId ?? monitor.config?.jobId ?? undefined;
  const activeJob = jobs.find((x) => x.id === selectedJobId);
  const activeAlarmCount = alarmSummary?.activeCount ?? 0;
  const criticalAlarmCount = alarmSummary?.criticalCount ?? 0;
  const pendingAlarmCount = alarmSummary?.pendingCount ?? 0;
  const latestActiveMessage = alarmSummary?.latestActiveMessage;
  const latestCriticalAlarm = alarms.find((alarm) => alarm.active && alarm.severity === 'Critical');
  const criticalGuidance = latestCriticalAlarm ? localizeAlarmGuidance(alarmGuidance(latestCriticalAlarm.code), lang) : undefined;
  const jobLabel = activeJob ? activeJob.name : selectedJobId ?? t('production.hero.noJob');
  const jobVersion = status?.lockedJobVersion ?? activeJob?.publishedVersion ?? null;
  const stateDetail = !statusFresh ? t('production.state.unconfirmed')
    : locked ? t('production.state.lockedTo', { jobId: status?.jobId ?? '-', version: status?.lockedJobVersion ?? '-' })
      : canConfigure ? t('production.state.stoppedEditable') : t('production.state.stopped');
  const startBlockedReason = !statusFresh ? t('production.blocked.statusUnconfirmed')
    : locked ? t('production.blocked.locked')
      : !configReady ? t('production.blocked.configNotReady')
        : conflict ? t('production.blocked.conflict')
          : dirty ? t('production.blocked.dirty')
            : !config.jobId ? t('production.blocked.noJob') : undefined;

  useEffect(() => {
    if (!open) { initialJobAppliedRef.current = undefined; return; }
    if (!initialJobId || !configReady || !statusFresh || locked
      || !jobs.some((job) => job.id === initialJobId && job.publishedVersion != null)
      || initialJobAppliedRef.current === initialJobId) return;
    initialJobAppliedRef.current = initialJobId;
    if (config?.jobId !== initialJobId) changeConfig({ jobId: initialJobId });
  }, [open, initialJobId, configReady, statusFresh, locked, jobs, config?.jobId, changeConfig]);

  const acknowledgeAlarm = (id: string) => call({
    url: alarmEndpoints.ack(id), successMessage: t('production.toast.alarmAcked'), action: `ack:${id}`,
    onSuccess: (data) => {
      const alarm = data as Partial<AlarmRecord> | undefined;
      if (alarm?.id !== id || alarm.acknowledged !== true) throw new Error(t('production.error.invalidAckReceipt'));
      monitor.invalidateAlarmReads();
    },
  });

  const undoAcknowledgeAlarm = (id: string) => call({
    url: alarmEndpoints.unack(id), successMessage: alarmCopy.alarmUnacked, action: `unack:${id}`,
    onSuccess: (data) => {
      const alarm = data as Partial<AlarmRecord> | undefined;
      if (alarm?.id !== id || alarm.acknowledged !== false) throw new Error(alarmCopy.invalidUnackReceipt);
      monitor.invalidateAlarmReads();
    },
  });

  const saveRow = (
    <Space>
      <Button data-testid="production-save-config-btn" loading={busy.has('save')} disabled={configLocked || !dirty || conflict || busy.size > 0} onClick={() => void saveConfig()}>{t('production.save.save')}</Button>
      <Button data-testid="production-discard-config-btn" disabled={!dirty || busy.has('save') || !configReady} onClick={discard}>{t('production.save.discard')}</Button>
      <span className="production-actions-hint">{locked ? t('production.save.lockedHint') : dirty ? t('production.save.dirtyHint') : configReady ? t('production.save.syncedHint') : t('production.save.readingHint')}</span>
    </Space>
  );

  const localDetails = (
    <ProductionStatusAndGuards
      status={status} statusFresh={statusFresh} state={state} stateColor={stateColor} stateDetail={stateDetail}
      locked={locked} jobLabel={jobLabel} jobVersion={jobVersion} activeTab={activeTab} lastUpdatedAt={lastUpdatedAt}
      locale={locale} listSeparator={listSeparator} startBlockedReason={startBlockedReason} busy={busy}
      dirty={dirty} conflict={conflict} configReady={configReady} configLocked={configLocked} merge={merge}
      operationError={operationError} errors={errors} canReconcile={canReconcile} pendingActions={pendingActions}
      resolveOpen={resolveOpen} setResolveOpen={setResolveOpen} resolveTarget={resolveTarget} setResolveTarget={setResolveTarget}
      resolveSubmitting={resolveSubmitting} setResolveSubmitting={setResolveSubmitting} resolveRequest={resolveRequest}
      resolveForm={resolveForm} resolveActionUrl={stationActionUrl.resolve}
      activeAlarmCount={activeAlarmCount} criticalAlarmCount={criticalAlarmCount} pendingAlarmCount={pendingAlarmCount}
      latestActiveMessage={latestActiveMessage} criticalGuidance={criticalGuidance} alarmCopy={alarmCopy} kiosk={kiosk}
      onStart={() => void startProduction()} onStop={stopProduction}
      onRecover={() => void call({ url: stationActionUrl.recover, successMessage: t('production.toast.recoverSent'), action: 'recover', onSuccess: acceptStatus })}
      onRefresh={monitor.refresh} onCall={call} onAcceptStatus={acceptStatus}
      onStaleMerge={() => { void messageApi.warning(t('production.merge.stale')); }}
      onViewPendingAlarms={() => { setAlarmFilter('pending'); setActiveTab('alarms'); }}
      t={t}
    />
  );

  const operatorTab = open && <div className="operator-workspace-content">
    <Suspense fallback={<span role="status">{t('production.loading.handoff')}</span>}>
      <OperatorHandoffBar stationId={stationScoped ? stationId : undefined} kiosk={kiosk} onCalled={monitor.refresh} />
    </Suspense>
    <Suspense fallback={pendingAlarmCount > 0 ? <span role="status">{t('production.loading.alarmQueue')}</span> : null}>
      <OperatorAlarmQueue key={stationScoped ? stationId : 'default'} busy={busy} onAcknowledge={acknowledgeAlarm}
        onUndoAcknowledge={undoAcknowledgeAlarm} active={pendingAlarmCount > 0 || !alarmSummary || Boolean(errors.alarmSummary)}
        stationId={stationScoped ? stationId : undefined} />
    </Suspense>
    <OperatorDashboard key={`${stationId ?? 'default'}-${selectedJobId ?? ''}-${layoutRevision}`} jobId={selectedJobId} status={status} statusFresh={statusFresh}
      alarmSummary={alarmSummary} alarmFresh={!errors.alarmSummary && Boolean(alarmSummary)} kiosk={kiosk} lastUpdatedAt={lastUpdatedAt}
      stationId={stationScoped ? stationId : undefined}
      onEdit={canConfigure && !kiosk && jobs.length > 0 ? () => setLayoutEditorOpen(true) : undefined} />
  </div>;

  const runTabKeys = ['operator', 'monitor', 'parallel', 'alarms', 'stations', ...(canConfigure ? ['deliveries'] : [])];
  const configTabKeys = canConfigure ? ['config', 'ptp', 'sync'] : [];
  const runFallbackTab = canConfigure ? 'monitor' : 'operator';
  const shownTab = (tabGroup === 'run' ? runTabKeys : configTabKeys).includes(activeTab)
    ? activeTab : (tabGroup === 'run' ? runFallbackTab : 'config');
  const syncUrlParams = (nextTab?: string, nextStationId?: string) => {
    if (!embedded || kiosk || typeof window === 'undefined') return;
    const params = new URLSearchParams(window.location.search);
    if (nextTab) {
      if (['operator', 'stations', 'deliveries', 'monitor', 'alarms', 'parallel'].includes(nextTab)) {
        params.set('view', nextTab);
      }
    }
    if (nextStationId !== undefined) {
      if (nextStationId && nextStationId !== 'default') params.set('stationId', nextStationId);
      else params.delete('stationId');
    }
    const query = params.toString();
    const nextUrl = `${window.location.pathname}${query ? `?${query}` : ''}${window.location.hash}`;
    if (`${window.location.pathname}${window.location.search}${window.location.hash}` !== nextUrl) {
      window.history.replaceState(null, '', nextUrl);
    }
  };
  const handleTabChange = (nextTab: string) => {
    setActiveTab(nextTab);
    syncUrlParams(nextTab);
  };
  const switchTabGroup = (next: 'run' | 'configure') => {
    setTabGroup(next);
    const keys = next === 'run' ? runTabKeys : configTabKeys;
    if (!keys.includes(activeTab)) handleTabChange(next === 'run' ? runFallbackTab : 'config');
  };
  const runTabItems = [
    { key: 'operator', label: <span data-testid="production-tab-operator">{t('production.tab.operator')}</span>, children: shownTab === 'operator' && operatorTab },
    { key: 'monitor', label: <span data-testid="production-tab-monitor">{t('production.tab.monitor')}</span>, children: <ProductionMonitorTab status={status} statusFresh={statusFresh} locked={locked} stateDetail={stateDetail} locale={locale} t={t} /> },
    { key: 'parallel', label: <span data-testid="production-tab-parallel">{t('production.tab.parallel')}</span>, children: open && shownTab === 'parallel' &&
      <Suspense fallback={<span role="status">{t('production.loading.parallel')}</span>}>
        <LocalParallelRuntimes jobs={jobs} canConfigure={canConfigure} canReconcile={canReconcile} />
      </Suspense> },
    { key: 'alarms', label: <span data-testid="production-tab-alarms">{activeAlarmCount ? t('production.tab.alarmsWithCount', { count: activeAlarmCount }) : t('production.tab.alarms')}</span>, children: <ProductionAlarmsTab
      alarms={alarms} alarmTotal={alarmTotal} alarmPage={alarmPage} alarmFilter={alarmFilter} alarmsLoading={alarmsLoading}
      alarmsError={errors.alarms} expandedAlarmIds={expandedAlarmIds} setExpandedAlarmIds={setExpandedAlarmIds}
      setAlarmPage={setAlarmPage} setAlarmFilter={setAlarmFilter} busy={busy}
      acknowledgeAlarm={(id) => void acknowledgeAlarm(id)} undoAcknowledgeAlarm={(id) => void undoAcknowledgeAlarm(id)}
      alarmCopy={alarmCopy} lang={lang} locale={locale} t={t} /> },
    { key: 'stations', label: <span data-testid="production-tab-stations">{t('production.tab.stations')}</span>, children: open && shownTab === 'stations' &&
      <Suspense fallback={<span role="status">{t('production.loading.stations')}</span>}>
        <ProductionStations canSend={canConfigure} canControl />
      </Suspense> },
    ...(canConfigure ? [{ key: 'deliveries', label: <span data-testid="production-tab-deliveries">{t('production.tab.deliveries')}</span>, children: open && shownTab === 'deliveries' &&
      <Suspense fallback={<span role="status">{t('production.loading.deliveries')}</span>}>
        <RecipeDeliveryInbox onPublished={monitor.refresh} />
      </Suspense> }] : []),
  ];
  const configTabItems = canConfigure ? [
    { key: 'config', label: <span data-testid="production-tab-config">{t('production.tab.config')}</span>, children: <ProductionConfigTab config={config} jobs={jobs} initialJobId={initialJobId} dirty={dirty} configLocked={configLocked} changeConfig={changeConfig} saveRow={saveRow} t={t} /> },
    { key: 'ptp', label: <span data-testid="production-tab-ptp">{t('production.tab.ptp')}</span>, children: <ProductionPtpTab config={config} configLocked={configLocked} changeConfig={changeConfig} saveRow={saveRow} t={t} /> },
    { key: 'sync', label: <span data-testid="production-tab-sync">{t('production.tab.sync')}</span>, children: <ProductionSyncTab config={config} configLocked={configLocked} changeConfig={changeConfig} saveRow={saveRow} t={t} /> },
  ] : [];

  const body = kiosk ? (
    <Space orientation="vertical" style={{ width: '100%' }} size="middle">
      {contextHolder}
      {kioskStatus && <div className="runtime-only-kiosk-strip">{kioskStatus}</div>}
      {localDetails}
      {operatorTab}
    </Space>
  ) : (
    <Space orientation="vertical" style={{ width: '100%' }} size="middle">
      {contextHolder}
      {shownTab !== 'stations' && shownTab !== 'deliveries' && shownTab !== 'parallel' && localDetails}
      {canConfigure && <Segmented size="small" value={tabGroup}
        onChange={(value) => switchTabGroup(value as 'run' | 'configure')}
        options={[{ label: t('production.group.run'), value: 'run' }, { label: t('production.group.configure'), value: 'configure' }]} />}
      <Tabs activeKey={shownTab} onChange={handleTabChange} items={tabGroup === 'run' ? runTabItems : configTabItems} />
      {open && canConfigure && layoutEditorOpen && <Suspense fallback={<span role="status">{t('production.loading.layout')}</span>}>
        <OperatorLayoutDialog jobs={jobs} initialJobId={selectedJobId}
          onClose={() => setLayoutEditorOpen(false)} onSaved={() => setLayoutRevision((revision) => revision + 1)} />
      </Suspense>}
    </Space>
  );

  if (embedded) return <div className={`runtime-only-page${kiosk ? ' is-kiosk' : ''}`}>
    {!kiosk && (
      <header className="runtime-only-header">
        <div className="runtime-only-title">{t('production.title.runtime')}</div>
        {headerActions && <div className="runtime-only-actions">{headerActions}</div>}
      </header>
    )}
    {body}
  </div>;
  return <Modal open={open} onCancel={onClose} footer={null} title={t('production.title.panel')} width="min(1120px, calc(100vw - 32px))">{body}</Modal>;
}

