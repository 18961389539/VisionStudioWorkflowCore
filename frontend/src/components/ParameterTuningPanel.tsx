import { useEffect, useEffectEvent, useMemo, useRef, useState } from 'react';
import {
  Alert, Button, Card, Checkbox, Col, Divider, Input, InputNumber, Modal, Popconfirm, Progress, Row, Select, Slider, Space, Statistic, Switch,
  Table, Tag, Tooltip, Typography, message
} from 'antd';
import ImageViewer from './ImageViewer';
import MatrixEditor from './MatrixEditor';
import type {
  NodeCatalogItem, ParameterDescriptor, ValidationRunRecord, VisionRoi, WorkflowPayload
} from '../domain/types';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { isParameterVisible } from '../domain/validation';
import { apiJson } from '../services/apiClient';
import { tuningHistory } from '../services/endpoints';
import { useTuningData } from '../hooks/useTuningData';
import { useTuningPreview } from '../hooks/useTuningPreview';
import { useTuningCandidates } from '../hooks/useTuningCandidates';
import type { PrepareWorkflowChange, PreparedWorkflowChange } from '../hooks/useWorkflowChanges';
import {
  PREVIEW_LATENCY_BUDGET_MS, appendPreviewHistory, createPreviewHistoryEntry, extractPreviewMetrics,
  formatMetricValue, formatQualityScore, restoreHistoryParameters, type PreviewHistoryEntry
} from '../domain/tuningPreviewInsights';
import { diffWorkflowPayloads } from '../domain/workflowDiff';
import { WorkflowVersionDiffPanel } from './WorkflowVersionDiffPanel';
import { STORAGE_KEYS, readStoredJson, writeStoredJson } from '../services/storage';

type WorkflowBaselineSnapshot = {
  id: string;
  workflowScope?: string;
  label: string;
  savedAt: number;
  workflow: WorkflowPayload;
  disposition?: string;
  qualityScore?: number;
  durationMs?: number;
  edgePointCount?: number;
  previewUrl?: string;
};

type Props = {
  open: boolean;
  onClose: () => void;
  currentWorkflow: WorkflowPayload;
  catalog: NodeCatalogItem[];
  initialNodeId?: string;
  prepareWorkflowChange: PrepareWorkflowChange;
  onApplied: () => void;
};

type ParamMap = Record<string, unknown>;
const clone = <T,>(value: T): T => JSON.parse(JSON.stringify(value)) as T;
const classificationColor: Record<string, string> = { TRUE_OK: 'green', TRUE_NG: 'green', FALSE_OK: 'red', FALSE_NG: 'orange', ERROR: 'volcano' };

function ParameterEditor({ descriptor, value, onChange, nodeType }: { descriptor: ParameterDescriptor; value: unknown; onChange: (value: unknown) => void; nodeType?: string }) {
  const effective = value ?? descriptor.defaultValue;
  if (nodeType === 'jlvision.matrixOp' && ['matrixA', 'matrixB'].includes(descriptor.name))
    return <MatrixEditor label={descriptor.label} value={String(effective ?? '')} onChange={onChange} />;
  if (descriptor.type === 'number') {
    const numValue = descriptor.optional && effective == null ? null : Number(effective ?? 0);
    const hasBounds = typeof descriptor.min === 'number' && typeof descriptor.max === 'number'
      && Number.isFinite(descriptor.min) && Number.isFinite(descriptor.max) && descriptor.max > descriptor.min;
    const input = <InputNumber aria-label={descriptor.label} style={{ width: '100%' }} value={numValue} min={descriptor.min ?? undefined} max={descriptor.max ?? undefined} step={descriptor.step ?? undefined} onChange={onChange} />;
    if (!hasBounds) return input;
    return (
      <Row gutter={8} align="middle">
        <Col flex="1 1 0">
          <Slider
            min={descriptor.min ?? 0}
            max={descriptor.max ?? 100}
            step={descriptor.step ?? undefined}
            value={typeof numValue === 'number' && Number.isFinite(numValue) ? numValue : descriptor.min ?? 0}
            onChange={(next) => onChange(next)}
          />
        </Col>
        <Col flex="0 0 88px">{input}</Col>
      </Row>
    );
  }
  if (descriptor.type === 'boolean') return <Switch aria-label={descriptor.label} checked={Boolean(effective)} onChange={onChange} />;
  if (descriptor.type === 'select') return <Select aria-label={descriptor.label} style={{ width: '100%' }} value={String(effective ?? '')} options={descriptor.options ?? undefined} onChange={onChange} />;
  if (descriptor.type === 'textarea') return <Input.TextArea aria-label={descriptor.label} autoSize={{ minRows: 3, maxRows: 8 }} value={String(effective ?? '')} onChange={(e) => onChange(e.target.value)} />;
  return <Input aria-label={descriptor.label} value={String(effective ?? '')} onChange={(e) => onChange(e.target.value)} />;
}

