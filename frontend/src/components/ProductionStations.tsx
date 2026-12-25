import { lazy, Suspense, useState } from 'react';
import { Alert, Button, Checkbox, Empty, Input, Modal, Select, Space, Spin, Table, Tag } from 'antd';
import type { ContractDto } from '../domain/types';
import { apiJson } from '../services/apiClient';
import { production } from '../services/endpoints';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import type { Lang } from '../i18n/lang';
import { stationRolloutState, type StationRollout, type StationRolloutState } from '../domain/stationRolloutStatus';
import { useProductionPoll } from '../hooks/useProductionPoll';
import { demoStationRollouts, demoStations, isDemoStation, productionDemoEnabled } from '../domain/productionDemoData';
import { RecipeRolloutDialog } from './ProductionRecipeRollouts';

const StationSetupWizard = lazy(() => import('./StationSetupWizard'));

type Station = ContractDto<'ProductionStationOverview'>;
type StationControlBatch = ContractDto<'StationProductionControlBatch'>;
type StationControlAction = StationControlBatch['action'];

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

const connectionLabels = (lang: Lang): Record<Station['connection'], string> => ({
  Waiting: text(lang, '等待数据', 'Awaiting data'), Online: text(lang, '在线', 'Online'), Offline: text(lang, '离线', 'Offline'), Timeout: text(lang, '连接超时', 'Connection timeout'),
  Unauthorized: text(lang, '认证失败', 'Authentication failed'), InvalidResponse: text(lang, '响应无效', 'Invalid response'), IdentityMismatch: text(lang, '工位身份不符', 'Station identity mismatch'),
});
const versionLabels = (lang: Lang): Record<Station['versionCheck'], string> => ({
  NotConfigured: text(lang, '未设置目标', 'No target configured'), Unverified: text(lang, '待核验', 'Unverified'), Matches: text(lang, '运行版本一致', 'Matches running version'),
  PublishedOnly: text(lang, '已发布 · 待启动', 'Published · not started'), Mismatch: text(lang, '版本不一致', 'Version mismatch'),
});
const rolloutLabels = (lang: Lang): Record<StationRolloutState, { text: string; color?: string }> => ({
  Rejected: { text: text(lang, '下发被拒绝', 'Rollout rejected'), color: 'red' },
  Unconfirmed: { text: text(lang, '下发未确认', 'Rollout unconfirmed'), color: 'orange' },
  Unverified: { text: text(lang, '已接收 · 待核验', 'Received · unverified'), color: 'orange' },
  OtherRecipe: { text: text(lang, '当前为其他配方', 'Another recipe active'), color: 'orange' },
  AwaitingPublish: { text: text(lang, '已接收 · 待发布', 'Received · awaiting publish'), color: 'gold' },
  AwaitingSwitch: { text: text(lang, '已发布 · 待切换', 'Published · awaiting switch'), color: 'processing' },
  Locked: { text: text(lang, '已锁定 · 尚未运行', 'Locked · not running yet'), color: 'processing' },
  Running: { text: text(lang, '已切换运行', 'Switched and running'), color: 'green' },
  PublishedChanged: { text: text(lang, '已锁定 · 发布版本已变更', 'Locked · published version changed'), color: 'orange' },
  HashMismatch: { text: text(lang, '流程指纹不符', 'Workflow fingerprint mismatch'), color: 'red' },
});

async function readStations(signal: AbortSignal, lang: Lang): Promise<Station[]> {
  const value = await apiJson<unknown>(production.stations, { signal, errorLabel: text(lang, '工位总览读取失败', 'Failed to read the station overview') });
  if (!Array.isArray(value) || !value.every((item) => item && typeof item.id === 'string'
    && typeof item.name === 'string' && typeof item.operatorUrl === 'string'
    && Object.hasOwn(connectionLabels(lang), item.connection) && Object.hasOwn(versionLabels(lang), item.versionCheck)
    && (item.status === null || item.status?.stationId === item.id))) {
    throw new Error(text(lang, '工位总览响应无效', 'Invalid station overview response'));
  }
  return value.length === 0 && productionDemoEnabled ? demoStations() : value;
}

