import { useCallback, useEffect, useRef, useState } from 'react';
import { Alert, Button, Checkbox, Empty, message, Modal, Select, Space, Spin, Table, Tag } from 'antd';
import { apiFetch, apiJson, readJsonResponse } from '../services/apiClient';
import { apiErrorMessage, readErrorPayload } from '../services/apiErrors';
import { jobs, production } from '../services/endpoints';
import type { ContractDto, JobDescriptor } from '../domain/types';
import { useProductionActions } from '../hooks/useProductionActions';
import { useProductionPoll } from '../hooks/useProductionPoll';
import { demoRecipeDeliveries, productionDemoEnabled } from '../domain/productionDemoData';
import { useI18n } from '../i18n/provider';
import type { Lang } from '../i18n/lang';

type Station = ContractDto<'ProductionStationOverview'>;
type Batch = ContractDto<'RecipeRolloutBatch'>;
type Receipt = ContractDto<'RecipeDeliveryReceipt'>;
type Finding = ContractDto<'Finding'>;

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

function useList<T>(endpoint: string) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [data, setData] = useState<T[]>();
  const [error, setError] = useState<string>();
  const [revision, setRevision] = useState(0);
  useEffect(() => {
    const lifecycle = new AbortController();
    const signal = AbortSignal.any([lifecycle.signal, AbortSignal.timeout(8_000)]);
    void apiJson<T[]>(endpoint, { signal, errorLabel: text('读取失败', 'Read failed') }).then((value) => {
      if (lifecycle.signal.aborted) return;
      if (!Array.isArray(value)) throw new Error(text('列表响应无效', 'Invalid list response'));
      signal.throwIfAborted();
      setData(value);
      setError(undefined);
    }).catch((reason) => {
      if (!lifecycle.signal.aborted) setError(reason instanceof Error ? reason.message : text('读取失败', 'Read failed'));
    });
    return () => lifecycle.abort();
  }, [endpoint, revision, text]);
  return { data, error, refresh: () => setRevision((value) => value + 1) };
}

async function readRecipeRolloutHistory(signal: AbortSignal, lang: Lang): Promise<Batch[]> {
  const history = await apiJson<unknown>(production.recipeRollouts, { signal, errorLabel: text(lang, '下发记录读取失败', 'Failed to read the rollout history') });
  if (!Array.isArray(history) || !history.every((batch) => batch && typeof batch.id === 'string'
    && typeof batch.jobId === 'string' && typeof batch.jobName === 'string' && Number.isInteger(batch.sourceVersion)
    && typeof batch.workflowHash === 'string' && typeof batch.createdAt === 'string' && Number.isFinite(Date.parse(batch.createdAt))
    && Array.isArray(batch.stations) && batch.stations.every((station: Batch['stations'][number]) => station &&
      typeof station.stationId === 'string' && ['Received', 'Rejected', 'Unconfirmed'].includes(station.outcome)))) {
    throw new Error(text(lang, '下发记录响应无效', 'Invalid rollout history response'));
  }
  return history;
}

const timeLabel = (value: string) => new Date(value).toLocaleString('zh-CN', { hour12: false });
const versionLabel = (version?: number | null) => version == null ? '—' : 'V' + version;
const failureDetails = (lang: Lang): Record<string, string> => ({
  timeout: text(lang, '等待工位响应超时', 'Timed out waiting for the station response'), connection_error: text(lang, '工位连接失败', 'Station connection failed'),
  receipt_mismatch: text(lang, '回执与下发版本不符', 'Receipt does not match the rollout version'), invalid_response: text(lang, '回执无效', 'Invalid receipt'),
});
const maxBatchStations = 8;
const publishedJob = (job: JobDescriptor) => job.versions?.find((version) => version.version === job.publishedVersion);

