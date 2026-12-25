import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Card, Checkbox, Col, Input, Modal, Popconfirm, Progress, Row, Segmented, Select, Space, Statistic, Table, Tag, Typography, message, notification } from 'antd';
import type { MediaItemDescriptor, RunTraceRecord, ValidationDatasetDetail, ValidationDatasetSummary, ValidationResultRecord, ValidationRunRecord, WorkflowPayload } from '../domain/types';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { flashDocumentTitle, playBatchCompletionTone, useBatchCompletionNotice } from '../hooks/useBatchCompletionNotice';
import { apiJsonResult } from '../services/apiClient';
import { ai, jobs as jobEndpoints, validation, apiUrl } from '../services/endpoints';
import DataErrorAlert from './DataErrorAlert';
import ValidationComparisonCard from './validation/ValidationComparisonCard';
import { buildValidationResultsCsv, summarizeFailedNodes, validateWorkflowJson } from './validation/validationUtils';

type Props = {
  open: boolean;
  onClose: () => void;
  currentWorkflow?: WorkflowPayload;
  initialWorkflow?: WorkflowPayload;
  autoLinkRecipe?: { jobId: string; version: number };
  /** 从结果行打开对应验证运行（图像、节点结果与诊断）；未注入时只展示结果文本。 */
  onOpenTrace?: (runId: string) => void;
};
const clsColor: Record<string, string> = { TRUE_OK: 'green', TRUE_NG: 'green', FALSE_OK: 'red', FALSE_NG: 'orange', ERROR: 'volcano' };

export type DatasetHealthFinding = {
  severity: string;
  category: string;
  title: string;
  detail: string;
  recommendedAction: string;
};