async function readStationRollouts(signal: AbortSignal, lang: Lang): Promise<StationRollout[]> {
  const value = await apiJson<unknown>(production.latestStationRollouts, { signal, errorLabel: text(lang, '工位下发进度读取失败', 'Failed to read the station rollout progress') });
  if (!Array.isArray(value) || !value.every((item) => item && item.delivery && typeof item.batchId === 'string'
    && typeof item.jobId === 'string' && typeof item.jobName === 'string' && Number.isInteger(item.sourceVersion)
    && typeof item.workflowHash === 'string' && typeof item.createdAt === 'string' && Number.isFinite(Date.parse(item.createdAt))
    && typeof item.delivery.stationId === 'string' && ['Received', 'Rejected', 'Unconfirmed'].includes(item.delivery.outcome))) {
    throw new Error(text(lang, '工位下发进度响应无效', 'Invalid station rollout progress response'));
  }

  return value.length === 0 && productionDemoEnabled ? demoStationRollouts() : value;
}

async function controlStations(action: StationControlAction, stationIds: string[], lang: Lang): Promise<StationControlBatch> {
  const value = await apiJson<StationControlBatch>(production.stationControl, {
    method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ stationIds, action }), timeoutMs: 70_000,
    errorLabel: text(lang, '多工位生产操作失败', 'Multi-station production operation failed'),
  });
  if (!value || value.action !== action || !Array.isArray(value.stations)
    || !value.stations.every((item) => item && typeof item.stationId === 'string'
      && typeof item.stationName === 'string' && typeof item.succeeded === 'boolean')) {
    throw new Error(text(lang, '多工位生产操作响应无效', 'Invalid multi-station production operation response'));
  }
  return value;
}

function operatorLink(value: string) {
  try {
    const url = new URL(value);
    return ['http:', 'https:'].includes(url.protocol) && !url.username && !url.password ? url.href : undefined;
  } catch { return undefined; }
}

function attentionRank(station: Station, rollout: StationRolloutState | undefined) {
  if (station.status?.state === 'Faulted' || Number(station.status?.criticalAlarms ?? 0) > 0 || rollout === 'HashMismatch') return 3;
  if (station.connection !== 'Online' || station.versionCheck === 'Mismatch' || rollout === 'Rejected'
    || rollout === 'Unconfirmed' || Number(station.status?.pendingAlarms ?? 0) > 0) return 2;
  return rollout && rollout !== 'Running' ? 1 : 0;
}

const formatVersion = (version: number | string | null | undefined) => version == null ? '—' : 'V' + version;