export function RecipeRolloutDialog({ stations, onCompleted, onClose }: {
  stations: Station[];
  onCompleted: () => void;
  onClose: () => void;
}) {
  const [jobId, setJobId] = useState<string>();
  const [stationIds, setStationIds] = useState<string[]>([]);
  const [lastBatch, setLastBatch] = useState<Batch>();
  const [retryBatch, setRetryBatch] = useState<Batch>();
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const recipes = useList<JobDescriptor>(jobs.list);
  const history = useProductionPoll((signal) => readRecipeRolloutHistory(signal, lang), true, 10_000);
  const [messages, holder] = message.useMessage();
  const { busy, error, call } = useProductionActions(true, messages, () => { history.refresh(); onCompleted(); });
  const pending = busy.has('send-recipes');
  const eligible = stations.filter((station) => station.recipeDeliveryEnabled);
  const selectedJob = recipes.data?.find((job) => job.id === jobId);
  const version = selectedJob && publishedJob(selectedJob);
  const recent = lastBatch && !history.data?.some((batch) => batch.id === lastBatch.id)
    ? [lastBatch, ...(history.data ?? [])].sort((left, right) => Date.parse(right.createdAt) - Date.parse(left.createdAt))
    : history.data ?? [];
  const matchesPublishedRecipe = (batch: Batch) => {
    const job = recipes.data?.find((candidate) => candidate.id === batch.jobId);
    const published = job && publishedJob(job);
    return published?.version === batch.sourceVersion && published.workflowHash === batch.workflowHash;
  };
  const retryAvailable = !retryBatch || matchesPublishedRecipe(retryBatch);
  const selectedCount = stationIds.length;
  const canSend = !recipes.error && !pending && retryAvailable && version && selectedCount > 0 && selectedCount <= maxBatchStations
    && stationIds.every((id) => eligible.some((station) => station.id === id));

  const send = () => {
    if (!canSend || !jobId || !version) return;
    void call({
      url: production.recipeRollouts, action: 'send-recipes', successMessage: text('批次结果已记录', 'Batch result recorded'),
      body: { jobId, sourceVersion: version.version, workflowHash: version.workflowHash, stationIds },
      onSuccess: (payload) => {
        const batch = payload as Batch | undefined;
        if (!batch?.id || !Array.isArray(batch.stations)) throw new Error(text('批次回执无效', 'Invalid batch receipt'));
        setLastBatch(batch);
      },
    });
  };

  return <Modal open title={text('配方分批下发', 'Batch recipe rollout')} footer={null} onCancel={onClose} closable={!pending}
    keyboard={!pending} mask={{ closable: !pending }} width="min(870px, calc(100vw - 32px))">
    {holder}
    <div className="recipe-rollout-form">
      <p>{text(`选择已发布的配方和本批工位。接收后生成本地草稿，由站点工程师发布。每批最多 ${maxBatchStations} 个工位。`, `Select a published recipe and the stations for this batch. Receipts create a local draft that the site engineer publishes. Up to ${maxBatchStations} stations per batch.`)}</p>
      <div className="workstation-heading"><label htmlFor="rollout-recipe">{text('来源配方', 'Source recipe')}</label>
        <Button size="small" disabled={pending} onClick={recipes.refresh}>{text('刷新来源', 'Refresh source')}</Button></div>
      <Select id="rollout-recipe" aria-label={text('来源配方', 'Source recipe')} placeholder={text('选择已发布版本', 'Select a published version')} value={jobId} disabled={pending}
        onChange={(id) => { setJobId(id); setRetryBatch(undefined); }} options={recipes.data?.filter((job) => publishedJob(job)).map((job) => ({
          value: job.id, label: job.name + ' · ' + versionLabel(job.publishedVersion),
        }))} />
      {version && <code className="station-secondary" title={version.workflowHash}>{text('流程指纹', 'Workflow fingerprint')} {version.workflowHash.slice(0, 12)}</code>}
      <fieldset className="operator-layout-widgets" disabled={pending}>
        <legend>{text(`本批工位（${selectedCount} / ${maxBatchStations}）`, `Stations in this batch (${selectedCount} / ${maxBatchStations})`)}</legend>
        {eligible.length === 0
          ? <span>{text('当前没有开通配方接收的工位。', 'No station currently has recipe delivery enabled.')}</span>
          : <Checkbox.Group<string> className="recipe-rollout-stations" value={stationIds} onChange={setStationIds}
            options={eligible.map((station) => ({ value: station.id,
              label: station.name + (station.connection === 'Online' ? '' : text('（未在线）', ' (offline)')),
              disabled: selectedCount >= maxBatchStations && !stationIds.includes(station.id),
            }))} />}
      </fieldset>
      {retryBatch && <Alert type={retryAvailable ? 'info' : 'warning'} showIcon
        title={retryAvailable ? text('已重选上批待处理工位，请核对后下发', 'Pending stations from the last batch are re-selected; reconcile before rollout') : text('来源已发布版本变化，请重新选择配方', 'The published source version changed; select the recipe again')}
        action={<Button size="small" disabled={pending} onClick={() => { setRetryBatch(undefined); setJobId(undefined); setStationIds([]); }}>{text('退出重试', 'Exit retry')}</Button>} />}
      {recipes.error && <Alert type="error" showIcon title={recipes.error} />}
      {error && <Alert type="error" showIcon title={error} />}
      <Button type="primary" loading={pending} disabled={!canSend} onClick={send}>{text('下发本批', 'Roll out this batch')}</Button>
    </div>
    <div className="workstation-heading"><h3>{text('批次记录', 'Batch history')}</h3><Button size="small" loading={history.refreshing} onClick={history.refresh}>{text('刷新记录', 'Refresh history')}</Button></div>
    {history.error && <Alert type="warning" showIcon title={history.error} />}
    {!history.data && !lastBatch ? (!history.error && <Spin />) : <Table<Batch> rowKey="id" size="small" dataSource={recent}
      pagination={{ pageSize: 5, hideOnSinglePage: true }} columns={[
        { title: text('来源版本', 'Source version'), render: (_, row) => <div title={row.workflowHash}>{row.jobName} · {versionLabel(row.sourceVersion)}</div> },
        { title: text('下发时间', 'Rollout time'), render: (_, row) => timeLabel(row.createdAt) },
        { title: text('工位回执', 'Station receipts'), render: (_, row) => row.stations.map((station) => {
          const received = station.outcome === 'Received';
          const detail = station.detail ? failureDetails(lang)[station.detail] ?? station.detail : undefined;
          return <div key={station.stationId} className="rollout-receipt">
            <span>{station.stationName}</span>
            <Tag color={received ? 'green' : station.outcome === 'Rejected' ? 'red' : 'orange'}>
              {received ? text(`已接收 · 本地 ${versionLabel(station.localVersion)}`, `Received · local ${versionLabel(station.localVersion)}`) : station.outcome === 'Rejected' ? text('工位拒绝', 'Station rejected') : text('未确认', 'Unconfirmed')}
            </Tag>
            {detail && <span className="station-secondary">{detail}</span>}
          </div>;
        }) },
        { title: text('后续操作', 'Follow-up'), render: (_, row) => {
          const retryIds = row.stations.filter((station) => station.outcome !== 'Received' && eligible.some((item) => item.id === station.stationId))
            .map((station) => station.stationId);
          return retryIds.length > 0 && <Button size="small" disabled={pending || Boolean(recipes.error) || Boolean(history.error) || !matchesPublishedRecipe(row)}
            onClick={() => { setRetryBatch(row); setJobId(row.jobId); setStationIds(retryIds); }}>{text('重选待处理工位', 'Re-select pending stations')}</Button>;
        } },
      ]} />}
  </Modal>;
}

