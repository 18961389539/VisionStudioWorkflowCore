import { useEffect, useEffectEvent, useMemo, useRef, useState } from 'react';
import {
  Alert, Button, Card, Col, Divider, Input, InputNumber, Modal, Progress, Row, Select, Space, Statistic, Switch,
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
import { useTuningData } from '../hooks/useTuningData';
import { useTuningPreview } from '../hooks/useTuningPreview';
import { useTuningCandidates } from '../hooks/useTuningCandidates';
import type { PrepareWorkflowChange, PreparedWorkflowChange } from '../hooks/useWorkflowChanges';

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
  if (descriptor.type === 'number') return <InputNumber aria-label={descriptor.label} style={{ width: '100%' }} value={descriptor.optional && effective == null ? null : Number(effective ?? 0)} min={descriptor.min ?? undefined} max={descriptor.max ?? undefined} step={descriptor.step ?? undefined} onChange={onChange} />;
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
  const progressRun = runs.find((x) => x.status === 'Running');

  // 非模态（2026-10-25）：调参天生要"边看画布边改"。撤掉遮罩后画布仍可平移/缩放/选中，
  // 但弹窗宽度保持原值——面板内部是像素下限栅格，压窄会直接破版。
  return <Modal open={open} width="min(1680px, calc(100vw - 32px))" mask={false} title={text('参数调优工作区', 'Parameter tuning workspace')} footer={null} onCancel={onClose} destroyOnHidden>
    {holder}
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
      <Col span={5}>
        <Card size="small" title={text('1 · 数据集 / 样本', '1 · Dataset / sample')}>
          <Typography.Text type="secondary">{text('数据集', 'Dataset')}</Typography.Text>
          <Select style={{ width: '100%', margin: '4px 0 8px' }} aria-label={text('调优数据集', 'Tuning dataset')} loading={data.loading.list} value={datasetId} onChange={data.chooseDataset} options={datasets.map((x) => ({ value: x.id, label: `${x.name} (${x.itemCount})` }))} />
          <Typography.Text type="secondary">{text('样本', 'Sample')}</Typography.Text>
          <Select style={{ width: '100%', marginTop: 4 }} aria-label={text('调优样本', 'Tuning sample')} loading={data.loading.detail} disabled={!data.ready} value={itemId} onChange={data.chooseItem} options={(dataset?.items ?? []).map((x) => ({ value: x.itemId, disabled: !x.replayReady, label: `${x.expectedDisposition} · ${x.displayName} · ${x.sourceKind}` }))} />
          {dataset && !data.sample && <Typography.Text type="warning">{text('当前数据集没有可离线重放的样本。', 'The current dataset has no samples available for offline replay.')}</Typography.Text>}
          {dataset && <div style={{ marginTop: 8 }}><Tag>{text(`${dataset.items.length} 个样本`, `${dataset.items.length} samples`)}</Tag><Tag color={dataset.dataset.topologyHash ? 'blue' : 'gold'}>{dataset.dataset.topologyHash ? text('拓扑已锁定', 'Topology locked') : text('等待拓扑', 'Awaiting topology')}</Tag></div>}
        </Card>
        <Card size="small" title={text('2 · 调优节点', '2 · Tuning node')} style={{ marginTop: 10 }}>
          <Select style={{ width: '100%' }} aria-label={text('调优节点', 'Tuning node')} value={nodeId} onChange={setNodeId} options={tunableNodes.map((x) => ({ value: x.id, label: `${x.name ?? x.id} · ${x.type}` }))} />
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

      <Col span={12}>
        <Card size="small" title={text('3 · 实时离线预览', '3 · Live offline preview')} extra={<Space><span>{text('自动预览', 'Auto preview')}</span><Switch aria-label={text('自动预览', 'Auto preview')} size="small" checked={autoPreview} onChange={setAutoPreview} /><Button size="small" disabled={!data.ready || !nodeId} loading={previewBusy && !previewControl.automatic && !previewControl.fullWorkflow} onClick={() => void previewControl.run(false)}>{text('运行当前节点', 'Run current node')}</Button><Button size="small" type="primary" ghost disabled={!data.ready || !nodeId} loading={previewBusy && !previewControl.automatic && Boolean(previewControl.fullWorkflow)} onClick={() => void previewControl.run(true)}>{text('运行完整工作流', 'Run full workflow')}</Button></Space>}>
          {previewControl.backgroundStale && <Alert type="info" showIcon title={text('背景为上次预览，当前参数的结果尚未更新', 'The background shows the last preview; results for the current parameters are not updated yet')} style={{ marginBottom: 8 }} />}
          <div style={{ height: 510 }}>
            <ImageViewer previewUrl={previewUrl} imageWidth={previewControl.imageWidth} imageHeight={previewControl.imageHeight} overlays={preview?.replay.overlays ?? []} roi={roi} roiEnabled={roiEnabled && data.ready} roiTargetLabel={selectedNode?.name ?? selectedNode?.id} loading={previewBusy} onRoiChange={updateRoi} />
          </div>
          <Space wrap style={{ marginTop: 8 }}>
            {preview && <Tag>{preview.fullWorkflow ? text('完整流程离线预览', 'Full workflow offline preview') : text('当前节点离线预览', 'Current node offline preview')}</Tag>}
            {preview && <Tag color={preview.replay.success ? 'green' : 'red'}>{preview.replay.success ? text('成功', 'Success') : text('失败', 'Failed')}</Tag>}
            {preview && <Tag>{text(`${preview.replay.totalDurationMs.toFixed(2)} 毫秒`, `${preview.replay.totalDurationMs.toFixed(2)} ms`)}</Tag>}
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

      <Col span={7}>
        <Card size="small" title={text('4 · 候选工作流操作', '4 · Candidate workflow actions')}>
          <Space wrap>
            <Button onClick={resetCandidate}>{text('还原为设计器版本', 'Restore designer version')}</Button>
            <Button type="primary" onClick={() => {
              const change = sourceChange.current;
              if (change) void change.apply(clone(workflow)).then((applied) => { if (applied && sourceChange.current === change) onApplied(); });
            }}>{text('应用到设计器', 'Apply to designer')}</Button>
            <Button type="primary" ghost loading={validationBusy} disabled={!dataset || Boolean(data.errors.detail) || Boolean(data.loading.detail) || !dataset.items.length || actions.validatingCurrent || actions.uncertain} onClick={() => void actions.startValidation()}>{text('验证数据集', 'Validate dataset')}</Button>
          </Space>
          {progressRun && <div style={{ marginTop: 10 }}><Typography.Text>{text(`验证进度 ${progressRun.completedCount}/${progressRun.requestedCount}`, `Validation progress ${progressRun.completedCount}/${progressRun.requestedCount}`)}</Typography.Text><Progress percent={progressRun.requestedCount ? Math.round(progressRun.completedCount / progressRun.requestedCount * 100) : 0} /></div>}
        </Card>
        <Card size="small" title={text('已保存的验证候选项', 'Saved validation candidates')} style={{ marginTop: 10 }}>
          <Table size="small" pagination={{ pageSize: 6 }} rowKey="runId" dataSource={runs} columns={[
            { title: text('状态', 'Status'), dataIndex: 'status', width: 88, render: (v: string) => <Tag color={v === 'Completed' ? 'green' : v === 'Running' ? 'blue' : 'red'}>{localizeStatus(v)}</Tag> },
            { title: text('准确率', 'Accuracy'), render: (_: unknown, r: ValidationRunRecord) => r.summary ? `${(r.summary.accuracy * 100).toFixed(1)}%` : '-' },
            { title: text('误判 OK', 'False OK'), render: (_: unknown, r: ValidationRunRecord) => r.summary?.falseOk ?? '-' },
            { title: text('误判 NG', 'False NG'), render: (_: unknown, r: ValidationRunRecord) => r.summary?.falseNg ?? '-' },
            { title: text('P95 耗时', 'P95 duration'), render: (_: unknown, r: ValidationRunRecord) => r.summary ? text(`${r.summary.p95DurationMs.toFixed(1)} 毫秒`, `${r.summary.p95DurationMs.toFixed(1)} ms`) : '-' },
            { title: '', width: 60, render: (_: unknown, r: ValidationRunRecord) => <Button size="small" loading={actions.candidateBusy} disabled={r.status === 'Running'} onClick={() => void actions.loadCandidate(r.runId)}>{text('加载', 'Load')}</Button> }
          ]} />
        </Card>
        <Card size="small" title={text('5 · A/B 回归对比', '5 · A/B regression comparison')} style={{ marginTop: 10 }}>
          <Select placeholder={text('选择基线运行', 'Select baseline run')} style={{ width: '100%', marginBottom: 6 }} aria-label={text('基线验证运行', 'Baseline validation run')} value={baselineRunId} onChange={(runId) => chooseComparison('baseline', runId)} options={completedRuns.map((x) => ({ value: x.runId, label: `${x.runId.slice(-8)} · ${(x.summary!.accuracy * 100).toFixed(1)}%` }))} />
          <Select placeholder={text('选择候选运行', 'Select candidate run')} style={{ width: '100%' }} aria-label={text('候选验证运行', 'Candidate validation run')} value={candidateRunId} onChange={(runId) => chooseComparison('candidate', runId)} options={completedRuns.map((x) => ({ value: x.runId, label: `${x.runId.slice(-8)} · ${(x.summary!.accuracy * 100).toFixed(1)}%` }))} />
          {baseline && candidate && <>
            <Divider style={{ margin: '10px 0' }} />
            <Row gutter={6}>
              <Col span={12}><Statistic title={text('准确率变化', 'Accuracy change')} precision={2} suffix={text('百分点', 'pp')} value={(candidate.accuracy - baseline.accuracy) * 100} /></Col>
              <Col span={12}><Statistic title={text('P95 耗时变化', 'P95 duration change')} precision={2} suffix={text('毫秒', 'ms')} value={candidate.p95DurationMs - baseline.p95DurationMs} /></Col>
              <Col span={12}><Statistic title={text('误判 OK 变化', 'False OK change')} value={candidate.falseOk - baseline.falseOk} /></Col>
              <Col span={12}><Statistic title={text('误判 NG 变化', 'False NG change')} value={candidate.falseNg - baseline.falseNg} /></Col>
            </Row>
          </>}
        </Card>
      </Col>
    </Row>
  </Modal>;
}