export default function ProductionStations({ canSend, canControl }: { canSend: boolean; canControl: boolean }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const { data: stations, error, refresh, refreshing } = useProductionPoll((signal) => readStations(signal, lang));
  const rollouts = useProductionPoll((signal) => readStationRollouts(signal, lang), canSend, 10_000);
  const [onlyAttention, setOnlyAttention] = useState(false);
  const [search, setSearch] = useState('');
  const [phase, setPhase] = useState<'all' | 'AwaitingPublish' | 'AwaitingSwitch' | 'Running'>('all');
  const [rolloutOpen, setRolloutOpen] = useState(false);
  const [wizardOpen, setWizardOpen] = useState(false);
  const [selectedStationIds, setSelectedStationIds] = useState<string[]>([]);
  const [controlAction, setControlAction] = useState<StationControlAction | null>(null);
  const [pendingControlAction, setPendingControlAction] = useState<StationControlAction | null>(null);
  const [controlBatch, setControlBatch] = useState<StationControlBatch | null>(null);
  const [controlError, setControlError] = useState<string | null>(null);

  if (!stations && !error) return <Spin data-testid="production-stations-loading">{text('正在读取工位总览…', 'Loading station overview…')}</Spin>;

  const recent = new Map((canSend ? rollouts.data ?? [] : []).map((rollout) => [rollout.delivery.stationId, rollout]));
  const query = search.trim().toLocaleLowerCase();
  const rows = (stations ?? []).map((station) => {
    const followup = recent.get(station.id);
    const rollout = followup && stationRolloutState(station, followup, Boolean(error || rollouts.error));
    return { station, followup, rollout, rank: attentionRank(station, rollout) };
  });
  const visible = rows.filter(({ station, followup, rank, rollout }) => (!onlyAttention || error || rank > 0)
    && (phase === 'all' || !canSend || error || rollouts.error || rollout === phase)
    && (!query || [station.name, station.id, station.status?.job?.name, station.status?.jobId,
      station.target?.jobId, followup?.jobName, followup?.jobId].some((value) => value?.toLocaleLowerCase().includes(query))));
  if (!error) visible.sort((left, right) => right.rank - left.rank);
  const onlineCount = rows.filter(({ station }) => station.connection === 'Online').length;
  const attentionCount = rows.filter(({ rank }) => rank > 0).length;
  const simulation = productionDemoEnabled && rows.some(({ station }) => isDemoStation(station));
  const selected = rows.filter(({ station }) => selectedStationIds.includes(station.id));
  const controlIds = selected.filter(({ station }) => station.connection === 'Online'
    && station.productionControlEnabled).map(({ station }) => station.id);
  const startIds = selected.filter(({ station }) => controlIds.includes(station.id)
    && station.status?.state === 'Stopped').map(({ station }) => station.id);
  const stopIds = selected.filter(({ station }) => controlIds.includes(station.id)
    && station.status != null && station.status.lockedVersion != null
    && !['Stopped', 'Stopping'].includes(station.status.state)).map(({ station }) => station.id);
  const selectionTooLarge = selectedStationIds.length > 8;

  const runControl = async (action: StationControlAction, stationIds: string[]) => {
    if (controlAction || stationIds.length === 0 || stationIds.length > 8) return;
    setControlAction(action);
    setControlBatch(null);
    setControlError(null);
    try {
      setControlBatch(await controlStations(action, stationIds, lang));
      refresh();
      rollouts.refresh();
    } catch (failure) {
      setControlError(failure instanceof Error ? failure.message : text('多工位生产操作未完成或结果未确认', 'The multi-station production operation did not complete or its result is unconfirmed'));
    } finally {
      setControlAction(null);
    }
  };

  return <section className="station-overview" data-testid="production-stations-overview" aria-label={text('多工位总览', 'Multi-station overview')}>
    <div className="workstation-heading">
      <div><h2>{text('多工位总览', 'Multi-station overview')}</h2>
        {rows.length > 0 && <p>{error ? text('正在显示最后一次读取结果', 'Showing the last read result') : onlineCount + ' / ' + rows.length + text(' 在线 · ', ' online · ') + attentionCount + text(' 个需关注', ' need attention')}</p>}
      </div>
      <Space wrap>
        {rows.length > 0 && <>
          <Input data-testid="production-stations-search" allowClear aria-label={text('搜索工位或配方', 'Search stations or recipes')} placeholder={text('搜索工位或配方', 'Search stations or recipes')} value={search}
            onChange={(event) => setSearch(event.target.value)} />
          <Checkbox data-testid="production-stations-attention-checkbox" checked={onlyAttention} disabled={Boolean(error)} onChange={(event) => {
            setOnlyAttention(event.target.checked);
            if (event.target.checked) setPhase('all');
          }}>{text('仅看需关注', 'Attention only')}</Checkbox>
          {canSend && (recent.size > 0 || phase !== 'all') && <Select data-testid="production-stations-phase-select" aria-label={text('下发进度', 'Rollout progress')} className="station-rollout-filter" value={phase}
            disabled={Boolean(error || rollouts.error)} onChange={(value) => {
              setPhase(value);
              if (value !== 'all') setOnlyAttention(false);
            }} options={[
              { value: 'all', label: text('所有下发进度', 'All rollout progress') }, { value: 'AwaitingPublish', label: text('待发布', 'Awaiting publish') },
              { value: 'AwaitingSwitch', label: text('待切换', 'Awaiting switch') }, { value: 'Running', label: text('已切换运行', 'Switched and running') },
            ]} />}
        </>}
        <Button data-testid="production-stations-refresh-btn" loading={refreshing} onClick={() => { refresh(); rollouts.refresh(); }}>{text('刷新总览', 'Refresh overview')}</Button>
        {canControl && <Button data-testid="production-stations-start-selected-btn" type="primary" disabled={startIds.length === 0 || selectionTooLarge || controlAction !== null}
          loading={controlAction === 'Start'} onClick={() => setPendingControlAction('Start')}>{text('启动已选', 'Start selected')}</Button>}
        {canControl && <Button data-testid="production-stations-stop-selected-btn" danger disabled={stopIds.length === 0 || selectionTooLarge || controlAction !== null}
          loading={controlAction === 'Stop'} onClick={() => setPendingControlAction('Stop')}>{text('停止已选', 'Stop selected')}</Button>}
        {canSend && rows.length > 0 && <Button data-testid="production-stations-add-btn" disabled={simulation} onClick={() => setWizardOpen(true)}>{text('添加工位', 'Add station')}</Button>}
        {canSend && <Button data-testid="production-stations-rollout-btn" type="primary" disabled={!stations || Boolean(error) || simulation} onClick={() => setRolloutOpen(true)}>{text('配方分批下发', 'Batch recipe rollout')}</Button>}
      </Space>
    </div>
    {simulation && <Alert data-testid="production-stations-simulation" type="info" showIcon title={text('开发仿真工位', 'Development simulation stations')}
      description={text('当前宿主未配置真实工位，以下在线、待切换和超时数据仅用于界面预览；仿真状态下不允许新增工位或下发配方。', 'This host has no real stations configured; the online, switching, and timeout data below is for interface preview only. Adding stations or rolling out recipes is disabled while simulation is on.')} />}
    {error && <Alert data-testid="production-stations-error" type="warning" showIcon title={text('工位状态尚未确认', 'Station status not confirmed yet')} description={error} />}
    {canSend && rollouts.error && <Alert data-testid="production-stations-rollout-error" type="warning" showIcon title={text('工位下发进度未更新', 'Station rollout progress not updated')} description={rollouts.error} />}
    {canControl && selectedStationIds.length > 0 && <Alert
      type={selectionTooLarge ? 'error' : 'info'} showIcon
      title={text(`已选 ${selectedStationIds.length} 个工位`, `${selectedStationIds.length} station(s) selected`)}
      description={selectionTooLarge
        ? text('一次最多控制 8 个工位；请取消部分选择。', 'At most 8 stations can be controlled at once; clear part of the selection.')
        : text(`可启动 ${startIds.length} 个、可停止 ${stopIds.length} 个。没有控制令牌或当前离线的工位不会提交。`, `${startIds.length} can be started and ${stopIds.length} can be stopped. Stations without a control token or currently offline are not submitted.`)} />}
    {controlError && <Alert type="error" showIcon title={text('多工位生产操作结果未确认', 'Multi-station production operation result unconfirmed')} description={controlError}
      closable onClose={() => setControlError(null)} />}
    {controlBatch && <Alert type={controlBatch.stations.every((result) => result.succeeded) ? 'success' : 'warning'} showIcon
      title={`${controlBatch.action === 'Start' ? text('启动', 'Start') : text('停止', 'Stop')}${text('请求已完成：', ' request completed: ')}${controlBatch.stations.filter((result) => result.succeeded).length}/${controlBatch.stations.length}${text(' 成功', ' succeeded')}`}
      description={<ul style={{ margin: 0, paddingLeft: 18 }}>
        {controlBatch.stations.map((result) => <li key={result.stationId}>
          {text(`${result.stationName}（${result.stationId}）：`, `${result.stationName} (${result.stationId}): `)}{result.succeeded
            ? `${localizeStatus(result.state) ?? text('结果已确认', 'Result confirmed')}${result.jobId ? ` · ${result.jobId}` : ''}`
            : `${text('失败', 'Failed')} · ${result.detail ?? text('未知错误', 'Unknown error')}`}
        </li>)}
      </ul>}
      closable onClose={() => setControlBatch(null)} />}
    <Modal open={pendingControlAction !== null}
      title={pendingControlAction === 'Start' ? text(`启动 ${startIds.length} 个工位`, `Start ${startIds.length} station(s)`) : text(`停止 ${stopIds.length} 个工位`, `Stop ${stopIds.length} station(s)`)}
      footer={[
        <Button key="cancel" disabled={controlAction !== null} onClick={() => setPendingControlAction(null)}>{text('取消', 'Cancel')}</Button>,
        <Button key="confirm" type="primary" danger={pendingControlAction === 'Stop'} loading={controlAction !== null}
          onClick={() => {
            const action = pendingControlAction;
            if (!action) return;
            const ids = action === 'Start' ? startIds : stopIds;
            setPendingControlAction(null);
            void runControl(action, ids);
          }}>
          {pendingControlAction === 'Start' ? text('并发启动', 'Start concurrently') : text('并发停止', 'Stop concurrently')}
        </Button>,
      ]} destroyOnHidden
      onCancel={() => { if (!controlAction) setPendingControlAction(null); }}
    >
      {pendingControlAction === 'Start'
        ? text('各工位会使用自己的已配置生产作业并发启动。请确认现场设备、夹具与安全条件；离线或未配置控制令牌的工位不会提交。', 'Each station starts concurrently with its own configured production job. Confirm the on-site devices, fixtures, and safety conditions; stations that are offline or lack a control token are not submitted.')
        : text('各工位会并发停止各自的生产循环。离线或未配置控制令牌的工位不会提交。', 'Each station stops its own production cycle concurrently. Stations that are offline or lack a control token are not submitted.')}
    </Modal>
    {stations?.length === 0 && !error && <div data-testid="production-stations-empty" style={{ display: 'grid', gap: 8, justifyItems: 'center', paddingBottom: 4 }}>
      <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('当前宿主尚未配置工位', 'No stations configured on this host yet')} />
      <p style={{ margin: 0, maxWidth: 560, textAlign: 'center', color: 'var(--vs-text-4)', fontSize: 12, lineHeight: 1.7 }}>
        {text('工位登记要改总览宿主的站点配置并重启。用向导按后端同一套规则生成配置片段与令牌环境变量， 避免手写 ID、地址或令牌把宿主卡在启动校验上。', 'Registering stations requires changing the site configuration of the overview host and restarting it. Use the wizard to generate configuration snippets and token environment variables by the same rules as the backend, instead of hand-writing IDs, addresses, or tokens that stall the host at startup validation.')}
      </p>
      {canSend && <Button data-testid="production-stations-generate-btn" type="primary" onClick={() => setWizardOpen(true)}>{text('生成工位配置', 'Generate station configuration')}</Button>}
    </div>}
    {wizardOpen && <Suspense fallback={null}>
      <StationSetupWizard startIndex={rows.length} existingIds={rows.map(({ station }) => station.id)}
        stationCount={rows.length} onClose={() => setWizardOpen(false)} />
    </Suspense>}
    {canSend && rolloutOpen && stations && <RecipeRolloutDialog stations={stations}
      onCompleted={rollouts.refresh} onClose={() => setRolloutOpen(false)} />}
    {rows.length > 0 && <Table<(typeof rows)[number]> rowKey={({ station }) => station.id} size="middle" dataSource={visible} pagination={false}
      rowSelection={canControl ? {
        selectedRowKeys: selectedStationIds,
        onChange: (keys) => setSelectedStationIds(keys.map(String)),
        getCheckboxProps: ({ station }) => ({
          disabled: station.connection !== 'Online' || !station.productionControlEnabled,
          'aria-label': text(`选择${station.name}`, `Select ${station.name}`),
        }),
      } : undefined}
      scroll={{ x: 980 }} locale={{ emptyText: query || phase !== 'all' ? text('没有匹配的工位', 'No matching stations') : text('没有需要关注的工位', 'No stations need attention') }}
      columns={[
        { title: text('工位', 'Station'), width: 160, render: (_, { station }) => <>
          <strong>{station.name}</strong><div className="station-secondary">{station.id}</div>
        </> },
        { title: text('连接 / 运行', 'Connection / run'), width: 140, render: (_, { station }) => {
          const live = !error && station.connection === 'Online';
          return <>
            <Tag color={live ? 'green' : 'default'}>{error ? text('状态未确认', 'Status unconfirmed') : connectionLabels(lang)[station.connection]}</Tag>
            {station.status && <div className="station-secondary">{live ? '' : text('上次 · ', 'Last · ')}{localizeStatus(station.status.state)}</div>}
          </>;
        } },
        { title: text('配方版本', 'Recipe version'), width: 260, render: (_, { station, followup, rollout }) => <>
          <strong>{station.status?.job?.name ?? station.status?.jobId ?? '—'}</strong>
          <div className="station-secondary">{text('发布', 'Published')} {formatVersion(station.status?.job?.publishedVersion)} · {text('运行', 'Running')} {formatVersion(station.status?.lockedVersion)}</div>
          {station.target && <div className="station-secondary"
            title={station.target.workflowHash ?? undefined}>{text('目标', 'Target')} {station.target.jobId} / {formatVersion(station.target.version)}</div>}
          {(station.target || !followup) && <Tag color={error ? 'default' : station.versionCheck === 'Mismatch' ? 'red' : station.versionCheck === 'Matches' ? 'green' : 'default'}>
            {error && station.target ? text('待核验', 'Unverified') : versionLabels(lang)[station.versionCheck]}
          </Tag>}
          {followup && rollout && <div className="station-rollout-progress">
            <div className="station-secondary" title={followup.workflowHash}>
              {text('最新下发', 'Latest rollout')} {followup.jobName} · {text('来源', 'Source')} {formatVersion(followup.sourceVersion)}
              {followup.delivery.localVersion != null && ' → ' + text('本地 ', 'local ') + formatVersion(followup.delivery.localVersion)}
            </div>
            <Tag color={rolloutLabels(lang)[rollout].color}>{rolloutLabels(lang)[rollout].text}</Tag>
          </div>}
        </> },
        { title: text('生产 / 告警', 'Production / alarms'), width: 180, render: (_, { station: { status } }) => status ? <>
          <div>{status.lockedVersion == null && Number(status.cycleCount) > 0 ? text('上次会话 · ', 'Last session · ') : ''}{text('合格', 'OK')} {status.okCount} · {text('不合格', 'NG')} {status.ngCount}</div>
          <div className="station-secondary">{text('活动', 'Active')} {status.activeAlarms} · {text('待确认', 'Pending')} {status.pendingAlarms}</div>
        </> : '—' },
        { title: text('最后在线', 'Last seen'), width: 160, render: (_, { station }) =>
          station.lastSeenAt ? new Date(station.lastSeenAt).toLocaleString('zh-CN') : '—' },
        { title: text('操作台', 'Operator'), width: 90, render: (_, { station }) => {
          const href = operatorLink(station.operatorUrl);
          return href ? <a href={href} target="_blank" rel="noopener noreferrer" aria-label={text('打开' + station.name + '操作台', 'Open the operator console of ' + station.name)}>{text('打开', 'Open')}</a> : '—';
        } },
      ]} />}
  </section>;
}