export function RecipeDeliveryInbox({ onPublished }: { onPublished: () => void }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const deliveries = useList<Receipt>(production.recipeDeliveries);
  const [candidate, setCandidate] = useState<Receipt>();
  const simulation = productionDemoEnabled && deliveries.data?.length === 0;
  const rows = simulation ? demoRecipeDeliveries() : deliveries.data;
  return <section className="station-overview" aria-label={text('工位配方收件箱', 'Station recipe inbox')}>
    <div className="workstation-heading">
      <h2>{text('工位配方收件箱', 'Station recipe inbox')}</h2><Button onClick={deliveries.refresh}>{text('刷新收件箱', 'Refresh inbox')}</Button>
    </div>
    {simulation && <Alert type="info" showIcon title={text('开发仿真收件箱', 'Development simulation inbox')}
      description={text('以下配方回执用于预览待发布、待验证和已发布状态；仿真记录不会写入工位或触发真实发布。', 'These recipe receipts preview the awaiting-publish, awaiting-validation and published states; simulation records are not written to stations and never trigger a real publish.')} />}
    {deliveries.error && <Alert type="warning" showIcon title={deliveries.error} />}
    {rows && (rows.length === 0 ? <Empty description={text('暂无收到的配方', 'No recipes received yet')} /> :
      <Table<Receipt> dataSource={rows} rowKey="id" size="small" scroll={{ x: 720 }}
        pagination={{ pageSize: 8, hideOnSinglePage: true }} columns={[
          { title: text('收到的配方', 'Received recipe'), render: (_, row) => <div title={row.workflowHash}>{row.jobName} · {row.jobId}</div> },
          { title: text('来源 / 本地', 'Source / local'), render: (_, row) => versionLabel(row.sourceVersion) + ' / ' + versionLabel(row.localVersion) },
          { title: text('当前发布', 'Published'), render: (_, row) => versionLabel(row.publishedVersion) },
          { title: text('接收时间', 'Received at'), render: (_, row) => timeLabel(row.receivedAt) },
          { title: text('处理', 'Action'), render: (_, row) => row.publishedVersion === row.localVersion ? <Tag color="green">{text('已发布', 'Published')}</Tag> :
            simulation ? <Tag color="blue">{text('仿真待发布', 'Simulation · awaiting publish')}</Tag>
              : <Button size="small" disabled={Boolean(deliveries.error)} onClick={() => setCandidate(row)}>{text('核对并发布', 'Reconcile and publish')}</Button> },
        ]} />)}
    {!deliveries.data && !deliveries.error && <Spin />}
    {candidate && <ReviewRecipeDelivery receipt={candidate} onClose={() => { setCandidate(undefined); deliveries.refresh(); }}
      onPublished={() => { setCandidate(undefined); deliveries.refresh(); onPublished(); }} />}
  </section>;
}