export default function ParameterTuningPanel({ open, onClose, currentWorkflow, catalog, initialNodeId, prepareWorkflowChange, onApplied }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [workflow, setWorkflow] = useState<WorkflowPayload>(() => clone(currentWorkflow));
  const [nodeId, setNodeId] = useState<string>();
  const [autoPreview, setAutoPreview] = useState(true);
  const [revision, setRevision] = useState(0);
  const [comparison, setComparison] = useState<{ datasetId?: string; baseline?: string; candidate?: string }>({});
  const [history, setHistory] = useState<PreviewHistoryEntry[]>(() =>
    readStoredJson<PreviewHistoryEntry[]>(
      STORAGE_KEYS.debugParameterHistory,
      (v) => (Array.isArray(v) ? v as PreviewHistoryEntry[] : undefined),
      []
    ));
  const historyRef = useRef<PreviewHistoryEntry[]>(history);
  const lastRecordedPreview = useRef<string | undefined>(undefined);
  const [baselines, setBaselines] = useState<WorkflowBaselineSnapshot[]>(() =>
    readStoredJson<WorkflowBaselineSnapshot[]>(
      STORAGE_KEYS.debugVersionBaselines,
      (v) => (Array.isArray(v) ? v as WorkflowBaselineSnapshot[] : undefined),
      []
    ));
  const [selectedBaselineId, setSelectedBaselineId] = useState<string>('designer');
  const [diffOpen, setDiffOpen] = useState(false);
  const [ngOnly, setNgOnly] = useState(false);
  const [candidatesCollapsed, setCandidatesCollapsed] = useState(false);
  const [compareBaselineImage, setCompareBaselineImage] = useState(false);
  const [modalApi, modalHolder] = Modal.useModal();
  const workflowScope = useMemo(
    () => currentWorkflow.nodes.map((node) => `${node.id}:${node.type}`).sort().join('|'),
    [currentWorkflow.nodes]
  );
  const scopedHistory = useMemo(
    () => history.filter((entry) => !entry.workflowScope || entry.workflowScope === workflowScope),
    [history, workflowScope]
  );
  const scopedBaselines = useMemo(
    () => baselines.filter((item) => !item.workflowScope || item.workflowScope === workflowScope),
    [baselines, workflowScope]
  );
  const activeBaseline = useMemo(
    () => scopedBaselines.find((b) => b.id === selectedBaselineId),
    [scopedBaselines, selectedBaselineId]
  );
  const workflowDiff = useMemo(
    () => diffWorkflowPayloads(activeBaseline?.workflow ?? currentWorkflow, workflow),
    [activeBaseline, currentWorkflow, workflow]
  );
  const designerDiff = useMemo(
    () => diffWorkflowPayloads(currentWorkflow, workflow),
    [currentWorkflow, workflow]
  );
  const modifiedNodeIds = useMemo(
    () => new Set(designerDiff.nodes.filter((item) => item.change !== 'unchanged').map((item) => item.id)),
    [designerDiff]
  );
  const unappliedChangeCount = designerDiff.summary.added + designerDiff.summary.removed + designerDiff.summary.changed
    + designerDiff.summary.edgeAdded + designerDiff.summary.edgeRemoved + designerDiff.summary.edgeChanged;
  useEffect(() => {
    writeStoredJson(STORAGE_KEYS.debugParameterHistory, history.slice(0, 12));
  }, [history]);
  useEffect(() => {
    writeStoredJson(STORAGE_KEYS.debugVersionBaselines, baselines.slice(0, 10));
  }, [baselines]);
  const [messageApi, holder] = message.useMessage();
  const sourceChange = useRef<PreparedWorkflowChange | undefined>(undefined);
  const data = useTuningData(open);
  const { datasets, datasetId, dataset, runs, itemId } = data;
  const previewControl = useTuningPreview({ open, workflow, nodeId, sample: data.sample, ready: data.ready, autoPreview, revision });
  const { preview, previewUrl, busy: previewBusy } = previewControl;
  const actions = useTuningCandidates({ open, datasetId, scopeRevision: data.scopeRevision, workflow, revision, runs, runsRevision: data.runsRevision, runsFresh: data.runsFresh,
    refreshRuns: data.refreshRuns, onStarted: data.acceptRun,
    onLoad: (candidate) => {
      setWorkflow(candidate); setRevision((value) => value + 1);
      setNodeId((current) => candidate.nodes.some((node) => node.id === current) ? current : candidate.nodes[0]?.id);
    }, success: (content) => { void messageApi.success(content); } });
  const { validationBusy } = actions;
  const baselineRunId = comparison.datasetId === datasetId ? comparison.baseline : undefined;
  const candidateRunId = comparison.datasetId === datasetId ? comparison.candidate : undefined;
  const chooseComparison = (kind: 'baseline' | 'candidate', runId: string) => setComparison((current) => ({
    ...(current.datasetId === datasetId ? current : {}), datasetId, [kind]: runId,
  }));
  const submittedRunId = actions.submitted?.runId;
  useEffect(() => {
    if (submittedRunId) setComparison((current) => ({
      ...(current.datasetId === datasetId ? current : {}), datasetId, candidate: submittedRunId,
    }));
  }, [datasetId, submittedRunId]);

  const selectedNode = workflow.nodes.find((x) => x.id === nodeId);
  const selectedCatalog = catalog.find((x) => x.type === selectedNode?.type);
  const parameters = (selectedNode?.parameters ?? {}) as ParamMap;
  const connectedDeviceValue = selectedCatalog?.type === 'device.writeTag'
    && workflow.edges.some(edge => edge.targetNodeId === nodeId && edge.targetPort === 'value');
  const connectedCoordinatePorts = selectedCatalog && ['coordinate.point', 'coordinate.point3D', 'coordinate.pose'].includes(selectedCatalog.type)
    ? workflow.edges.filter(edge => edge.targetNodeId === nodeId && ['x', 'y', 'z', 'thetaDeg'].includes(edge.targetPort)).map(edge => edge.targetPort) : [];
  const connectedMatrixPorts = selectedCatalog?.type === 'jlvision.matrixOp'
    ? workflow.edges.filter(edge => edge.targetNodeId === nodeId && ['matrixA', 'matrixB'].includes(edge.targetPort)).map(edge => edge.targetPort) : [];
  const httpPorts = selectedCatalog?.type === 'output.httpRequest' ? workflow.edges.filter(edge => edge.targetNodeId === nodeId).map(edge => edge.targetPort) : [];
  const overriddenHttpParameters = [...httpPorts.filter(port => ['url', 'body', 'idempotencyKey'].includes(port)), ...(httpPorts.includes('value') ? ['body', 'contentType'] : [])];
  const overriddenSaveParameters = selectedCatalog?.type === 'output.saveImage'
    ? workflow.edges.filter(edge => edge.targetNodeId === nodeId && ['path', 'partId'].includes(edge.targetPort)).map(edge => edge.targetPort) : [];
  const automaticPsfSize = selectedCatalog?.type === 'jlvision.restoration' && ['psfMotion', 'psfDefocus'].includes(String(parameters.operator))
    && workflow.edges.some(edge => edge.targetNodeId === nodeId && edge.targetPort === 'image');
  const roi = parameters.roi as VisionRoi | undefined;
  const roiEnabled = Boolean(selectedCatalog?.capabilities?.supportsRoi || selectedCatalog?.inputs.some((x) => x.dataType === 'Image'));
  const tunableNodes = useMemo(() => workflow.nodes.filter((node) => {
    const meta = catalog.find((x) => x.type === node.type);
    return Boolean(meta && (meta.parameters.length > 0 || meta.capabilities?.supportsRoi || meta.inputs.some((x) => x.dataType === 'Image')));
  }), [workflow.nodes, catalog]);
  const completedRuns = runs.filter((x) => x.status === 'Completed' && x.summary);
  const baseline = completedRuns.find((x) => x.runId === baselineRunId)?.summary;
  const candidate = completedRuns.find((x) => x.runId === candidateRunId)?.summary;

  const initializeOnOpen = useEffectEvent(() => {
    sourceChange.current?.cancel();
    sourceChange.current = prepareWorkflowChange(text('应用参数调优', 'Parameter tuning'), 'edit');
    const fresh = clone(currentWorkflow);
    setWorkflow(fresh);
    const preferred = fresh.nodes.some((x) => x.id === initialNodeId) ? initialNodeId : undefined;
    setNodeId(preferred ?? fresh.nodes.find((n) => {
      const meta = catalog.find((x) => x.type === n.type); return Boolean(meta?.parameters.length || meta?.capabilities?.supportsRoi);
    })?.id ?? fresh.nodes[0]?.id);
    setRevision((value) => value + 1);
    lastRecordedPreview.current = undefined;
  });
  useEffect(() => {
    if (!open) return;
    initializeOnOpen();
    return () => { sourceChange.current?.cancel(); sourceChange.current = undefined; };
  }, [open]);
  const updateNode = (mutate: (parameters: ParamMap) => ParamMap) => {
    if (!nodeId) return;
    setRevision((value) => value + 1);
    setWorkflow((current) => ({ ...current, nodes: current.nodes.map((node) => node.id === nodeId ? { ...node, parameters: mutate({ ...node.parameters }) } : node) }));
  };
  const updateParameter = (key: string, value: unknown) => updateNode((p) => ({ ...p, [key]: value }));
  const updateRoi = (value?: VisionRoi) => updateNode((p) => { if (value) p.roi = value; else delete p.roi; return p; });

  const resetCandidate = () => {
    sourceChange.current?.cancel();
    sourceChange.current = prepareWorkflowChange(text('应用参数调优', 'Parameter tuning'), 'edit');
    const fresh = clone(currentWorkflow); setWorkflow(fresh); setRevision((value) => value + 1);
    if (!fresh.nodes.some((x) => x.id === nodeId)) setNodeId(fresh.nodes[0]?.id);
  };

  const nodeReport = preview?.selectedNodeReport;
  const previewMetrics = extractPreviewMetrics(nodeReport);
  const progressRun = runs.find((x) => x.status === 'Running' || x.status === 'Queued');

  // 每次完成的预览都进入参数历史：保留当时的节点参数、改动差异、质量/耗时，可一键恢复。
  useEffect(() => {
    if (!preview || !nodeId || !selectedNode) return;
    const recordId = `${preview.replay.runId}:${nodeId}`;
    if (lastRecordedPreview.current === recordId) return;
    lastRecordedPreview.current = recordId;
    const parameters = clone((selectedNode.parameters ?? {}) as ParamMap);
    const previous = historyRef.current.find((entry) => entry.nodeId === nodeId && (!entry.workflowScope || entry.workflowScope === workflowScope))?.parameters
      ?? (currentWorkflow.nodes.find((node) => node.id === nodeId)?.parameters as ParamMap | undefined);
    const entry = {
      ...createPreviewHistoryEntry({
        runId: preview.replay.runId, at: Date.now(), nodeId, nodeLabel: selectedNode.name ?? selectedNode.id,
        parameters, previousParameters: previous, preview, roundTripMs: previewControl.roundTripMs
      }),
      workflowScope,
    };
    setHistory((current) => {
      const next = appendPreviewHistory(current, entry);
      historyRef.current = next;
      try {
        window.localStorage.setItem(`vs.tuning.history.${currentWorkflow.id}`, JSON.stringify(next));
      } catch { /* ignore storage quota */ }
      return next;
    });
    if (entry.changes.length > 0 && currentWorkflow.id) {
      for (const diff of entry.changes) {
        void apiJson(tuningHistory.append(currentWorkflow.id), {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({
            nodeId,
            parameterKey: diff.key,
            beforeValue: diff.before ?? null,
            afterValue: diff.after ?? null,
            operator: 'engineer',
            reason: 'Parameter tuning preview',
            workflowVersion: 'draft',
            published: false
          })
        }).catch(() => undefined);
      }
    }
  }, [preview, nodeId, selectedNode, currentWorkflow.id, currentWorkflow.nodes, previewControl.roundTripMs, workflowScope]);

  const saveCurrentBaseline = () => {
    const id = `baseline-${Date.now()}`;
    const label = `V${scopedBaselines.length + 1} · ${new Date().toLocaleTimeString()}`;
    const snap: WorkflowBaselineSnapshot = {
      id,
      workflowScope,
      label,
      savedAt: Date.now(),
      workflow: clone(workflow),
      disposition: previewMetrics.disposition,
      qualityScore: previewMetrics.qualityScore,
      durationMs: nodeReport?.durationMs,
      edgePointCount: previewMetrics.edgePointCount,
      previewUrl: previewUrl ?? undefined,
    };
    setBaselines((current) => [snap, ...current].slice(0, 10));
    setSelectedBaselineId(id);
    void messageApi.success(text(`已保存版本基线：${label}`, `Saved version baseline: ${label}`));
  };

  const clearScopedHistory = () => {
    setHistory((current) => {
      const next = current.filter((entry) => entry.workflowScope && entry.workflowScope !== workflowScope);
      historyRef.current = next;
      return next;
    });
  };

  const removeBaseline = (id: string) => {
    setBaselines((current) => current.filter((item) => item.id !== id));
    if (selectedBaselineId === id) setSelectedBaselineId('designer');
  };

  const handleClose = () => {
    if (unappliedChangeCount === 0) {
      onClose();
      return;
    }
    modalApi.confirm({
      title: text('存在未应用的调优修改', 'Unapplied tuning changes'),
      content: text(`当前有 ${unappliedChangeCount} 处节点修改尚未应用到设计器，关闭将丢弃这些临时调优。`, `There are ${unappliedChangeCount} unapplied change(s). Closing will discard them.`),
      okText: text('仍要关闭', 'Discard & close'),
      cancelText: text('继续调优', 'Keep editing'),
      okButtonProps: { danger: true },
      onOk: onClose,
    });
  };

  const restoreHistory = (entry: PreviewHistoryEntry) => {
    const nodes = restoreHistoryParameters(workflow.nodes, entry);
    if (!nodes) return;
    setWorkflow((current) => ({ ...current, nodes: nodes as WorkflowPayload['nodes'] }));
    setNodeId(entry.nodeId);
    setRevision((value) => value + 1);
  };

  const visibleSamples = useMemo(
    () => (dataset?.items ?? []).filter((item) => !ngOnly || item.expectedDisposition === 'NG'),
    [dataset?.items, ngOnly]
  );
  const readySamples = useMemo(() => visibleSamples.filter((item) => item.replayReady), [visibleSamples]);
  const currentSampleIndex = readySamples.findIndex((item) => item.itemId === itemId);
  const stepSample = (delta: -1 | 1) => {
    if (readySamples.length === 0) return;
    const baseIndex = currentSampleIndex >= 0 ? currentSampleIndex : 0;
    const nextIndex = (baseIndex + delta + readySamples.length) % readySamples.length;
    data.chooseItem(readySamples[nextIndex].itemId);
  };
  const showingBaselineImage = Boolean(compareBaselineImage && activeBaseline?.previewUrl);

  // 非模态（2026-10-25）：调参天生要"边看画布边改"。撤掉遮罩后画布仍可平移/缩放/选中，
  // 但弹窗宽度保持原值——面板内部是像素下限栅格，压窄会直接破版。
  return <>
    <Modal open={open} width="min(1680px, calc(100vw - 32px))" mask={false} title={text('参数调优工作区', 'Parameter tuning workspace')} footer={null} onCancel={handleClose} destroyOnHidden>
    {holder}
    {modalHolder}
    <Alert type="info" showIcon style={{ marginBottom: 10 }} title={text('快速参数 / ROI 预览为临时运行，不会写入运行追踪历史。使用“验证数据集”可生成可持久保存的回归证据和 A/B 指标。', 'Quick parameter / ROI previews are temporary runs and do not enter run trace history. Use “Validate dataset” to produce persistent regression evidence and A/B metrics.')} />
    {Object.entries(data.errors).map(([resource, content]) => <Alert key={resource} type="warning" showIcon style={{ marginBottom: 8 }}
      title={text(`${({ list: '数据集列表', detail: '数据集详情', runs: '验证记录' })[resource]}暂不可用`, `${({ list: 'Dataset list', detail: 'Dataset details', runs: 'Validation records' })[resource]} unavailable`)} description={content}
      action={<Button onClick={data.refresh}>{text('重新读取', 'Reload')}</Button>} />)}
    {previewControl.error && <Alert type="error" showIcon title={text('离线预览失败', 'Offline preview failed')} description={previewControl.error} style={{ marginBottom: 8 }} />}
    {actions.errors.candidate && <Alert type="error" showIcon title={text('候选载入未完成', 'Candidate loading incomplete')} description={actions.errors.candidate} style={{ marginBottom: 8 }} />}
    {actions.errors.validation && <Alert type="error" showIcon title={text('验证启动未完成或结果未确认', 'Validation failed to start or the result is unconfirmed')} description={actions.errors.validation} style={{ marginBottom: 8 }}
      action={actions.uncertain && <Space><Button onClick={data.refreshRuns}>{text('刷新验证记录', 'Refresh validation records')}</Button>
        <Button disabled={!actions.canAcknowledge} onClick={actions.acknowledge}>{text('已核对记录，允许重新提交', 'Records checked; allow resubmission')}</Button></Space>} />}
    {actions.submittedStale && <Alert type="info" showIcon title={text('当前参数与已提交验证的快照不同', 'Current parameters differ from the submitted validation snapshot')} description={text('验证记录对应提交时的候选工作流；当前修改需另行验证。', 'The validation record refers to the candidate workflow at submission time; current changes need separate validation.')} style={{ marginBottom: 8 }} />}
    <Row gutter={10}>
      <Col xs={24} lg={5}>
        <Card size="small" title={text('1 · 数据集 / 样本', '1 · Dataset / sample')}>
          <Typography.Text type="secondary">{text('数据集', 'Dataset')}</Typography.Text>
          <Select style={{ width: '100%', margin: '4px 0 8px' }} aria-label={text('调优数据集', 'Tuning dataset')} loading={data.loading.list} value={datasetId} onChange={data.chooseDataset} options={datasets.map((x) => ({ value: x.id, label: `${x.name} (${x.itemCount})` }))} />
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: 4 }}>
            <Typography.Text type="secondary">{text('样本', 'Sample')}</Typography.Text>
            <Checkbox checked={ngOnly} onChange={(e) => setNgOnly(e.target.checked)}>{text('仅看 NG', 'NG only')}</Checkbox>
          </div>
          <Select style={{ width: '100%' }} aria-label={text('调优样本', 'Tuning sample')} loading={data.loading.detail} disabled={!data.ready} value={itemId} onChange={data.chooseItem} options={visibleSamples.map((x) => ({ value: x.itemId, disabled: !x.replayReady, label: `${x.expectedDisposition} · ${x.displayName} · ${x.sourceKind}` }))} />
          <Space style={{ width: '100%', justifyContent: 'space-between', marginTop: 6 }}>
            <Button size="small" disabled={!data.ready || readySamples.length <= 1} onClick={() => stepSample(-1)}>{text('上一张', 'Prev')}</Button>
            <Typography.Text type="secondary">{readySamples.length ? `${currentSampleIndex >= 0 ? currentSampleIndex + 1 : 0}/${readySamples.length}` : '0/0'}</Typography.Text>
            <Button size="small" disabled={!data.ready || readySamples.length <= 1} onClick={() => stepSample(1)}>{text('下一张', 'Next')}</Button>
          </Space>
          {dataset && !data.sample && <Typography.Text type="warning">{text('当前数据集没有可离线重放的样本。', 'The current dataset has no samples available for offline replay.')}</Typography.Text>}
          {dataset && <div style={{ marginTop: 8 }}><Tag>{text(`${dataset.items.length} 个样本`, `${dataset.items.length} samples`)}</Tag><Tag color={dataset.dataset.topologyHash ? 'blue' : 'gold'}>{dataset.dataset.topologyHash ? text('拓扑已锁定', 'Topology locked') : text('等待拓扑', 'Awaiting topology')}</Tag></div>}
        </Card>
        <Card size="small" title={text('2 · 调优节点', '2 · Tuning node')} style={{ marginTop: 10 }}>
          <Select style={{ width: '100%' }} aria-label={text('调优节点', 'Tuning node')} value={nodeId} onChange={setNodeId} options={tunableNodes.map((x) => ({ value: x.id, label: `${modifiedNodeIds.has(x.id) ? '● ' : ''}${x.name ?? x.id} · ${x.type}` }))} />
          {/* 节点说明常有 200+ 字，全文铺开会把参数区挤到折叠线以下；默认三行、按需展开 */}
          {selectedCatalog && <><Typography.Title level={5} style={{ margin: '10px 0 2px' }}>{selectedCatalog.displayName}</Typography.Title>
            <Typography.Paragraph type="secondary" style={{ marginBottom: 0 }} ellipsis={{ rows: 3, expandable: true, symbol: text('展开', 'Expand') }}>
              {selectedCatalog.description}
            </Typography.Paragraph></>}
        </Card>
        <Card size="small" title={text('参数', 'Parameters')} style={{ marginTop: 10, maxHeight: 520, overflow: 'auto' }}>
          {!selectedCatalog?.parameters.length && !roiEnabled && <Typography.Text type="secondary">{text('此节点没有可调参数。', 'This node has no tunable parameters.')}</Typography.Text>}
          {connectedMatrixPorts.length > 0 && <Typography.Paragraph type="secondary">{text(`${connectedMatrixPorts.join('、')} 使用接线数据；请在上游节点调节矩阵。`, `${connectedMatrixPorts.join(', ')} use wired data; adjust the matrix in the upstream node.`)}</Typography.Paragraph>}
          {connectedCoordinatePorts.length > 0 && <Typography.Paragraph type="secondary">{text(`${connectedCoordinatePorts.join('、')} 来自上游输入；请在上游节点调节坐标。`, `${connectedCoordinatePorts.join(', ')} come from upstream inputs; adjust the coordinates in the upstream node.`)}</Typography.Paragraph>}
          {connectedDeviceValue && <Typography.Paragraph type="secondary">{text('写入值来自上游输入，备用类型和值不参与本次执行。', 'The write value comes from an upstream input; the fallback type and value do not take part in this execution.')}</Typography.Paragraph>}
          {automaticPsfSize && <Typography.Paragraph type="secondary">{text('模糊核宽高跟随参考图像，尺寸参数由输入确定。', 'The blur kernel dimensions follow the reference image; the size parameters are determined by the input.')}</Typography.Paragraph>}
          {selectedCatalog?.parameters.filter((descriptor) => !connectedCoordinatePorts.includes(descriptor.name) && !connectedMatrixPorts.includes(descriptor.name) && !overriddenHttpParameters.includes(descriptor.name) && !overriddenSaveParameters.includes(descriptor.name)
            && !(connectedDeviceValue && ['valueType', 'fallbackValue'].includes(descriptor.name))
            && !(automaticPsfSize && ['width', 'height'].includes(descriptor.name)) && isParameterVisible(descriptor, selectedCatalog.parameters, parameters)).map((descriptor) => <div key={descriptor.name} style={{ marginBottom: 10 }}>
            <Typography.Text strong>{descriptor.label}{descriptor.unit ? ` (${descriptor.unit})` : ''}
              {/* 参考性说明收进 ? 悬停提示，与属性面板一致，避免长描述把参数区挤下去 */}
              {descriptor.description && <Tooltip title={descriptor.description} trigger={['hover', 'focus']}>
                <button type="button" className="property-help" aria-label={text(`${descriptor.label}说明`, `${descriptor.label} description`)}>?</button>
              </Tooltip>}
            </Typography.Text>
            <div style={{ marginTop: 4 }}><ParameterEditor nodeType={selectedCatalog.type} descriptor={descriptor} value={parameters[descriptor.name]} onChange={(value) => updateParameter(descriptor.name, value)} /></div>
          </div>)}
          {roiEnabled && <Tag color="blue">{text('可在图像查看器中编辑 ROI', 'ROI editable in the image viewer')}</Tag>}
        </Card>
      </Col>

      <Col xs={24} lg={candidatesCollapsed ? 19 : 12}>
        <Card size="small" title={<Space size={6}><span>{text('3 · 实时离线预览', '3 · Live offline preview')}</span><Tag>{text('目标 ≤100ms · 80ms 合并', 'target ≤100ms · 80ms merge')}</Tag></Space>} extra={<Space wrap><span>{text('自动预览', 'Auto preview')}</span><Switch aria-label={text('自动预览', 'Auto preview')} size="small" checked={autoPreview} onChange={setAutoPreview} />{activeBaseline?.previewUrl && <Space size={4}><span>{text('对比基线图', 'Baseline image')}</span><Switch aria-label={text('对比基线图', 'Baseline image')} size="small" checked={compareBaselineImage} onChange={setCompareBaselineImage} /></Space>}{previewBusy && <Button size="small" danger onClick={previewControl.cancel}>{text('取消', 'Cancel')}</Button>}<Button size="small" disabled={!data.ready || !nodeId} loading={previewBusy && !previewControl.automatic && !previewControl.fullWorkflow} onClick={() => void previewControl.run(false)}>{text('运行当前节点', 'Run current node')}</Button><Button size="small" type="primary" ghost disabled={!data.ready || !nodeId} loading={previewBusy && !previewControl.automatic && Boolean(previewControl.fullWorkflow)} onClick={() => void previewControl.run(true)}>{text('运行完整工作流', 'Run full workflow')}</Button><Button size="small" onClick={() => setCandidatesCollapsed((prev) => !prev)}>{candidatesCollapsed ? text('展开候选区', 'Show candidates') : text('收起候选区', 'Hide candidates')}</Button></Space>}>
          {showingBaselineImage && <Alert type="warning" showIcon title={text(`正在查看基线图像：${activeBaseline?.label}`, `Viewing baseline image: ${activeBaseline?.label}`)} style={{ marginBottom: 8 }} />}
          {!showingBaselineImage && previewControl.backgroundStale && <Alert type="info" showIcon title={text('背景为上次预览，当前参数的结果尚未更新', 'The background shows the last preview; results for the current parameters are not updated yet')} style={{ marginBottom: 8 }} />}
          <div style={{ height: 510 }}>
            <ImageViewer previewUrl={showingBaselineImage ? activeBaseline?.previewUrl : previewUrl} imageWidth={previewControl.imageWidth} imageHeight={previewControl.imageHeight} overlays={showingBaselineImage ? [] : (preview?.replay.overlays ?? [])} roi={roi} roiEnabled={!showingBaselineImage && roiEnabled && data.ready} roiTargetLabel={selectedNode?.name ?? selectedNode?.id} loading={previewBusy} onRoiChange={updateRoi} />
          </div>
          <Space wrap style={{ marginTop: 8 }}>
            {preview && <Tag>{preview.fullWorkflow ? text('完整流程离线预览', 'Full workflow offline preview') : text('当前节点离线预览', 'Current node offline preview')}</Tag>}
            {preview && <Tag color={preview.replay.success ? 'green' : 'red'}>{preview.replay.success ? text('成功', 'Success') : text('失败', 'Failed')}</Tag>}
            {previewControl.roundTripMs !== undefined && <Tag color={previewControl.roundTripMs <= PREVIEW_LATENCY_BUDGET_MS ? 'green' : 'gold'}>
              {text(`响应 ${previewControl.roundTripMs} 毫秒 · ${previewControl.roundTripMs <= PREVIEW_LATENCY_BUDGET_MS ? '达标' : `超出 ${PREVIEW_LATENCY_BUDGET_MS}ms 目标`}`, `Response ${previewControl.roundTripMs} ms · ${previewControl.roundTripMs <= PREVIEW_LATENCY_BUDGET_MS ? 'within budget' : `over ${PREVIEW_LATENCY_BUDGET_MS}ms target`}`)}
            </Tag>}
            {preview && <Tag>{text(`流程 ${preview.replay.totalDurationMs.toFixed(2)} 毫秒`, `Flow ${preview.replay.totalDurationMs.toFixed(2)} ms`)}</Tag>}
            {nodeReport && <Tag>{text(`节点 ${nodeReport.durationMs.toFixed(2)} 毫秒`, `Node ${nodeReport.durationMs.toFixed(2)} ms`)}</Tag>}
            {previewMetrics.qualityScore !== undefined && <Tag color="blue">{text(`质量评分 ${formatQualityScore(previewMetrics.qualityScore)}`, `Quality ${formatQualityScore(previewMetrics.qualityScore)}`)}</Tag>}
            {previewMetrics.qualityText && <Tag color="blue">{previewMetrics.qualityText}</Tag>}
            {previewMetrics.keyMetrics.map((metric) => <Tag key={metric.key} title={metric.key}>{`${metric.key}: ${metric.value}`}</Tag>)}
            {preview?.classification && <Tag color={classificationColor[preview.classification] ?? 'default'}>{preview.expectedDisposition === 'OK' ? text('合格', 'OK') : text('不合格', 'NG')} → {preview.actualDisposition === 'OK' ? text('合格', 'OK') : text('不合格', 'NG')} · {text({ TRUE_OK: '正确判定为合格', TRUE_NG: '正确判定为不合格', FALSE_OK: '误判为合格', FALSE_NG: '误判为不合格', ERROR: '错误' }[preview.classification] ?? preview.classification, { TRUE_OK: 'True OK', TRUE_NG: 'True NG', FALSE_OK: 'False OK', FALSE_NG: 'False NG', ERROR: 'Error' }[preview.classification] ?? preview.classification)}</Tag>}
            {preview?.replay.error && <Tag color="red">{preview.replay.error}</Tag>}
          </Space>
        </Card>
        {/* 未运行时三块各画一个空 {}，白占 250px；有报告才铺开细节 */}
        {nodeReport ? <>
          <Row gutter={10} style={{ marginTop: 10 }}>
            <Col span={12}><Card size="small" title={text('节点输入', 'Node input')}><pre style={{ maxHeight: 180, overflow: 'auto', whiteSpace: 'pre-wrap' }}>{JSON.stringify(nodeReport.inputs ?? {}, null, 2)}</pre></Card></Col>
            <Col span={12}><Card size="small" title={text('节点输出', 'Node output')}><pre style={{ maxHeight: 180, overflow: 'auto', whiteSpace: 'pre-wrap' }}>{JSON.stringify(nodeReport.outputs ?? {}, null, 2)}</pre></Card></Col>
          </Row>
          <Card size="small" title={text('节点摘要', 'Node summary')} style={{ marginTop: 10 }}>
            <Space wrap><Tag color={nodeReport.success ? 'green' : 'red'}>{nodeReport.success ? text('成功', 'Success') : text('错误', 'Error')}</Tag><Tag>{text(`${nodeReport.durationMs.toFixed(3)} 毫秒`, `${nodeReport.durationMs.toFixed(3)} ms`)}</Tag><Tag>{localizeStatus(nodeReport.phase)}</Tag></Space>
            <pre style={{ maxHeight: 150, overflow: 'auto', whiteSpace: 'pre-wrap' }}>{JSON.stringify(nodeReport.summary ?? {}, null, 2)}</pre>
          </Card>
        </> : <Card size="small" title={text('节点输入 / 输出 / 摘要', 'Node input / output / summary')} style={{ marginTop: 10 }}>
          <Typography.Text type="secondary">{text('运行当前节点或完整工作流后显示。', 'Shown after running the current node or the full workflow.')}</Typography.Text>
        </Card>}
      </Col>

      <Col xs={24} lg={candidatesCollapsed ? 0 : 7} style={candidatesCollapsed ? { display: 'none' } : undefined}>
        <Card size="small" title={text('4 · 候选工作流操作', '4 · Candidate workflow actions')}>
          <Space wrap>
            <Button onClick={resetCandidate}>{text('还原为设计器版本', 'Restore designer version')}</Button>
            <Button type="primary" disabled={unappliedChangeCount === 0} onClick={() => {
              const change = sourceChange.current;
              if (change) void change.apply(clone(workflow)).then((applied) => { if (applied && sourceChange.current === change) onApplied(); });
            }}>{unappliedChangeCount > 0 ? text(`应用到设计器 (${unappliedChangeCount})`, `Apply to designer (${unappliedChangeCount})`) : text('应用到设计器', 'Apply to designer')}</Button>
            <Button type="primary" ghost loading={validationBusy} disabled={!dataset || Boolean(data.errors.detail) || Boolean(data.loading.detail) || !dataset.items.length || actions.validatingCurrent || actions.uncertain} onClick={() => void actions.startValidation()}>{text('验证数据集', 'Validate dataset')}</Button>
            <Button onClick={saveCurrentBaseline}>{text('保存为基线', 'Save baseline')}</Button>
            <Button onClick={() => setDiffOpen(true)}>{text('版本差异对比', 'Version diff')}</Button>
          </Space>
          {progressRun && <div style={{ marginTop: 10 }}>
            <Space style={{ width: '100%', justifyContent: 'space-between' }}>
              <Typography.Text>{text(`验证进度 ${progressRun.completedCount}/${progressRun.requestedCount}`, `Validation progress ${progressRun.completedCount}/${progressRun.requestedCount}`)}</Typography.Text>
              <Button size="small" danger onClick={() => void actions.cancelValidation(progressRun.runId)}>{text('取消', 'Cancel')}</Button>
            </Space>
            <Progress percent={progressRun.requestedCount ? Math.round(progressRun.completedCount / progressRun.requestedCount * 100) : 0} />
          </div>}
        </Card>
        <Card size="small" title={text('参数历史（查看每次修改效果）', 'Parameter history (effect of each edit)')} extra={scopedHistory.length > 0 && <Popconfirm title={text('清空当前流程的调优历史？', 'Clear tuning history for this workflow?')} okText={text('清空', 'Clear')} cancelText={text('取消', 'Cancel')} onConfirm={clearScopedHistory}><Button size="small" danger type="text">{text('清空', 'Clear')}</Button></Popconfirm>} style={{ marginTop: 10, maxHeight: 300, overflow: 'auto' }}>
          {scopedHistory.length === 0 ? <Typography.Text type="secondary">{text('每次预览完成后记录参数、改动、质量评分与耗时，可恢复历史参数。', 'Each completed preview records parameters, edits, quality score and latency; restore any saved parameters.')}</Typography.Text>
            : scopedHistory.map((entry) => <div key={entry.id} data-testid="tuning-history-item" style={{ padding: '6px 0', borderBottom: '1px solid var(--vs-border-subtle)' }}>
              <Space wrap size={4}>
                <Typography.Text strong>{entry.nodeLabel ?? entry.nodeId}</Typography.Text>
                <Typography.Text type="secondary">{new Date(entry.at).toLocaleTimeString()}</Typography.Text>
                <Tag color={entry.success ? 'green' : 'red'}>{entry.success ? text('成功', 'OK') : text('失败', 'Failed')}</Tag>
                {entry.roundTripMs !== undefined && <Tag color={entry.budgetMet ? 'green' : 'gold'}>{entry.roundTripMs} ms</Tag>}
                {entry.durationMs !== undefined && <Tag>{entry.durationMs.toFixed(2)} ms</Tag>}
                {entry.qualityScore !== undefined && <Tag color="blue">{text('质量 ', 'Quality ')}{formatQualityScore(entry.qualityScore)}</Tag>}
                {entry.edgePointCount !== undefined && <Tag>{text('点 ', 'points ')}{entry.edgePointCount}</Tag>}
                <Button size="small" type="link" disabled={!workflow.nodes.some((node) => node.id === entry.nodeId)} onClick={() => restoreHistory(entry)}>{text('恢复', 'Restore')}</Button>
              </Space>
              <div><Typography.Text type="secondary">
                {entry.changes.length === 0 ? text('与设计器参数相同', 'Same as designer parameters')
                  : entry.changes.slice(0, 3).map((change) => `${change.key}: ${formatMetricValue(change.before)} → ${formatMetricValue(change.after)}`).join(text('；', '; '))}
              </Typography.Text></div>
            </div>)}
        </Card>
        <Card size="small" title={text('已保存的验证候选项', 'Saved validation candidates')} style={{ marginTop: 10 }}>
          <Table size="small" pagination={{ pageSize: 6 }} rowKey="runId" dataSource={runs} columns={[
            { title: text('状态', 'Status'), dataIndex: 'status', width: 88, render: (v: string) => <Tag color={v === 'Completed' ? 'green' : v === 'Running' ? 'blue' : v === 'Queued' ? 'gold' : 'red'}>{localizeStatus(v)}</Tag> },
            { title: text('准确率', 'Accuracy'), render: (_: unknown, r: ValidationRunRecord) => typeof r.summary?.accuracy === 'number' ? `${(r.summary.accuracy * 100).toFixed(1)}%` : '-' },
            { title: text('误判 OK', 'False OK'), render: (_: unknown, r: ValidationRunRecord) => r.summary?.falseOk ?? '-' },
            { title: text('误判 NG', 'False NG'), render: (_: unknown, r: ValidationRunRecord) => r.summary?.falseNg ?? '-' },
            { title: text('P95 耗时', 'P95 duration'), render: (_: unknown, r: ValidationRunRecord) => r.summary ? text(`${r.summary.p95DurationMs.toFixed(1)} 毫秒`, `${r.summary.p95DurationMs.toFixed(1)} ms`) : '-' },
            { title: '', width: 60, render: (_: unknown, r: ValidationRunRecord) => <Button size="small" loading={actions.candidateBusy} disabled={r.status === 'Running' || r.status === 'Queued'} onClick={() => void actions.loadCandidate(r.runId)}>{text('加载', 'Load')}</Button> }
          ]} />
        </Card>
        <Card size="small" title={text('5 · A/B 回归对比', '5 · A/B regression comparison')} style={{ marginTop: 10 }}>
          <Select placeholder={text('选择基线运行', 'Select baseline run')} style={{ width: '100%', marginBottom: 6 }} aria-label={text('基线验证运行', 'Baseline validation run')} value={baselineRunId} onChange={(runId) => chooseComparison('baseline', runId)} options={completedRuns.map((x) => ({ value: x.runId, label: `${x.runId.slice(-8)} · ${typeof x.summary?.accuracy === 'number' ? `${(x.summary.accuracy * 100).toFixed(1)}%` : '-'}` }))} />
          <Select placeholder={text('选择候选运行', 'Select candidate run')} style={{ width: '100%' }} aria-label={text('候选验证运行', 'Candidate validation run')} value={candidateRunId} onChange={(runId) => chooseComparison('candidate', runId)} options={completedRuns.map((x) => ({ value: x.runId, label: `${x.runId.slice(-8)} · ${typeof x.summary?.accuracy === 'number' ? `${(x.summary.accuracy * 100).toFixed(1)}%` : '-'}` }))} />
          {baseline && candidate && <>
            <Divider style={{ margin: '10px 0' }} />
            <Row gutter={6}>
              <Col span={12}><Statistic title={text('准确率变化', 'Accuracy change')} precision={typeof candidate.accuracy === 'number' && typeof baseline.accuracy === 'number' ? 2 : undefined} suffix={typeof candidate.accuracy === 'number' && typeof baseline.accuracy === 'number' ? text('百分点', 'pp') : undefined} value={typeof candidate.accuracy === 'number' && typeof baseline.accuracy === 'number' ? (candidate.accuracy - baseline.accuracy) * 100 : '-'} /></Col>
              <Col span={12}><Statistic title={text('P95 耗时变化', 'P95 duration change')} precision={2} suffix={text('毫秒', 'ms')} value={candidate.p95DurationMs - baseline.p95DurationMs} /></Col>
              <Col span={12}><Statistic title={text('误判 OK 变化', 'False OK change')} value={candidate.falseOk - baseline.falseOk} /></Col>
              <Col span={12}><Statistic title={text('误判 NG 变化', 'False NG change')} value={candidate.falseNg - baseline.falseNg} /></Col>
            </Row>
          </>}
        </Card>
      </Col>
    </Row>
    </Modal>
    <Modal open={open && diffOpen} width="min(1040px, calc(100vw - 32px))" title={text('版本基线与结果对比', 'Version baseline & result comparison')} footer={null} onCancel={() => setDiffOpen(false)} destroyOnHidden>
      <Space wrap style={{ marginBottom: 12, width: '100%', justifyContent: 'space-between' }}>
        <Space wrap>
          <Typography.Text strong>{text('对比基线：', 'Baseline:')}</Typography.Text>
          <Select style={{ minWidth: 260 }} aria-label={text('选择对比基线', 'Select baseline')} value={selectedBaselineId} onChange={setSelectedBaselineId}
            options={[
              { value: 'designer', label: text('当前设计器版本', 'Current designer version') },
              ...scopedBaselines.map((b) => ({ value: b.id, label: `${b.label}${b.qualityScore !== undefined ? text(` · 质量 ${formatQualityScore(b.qualityScore)}`, ` · Quality ${formatQualityScore(b.qualityScore)}`) : ''}` }))
            ]} />
          {activeBaseline && <Button size="small" danger onClick={() => removeBaseline(activeBaseline.id)}>{text('删除基线', 'Delete baseline')}</Button>}
        </Space>
      </Space>
      {activeBaseline && <Card size="small" title={text('测量与图像结果对比（基线 vs 当前）', 'Measurement & image comparison (baseline vs current)')} style={{ marginBottom: 12 }}>
        <Row gutter={12}>
          <Col span={12}>
            <Typography.Text type="secondary">{text('基线结果', 'Baseline')} ({activeBaseline.label})</Typography.Text>
            <div style={{ marginTop: 4 }}>
              <Space wrap size={4}>
                {activeBaseline.disposition && <Tag>{activeBaseline.disposition}</Tag>}
                {activeBaseline.qualityScore !== undefined && <Tag color="blue">{text('质量 ', 'Quality ')}{formatQualityScore(activeBaseline.qualityScore)}</Tag>}
                {activeBaseline.durationMs !== undefined && <Tag>{activeBaseline.durationMs.toFixed(2)} ms</Tag>}
                {activeBaseline.edgePointCount !== undefined && <Tag>{text('点 ', 'points ')}{activeBaseline.edgePointCount}</Tag>}
              </Space>
            </div>
            {activeBaseline.previewUrl && <img src={activeBaseline.previewUrl} alt="Baseline preview" style={{ marginTop: 8, maxWidth: '100%', maxHeight: 180, objectFit: 'contain' }} />}
          </Col>
          <Col span={12}>
            <Typography.Text type="secondary">{text('当前候选结果', 'Current candidate')}</Typography.Text>
            <div style={{ marginTop: 4 }}>
              <Space wrap size={4}>
                {previewMetrics.disposition && <Tag>{previewMetrics.disposition}</Tag>}
                {previewMetrics.qualityScore !== undefined && <Tag color="blue">{text('质量 ', 'Quality ')}{formatQualityScore(previewMetrics.qualityScore)}</Tag>}
                {nodeReport?.durationMs !== undefined && <Tag>{nodeReport.durationMs.toFixed(2)} ms</Tag>}
                {previewMetrics.edgePointCount !== undefined && <Tag>{text('点 ', 'points ')}{previewMetrics.edgePointCount}</Tag>}
              </Space>
            </div>
            {previewUrl && <img src={previewUrl} alt="Current preview" style={{ marginTop: 8, maxWidth: '100%', maxHeight: 180, objectFit: 'contain' }} />}
          </Col>
        </Row>
      </Card>}
      <WorkflowVersionDiffPanel diff={workflowDiff} title={text('参数与连接变化（高亮修改前 → 修改后）', 'Parameter and edge changes (before → after highlighted)')} />
    </Modal>
  </>;
}
