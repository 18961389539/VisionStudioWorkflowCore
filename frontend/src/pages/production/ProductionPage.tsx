import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Empty, Input, Modal, Popconfirm, Segmented, Select, Space, Spin, Table, Tag, Tooltip, message } from 'antd';
import type { TableColumnsType } from 'antd';
import { apiFetch, readJsonResponse } from '../../services/apiClient';
import { alarms as alarmEndpoints, production, traces } from '../../services/endpoints';
import {
  getCachedStations,
  loadStationsOnDemand,
  validateStationId,
  type StationSummary,
} from '../../services/stationCatalog';
import { useSecurityAccount } from '../../services/security';
import { useProductionActions } from '../../hooks/useProductionActions';
import { useCriticalAlarmSound } from '../../hooks/useCriticalAlarmSound';
import { useNetworkStatus } from '../../hooks/useNetworkStatus';
import { reconnectMonitorStream, useMonitorConnectionState, useMonitorSnapshot } from '../../hooks/useMonitorStream';
import { ProductionShortcutHelpModal, useProductionShortcuts } from '../../hooks/useProductionShortcuts';
import { AccessibilityToolbar } from '../../components/AccessibilityToolbar';
import { ConnectionStatusBanner, DataFreshnessIndicator, SignalRStatusBadge } from '../../components/ConnectionStatusBanner';
import { DispositionBadge, formatDispositionLabel } from '../../components/DispositionBadge';
import { useI18n } from '../../i18n/provider';
import { useProductionConsole } from './useProductionConsole';
import {
  buildEquipmentRows,
  isSnapshotStale,
  outcomeFromDisposition,
  overallEquipmentLevel,
  traceForCurrentCycle,
  yieldPercent,
  type OperatorCycleSnapshot,
  type OperatorTrace,
  type OperatorTraceSummary,
} from './productionConsole';
import { InspectionImagePanel } from './InspectionImagePanel';
import { InspectionResultPanel } from './InspectionResultPanel';
import { MeasurementResultPanel } from './MeasurementResultPanel';
import { ProductionStatisticsPanel } from './ProductionStatisticsPanel';
import { DeviceStatusPanel } from './DeviceStatusPanel';
import { AlarmPanel } from './AlarmPanel';
import { RecipeSwitchPanel } from './RecipeSwitchPanel';
import './production.css';

const stateColor: Record<string, string> = {
  Running: 'green',
  Starting: 'processing',
  Stopping: 'processing',
  Recovering: 'orange',
  Faulted: 'red',
  Stopped: 'default',
};

/**
 * 独立生产运行界面（2026-12）。
 *
 * 操作员无需进入流程编辑器即可完成日常生产：顶部状态栏确认设备/产品/配方/模式，
 * 中央查看实时图像与检测结果，右侧查看统计、设备健康与报警；
 * 换型必须先做依赖预检。
 * 页面只读取后端生产运行时，不持有任何执行生命周期——
 * 刷新或关闭浏览器不会停止生产任务。
 */