export type DatasetHealthCheckResponse = {
  checkId: string;
  collection?: string | null;
  overallHealth: string;
  healthScore: number;
  totalItems: number;
  sampledItems: number;
  labelDistribution: Record<string, number>;
  missingOrCorruptCount: number;
  duplicateCount: number;
  duplicateRate: number;
  abnormalResolutionCount: number;
  abnormalResolutionRate: number;
  findings: DatasetHealthFinding[];
  recommendations: string[];
  summary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

const datasetHealthColor = (health: string) => {
  const normalized = health.trim().toLowerCase();
  if (normalized === 'critical') return 'red';
  if (normalized === 'warning') return 'orange';
  return 'green';
};

const datasetSeverityColor = (severity: string) => {
  const normalized = severity.trim().toLowerCase();
  if (normalized === 'critical' || normalized === 'error') return 'red';
  if (normalized === 'warning' || normalized === 'warn') return 'orange';
  return 'blue';
};

export default function DatasetValidationPanel({ open, onClose, currentWorkflow, initialWorkflow, autoLinkRecipe, onOpenTrace }: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [datasets, setDatasets] = useState<ValidationDatasetSummary[]>([]);
  const [datasetId, setDatasetId] = useState<string>();
  const [detail, setDetail] = useState<ValidationDatasetDetail>();
  const [traces, setTraces] = useState<RunTraceRecord[]>([]);
  const [selectedTraceIds, setSelectedTraceIds] = useState<string[]>([]);
  const [mediaItems, setMediaItems] = useState<MediaItemDescriptor[]>([]);
  const [selectedMediaRefs, setSelectedMediaRefs] = useState<string[]>([]);
  const [runs, setRuns] = useState<ValidationRunRecord[]>([]);
  const [selectedRunId, setSelectedRunId] = useState<string>();
  const [selectedRun, setSelectedRun] = useState<ValidationRunRecord>();
  const [workflowSourceRunId, setWorkflowSourceRunId] = useState<string>();
  const [workflowText, setWorkflowText] = useState('');
  const [createOpen, setCreateOpen] = useState(false);
  const [newName, setNewName] = useState(() => text('验证数据集', 'Validation dataset'));
  const [newDescription, setNewDescription] = useState('');
  const [baselineRunId, setBaselineRunId] = useState<string>();
  const [candidateRunId, setCandidateRunId] = useState<string>();
  const [resultFilter, setResultFilter] = useState<'all' | 'misclassified' | 'errors'>('all');
  const [itemFilter, setItemFilter] = useState<'all' | 'OK' | 'NG' | 'notReady'>('all');
  const [selectedItemIds, setSelectedItemIds] = useState<string[]>([]);
  const [bulkLabel, setBulkLabel] = useState<'OK' | 'NG'>('OK');
  const [bulkBusy, setBulkBusy] = useState(false);
  const [busy, setBusy] = useState(false);
  const [healthChecking, setHealthChecking] = useState(false);
  const [healthError, setHealthError] = useState<string>();
  const [healthReport, setHealthReport] = useState<DatasetHealthCheckResponse>();
  const [sourcesCollapsed, setSourcesCollapsed] = useState(false);
  const [traceSearch, setTraceSearch] = useState('');
  const [hideAddedTraces, setHideAddedTraces] = useState(false);
  const [mediaSearch, setMediaSearch] = useState('');
  const [hideAddedMedia, setHideAddedMedia] = useState(false);
  const [loadErrors, setLoadErrors] = useState<Partial<Record<'datasets' | 'traces' | 'media' | 'detail' | 'run' | 'autoLink', string>>>({});
  const setSourceError = useCallback((source: 'datasets' | 'traces' | 'media' | 'detail' | 'run' | 'autoLink', error?: string) => {
    setLoadErrors((prev) => {
      if (prev[source] === error) return prev;
      const next = { ...prev };
      if (error) next[source] = error;
      else delete next[source];
      return next;
    });
  }, []);
  const loadError = useMemo(() => {
    const messages = Object.values(loadErrors).filter((msg): msg is string => Boolean(msg));
    return messages.length ? messages.join('；') : undefined;
  }, [loadErrors]);
  const [autoLinkRunId, setAutoLinkRunId] = useState<string>();
  const [messageApi, holder] = message.useMessage();
  const [notify, notificationHolder] = notification.useNotification();
  // 数据集/运行详情按选择变化并发加载：只有最后一次请求可以写状态，旧响应必须丢弃，
  // 否则慢响应会把新选择的数据集明细或运行结果覆盖成上一个对象。
  const detailRequest = useRef(0);
  const runRequest = useRef(0);
  const detailAbort = useRef<AbortController | null>(null);
  const runAbort = useRef<AbortController | null>(null);
  const detailDatasetId = useRef<string | undefined>(undefined);
  const autoLinkedRunRef = useRef<string | undefined>(undefined);

  const datasetItems = useMemo(() => detail?.items ?? [], [detail]);
  const existingTraceRefs = useMemo(
    () => new Set(datasetItems.filter((x) => x.sourceKind === 'TRACE').map((x) => x.sourceRef)),
    [datasetItems]
  );
  const existingMediaRefs = useMemo(
    () => new Set(datasetItems.filter((x) => x.sourceKind === 'MEDIA').map((x) => x.sourceRef)),
    [datasetItems]
  );
  const replayableTraces = useMemo(() => traces.filter((x) => x.hasReplayInput || x.hasReplayFrameSet), [traces]);
  const filteredReplayableTraces = useMemo(() => {
    const q = traceSearch.trim().toLowerCase();
    return replayableTraces.filter((item) => {
      if (hideAddedTraces && existingTraceRefs.has(item.runId)) return false;
      if (!q) return true;
      return item.runId.toLowerCase().includes(q) || (item.workflowName ?? '').toLowerCase().includes(q);
    });
  }, [replayableTraces, traceSearch, hideAddedTraces, existingTraceRefs]);
  const labeledMediaItems = useMemo(() => mediaItems.filter((x) => x.label === 'OK' || x.label === 'NG'), [mediaItems]);
  const filteredMediaItems = useMemo(() => {
    const q = mediaSearch.trim().toLowerCase();
    return labeledMediaItems.filter((item) => {
      if (hideAddedMedia && existingMediaRefs.has(item.relativePath)) return false;
      if (!q) return true;
      return item.name.toLowerCase().includes(q) || item.relativePath.toLowerCase().includes(q);
    });
  }, [labeledMediaItems, mediaSearch, hideAddedMedia, existingMediaRefs]);
  const workflowJsonCheck = useMemo(() => validateWorkflowJson(workflowText), [workflowText]);
  const failedNodeSummary = useMemo(() => summarizeFailedNodes(selectedRun?.results ?? []), [selectedRun]);
  const filteredItems = useMemo(() => datasetItems.filter((item) => {
    if (itemFilter === 'OK') return item.expectedDisposition === 'OK';
    if (itemFilter === 'NG') return item.expectedDisposition === 'NG';
    if (itemFilter === 'notReady') return !item.replayReady;
    return true;
  }), [datasetItems, itemFilter]);
  useEffect(() => { setSelectedItemIds([]); }, [datasetId, itemFilter]);
  const resultRows = useMemo(() => {
    const rows = selectedRun?.results ?? [];
    if (resultFilter === 'errors') return rows.filter((row) => row.classification === 'ERROR');
    if (resultFilter === 'misclassified') return rows.filter((row) => row.classification === 'FALSE_OK' || row.classification === 'FALSE_NG');
    return rows;
  }, [resultFilter, selectedRun]);

  const loadDatasets = useCallback(async () => {
    const result = await apiJsonResult<ValidationDatasetSummary[]>(validation.datasets, { errorLabel: text('读取验证数据集失败', 'Failed to read validation datasets') });
    if (!result.ok) {
      // 失败≠空集：此前直接 return，界面保持空表，现场会误判为"没有数据集"。
      setSourceError('datasets', result.message);
      return;
    }
    const data = result.data;
    setDatasets(data);
    setSourceError('datasets', undefined);
    if (data.length) setDatasetId((current) => current || data[0].id);
  }, [setSourceError, text]);
  const loadTraces = useCallback(async () => {
    const result = await apiJsonResult<RunTraceRecord[]>(apiUrl('traces?take=500'), { errorLabel: text('读取追溯记录失败', 'Failed to read trace records') });
    if (!result.ok) {
      setSourceError('traces', result.message);
      return;
    }
    setSourceError('traces', undefined);
    setTraces(result.data);
  }, [setSourceError, text]);
  const loadMedia = useCallback(async () => {
    const result = await apiJsonResult<MediaItemDescriptor[]>(apiUrl('media/items?take=500'), { errorLabel: text('读取媒体库失败', 'Failed to read media library') });
    if (!result.ok) {
      setSourceError('media', result.message);
      return;
    }
    setSourceError('media', undefined);
    setMediaItems(result.data);
  }, [setSourceError, text]);
  const retrySources = () => { setLoadErrors({}); void loadDatasets(); void loadTraces(); void loadMedia(); };
  const loadDetail = useCallback(async (id: string) => {
    const request = ++detailRequest.current;
    detailAbort.current?.abort();
    const controller = new AbortController();
    detailAbort.current = controller;
    if (detailDatasetId.current !== id) {
      detailDatasetId.current = id;
      setDetail(undefined); setRuns([]);
    }
    try {
      const [datasetResult, runResult] = await Promise.all([
        apiJsonResult<ValidationDatasetDetail>(validation.dataset(id), { signal: controller.signal, errorLabel: text('读取数据集明细失败', 'Failed to read dataset details') }),
        apiJsonResult<ValidationRunRecord[]>(validation.datasetRuns(id), { signal: controller.signal, errorLabel: text('读取验证运行失败', 'Failed to read validation runs') })
      ]);
      if (request !== detailRequest.current || controller.signal.aborted) return;
      if (!datasetResult.ok) {
        setSourceError('detail', datasetResult.message);
      } else {
        setSourceError('detail', undefined);
        const data = datasetResult.data;
        setDetail(data);
        const sourceRunId = data.items.find((x) => x.sourceKind === 'TRACE' && x.sourceRunId)?.sourceRunId;
        if (sourceRunId) setWorkflowSourceRunId((current) => current || sourceRunId);
      }
      if (runResult.ok) {
        const data = runResult.data;
        setRuns(data);
        if (data.length) setSelectedRunId((current) => current || data[0].runId);
      }
    } catch (error) {
      if (controller.signal.aborted || request !== detailRequest.current) return;
      setSourceError('detail', error instanceof Error ? text(`读取数据集明细失败：${error.message}`, `Failed to read dataset details: ${error.message}`) : text('读取数据集明细失败：网络请求未完成', 'Failed to read dataset details: request did not complete'));
    }
  }, [setSourceError, text]);
  const loadRun = useCallback(async (id: string) => {
    const request = ++runRequest.current;
    runAbort.current?.abort();
    const controller = new AbortController();
    runAbort.current = controller;
    try {
      const result = await apiJsonResult<ValidationRunRecord>(apiUrl(`validation/runs/${id}?includeResults=true`), { signal: controller.signal, errorLabel: text('读取验证运行详情失败', 'Failed to read validation run details') });
      if (request !== runRequest.current || controller.signal.aborted) return;
      if (!result.ok) {
        setSourceError('run', result.message);
        return;
      }
      setSourceError('run', undefined);
      setSelectedRun(result.data);
    } catch (error) {
      if (controller.signal.aborted || request !== runRequest.current) return;
      setSourceError('run', error instanceof Error ? text(`读取验证运行详情失败：${error.message}`, `Failed to read validation run details: ${error.message}`) : text('读取验证运行详情失败：网络请求未完成', 'Failed to read validation run details: request did not complete'));
    }
  }, [setSourceError, text]);

  // 批量验证在后台跑：结束时主动提醒，避免用户切去看画布后忘记回来看结果。
  const announceRunFinished = useCallback((run: ValidationRunRecord) => {
    const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
    const datasetName = detail?.dataset.id === run.datasetId ? detail.dataset.name : run.datasetId;
    const summary = run.summary;
    const title = run.status === 'Completed'
      ? text('批量验证完成', 'Batch validation completed')
      : run.status === 'Cancelled'
        ? text('批量验证已取消', 'Batch validation cancelled')
        : text('批量验证失败', 'Batch validation failed');
    const accuracyText = typeof summary?.accuracy === 'number' ? `${(summary.accuracy * 100).toFixed(1)}%` : '-';
    const description = summary
      ? text(`${datasetName} · 准确率 ${accuracyText} · 误判 OK ${summary.falseOk} · 误判 NG ${summary.falseNg} · 错误 ${summary.errors}`,
        `${datasetName} · accuracy ${accuracyText} · false OK ${summary.falseOk} · false NG ${summary.falseNg} · errors ${summary.errors}`)
      : text(`${datasetName} · ${run.error ?? '未生成汇总'}`, `${datasetName} · ${run.error ?? 'No summary'}`);
    const notice = { title, description, duration: 0, placement: 'topRight' as const, onClick: () => setSelectedRunId(run.runId) };
    if (run.status === 'Completed') notify.success(notice); else notify.warning(notice);
    if (document.hidden) {
      playBatchCompletionTone();
      flashDocumentTitle(title);
    }
  }, [detail, lang, notify]);
  useBatchCompletionNotice(runs, announceRunFinished);

  useEffect(() => { if (open) { void loadDatasets(); void loadTraces(); void loadMedia(); } }, [open, loadDatasets, loadTraces, loadMedia]);
  useEffect(() => {
    if (!open || !initialWorkflow) return;
    setWorkflowSourceRunId(undefined);
    setWorkflowText(JSON.stringify(initialWorkflow, null, 2));
    setAutoLinkRunId(undefined);
    autoLinkedRunRef.current = undefined;
  }, [open, initialWorkflow]);
  useEffect(() => () => { detailAbort.current?.abort(); runAbort.current?.abort(); }, []);
  useEffect(() => { if (open && datasetId) void loadDetail(datasetId); }, [open, datasetId, loadDetail]);
  useEffect(() => { if (open && selectedRunId) void loadRun(selectedRunId); }, [open, selectedRunId, loadRun]);
  useEffect(() => {
    if (!open || !runs.some((x) => x.status === 'Running' || x.status === 'Queued') || !datasetId) return;
    const timer = window.setInterval(() => { void loadDetail(datasetId); if (selectedRunId) void loadRun(selectedRunId); }, 1000);
    return () => window.clearInterval(timer);
  }, [open, datasetId, selectedRunId, runs, loadDetail, loadRun]);
  useEffect(() => {
    if (!open || !autoLinkRecipe || !autoLinkRunId || autoLinkedRunRef.current === autoLinkRunId) return;
    const run = runs.find((item) => item.runId === autoLinkRunId);
    if (!run || run.status === 'Running' || run.status === 'Queued') return;
    autoLinkedRunRef.current = autoLinkRunId;
    if (run.status !== 'Completed') {
      setSourceError('autoLink', text(`V${autoLinkRecipe.version} 的验证未完成（${localizeStatus(run.status)}），未自动关联。`, `Validation for V${autoLinkRecipe.version} did not finish (${localizeStatus(run.status)}); not linked automatically.`));
      return;
    }
    void (async () => {
      const result = await apiJsonResult<{ accepted?: boolean; reason?: string }>(jobEndpoints.validate(autoLinkRecipe.jobId, autoLinkRecipe.version), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ validationRunId: autoLinkRunId }), errorLabel: text('验证完成，但自动关联到配方版本失败', 'Validation finished, but linking to the recipe version failed')
      });
      if (!result.ok) {
        setSourceError('autoLink', result.message);
        return;
      }
      const data = result.data;
      if (!data.accepted) {
        setSourceError('autoLink', text(`验证已完成，但未达到 V${autoLinkRecipe.version} 的发布门槛：${data.reason ?? '验证策略未通过'}`, `Validation finished but did not meet the release gate for V${autoLinkRecipe.version}: ${data.reason ?? 'validation policy not satisfied'}`));
        return;
      }
      setSourceError('autoLink', undefined);
      messageApi.success(text(`V${autoLinkRecipe.version} 验证通过并已自动关联`, `V${autoLinkRecipe.version} passed validation and was linked automatically`));
    })().catch((error) => {
      setSourceError('autoLink', error instanceof Error ? text(`验证完成，但自动关联失败：${error.message}`, `Validation finished, but automatic linking failed: ${error.message}`) : text('验证完成，但自动关联失败', 'Validation finished, but automatic linking failed'));
    });
  }, [autoLinkRecipe, autoLinkRunId, messageApi, open, runs, setSourceError, text]);

  const createDataset = async () => {
    const result = await apiJsonResult<{ dataset: { id: string } }>(validation.datasets, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name: newName, description: newDescription }), errorLabel: text('创建数据集失败', 'Failed to create dataset') });
    if (!result.ok) return messageApi.error(result.message);
    setCreateOpen(false); setDatasetId(result.data.dataset.id); await loadDatasets();
  };
  const deleteCurrentDataset = async () => {
    if (!datasetId) return;
    const deletedId = datasetId;
    const result = await apiJsonResult<unknown>(validation.dataset(deletedId), {
      method: 'DELETE',
      errorLabel: text('删除数据集失败', 'Failed to delete dataset'),
    });
    if (!result.ok) return messageApi.error(result.message);
    messageApi.success(text('已删除数据集', 'Dataset deleted'));
    setDatasets((prev) => {
      const next = prev.filter((item) => item.id !== deletedId);
      setDatasetId(next[0]?.id);
      return next;
    });
    setDetail(undefined);
    setRuns([]);
    setSelectedRunId(undefined);
    setSelectedRun(undefined);
    setBaselineRunId(undefined);
    setCandidateRunId(undefined);
  };
  const exportResultsCsv = () => {
    if (!selectedRun || !resultRows.length) return;
    const csv = buildValidationResultsCsv(resultRows as ValidationResultRecord[]);
    const blob = new Blob([csv], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `validation-${selectedRun.runId.slice(0, 12)}.csv`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  };
  const addSelected = async () => {
    if (!datasetId || selectedTraceIds.length === 0) return;
    const items = selectedTraceIds.map((id) => { const t = traces.find((x) => x.runId === id); return { sourceKind: 'TRACE', sourceRef: id, expectedDisposition: t?.disposition === 'OK' ? 'OK' : 'NG' }; });
    const result = await apiJsonResult<ValidationDatasetDetail>(validation.datasetItems(datasetId), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ items }), errorLabel: text('添加样本失败', 'Failed to add samples') });
    if (!result.ok) return messageApi.error(result.message);
    setSelectedTraceIds([]); setDetail(result.data); await loadDatasets();
  };
  const addSelectedMedia = async () => {
    if (!datasetId || selectedMediaRefs.length === 0) return;
    const items = selectedMediaRefs.map((ref) => {
      const item = mediaItems.find((x) => x.relativePath === ref);
      const label = item?.label === 'NG' ? 'NG' : 'OK';
      return { sourceKind: 'MEDIA', sourceRef: ref, expectedDisposition: label };
    });
    const result = await apiJsonResult<ValidationDatasetDetail>(validation.datasetItems(datasetId), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ items }), errorLabel: text('添加媒体样本失败', 'Failed to add media samples') });
    if (!result.ok) return messageApi.error(result.message);
    setSelectedMediaRefs([]); setDetail(result.data); await loadDatasets();
  };
  const updateLabel = async (itemId: string, expectedDisposition: 'OK' | 'NG') => {
    if (!datasetId) return;
    const result = await apiJsonResult<ValidationDatasetDetail>(validation.datasetItem(datasetId, itemId), { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ expectedDisposition }), errorLabel: text('修改样本标签失败', 'Failed to update sample label') });
    if (!result.ok) return messageApi.error(result.message);
    setDetail(result.data);
  };
  const removeItem = async (itemId: string) => {
    if (!datasetId) return;
    const result = await apiJsonResult<unknown>(validation.datasetItem(datasetId, itemId), { method: 'DELETE', errorLabel: text('移除样本失败', 'Failed to remove sample') });
    if (!result.ok) return messageApi.error(result.message);
    await loadDetail(datasetId);
  };
  const bulkSetLabel = async () => {
    if (!datasetId || selectedItemIds.length === 0) return;
    setBulkBusy(true);
    let failed = 0;
    // 分批并发，避免上百个样本同时写 SQLite 互相抢锁。
    for (let index = 0; index < selectedItemIds.length; index += 6) {
      const batch = selectedItemIds.slice(index, index + 6);
      const results = await Promise.all(batch.map((itemId) => apiJsonResult<ValidationDatasetDetail>(
        validation.datasetItem(datasetId, itemId),
        { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ expectedDisposition: bulkLabel }), errorLabel: text('批量修改样本标签失败', 'Failed to update sample labels') }
      )));
      failed += results.filter((result) => !result.ok).length;
    }
    setBulkBusy(false);
    setSelectedItemIds([]);
    await loadDetail(datasetId);
    if (failed > 0) messageApi.error(text(`批量改标签完成，${failed} 个样本失败，请刷新后核对`, `${failed} sample(s) failed; refresh and verify`));
    else messageApi.success(text(`已把 ${selectedItemIds.length} 个样本设为${bulkLabel === 'OK' ? '合格' : '不合格'}`, `Updated ${selectedItemIds.length} sample(s) to ${bulkLabel}`));
  };
  const bulkRemove = async () => {
    if (!datasetId || selectedItemIds.length === 0) return;
    setBulkBusy(true);
    let failed = 0;
    for (let index = 0; index < selectedItemIds.length; index += 6) {
      const batch = selectedItemIds.slice(index, index + 6);
      const results = await Promise.all(batch.map((itemId) => apiJsonResult<unknown>(
        validation.datasetItem(datasetId, itemId),
        { method: 'DELETE', errorLabel: text('批量移除样本失败', 'Failed to remove samples') }
      )));
      failed += results.filter((result) => !result.ok).length;
    }
    setBulkBusy(false);
    setSelectedItemIds([]);
    await loadDetail(datasetId);
    if (failed > 0) messageApi.error(text(`批量移除完成，${failed} 个样本失败，请刷新后核对`, `${failed} sample(s) failed; refresh and verify`));
    else messageApi.success(text(`已移除 ${selectedItemIds.length} 个样本`, `Removed ${selectedItemIds.length} sample(s)`));
  };
  const loadCandidateWorkflow = async () => {
    if (!workflowSourceRunId) return;
    const result = await apiJsonResult<WorkflowPayload>(apiUrl(`traces/${workflowSourceRunId}/workflow`), { errorLabel: text('加载工作流失败', 'Failed to load workflow') });
    if (!result.ok) return messageApi.error(result.message);
    setWorkflowText(JSON.stringify(result.data, null, 2));
  };
  const startRun = async () => {
    if (!datasetId) return;
    if (!workflowSourceRunId && !workflowText.trim()) return messageApi.warning(text('请加载运行追踪中的工作流，或使用当前设计器中的工作流', 'Load a workflow from a run trace, or use the workflow in the current designer'));
    let workflow: WorkflowPayload | undefined;
    if (workflowText.trim()) {
      try { workflow = JSON.parse(workflowText) as WorkflowPayload; } catch { return messageApi.error(text('候选工作流 JSON 格式无效', 'Candidate workflow JSON is invalid')); }
    }
    setBusy(true);
    try {
      const result = await apiJsonResult<{ runId?: string }>(validation.datasetRuns(datasetId), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sourceWorkflowRunId: workflowSourceRunId ?? 'designer-current', workflow }), errorLabel: text('启动验证失败', 'Failed to start validation') });
      if (!result.ok) return messageApi.error(result.message);
      const data = result.data;
      setSelectedRunId(data.runId);
      if (autoLinkRecipe && typeof data.runId === 'string') setAutoLinkRunId(data.runId);
      messageApi.success(text('批量验证已启动', 'Batch validation started')); await loadDetail(datasetId);
    } finally { setBusy(false); }
  };
  const cancelRun = async (runId: string) => {
    const result = await apiJsonResult<unknown>(validation.runCancel(runId), { method: 'POST', errorLabel: text('取消批量验证失败', 'Failed to cancel batch validation') });
    if (!result.ok) return messageApi.error(result.message);
    messageApi.success(text('已请求取消', 'Cancellation requested'));
  };
  const runDatasetHealthCheck = async () => {
    if (healthChecking) return;
    setHealthChecking(true);
    setHealthError(undefined);
    const result = await apiJsonResult<DatasetHealthCheckResponse>(ai.datasetsHealthCheck, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ maxItems: 1000, useAiNarrative: true }),
      errorLabel: text('AI 数据集质量体检失败', 'AI dataset health check failed')
    });
    setHealthChecking(false);
    if (!result.ok) {
      setHealthError(result.message);
      return;
    }
    setHealthReport(result.data);
  };

  // 非模态（2026-10-25）：对照画布挑失败样本时不需要反复开关面板。
  return <Modal open={open} width="min(1560px, calc(100vw - 32px))" mask={false} title={text('数据集 / 批量验证', 'Datasets / Batch validation')} footer={null} onCancel={onClose} destroyOnHidden>
    {holder}
    {notificationHolder}
    <DataErrorAlert scope={text('验证数据', 'Validation data')} error={loadError} onRetry={retrySources} />
    <Alert type="info" showIcon style={{ marginBottom: 12 }} title={text('可在已保存的回放输入上运行同一候选工作流。数据集标签表示预期 OK/NG；批量结果会统计误判、失败节点和耗时分布。', 'Run the same candidate workflow on saved replay inputs. Dataset labels are the expected OK/NG; batch results report misclassifications, failed nodes and duration distribution.')} />
    <div className="validation-flow" aria-label={text('从运行到验证的步骤', 'From run to validation')}>
      {[
        text('运行流程', 'Run workflow'),
        text('留图 / 追溯', 'Trace image'),
        text('标记 OK/NG', 'Label OK/NG'),
        text('建立数据集', 'Build dataset'),
        text('批量验证', 'Batch validation'),
        text('关联配方', 'Link recipe'),
      ].map((label, index) => <span className="validation-flow-step" key={label}>
        <b>{index + 1}</b>{label}
      </span>)}
    </div>
    <Row gutter={12}>
      <Col xs={24} lg={sourcesCollapsed ? 0 : 7} xl={sourcesCollapsed ? 0 : 5} style={sourcesCollapsed ? { display: 'none' } : undefined}>
        <Card size="small" title={text('数据集', 'Datasets')} extra={<Space size={4}>
          <Button size="small" onClick={() => setCreateOpen(true)}>{text('新建', 'New')}</Button>
          <Popconfirm
            title={text('确认删除当前数据集？', 'Delete current dataset?')}
            description={text('删除后数据集与样本配置将不可恢复。', 'The dataset and its sample items will be removed.')}
            okText={text('删除', 'Delete')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }}
            onConfirm={() => void deleteCurrentDataset()} disabled={!datasetId}>
            <Button size="small" danger disabled={!datasetId}>{text('删除', 'Delete')}</Button>
          </Popconfirm>
        </Space>}>
          <Select style={{ width: '100%', marginBottom: 8 }} value={datasetId} onChange={(v) => { setDatasetId(v); setSelectedRunId(undefined); setSelectedRun(undefined); setWorkflowText(''); setWorkflowSourceRunId(undefined); setDetail(undefined); setRuns([]); setSelectedTraceIds([]); setSelectedMediaRefs([]); }} options={datasets.map((x) => ({ value: x.id, label: `${x.name} (${x.itemCount})` }))} />
          {detail && <>
            <Typography.Title level={5} style={{ margin: '8px 0 0' }}>{detail.dataset.name}</Typography.Title>
            <Typography.Paragraph type="secondary">{detail.dataset.description || text('暂无说明', 'No description')}</Typography.Paragraph>
            <Typography.Text code>{detail.dataset.topologyHash?.slice(0, 16) ?? text('尚无拓扑信息', 'No topology info')}</Typography.Text>
          </>}
        </Card>
        <Card size="small" title={text('添加可回放的运行追踪', 'Add replayable run traces')} style={{ marginTop: 12 }}>
          <Space orientation="vertical" size={6} style={{ width: '100%', marginBottom: 8 }}>
            <Input size="small" allowClear value={traceSearch} onChange={(e) => setTraceSearch(e.target.value)} placeholder={text('搜索 Run ID / 工作流名', 'Search Run ID / workflow')} />
            <Checkbox checked={hideAddedTraces} onChange={(e) => setHideAddedTraces(e.target.checked)}>{text('隐藏已加入样本', 'Hide already added')}</Checkbox>
          </Space>
          <Table size="small" pagination={{ pageSize: 6 }} rowKey="runId" dataSource={filteredReplayableTraces}
            rowSelection={{ selectedRowKeys: selectedTraceIds, onChange: (keys) => setSelectedTraceIds(keys.map(String)) }}
            columns={[
              { title: text('判定', 'Verdict'), dataIndex: 'disposition', width: 65, render: (v: string) => <Tag color={v === 'OK' ? 'green' : 'red'}>{v === 'OK' ? text('合格', 'OK') : text('不合格', 'NG')}</Tag> },
              { title: text('运行 ID', 'Run ID'), dataIndex: 'runId', render: (v: string) => <Space size={4}><Typography.Text code>{v.slice(0, 8)}</Typography.Text>{existingTraceRefs.has(v) && <Tag color="cyan">{text('已加入', 'Added')}</Tag>}</Space> }
            ]} />
          <Button block type="primary" disabled={!selectedTraceIds.length} onClick={() => void addSelected()}>
            {selectedTraceIds.length ? text(`添加 ${selectedTraceIds.length} 条运行追踪`, `Add ${selectedTraceIds.length} run trace(s)`) : text('添加运行追踪', 'Add run traces')}
          </Button>
        </Card>
        <Card size="small" title={text('添加媒体库图像', 'Add media library images')} style={{ marginTop: 12 }}>
          <Space orientation="vertical" size={6} style={{ width: '100%', marginBottom: 8 }}>
            <Input size="small" allowClear value={mediaSearch} onChange={(e) => setMediaSearch(e.target.value)} placeholder={text('搜索文件名 / 路径', 'Search filename / path')} />
            <Checkbox checked={hideAddedMedia} onChange={(e) => setHideAddedMedia(e.target.checked)}>{text('隐藏已加入样本', 'Hide already added')}</Checkbox>
          </Space>
          <Table size="small" pagination={{ pageSize: 6 }} rowKey="relativePath" dataSource={filteredMediaItems}
            rowSelection={{ selectedRowKeys: selectedMediaRefs, onChange: (keys) => setSelectedMediaRefs(keys.map(String)) }}
            columns={[
              { title: text('标签', 'Label'), dataIndex: 'label', width: 72, render: (v: string) => <Tag color={v === 'OK' ? 'green' : v === 'NG' ? 'red' : 'default'}>{v === 'OK' ? text('合格', 'OK') : v === 'NG' ? text('不合格', 'NG') : v}</Tag> },
              { title: text('图像', 'Image'), dataIndex: 'name', ellipsis: true, render: (v: string, row) => <Space size={4}><span>{v}</span>{existingMediaRefs.has(row.relativePath) && <Tag color="cyan">{text('已加入', 'Added')}</Tag>}</Space> }
            ]} />
          <Button block type="primary" ghost disabled={!selectedMediaRefs.length} onClick={() => void addSelectedMedia()}>
            {selectedMediaRefs.length ? text(`添加 ${selectedMediaRefs.length} 张图像`, `Add ${selectedMediaRefs.length} image(s)`) : text('添加图像', 'Add images')}
          </Button>
        </Card>
      </Col>
      <Col xs={24} lg={sourcesCollapsed ? 24 : 17} xl={sourcesCollapsed ? 24 : 19}>
        <Card size="small" title={text('已标注数据集', 'Labeled dataset')} extra={<Space size={8}>
          <Button size="small" type="primary" ghost loading={healthChecking} onClick={() => void runDatasetHealthCheck()}>
            {text('AI 数据集质量体检', 'AI dataset health check')}
          </Button>
          <Button size="small" onClick={() => setSourcesCollapsed((prev) => !prev)}>
            {sourcesCollapsed ? text('展开来源栏', 'Show sources') : text('收起来源栏', 'Hide sources')}
          </Button>
        </Space>}>
          {(healthError || healthReport) && (
            <Card
              size="small"
              style={{ marginBottom: 12 }}
              title={text('AI 数据集质量体检（只读）', 'AI Dataset Health Check (Read-only)')}
              extra={healthReport && (
                <Space size={6} wrap>
                  <Tag color={datasetHealthColor(healthReport.overallHealth)}>{localizeStatus(healthReport.overallHealth)}</Tag>
                  <Tag color={healthReport.healthScore >= 85 ? 'green' : healthReport.healthScore >= 60 ? 'orange' : 'red'}>
                    {text(`健康评分 ${healthReport.healthScore}/100`, `Health score ${healthReport.healthScore}/100`)}
                  </Tag>
                </Space>
              )}
            >
              {healthError && <Alert type="error" showIcon message={healthError} style={{ marginBottom: healthReport ? 8 : 0 }} />}
              {healthReport && (
                <Space orientation="vertical" size={8} style={{ width: '100%' }}>
                  <Row gutter={8} align="middle">
                    <Col xs={12} sm={6} md={4}>
                      <Statistic title={text('健康评分', 'Health score')} value={healthReport.healthScore} suffix="/ 100" />
                    </Col>
                    <Col xs={12} sm={6} md={4}>
                      <Statistic title={text('样本总数', 'Total samples')} value={healthReport.totalItems} />
                    </Col>
                    <Col xs={12} sm={6} md={5}>
                      <Statistic title={text('缺失 / 损坏路径', 'Missing / corrupt')} value={healthReport.missingOrCorruptCount} />
                    </Col>
                    <Col xs={12} sm={6} md={5}>
                      <Statistic title={text('SHA256 重复率', 'Duplicate rate')} value={(healthReport.duplicateRate * 100).toFixed(1)} suffix="%" />
                    </Col>
                    <Col xs={12} sm={6} md={6}>
                      <Statistic title={text('异常分辨率占比', 'Abnormal resolution')} value={(healthReport.abnormalResolutionRate * 100).toFixed(1)} suffix="%" />
                    </Col>
                  </Row>
                  <div>
                    <Typography.Text type="secondary" style={{ marginRight: 8 }}>
                      {text('标签分布均衡度：', 'Label balance:')}
                    </Typography.Text>
                    <Space wrap size={4}>
                      {Object.entries(healthReport.labelDistribution).length > 0
                        ? Object.entries(healthReport.labelDistribution).map(([label, count]) => (
                            <Tag key={label} color={label === 'OK' ? 'green' : label === 'NG' ? 'red' : 'default'}>
                              {`${label}: ${count}`}
                            </Tag>
                          ))
                        : <Tag>{text('无标签数据', 'No label data')}</Tag>}
                    </Space>
                  </div>
                  <Typography.Text strong>{healthReport.summary}</Typography.Text>
                  <Typography.Paragraph style={{ marginBottom: 0, whiteSpace: 'pre-wrap' }}>
                    {healthReport.narrative}
                  </Typography.Paragraph>
                  {healthReport.findings.length > 0 && (
                    <Space orientation="vertical" size={6} style={{ width: '100%' }}>
                      <Typography.Text strong>{text('质量发现与清洗 / 补采建议', 'Findings & cleaning / recapture advice')}</Typography.Text>
                      {healthReport.findings.map((finding, index) => (
                        <Alert
                          key={`${finding.category}-${index}`}
                          type={datasetSeverityColor(finding.severity) === 'red' ? 'error' : datasetSeverityColor(finding.severity) === 'orange' ? 'warning' : 'info'}
                          showIcon
                          message={
                            <Space size={6} wrap>
                              <Tag color={datasetSeverityColor(finding.severity)}>{finding.severity}</Tag>
                              <span>{finding.title}</span>
                            </Space>
                          }
                          description={
                            <div>
                              <div>{finding.detail}</div>
                              <div style={{ marginTop: 4 }}>
                                <strong>{text('清洗/补采建议：', 'Recommended action: ')}</strong>
                                {finding.recommendedAction}
                              </div>
                            </div>
                          }
                        />
                      ))}
                    </Space>
                  )}
                  <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                    {text(
                      `提供方: ${healthReport.providerId} (${healthReport.modelVersion}) · 审计追踪: ${healthReport.auditTraceId}`,
                      `Provider: ${healthReport.providerId} (${healthReport.modelVersion}) · Audit trace: ${healthReport.auditTraceId}`
                    )}
                  </Typography.Text>
                </Space>
              )}
            </Card>
          )}
          <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 8, marginBottom: 8 }}>
            <Segmented size="small" value={itemFilter} onChange={(value) => setItemFilter(value as typeof itemFilter)}
              options={[
                { label: text('全部', 'All'), value: 'all' },
                { label: 'OK', value: 'OK' },
                { label: 'NG', value: 'NG' },
                { label: text('不可回放', 'Not replayable'), value: 'notReady' }
              ]} />
            <span style={{ fontSize: 12, color: 'var(--vs-text-4)' }}>{text(`已选 ${selectedItemIds.length} 个`, `${selectedItemIds.length} selected`)}</span>
            <Select size="small" style={{ width: 110 }} value={bulkLabel} onChange={(value) => setBulkLabel(value)}
              options={[{ value: 'OK', label: text('合格', 'Pass') }, { value: 'NG', label: text('不合格', 'Fail') }]} />
            <Popconfirm
              title={text(`将 ${selectedItemIds.length} 个样本设为${bulkLabel === 'OK' ? '合格' : '不合格'}？`, `Set ${selectedItemIds.length} sample(s) to ${bulkLabel}?`)}
              description={text('只修改预期标签，不改样本来源与已有验证结果。', 'Only expected labels change; sources and existing validation results stay.')}
              okText={text('应用', 'Apply')} cancelText={text('取消', 'Cancel')}
              onConfirm={() => void bulkSetLabel()}>
              <Button size="small" loading={bulkBusy} disabled={selectedItemIds.length === 0}>{text('批量设标签', 'Set labels')}</Button>
            </Popconfirm>
            <Popconfirm
              title={text(`移除选中的 ${selectedItemIds.length} 个样本？`, `Remove ${selectedItemIds.length} selected sample(s)?`)}
              description={text('样本与对应标签会被删除；已有验证结果保留，但重新运行不再包含它们。', 'Samples and labels are deleted; existing validation results stay but future runs exclude them.')}
              okText={text('移除', 'Remove')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }}
              onConfirm={() => void bulkRemove()}>
              <Button size="small" danger loading={bulkBusy} disabled={selectedItemIds.length === 0}>{text('批量移除', 'Remove selected')}</Button>
            </Popconfirm>
          </div>
          <Table key={itemFilter} size="small" pagination={{ pageSize: 7 }} rowKey="itemId" dataSource={filteredItems}
            rowSelection={{ selectedRowKeys: selectedItemIds, onChange: (keys) => setSelectedItemIds(keys.map(String)) }}
            locale={{ emptyText: itemFilter === 'all' ? text('还没有样本：在左侧勾选运行追踪，或添加图像后加入本数据集', 'No samples yet: select run traces on the left, or add images to this dataset') : text('当前筛选没有样本', 'No samples match this filter') }} columns={[
            { title: '#', dataIndex: 'sortOrder', width: 50 },
            { title: text('来源类型', 'Source type'), dataIndex: 'sourceKind', width: 80, render: (v: string) => <Tag color={v === 'TRACE' ? 'blue' : 'purple'}>{v === 'TRACE' ? text('运行追踪', 'Trace') : v === 'MEDIA' ? text('媒体', 'Media') : v}</Tag> },
            { title: text('来源', 'Source'), dataIndex: 'sourceRef', width: 180, render: (v: string) => <Typography.Text code>{v.length > 28 ? `${v.slice(0, 25)}…` : v}</Typography.Text> },
            { title: text('名称', 'Name'), dataIndex: 'displayName' },
            { title: text('预期结果', 'Expected'), width: 110, render: (_: unknown, row) => <Select size="small" value={row.expectedDisposition} onChange={(v) => void updateLabel(row.itemId, v)} options={[{ value: 'OK', label: text('合格', 'OK') }, { value: 'NG', label: text('不合格', 'NG') }]} /> },
            { title: text('可回放', 'Replayable'), dataIndex: 'replayReady', width: 75, render: (v: boolean) => <Tag color={v ? 'green' : 'red'}>{v ? text('就绪', 'Ready') : text('缺失', 'Missing')}</Tag> },
            { title: '', width: 70, render: (_: unknown, row) => <Popconfirm
              title={text('从数据集移除样本', 'Remove sample from dataset')}
              description={text('该样本与对应标签会被删除；已有验证结果保留，但重新运行不再包含它。', 'This sample and its label are deleted; existing validation results stay but future runs exclude it.')}
              okText={text('移除', 'Remove')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }}
              onConfirm={() => void removeItem(row.itemId)}>
              <Button size="small" danger>{text('移除', 'Remove')}</Button>
            </Popconfirm> }
          ]} />
        </Card>

        <Row gutter={12} style={{ marginTop: 12 }}>
          <Col xs={24} md={10}>
            <Card size="small" title={text('候选工作流', 'Candidate workflow')} extra={<Button size="small" disabled={!workflowText.trim() || !workflowJsonCheck.valid} onClick={() => { if (workflowJsonCheck.formatted) setWorkflowText(workflowJsonCheck.formatted); }}>{text('格式化 JSON', 'Format JSON')}</Button>}>
              <Space.Compact style={{ width: '100%', marginBottom: 8 }}>
                <Select style={{ flex: 1 }} placeholder={text('选择来源运行追踪', 'Select a source run trace')} value={workflowSourceRunId} onChange={setWorkflowSourceRunId} options={replayableTraces.map((x) => ({ value: x.runId, label: `${x.workflowName} · ${x.runId.slice(0, 8)}` }))} />
                <Button onClick={() => void loadCandidateWorkflow()}>{text('加载追踪工作流', 'Load trace workflow')}</Button>
                <Button onClick={() => { if (!currentWorkflow) return; setWorkflowSourceRunId(undefined); setWorkflowText(JSON.stringify(currentWorkflow, null, 2)); }}>{text('使用当前设计器', 'Use current designer')}</Button>
              </Space.Compact>
              <Input.TextArea rows={10} value={workflowText} onChange={(e) => setWorkflowText(e.target.value)} status={!workflowJsonCheck.valid ? 'error' : undefined} placeholder={text('加载来源工作流后，可编辑参数或 ROI JSON。留空时将直接使用来源工作流。', 'After loading the source workflow you can edit parameters or the ROI JSON. Leave empty to use the source workflow as is.')} />
              {!workflowJsonCheck.valid && <Alert type="error" showIcon style={{ marginTop: 8 }} title={text('工作流 JSON 语法有误', 'Invalid workflow JSON')} description={workflowJsonCheck.error} />}
              <Button style={{ marginTop: 8 }} block type="primary" loading={busy} disabled={!detail?.items.length || !workflowJsonCheck.valid}
                title={!detail?.items.length ? text('先添加至少一个样本：没有样本就没有可回放的输入', 'Add at least one sample first: without samples there is no replay input') : !workflowJsonCheck.valid ? workflowJsonCheck.error : undefined}
                onClick={() => void startRun()}>{text('运行数据集验证', 'Run dataset validation')}</Button>
            </Card>
          </Col>
          <Col xs={24} md={14}>
            <Card size="small" title={text('验证运行记录', 'Validation runs')}>
              <Table size="small" pagination={{ pageSize: 5 }} rowKey="runId" dataSource={runs}
                rowClassName={(row) => row.runId === selectedRunId ? 'validation-run-selected' : ''}
                onRow={(row) => ({ onClick: () => { setSelectedRunId(row.runId); setSelectedRun(undefined); } })} columns={[
                { title: text('状态', 'Status'), dataIndex: 'status', width: 95, render: (v: string) => <Tag color={v === 'Completed' ? 'green' : v === 'Running' ? 'blue' : v === 'Failed' ? 'red' : 'gold'}>{localizeStatus(v)}</Tag> },
                { title: text('进度', 'Progress'), width: 160, render: (_: unknown, row) => <Progress size="small" percent={row.requestedCount ? Math.round(100 * row.completedCount / row.requestedCount) : 0} /> },
                { title: text('准确率', 'Accuracy'), width: 90, render: (_: unknown, row) => typeof row.summary?.accuracy === 'number' ? `${(row.summary.accuracy * 100).toFixed(1)}%` : '-' },
                { title: text('误判为 OK', 'False OK'), width: 85, render: (_: unknown, row) => row.summary?.falseOk ?? '-' },
                { title: text('误判为 NG', 'False NG'), width: 85, render: (_: unknown, row) => row.summary?.falseNg ?? '-' },
                { title: text('耗时 P95', 'P95 duration'), width: 85, render: (_: unknown, row) => row.summary ? text(`${row.summary.p95DurationMs.toFixed(1)} 毫秒`, `${row.summary.p95DurationMs.toFixed(1)} ms`) : '-' },
                { title: '', width: 70, render: (_: unknown, row) => (row.status === 'Running' || row.status === 'Queued') ? <Button size="small" danger onClick={(e) => { e.stopPropagation(); void cancelRun(row.runId); }}>{text('取消', 'Cancel')}</Button> : null }
              ]} />
            </Card>
          </Col>
        </Row>

        {selectedRun && <Card size="small" title={text(`结果 · ${selectedRun.runId.slice(0, 16)}`, `Results · ${selectedRun.runId.slice(0, 16)}`)} extra={<Button size="small" disabled={!resultRows.length} onClick={exportResultsCsv}>{text('导出 CSV', 'Export CSV')}</Button>} style={{ marginTop: 12 }}>
          {selectedRun.summary && <Row gutter={8} style={{ marginBottom: 10 }}>
            <Col span={4}><Statistic title={text('准确率', 'Accuracy')} value={typeof selectedRun.summary.accuracy === 'number' ? selectedRun.summary.accuracy * 100 : '-'} precision={typeof selectedRun.summary.accuracy === 'number' ? 1 : undefined} suffix={typeof selectedRun.summary.accuracy === 'number' ? '%' : undefined} /></Col>
            <Col span={4}><Statistic title={text('误判为 OK', 'False OK')} value={selectedRun.summary.falseOk} /></Col>
            <Col span={4}><Statistic title={text('误判为 NG', 'False NG')} value={selectedRun.summary.falseNg} /></Col>
            <Col span={4}><Statistic title={text('错误数', 'Errors')} value={selectedRun.summary.errors} /></Col>
            <Col span={4}><Statistic title={text('耗时 P95', 'P95 duration')} value={selectedRun.summary.p95DurationMs} precision={1} suffix={text('毫秒', 'ms')} /></Col>
            <Col span={4}><Statistic title={text('耗时 P99', 'P99 duration')} value={selectedRun.summary.p99DurationMs} precision={1} suffix={text('毫秒', 'ms')} /></Col>
          </Row>}
          {failedNodeSummary.length > 0 && <Space wrap size={6} style={{ marginBottom: 10 }}>
            <Typography.Text type="secondary">{text('高频失败节点：', 'Top failed nodes:')}</Typography.Text>
            {failedNodeSummary.slice(0, 6).map((stat) => (
              <Tag key={stat.nodeId} color="volcano">{`${stat.nodeId} (${stat.count})`}</Tag>
            ))}
          </Space>}
          <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 8, marginBottom: 8 }}>
            <Typography.Text strong>{text('结果明细', 'Result details')}</Typography.Text>
            <Segmented size="small" value={resultFilter} onChange={(value) => setResultFilter(value as typeof resultFilter)}
              options={[
                { label: text('全部', 'All'), value: 'all' },
                { label: text('仅误判', 'Misclassified'), value: 'misclassified' },
                { label: text('仅错误', 'Errors'), value: 'errors' }
              ]} />
            <Typography.Text type="secondary">
              {text(`显示 ${resultRows.length} / ${selectedRun.results?.length ?? 0} 条`, `${resultRows.length} / ${selectedRun.results?.length ?? 0} shown`)}
            </Typography.Text>
          </div>
          <Table key={resultFilter} size="small" pagination={{ pageSize: 8 }} rowKey="itemId" dataSource={resultRows as ValidationResultRecord[]}
            locale={{ emptyText: text('当前筛选没有结果；切回“全部”查看完整明细。', 'No results match this filter; switch back to All.') }} columns={[
            { title: text('来源类型', 'Source type'), dataIndex: 'sourceKind', width: 80, render: (v: string) => v === 'TRACE' ? text('运行追踪', 'Trace') : v === 'MEDIA' ? text('媒体', 'Media') : v },
            { title: text('来源', 'Source'), dataIndex: 'sourceRef', width: 160, render: (v: string) => <Typography.Text code>{v.length > 24 ? `${v.slice(0, 21)}…` : v}</Typography.Text> },
            { title: text('预期结果', 'Expected'), dataIndex: 'expectedDisposition', width: 85, render: (v: string) => v === 'OK' ? text('合格', 'OK') : v === 'NG' ? text('不合格', 'NG') : v },
            { title: text('实际结果', 'Actual'), dataIndex: 'actualDisposition', width: 85, render: (v: string) => v === 'OK' ? text('合格', 'OK') : v === 'NG' ? text('不合格', 'NG') : v },
            { title: text('分类', 'Classification'), dataIndex: 'classification', width: 105, render: (v: string) => <Tag color={clsColor[v] ?? 'default'}>{{ TRUE_OK: text('正确判定为合格', 'True OK'), TRUE_NG: text('正确判定为不合格', 'True NG'), FALSE_OK: text('误判为合格', 'False OK'), FALSE_NG: text('误判为不合格', 'False NG'), ERROR: text('错误', 'Error') }[v] ?? v}</Tag> },
            { title: text('耗时', 'Duration'), dataIndex: 'durationMs', width: 90, render: (v: number) => text(`${v.toFixed(2)} 毫秒`, `${v.toFixed(2)} ms`) },
            { title: text('失败节点', 'Failed nodes'), dataIndex: 'failedNodeIds', render: (v: string[]) => v?.length ? v.join(', ') : '-' },
            { title: text('错误信息', 'Error message'), dataIndex: 'error', render: (v?: string | null) => v ?? '-' },
            {
              title: '', width: 120, render: (_: unknown, row: ValidationResultRecord) => {
                // 优先打开本次验证运行（replayRunId）；媒体样本若未生成运行记录则回退到来源追溯。
                const targetRunId = row.replayRunId ?? (row.sourceKind === 'TRACE' ? row.sourceRef : undefined);
                if (!targetRunId || !onOpenTrace) return <Typography.Text type="secondary">—</Typography.Text>;
                return <Button size="small" type="link" style={{ padding: 0, height: 'auto' }}
                  title={row.replayRunId
                    ? text('打开本次验证运行的图像与节点结果', 'Open this validation run image and node results')
                    : text('本次未生成运行记录；打开来源追溯中的图像与结果', 'No run produced for this sample; open the source trace')}
                  onClick={() => { onClose(); onOpenTrace(targetRunId); }}>{text('查看图像与结果', 'View image & result')}</Button>;
              }
            }
          ]} />
        </Card>}

        <ValidationComparisonCard
          open={open}
          runs={runs}
          baselineRunId={baselineRunId}
          candidateRunId={candidateRunId}
          onBaselineChange={setBaselineRunId}
          onCandidateChange={setCandidateRunId}
          onOpenTrace={onOpenTrace}
          onClosePanel={onClose}
          text={text}
        />
      </Col>
    </Row>

    <Modal open={createOpen} title={text('创建验证数据集', 'Create validation dataset')} okText={text('创建', 'Create')} cancelText={text('取消', 'Cancel')} onOk={() => void createDataset()} onCancel={() => setCreateOpen(false)}>
      <Input value={newName} onChange={(e) => setNewName(e.target.value)} placeholder={text('数据集名称', 'Dataset name')} />
      <Input.TextArea value={newDescription} onChange={(e) => setNewDescription(e.target.value)} rows={4} placeholder={text('用途 / 产品 / 验收范围', 'Purpose / product / acceptance scope')} style={{ marginTop: 8 }} />
    </Modal>
  </Modal>;
}