function ReviewRecipeDelivery({ receipt, onClose, onPublished }: {
  receipt: Receipt; onClose: () => void; onPublished: () => void;
}) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [findings, setFindings] = useState<Finding[]>();
  const [ack, setAck] = useState(false);
  const request = useRef<AbortController | undefined>(undefined);
  useEffect(() => () => request.current?.abort(), []);
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);

  const publish = async () => {
    if (request.current || (findings && !ack)) return;
    const controller = new AbortController();
    request.current = controller;
    const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(20_000)]);
    setBusy(true);
    setError(undefined);
    try {
      const response = await apiFetch(production.publishRecipeDelivery(receipt.id), {
        method: 'POST', signal, headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ expectedUpdatedAt: receipt.jobUpdatedAt, acknowledgeMaturityNodes: ack }),
      });
      if (response.ok) {
        const published: Partial<JobDescriptor> | null = await readJsonResponse(response, { errorLabel: text('发布回执读取失败', 'Failed to read the publish receipt') });
        signal.throwIfAborted();
        if (published?.id !== receipt.jobId || published.publishedVersion !== receipt.localVersion)
          throw new Error(text('发布回执与本地版本不符。', 'The publish receipt does not match the local version.'));
        onPublished();
        return;
      }
      const payload = await readErrorPayload(response) as Partial<ContractDto<'AcknowledgementRequired'>> | null;
      signal.throwIfAborted();
      if (response.status === 409 && payload?.code === 'NODE_MATURITY_ACK_REQUIRED' && Array.isArray(payload.findings)) {
        setFindings(payload.findings);
        setAck(false);
        return;
      }
      setError(apiErrorMessage(payload, text('发布未完成（HTTP ' + response.status + '）', 'Publish not completed (HTTP ' + response.status + ')')));
    } catch (reason) {
      if (!controller.signal.aborted) setError(text('发布结果未确认，请关闭后核对当前发布版本。',
        'Publish result unconfirmed; close this dialog and reconcile the current published version.') +
        (reason instanceof Error && !signal.aborted ? reason.message : ''));
    } finally {
      if (!controller.signal.aborted) { request.current = undefined; setBusy(false); }
    }
  };

  return <Modal open title={text('核对工位配方', 'Reconcile station recipe')} okText={text('发布本地版本', 'Publish local version')} cancelText={text('关闭', 'Close')} onCancel={onClose}
    onOk={() => void publish()} confirmLoading={busy} closable={!busy} keyboard={!busy}
    mask={{ closable: !busy }} cancelButtonProps={{ disabled: busy }} okButtonProps={{ disabled: Boolean(findings && !ack) }}>
    <Space orientation="vertical">
      <strong>{receipt.jobName} · {text(`本地 ${versionLabel(receipt.localVersion)}`, `local ${versionLabel(receipt.localVersion)}`)}</strong>
      <span>{text(`当前发布 ${versionLabel(receipt.publishedVersion)} · 来源 ${versionLabel(receipt.sourceVersion)}`, `Published ${versionLabel(receipt.publishedVersion)} · source ${versionLabel(receipt.sourceVersion)}`)}</span>
      <code className="rollout-fingerprint">{receipt.workflowHash}</code>
      <p>{text('发布会更新该配方的本地发布版本。正在运行的生产会话继续使用启动时锁定的版本。', 'Publishing updates the local published version of this recipe. Running production sessions keep the version locked at start-up.')}</p>
      {receipt.requiresValidation && <Alert type="info" showIcon title={text('此版本须在站点通过数据集验证。请在设计端关联该本地版本。', 'This version must pass dataset validation at the site. Link that local version on the design side.')} />}
      {findings && <Alert type="warning" showIcon title={text('请核对预览或实验节点', 'Reconcile the preview or experiment nodes')}
        description={<><ul>{findings.map((finding) => <li key={finding.nodeId}>{finding.nodeType} · {finding.reason}</li>)}</ul>
          <Checkbox checked={ack} disabled={busy} onChange={(event) => setAck(event.target.checked)}>{text('我已核对这些节点', 'I have reconciled these nodes')}</Checkbox></>} />}
      {error && <Alert type="error" showIcon title={error} />}
    </Space>
  </Modal>;
}