export default function ProductionPage({ stationId, kiosk = false }: { stationId?: string; kiosk?: boolean }) {
  const { lang, dateLocale, localizeStatus } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();
  const { enabled: securityEnabled, user } = useSecurityAccount();
  const canEngineer = !securityEnabled || user?.role === 'Engineer' || user?.role === 'Administrator';
  const isOperatorRestricted = securityEnabled && user?.role === 'Operator';
  const network = useNetworkStatus();
  useMonitorSnapshot(true);
  const signalrConnection = useMonitorConnectionState();
  const [activeStationId, setActiveStationId] = useState<string | undefined>(() => validateStationId(stationId));
  const [stations, setStations] = useState<StationSummary[]>(() => getCachedStations());
  const { snapshot, error, stale: networkStale, lastUpdatedAt, paused, setPaused, refresh } = useProductionConsole(activeStationId);
  const { enabled: alarmSoundEnabled, toggle: toggleAlarmSound } = useCriticalAlarmSound(snapshot?.alarmSummary.criticalCount);
  const { busy, error: actionError, call } = useProductionActions(true, messageApi, refresh);
  const [recipeOpen, setRecipeOpen] = useState(false);
  const [historyOpen, setHistoryOpen] = useState(false);
  const [guideOpen, setGuideOpen] = useState(false);
  const [shortcutsOpen, setShortcutsOpen] = useState(false);
  const alarmSectionRef = useRef<HTMLDivElement | null>(null);
  const [selectedNodeId, setSelectedNodeId] = useState<string | null>(null);
  const [frozenFrame, setFrozenFrame] = useState<{ trace: OperatorTrace | null; cycle: OperatorCycleSnapshot | null } | null>(null);
  const [batchAckBusy, setBatchAckBusy] = useState(false);
  const [reviewBusy, setReviewBusy] = useState(false);
  const [historyFilter, setHistoryFilter] = useState<'ALL' | 'OK' | 'NG' | 'REVIEW' | 'ERROR'>('ALL');
  const [historySearch, setHistorySearch] = useState('');
  const [replayTrace, setReplayTrace] = useState<OperatorTrace | null>(null);
  const [replayLoading, setReplayLoading] = useState(false);
  const [replayError, setReplayError] = useState<string>();

  useEffect(() => {
    setActiveStationId(validateStationId(stationId));
  }, [stationId]);

  const ensureStationsLoaded = useCallback(async () => {
    if (kiosk) return;
    const parsed = await loadStationsOnDemand();
    if (parsed.length > 0) setStations(parsed);
  }, [kiosk]);

  const scopedId = activeStationId && activeStationId.toLowerCase() !== 'default' ? activeStationId : undefined;
  const actionUrls = {
    start: scopedId ? production.runtimeStart(scopedId) : production.start,
    stop: scopedId ? production.runtimeStop(scopedId) : production.stop,
    recover: scopedId ? production.runtimeRecover(scopedId) : production.recover,
  };
  const status = snapshot?.status;
  const jobId = status?.jobId ?? snapshot?.config.jobId ?? undefined;
  const jobLabel = snapshot?.job?.name ?? jobId ?? text('未配置配方', 'No recipe configured');
  const version = status?.lockedJobVersion ?? snapshot?.job?.publishedVersion ?? null;
  const equipmentRows = useMemo(
    () => (snapshot ? buildEquipmentRows(snapshot.assets, snapshot.inference) : []),
    [snapshot],
  );
  const equipmentLevel = overallEquipmentLevel(equipmentRows);

  const startBlocked = !network.online || !snapshot || !jobId || Boolean(status?.productionLocked) || error !== undefined;
  const startProduction = () => {
    if (!jobId) return;
    void call({
      url: actionUrls.start,
      action: 'start',
      body: { jobId },
      successMessage: text('生产已启动', 'Production started'),
      onSuccess: () => { void refresh(); },
    });
  };
  const stopProduction = () => {
    void call({
      url: actionUrls.stop,
      action: 'stop',
      timeoutMs: 70_000,
      successMessage: text('生产已停止', 'Production stopped'),
      onSuccess: () => { void refresh(); },
    });
  };
  const recoverProduction = () => {
    void call({
      url: actionUrls.recover,
      action: 'recover',
      successMessage: text('已发送恢复请求', 'Recovery requested'),
      onSuccess: () => { void refresh(); },
    });
  };
  const acknowledgeAlarm = (id: string) => {
    void call({
      url: alarmEndpoints.ack(id),
      action: `ack:${id}`,
      successMessage: text('告警已确认', 'Alarm acknowledged'),
      onSuccess: () => { void refresh(); },
    });
  };
  const batchAcknowledgeAlarms = async (ids: string[]) => {
    if (ids.length === 0) return;
    setBatchAckBusy(true);
    try {
      const results = await Promise.all(ids.map((id) => apiFetch(alarmEndpoints.ack(id), { method: 'POST' })));
      const failed = results.filter((res) => !res.ok).length;
      if (failed > 0) {
        messageApi.warning(text(`已确认 ${ids.length - failed} 条，${failed} 条失败`,
          `Acknowledged ${ids.length - failed}, ${failed} failed`));
      } else {
        messageApi.success(text(`已批量确认 ${ids.length} 条非严重告警`,
          `Acknowledged ${ids.length} non-critical alarms`));
      }
      void refresh();
    } catch {
      messageApi.error(text('批量确认告警失败', 'Failed to acknowledge alarms'));
    } finally {
      setBatchAckBusy(false);
    }
  };
  const submitReviewDecision = async (runId: string, disposition: 'OK' | 'NG') => {
    setReviewBusy(true);
    try {
      const response = await apiFetch(traces.disposition(runId), {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ disposition }),
      });
      if (!response.ok) throw new Error(text('复判更新失败', 'Review update failed'));
      messageApi.success(text(`已复判为 ${disposition}`, `Reviewed as ${disposition}`));
      setReplayTrace((prev) => (prev && prev.runId === runId ? { ...prev, disposition } : prev));
      void refresh();
    } catch (reason) {
      messageApi.error(reason instanceof Error ? reason.message : text('复判更新失败', 'Review update failed'));
    } finally {
      setReviewBusy(false);
    }
  };
  const openTraceReplay = async (runId: string) => {
    setReplayLoading(true);
    setReplayError(undefined);
    try {
      const response = await apiFetch(traces.detail(runId));
      const data = await readJsonResponse<OperatorTrace>(response, {
        errorLabel: text('运行详情读取失败', 'Failed to read run trace'),
      });
      setReplayTrace(data);
    } catch (reason) {
      setReplayError(reason instanceof Error ? reason.message : text('运行详情读取失败', 'Failed to read run trace'));
    } finally {
      setReplayLoading(false);
    }
  };

  const historyColumns: TableColumnsType<OperatorTraceSummary> = [
    {
      title: text('时间', 'Time'), width: 180,
      render: (_: unknown, row: OperatorTraceSummary) => new Date(row.startedAt).toLocaleString(dateLocale),
    },
    {
      title: text('运行 ID', 'Run ID'), dataIndex: 'runId', ellipsis: true,
      render: (value: string) => <span className="production-mono">{value}</span>,
    },
    {
      title: text('判定', 'Result'), width: 170,
      render: (_: unknown, row: OperatorTraceSummary) => <DispositionBadge disposition={row.disposition} compact />,
    },
    {
      title: text('耗时', 'Duration'), dataIndex: 'totalDurationMs', width: 110, align: 'right',
      render: (value: number) => `${value.toFixed(1)} ms`,
    },
    {
      title: text('回放 / 图像', 'Replay / Image'), width: 140,
      render: (_: unknown, row: OperatorTraceSummary) => <Space size="small">
        <Button type="link" size="small" style={{ padding: 0 }} onClick={() => void openTraceReplay(row.runId)}>
          {text('回放', 'Replay')}
        </Button>
        <a href={traces.preview(row.runId)} target="_blank" rel="noopener noreferrer">
          {text('原图', 'Image')}
        </a>
      </Space>,
    },
  ];

  const liveCycle = snapshot?.currentCycle ?? null;
  const liveCycleTrace = snapshot ? traceForCurrentCycle(snapshot) : null;
  useProductionShortcuts({
    enabled: Boolean(snapshot),
    modalOpen: recipeOpen || historyOpen || guideOpen || shortcutsOpen,
    onToggleFreeze: () => setFrozenFrame((prev) => (prev ? null : { trace: liveCycleTrace, cycle: liveCycle })),
    onRefresh: () => void refresh(),
    onOpenHistory: kiosk ? undefined : () => setHistoryOpen(true),
    onFocusAlarms: () => alarmSectionRef.current?.scrollIntoView({ behavior: 'smooth', block: 'center' }),
    onOpenHelp: () => setShortcutsOpen(true),
  });

  if (!snapshot) {
    return <div className="production-page">
      {contextHolder}
      <ConnectionStatusBanner network={network} signalr={signalrConnection} stale={false} onReconnect={reconnectMonitorStream} />
      {error
        ? <Alert type="error" showIcon title={text('生产界面数据不可用', 'Production console unavailable')}
          description={error} action={<Button onClick={() => void refresh()}>{text('重试', 'Retry')}</Button>} />
        : <div className="production-loading" role="status">
          <Spin />
          <span>{text('正在读取生产状态…', 'Reading production state…')}</span>
        </div>}
    </div>;
  }

  const state = status?.state ?? 'Stopped';
  const cycle = frozenFrame ? frozenFrame.cycle : liveCycle;
  const cycleTrace = frozenFrame ? frozenFrame.trace : liveCycleTrace;
  const currentDisposition = cycle?.disposition ?? status?.lastDisposition ?? snapshot.latestTrace?.disposition;
  const currentOutcome = outcomeFromDisposition(currentDisposition);
  const yieldValue = status ? yieldPercent(status) : null;
  const isStale = networkStale || isSnapshotStale(snapshot.capturedAt);
  const currentStationId = status?.stationId ?? activeStationId ?? 'default';
  const filteredTraces = snapshot.recentTraces.filter((item) => {
    const disp = item.disposition.trim().toUpperCase();
    if (historyFilter !== 'ALL' && disp !== historyFilter) return false;
    if (historySearch.trim() && !item.runId.toLowerCase().includes(historySearch.trim().toLowerCase())) return false;
    return true;
  });

  return <div className={'production-page' + (kiosk ? ' is-kiosk' : '')} data-stale={isStale ? 'true' : undefined}>
    {contextHolder}
    <header className="production-topbar">
      <div className="production-topbar-title">
        <strong>{text('生产运行', 'Production')}</strong>
        <span>{text('独立生产界面 · 无需进入流程编辑器', 'Standalone production console')}</span>
      </div>
      <div className="production-status-bar">
        <div className="production-status-item">
          <span>{text('当前工位', 'Station')}</span>
          {!kiosk
            ? <Select
              size="small"
              aria-label={text('当前工位', 'Station')}
              value={currentStationId}
              style={{ minWidth: 120 }}
              options={stations.length > 0
                ? stations.map((s) => ({ value: s.id, label: s.name }))
                : [{ value: currentStationId, label: currentStationId }]}
              onOpenChange={(isOpen) => {
                if (isOpen) void ensureStationsLoaded();
              }}
              onChange={(next) => {
                const valid = validateStationId(next);
                if (!valid) return;
                setFrozenFrame(null);
                setSelectedNodeId(null);
                setActiveStationId(valid);
              }} />
            : <strong>{stations.find((s) => s.id === currentStationId)?.name ?? currentStationId}</strong>}
        </div>
        <div className="production-status-item">
          <span>{text('设备状态', 'Equipment')}</span>
          <strong data-level={equipmentLevel}>
            {equipmentLevel === 'Healthy'
              ? text('正常', 'Healthy')
              : equipmentLevel === 'Faulted' ? text('异常', 'Faulted')
                : equipmentLevel === 'Degraded' ? text('降级', 'Degraded')
                  : equipmentLevel === 'Unknown' ? text('未知', 'Unknown') : text('未配置', 'Not configured')}
          </strong>
        </div>
        <div className="production-status-item">
          <span>{text('当前产品', 'Product')}</span>
          <strong title={jobLabel}>{jobLabel}</strong>
        </div>
        <div className="production-status-item">
          <span>{text('配方版本', 'Recipe version')}</span>
          <strong>{version != null ? `V${version}` : '—'}</strong>
        </div>
        <div className="production-status-item">
          <span>{text('运行模式', 'Mode')}</span>
          <strong>{text('生产模式', 'Production')}</strong>
        </div>
        <div className="production-status-item">
          <span>{text('生产状态', 'State')}</span>
          <Tag color={stateColor[state] ?? 'default'}>{localizeStatus(state) ?? state}</Tag>
        </div>
        <div className="production-status-item">
          <span>{text('数据状态 / 推送', 'Data / Stream')}</span>
          <Space size={6} wrap>
            <DataFreshnessIndicator lastUpdatedAt={lastUpdatedAt} stale={isStale} />
            <SignalRStatusBadge connection={signalrConnection} onReconnect={reconnectMonitorStream} />
            {!kiosk && <Button size="small" type={paused ? 'primary' : 'text'}
              onClick={() => setPaused((prev) => !prev)}>
              {paused ? text('恢复刷新', 'Resume') : text('暂停', 'Pause')}
            </Button>}
            <Button size="small" type={alarmSoundEnabled ? 'text' : 'default'}
              onClick={toggleAlarmSound}
              aria-label={alarmSoundEnabled ? text('静音严重告警', 'Mute critical alarm sound') : text('开启严重告警提示音', 'Unmute critical alarm sound')}>
              {alarmSoundEnabled ? text('提示音开', 'Sound on') : text('已静音', 'Muted')}
            </Button>
          </Space>
        </div>
      </div>
      {!kiosk && <div className="production-actions">
        <Popconfirm
          title={text('确认启动生产？', 'Start production?')}
          description={text(`将使用配方 ${jobLabel} 启动连续检测。`, `Start continuous inspection with recipe ${jobLabel}.`)}
          okText={text('启动', 'Start')}
          cancelText={text('取消', 'Cancel')}
          onConfirm={startProduction}
          disabled={startBlocked || busy.size > 0}
        >
          <Button type="primary" loading={busy.has('start')} disabled={startBlocked || busy.size > 0}>
            {text('启动', 'Start')}
          </Button>
        </Popconfirm>
        <Popconfirm title={text('确认停止生产？', 'Stop production?')}
          description={text('停止后需重新启动才能继续生产。',
            'Production must be started again to continue.')}
          okText={text('停止', 'Stop')} cancelText={text('取消', 'Cancel')}
          okButtonProps={{ danger: true }}
          onConfirm={stopProduction} disabled={!network.online || !status?.productionLocked || busy.size > 0}>
          <Button danger loading={busy.has('stop')} disabled={!network.online || !status?.productionLocked || busy.size > 0}>
            {text('停止', 'Stop')}
          </Button>
        </Popconfirm>
        <Popconfirm
          title={text('确认执行故障复位？', 'Confirm fault recovery?')}
          description={text('请确认现场异常已排除，再执行复位。', 'Ensure the physical fault is cleared before recovering.')}
          okText={text('复位', 'Recover')}
          cancelText={text('取消', 'Cancel')}
          onConfirm={recoverProduction}
          disabled={!network.online || state !== 'Faulted' || busy.size > 0}
        >
          <Button loading={busy.has('recover')} disabled={!network.online || state !== 'Faulted' || busy.size > 0}>
            {text('复位', 'Recover')}
          </Button>
        </Popconfirm>
        <Tooltip title={isOperatorRestricted ? text('操作员权限不可进入计量中心修改参数', 'Operators cannot access Metrology configuration') : undefined}>
          <Button disabled={isOperatorRestricted}
            href={isOperatorRestricted ? undefined : (scopedId ? `?view=metrology&stationId=${encodeURIComponent(scopedId)}` : '?view=metrology')}
            target={isOperatorRestricted ? undefined : '_blank'}>
            {text('计量中心', 'Metrology')}
          </Button>
        </Tooltip>
        <Button onClick={() => {
          const params = new URLSearchParams();
          params.set('view', 'operator');
          if (scopedId) params.set('stationId', scopedId);
          window.history.pushState(null, '', `${window.location.pathname}?${params.toString()}`);
          window.dispatchEvent(new PopStateEvent('popstate'));
        }}>{text('多工位 / 运维', 'Operator shell')}</Button>
        <Tooltip title={!canEngineer ? text('当前为操作员权限，换型请联系工程师', 'Operator role: contact an engineer to switch recipes') : undefined}>
          <Button disabled={!canEngineer || !network.online} onClick={() => setRecipeOpen(true)}>
            {text('换型', 'Switch recipe')}
          </Button>
        </Tooltip>
        <Button onClick={() => setHistoryOpen(true)}>{text('历史查询 (H)', 'History (H)')}</Button>
        <Button type="text" onClick={() => setShortcutsOpen(true)}>{text('快捷键 (?)', 'Shortcuts (?)')}</Button>
        <Button type="text" onClick={() => setGuideOpen(true)}>{text('操作指引', 'Operator guide')}</Button>
        <AccessibilityToolbar compact />
      </div>}
    </header>

    <ConnectionStatusBanner
      network={network}
      signalr={signalrConnection}
      stale={isStale}
      lastUpdatedAt={lastUpdatedAt}
      error={error}
      onRefresh={() => void refresh()}
      onReconnect={reconnectMonitorStream}
    />
    {isOperatorRestricted && !kiosk && (
      <Alert
        data-testid="operator-rbac-notice"
        type="info"
        showIcon
        title={text('当前为操作员权限（只读参数模式）', 'Operator role active (restricted configuration)')}
        description={text('允许查看监控、冻结画面、查询历史与确认告警；配方换型、参数修改请联系工程师或管理员。',
          'Monitoring, freeze, history, and alarm ack are enabled; recipe switching and parameter edits require an Engineer or Administrator.')}
      />
    )}
    {actionError && <Alert type="error" showIcon title={text('操作未确认', 'Operation not confirmed')}
      description={actionError} />}
    {(snapshot.consecutiveNgStopRequested || status?.consecutiveNgStopRequested) && <Alert type="error" showIcon
      title={text('触发连续 NG 停机保护', 'Consecutive NG stop protection triggered')}
      description={snapshot.consecutiveNgStopReason ?? status?.consecutiveNgStopReason
        ?? text('连续不良已达到停机阈值，请核对工位与来料状态后处理。',
          'Consecutive NG reached the stop threshold. Inspect the station and incoming parts.')} />}
    {status?.lastError && <Alert type="error" showIcon
      title={text('最近一次生产错误', 'Latest production error')} description={status.lastError} />}
    {status?.productionLocked && <Alert type="info" showIcon
      title={text(`生产运行中，配方已锁定：${jobLabel}${version != null ? ` · V${version}` : ''}`,
        `Production is running; recipe locked: ${jobLabel}${version != null ? ` · V${version}` : ''}`)}
      description={text('操作员不能修改算法参数或连线；如需变更请停止生产并联系工程师。',
        'Operators cannot change algorithm parameters or connections. Stop production and contact an engineer.')} />}

    <main className="production-layout">
      <section className="production-column-main">
        <InspectionImagePanel
          trace={cycleTrace}
          cycle={cycle}
          highlightedNodeId={selectedNodeId}
          frozen={Boolean(frozenFrame)}
          onToggleFrozen={(next) => setFrozenFrame(next ? { trace: liveCycleTrace, cycle: liveCycle } : null)}
          liveCycleCount={status?.cycleCount}
        />
        <div className="production-split">
          <InspectionResultPanel
            snapshot={snapshot}
            cycle={cycle}
            onReviewDecision={kiosk ? undefined : (runId, disp) => void submitReviewDecision(runId, disp)}
            reviewBusy={reviewBusy}
          />
          <MeasurementResultPanel
            trace={cycleTrace}
            cycle={cycle}
            selectedNodeId={selectedNodeId}
            onSelectNode={setSelectedNodeId}
          />
        </div>
      </section>
      <aside className="production-column-side">
        <ProductionStatisticsPanel snapshot={snapshot} />
        <DeviceStatusPanel snapshot={snapshot} />
        <div ref={alarmSectionRef}>
          <AlarmPanel
            snapshot={snapshot}
            onAck={kiosk || !network.online ? undefined : acknowledgeAlarm}
            onBatchAck={kiosk || !network.online ? undefined : (ids) => void batchAcknowledgeAlarms(ids)}
            busyId={busy.values().next().value}
            batchBusy={batchAckBusy}
          />
        </div>
      </aside>
    </main>

    <footer className="production-foot">
      <span>{text('本班次累计', 'Session total')} {status?.cycleCount.toLocaleString(dateLocale)} ·
        {text('良率', 'Yield')} {yieldValue === null ? '—' : `${yieldValue.toFixed(1)}%`} ·
        {text('当前判定', 'Current result')} {formatDispositionLabel(currentDisposition, lang)}</span>
      <span>{text('生产任务由后端持续运行，关闭或刷新本页面不会停止生产。',
        'Production keeps running on the backend; closing or refreshing this page does not stop it.')}</span>
    </footer>

    <Modal open={recipeOpen} onCancel={() => setRecipeOpen(false)} footer={null} destroyOnHidden
      width="min(860px, calc(100vw - 32px))"
      title={text('换型 · 配方依赖校验', 'Switch recipe · dependency check')}>
      <RecipeSwitchPanel snapshot={snapshot} stationId={scopedId}
        onSwitched={() => { setRecipeOpen(false); void refresh(); }} />
    </Modal>

    <Modal open={historyOpen} onCancel={() => { setHistoryOpen(false); setReplayTrace(null); setReplayError(undefined); }} footer={null}
      width="min(1080px, calc(100vw - 32px))"
      title={text('历史查询 · 最近生产记录', 'History · recent production runs')}>
      <Space wrap style={{ marginBottom: 12, justifyContent: 'space-between', width: '100%' }}>
        <Segmented
          size="small"
          value={historyFilter}
          onChange={(value) => setHistoryFilter(value as 'ALL' | 'OK' | 'NG' | 'REVIEW' | 'ERROR')}
          options={[
            { label: text('全部', 'All'), value: 'ALL' },
            { label: 'OK', value: 'OK' },
            { label: 'NG', value: 'NG' },
            { label: text('待复检', 'Review'), value: 'REVIEW' },
            { label: text('异常', 'Error'), value: 'ERROR' },
          ]}
        />
        <Input.Search
          size="small"
          allowClear
          style={{ width: 240 }}
          placeholder={text('搜索运行 ID', 'Search Run ID')}
          value={historySearch}
          onChange={(e) => setHistorySearch(e.target.value)}
        />
      </Space>
      {filteredTraces.length === 0
        ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
          description={text('没有符合条件的历史生产记录。', 'No matching production records.')} />
        : <Table<OperatorTraceSummary> size="small" rowKey="runId" pagination={{ pageSize: 8 }}
          columns={historyColumns} dataSource={filteredTraces} />}
      {replayError && <Alert type="error" showIcon style={{ marginTop: 12 }} title={replayError} />}
      {replayLoading && <div className="production-loading" style={{ minHeight: 120 }}><Spin /></div>}
      {replayTrace && !replayLoading && (
        <div style={{ marginTop: 14, display: 'grid', gap: 12 }}>
          {!kiosk && outcomeFromDisposition(replayTrace.disposition) === 'Uncertain' && (
            <Alert type="warning" showIcon
              title={text('该历史记录待人工复判', 'This historical run requires manual review')}
              action={<Space size="small">
                <Button size="small" type="primary" loading={reviewBusy}
                  onClick={() => void submitReviewDecision(replayTrace.runId, 'OK')}>
                  {text('复判 OK', 'Pass (OK)')}
                </Button>
                <Button size="small" danger loading={reviewBusy}
                  onClick={() => void submitReviewDecision(replayTrace.runId, 'NG')}>
                  {text('复判 NG', 'Fail (NG)')}
                </Button>
              </Space>} />
          )}
          <InspectionImagePanel trace={replayTrace} />
          <MeasurementResultPanel trace={replayTrace} />
        </div>
      )}
    </Modal>

    <Modal open={guideOpen} onCancel={() => setGuideOpen(false)} footer={null}
      width="min(680px, calc(100vw - 32px))" title={text('操作员快速指引', 'Operator quick guide')}>
      <ol className="production-guide">
        <li>{text('开机后确认顶部“设备状态”为正常，且当前产品与配方版本正确。',
          'After power-on, confirm the equipment status is healthy '
            + 'and the product/recipe version is correct.')}</li>
        <li>{text('检查报警区：有严重或未确认报警时先按“处理建议”处置，必要时呼叫工程师。',
          'Check alarms: handle critical or pending alarms using the suggested action, '
            + 'and call an engineer when needed.')}</li>
        <li>{text('点击“启动”，观察实时图像与检测结果；OK / NG / 异常 / 待复检同时以图标、文字、状态码和颜色区分。',
          'Click Start and watch the live image and result; OK / NG / Error / Review are distinguished by icon, text, status code, and color.')}</li>
        <li>{text('需要换型时先停止生产，再打开“换型”，校验相机、标定与模型依赖后执行。',
          'To switch recipes, stop production first, then open Switch recipe and check dependencies.')}</li>
        <li>{text('刷新或关闭本页面不会停止生产；重新打开页面会自动恢复当前生产状态。',
          'Refreshing or closing this page does not stop production; reopening restores the current state.')}</li>
      </ol>
    </Modal>

    <ProductionShortcutHelpModal open={shortcutsOpen} onClose={() => setShortcutsOpen(false)} />

    {currentOutcome === 'Error' && <div className="production-sr-only" role="status">
      {text('检测结果异常', 'Inspection error')}
    </div>}
  </div>;
}