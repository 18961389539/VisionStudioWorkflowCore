import { useCallback, useEffect, useEffectEvent, useMemo, useRef, useState } from 'react';
import {
  Alert, Button, Card, Col, Descriptions, Divider, Empty, Input, InputNumber, Modal, Row, Select, Space,
  Table, Tabs, Tag, Typography, message
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';
import { useI18n } from '../i18n/provider';
import type {
  AiStatus, AiSuggestionSummary, CircleDiagnosticResponse, OptimizationPlan, OptimizationRankResponse,
  OptimizationRanking, OptimizationTrial, ParameterRange, WorkflowDraftResult
} from '../domain/aiAssistant';
import {
  isCircleDiagnosticResponse, isWorkflowDraftResult
} from '../domain/aiAssistant';
import type { NodeCatalogItem, WorkflowPayload } from '../domain/types';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';
import './aiAssistant.css';

type Props = {
  open: boolean;
  onClose: () => void;
  currentWorkflow: WorkflowPayload;
  catalog: NodeCatalogItem[];
  initialNodeId?: string;
  prepareWorkflowChange: PrepareWorkflowChange;
  onApplied: () => void;
};

type DiagnosisForm = {
  caliperCount: number;
  validCaliperCount: number;
  fitError: number;
  nominalRadius: number;
  fittedRadius: number | null;
  minContrast: number;
  meanEdgeContrast: number;
  radialBand: number;
  sigma: number;
  overexposedRatio: number;
  coverageDeg: number | null;
  maxAngularGapDeg: number | null;
  found: boolean;
  failureReason: string;
};

const circleTypes = ['measure.caliperCircle', 'measure.fitCircle'];

const numberValue = (value: unknown, fallback: number): number => {
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? parsed : fallback;
};

const parseSuggestedValue = (value: string): unknown => {
  if (value === 'true') return true;
  if (value === 'false') return false;
  const number = Number(value);
  return Number.isFinite(number) ? number : value;
};

const severityColor = (severity: string) => severity === 'Critical' ? 'red'
  : severity === 'Warning' ? 'orange' : severity === 'Pass' ? 'green' : 'blue';

const statusColor = (status: string) => status === 'Applied' ? 'green'
  : status === 'Undone' ? 'default' : status === 'Rejected' ? 'red' : 'blue';

export default function AiAssistantPanel({
  open, onClose, currentWorkflow, initialNodeId, prepareWorkflowChange, onApplied
}: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, holder] = message.useMessage();
  const [activeTab, setActiveTab] = useState('diagnose');
  const [status, setStatus] = useState<AiStatus>();
  const [statusError, setStatusError] = useState<string>();

  // ── 参数诊断 ───────────────────────────────────────────────────────────────
  const [diagnoseNodeId, setDiagnoseNodeId] = useState<string>();
  const [diagnoseForm, setDiagnoseForm] = useState<DiagnosisForm>({
    caliperCount: 72, validCaliperCount: 0, fitError: 0, nominalRadius: 100, fittedRadius: null,
    minContrast: 8, meanEdgeContrast: 0, radialBand: 8, sigma: 1, overexposedRatio: 0,
    coverageDeg: null, maxAngularGapDeg: null, found: false, failureReason: ''
  });
  const [diagnosing, setDiagnosing] = useState(false);
  const [diagnosis, setDiagnosis] = useState<CircleDiagnosticResponse>();

  // ── 自然语言流程 ───────────────────────────────────────────────────────────
  const [requirement, setRequirement] = useState(
    '我需要检测一个金属零件上的四个圆孔，测量孔径和孔间距，判断是否超差，并将结果发送给PLC。');
  const [holeCount, setHoleCount] = useState<number | null>(null);
  const [cameraId, setCameraId] = useState('');
  const [drafting, setDrafting] = useState(false);
  const [draft, setDraft] = useState<WorkflowDraftResult>();
  const [draftError, setDraftError] = useState<string>();

  // ── 参数优化 ───────────────────────────────────────────────────────────────
  const [optimizeNodeId, setOptimizeNodeId] = useState<string>();
  const [objective, setObjective] = useState('MinimizeFalseNegatives');
  const [ranges, setRanges] = useState<ParameterRange[]>([]);
  const [plan, setPlan] = useState<OptimizationPlan>();
  const [trialsText, setTrialsText] = useState('[]');
  const [ranking, setRanking] = useState<OptimizationRanking>();
  const [rankingError, setRankingError] = useState<string>();
  const [optimizing, setOptimizing] = useState(false);

  // ── 建议记录 ───────────────────────────────────────────────────────────────
  const [suggestions, setSuggestions] = useState<AiSuggestionSummary[]>([]);
  const [suggestionsError, setSuggestionsError] = useState<string>();
  const sourceChange = useRef<ReturnType<PrepareWorkflowChange> | undefined>(undefined);

  const circleNodes = useMemo(() => currentWorkflow.nodes.filter((node) => circleTypes.includes(node.type)), [currentWorkflow.nodes]);
  const diagnoseNode = circleNodes.find((node) => node.id === diagnoseNodeId);
  const optimizeNode = circleNodes.find((node) => node.id === optimizeNodeId);

  const refreshSuggestions = useCallback(async () => {
    try {
      setSuggestions(await apiJson<AiSuggestionSummary[]>(ai.suggestions(), { errorLabel: '读取 AI 建议失败' }));
      setSuggestionsError(undefined);
    } catch (error) {
      setSuggestionsError(error instanceof Error ? error.message : '读取 AI 建议失败');
    }
  }, []);

  const initialize = useEffectEvent(async () => {
    setStatusError(undefined);
    try {
      setStatus(await apiJson<AiStatus>(ai.status, { errorLabel: '读取 AI 状态失败' }));
    } catch (error) {
      setStatusError(error instanceof Error ? error.message : '读取 AI 状态失败');
    }
    await refreshSuggestions();
  });

  useEffect(() => {
    if (!open) return;
    void initialize();
    const preferred = circleNodes.some((node) => node.id === initialNodeId) ? initialNodeId : circleNodes[0]?.id;
    setDiagnoseNodeId((current) => circleNodes.some((node) => node.id === current) ? current : preferred);
    setOptimizeNodeId((current) => circleNodes.some((node) => node.id === current) ? current : preferred);
    return () => { sourceChange.current?.cancel(); sourceChange.current = undefined; };
  }, [open, circleNodes, initialNodeId]);

  const initializeNodeForm = useEffectEvent((node?: (typeof circleNodes)[number]) => {
    if (!node) return;
    const parameters = (node.parameters ?? {}) as Record<string, unknown>;
    setDiagnoseForm({
      caliperCount: numberValue(parameters.caliperCount, 72),
      validCaliperCount: 0,
      fitError: 0,
      nominalRadius: numberValue(parameters.radius, 100),
      fittedRadius: null,
      minContrast: numberValue(parameters.minContrast, 8),
      meanEdgeContrast: 0,
      radialBand: numberValue(parameters.radialBand, 8),
      sigma: numberValue(parameters.sigma, 1),
      overexposedRatio: 0,
      coverageDeg: null,
      maxAngularGapDeg: null,
      found: false,
      failureReason: ''
    });
    setDiagnosis(undefined);
  });

  useEffect(() => {
    if (!open) return;
    initializeNodeForm(diagnoseNode);
  }, [open, diagnoseNodeId, diagnoseNode]);

  const initializeRanges = useEffectEvent((node?: (typeof circleNodes)[number]) => {
    if (!node) return;
    const parameters = (node.parameters ?? {}) as Record<string, unknown>;
    const currentMinContrast = numberValue(parameters.minContrast, 8);
    const currentRadialBand = numberValue(parameters.radialBand, 8);
    const currentSigma = numberValue(parameters.sigma, 1);
    const currentCount = numberValue(parameters.caliperCount, 72);
    setRanges([
      { parameter: 'minContrast', min: Math.max(1, Math.round(currentMinContrast * 0.5)), max: Math.round(currentMinContrast * 2), step: 1, current: currentMinContrast },
      { parameter: 'radialBand', min: Math.max(2, Math.round(currentRadialBand * 0.5)), max: Math.round(currentRadialBand * 2), step: 2, current: currentRadialBand },
      { parameter: 'sigma', min: 0.4, max: Math.max(1.2, Math.round(currentSigma * 2 * 10) / 10), step: 0.2, current: currentSigma },
      { parameter: 'caliperCount', min: Math.max(12, Math.round(currentCount * 0.5)), max: Math.min(361, Math.round(currentCount * 2)), step: 12, current: currentCount }
    ]);
    setPlan(undefined);
    setRanking(undefined);
    setTrialsText('[]');
  });

  useEffect(() => {
    if (!open) return;
    initializeRanges(optimizeNode);
  }, [open, optimizeNodeId, optimizeNode]);

  const updateDiagnosis = (patch: Partial<DiagnosisForm>) => setDiagnoseForm((current) => ({ ...current, ...patch }));

  const runDiagnosis = async () => {
    if (!diagnoseNode) return;
    setDiagnosing(true);
    try {
      const nodeParameters = (diagnoseNode.parameters ?? {}) as Record<string, unknown>;
      const response = await apiJson<CircleDiagnosticResponse>(ai.circleDiagnosis, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          input: {
            nodeId: diagnoseNode.id,
            nodeType: diagnoseNode.type,
            caliperCount: diagnoseForm.caliperCount,
            validCaliperCount: diagnoseForm.validCaliperCount,
            fitError: diagnoseForm.fitError,
            nominalRadius: diagnoseForm.nominalRadius,
            fittedRadius: diagnoseForm.fittedRadius,
            minContrast: diagnoseForm.minContrast,
            meanEdgeContrast: diagnoseForm.meanEdgeContrast,
            radialBand: diagnoseForm.radialBand,
            sigma: diagnoseForm.sigma,
            maxFitOutliers: numberValue(nodeParameters.maxFitOutliers, 2),
            fitOutlierThreshold: numberValue(nodeParameters.fitOutlierThreshold, 2),
            overexposedRatio: diagnoseForm.overexposedRatio,
            coverageDeg: diagnoseForm.coverageDeg,
            maxAngularGapDeg: diagnoseForm.maxAngularGapDeg,
            minCoverageDegLimit: numberValue(nodeParameters.minCoverageDeg, 0),
            maxAngularGapLimitDeg: numberValue(nodeParameters.maxAngularGapDeg, 0),
            maxFitErrorLimit: numberValue(nodeParameters.maxFitError, 0),
            fitRadiusTolerance: numberValue(nodeParameters.fitRadiusTolerance, 0),
            acceptanceMetric: typeof nodeParameters.acceptanceMetric === 'string' ? nodeParameters.acceptanceMetric : 'all',
            found: diagnoseForm.found,
            failureReason: diagnoseForm.failureReason || null
          },
          useAiNarrative: true
        }),
        errorLabel: 'AI 诊断失败'
      });
      if (!isCircleDiagnosticResponse(response)) throw new Error(text('诊断响应格式无效', 'Invalid diagnosis response'));
      setDiagnosis(response);
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('AI 诊断失败', 'AI diagnosis failed'));
    } finally {
      setDiagnosing(false);
    }
  };

  const applyDiagnosis = async () => {
    if (!diagnosis || !diagnoseNode) return;
    const parameters = Object.assign({}, diagnoseNode.parameters) as Record<string, unknown>;
    for (const recommendation of diagnosis.analysis.recommendations) {
      parameters[recommendation.parameter] = parseSuggestedValue(recommendation.recommendedValue);
    }
    const updated: WorkflowPayload = {
      ...currentWorkflow,
      nodes: currentWorkflow.nodes.map((node) => node.id === diagnoseNode.id ? { ...node, parameters } : node)
    };
    sourceChange.current?.cancel();
    const change = prepareWorkflowChange(text('应用 AI 参数建议', 'Apply AI parameter advice'), 'edit');
    sourceChange.current = change;
    const applied = await change.apply(updated);
    if (!applied) return;
    try {
      await apiJson(ai.applySuggestion(diagnosis.suggestionId), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ note: 'engineer applied to designer' })
      });
      messageApi.success(text('参数建议已应用到设计器，并记录为已应用。', 'Advice applied to the designer and marked as applied.'));
      await refreshSuggestions();
      onApplied();
    } catch (error) {
      messageApi.warning(error instanceof Error ? error.message : text('建议状态记录失败', 'Failed to record suggestion status'));
    }
  };

  const runDraft = async () => {
    setDrafting(true);
    setDraftError(undefined);
    try {
      const response = await apiJson<WorkflowDraftResult>(ai.workflowDraft, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ requirement, holeCount, cameraId: cameraId.trim() || null }),
        errorLabel: 'AI 生成流程失败'
      });
      if (!isWorkflowDraftResult(response)) throw new Error(text('流程草案格式无效', 'Invalid workflow draft response'));
      setDraft(response);
      await refreshSuggestions();
    } catch (error) {
      setDraftError(error instanceof Error ? error.message : text('AI 生成流程失败', 'Workflow draft failed'));
    } finally {
      setDrafting(false);
    }
  };

  const applyDraft = async () => {
    if (!draft || draft.validation.status !== 'Passed') return;
    sourceChange.current?.cancel();
    const change = prepareWorkflowChange(text('载入 AI 生成流程', 'Load AI workflow draft'), 'replace');
    sourceChange.current = change;
    const applied = await change.apply(draft.workflow);
    if (!applied) return;
    try {
      await apiJson(ai.applySuggestion(draft.draftId), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ note: 'engineer loaded draft into designer' })
      });
      messageApi.success(text('候选流程已载入设计器，尚未保存或发布。', 'Draft loaded into the designer; not saved or published.'));
      onApplied();
    } catch (error) {
      messageApi.warning(error instanceof Error ? error.message : text('草案状态记录失败', 'Failed to record draft status'));
    }
  };

  const createPlan = async () => {
    if (!optimizeNode) return;
    setOptimizing(true);
    setRankingError(undefined);
    try {
      const response = await apiJson<OptimizationPlan>(ai.optimizationPlan, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ nodeId: optimizeNode.id, objective, parameters: ranges, maxCandidates: 48 }),
        errorLabel: '生成优化计划失败'
      });
      setPlan(response);
      setRanking(undefined);
      setTrialsText('[]');
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('生成优化计划失败', 'Optimization plan failed'));
    } finally {
      setOptimizing(false);
    }
  };

  const rankPlan = async () => {
    if (!plan) return;
    setOptimizing(true);
    setRankingError(undefined);
    try {
      const trials = JSON.parse(trialsText) as OptimizationTrial[];
      if (!Array.isArray(trials)) throw new Error(text('评估结果必须是 JSON 数组', 'Trials must be a JSON array'));
      const response = await apiJson<OptimizationRankResponse>(ai.optimizationRank, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ plan, trials }),
        errorLabel: '参数排名失败'
      });
      setRanking(response.ranking);
      await refreshSuggestions();
    } catch (error) {
      setRankingError(error instanceof Error ? error.message : text('参数排名失败', 'Ranking failed'));
    } finally {
      setOptimizing(false);
    }
  };

  const changeSuggestionStatus = async (id: string, action: 'apply' | 'undo' | 'reject') => {
    const url = action === 'apply' ? ai.applySuggestion(id) : action === 'undo' ? ai.undoSuggestion(id) : ai.rejectSuggestion(id);
    try {
      await apiJson(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ note: 'manual disposition from AI panel' }) });
      await refreshSuggestions();
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('更新建议状态失败', 'Failed to update suggestion'));
    }
  };

  const recommendationColumns: ColumnsType<CircleDiagnosticResponse['analysis']['recommendations'][number]> = [
    { title: text('参数', 'Parameter'), dataIndex: 'parameter', width: 150 },
    { title: text('当前值', 'Current'), dataIndex: 'currentValue', width: 100 },
    { title: text('建议值', 'Suggested'), dataIndex: 'recommendedValue', width: 100 },
    { title: text('风险', 'Risk'), dataIndex: 'risk', width: 80, render: (value: string) => <Tag color={value === 'High' ? 'red' : value === 'Medium' ? 'orange' : 'green'}>{value}</Tag> },
    { title: text('原因', 'Reason'), dataIndex: 'reason' },
    { title: text('置信度', 'Confidence'), dataIndex: 'confidence', width: 90, render: (value: number) => `${Math.round(value * 100)}%` }
  ];

  const suggestionColumns: ColumnsType<AiSuggestionSummary> = [
    { title: text('建议', 'Suggestion'), dataIndex: 'title', ellipsis: true },
    { title: text('类型', 'Kind'), dataIndex: 'kind', width: 130 },
    { title: text('状态', 'Status'), dataIndex: 'status', width: 100, render: (value: string) => <Tag color={statusColor(value)}>{value}</Tag> },
    { title: text('提供者', 'Provider'), dataIndex: 'providerId', width: 160, ellipsis: true },
    { title: text('创建时间', 'Created'), dataIndex: 'createdAt', width: 180, render: (value: string) => new Date(value).toLocaleString() },
    {
      title: text('操作', 'Actions'), key: 'actions', width: 220,
      render: (_value, record) => <Space size={4}>
        {(record.status === 'Proposed' || record.status === 'Undone') && <Button size="small" onClick={() => void changeSuggestionStatus(record.suggestionId, 'apply')}>{text('标记已应用', 'Mark applied')}</Button>}
        {record.status === 'Applied' && <Button size="small" onClick={() => void changeSuggestionStatus(record.suggestionId, 'undo')}>{text('撤销', 'Undo')}</Button>}
        {record.status === 'Proposed' && <Button size="small" danger onClick={() => void changeSuggestionStatus(record.suggestionId, 'reject')}>{text('拒绝', 'Reject')}</Button>}
      </Space>
    }
  ];

  return <Modal open={open} width="min(1520px, calc(100vw - 32px))" mask={false}
    title={text('AI 视觉调试助手', 'AI vision debug assistant')} footer={null} onCancel={onClose} destroyOnHidden>
    {holder}
    <Alert type="info" showIcon style={{ marginBottom: 10 }}
      title={text('AI 只生成建议和候选文档：不发布配方、不写 PLC、不触设备运动。所有建议保存前后快照并可追溯、撤销。',
        'AI only produces advice and candidate documents: no recipe publication, PLC writes or device motion. Every suggestion keeps before/after snapshots and can be traced or undone.')} />
    {statusError && <Alert type="warning" showIcon style={{ marginBottom: 8 }} title={text('AI 状态不可用', 'AI status unavailable')} description={statusError} />}
    {status && <div className="ai-status-bar">
      <Tag color={status.enabled ? 'green' : 'default'}>{status.enabled ? text('AI 已启用', 'AI enabled') : text('AI 已停用', 'AI disabled')}</Tag>
      {status.providers.map((provider) => <Tag key={provider.descriptor.id} color={provider.health.online ? 'green' : 'default'}>
        {provider.descriptor.displayName} · {provider.health.online ? text('在线', 'online') : text('离线', 'offline')}
      </Tag>)}
      <Tag color={status.privacy.allowCloudProviders ? 'orange' : 'blue'}>
        {text('隐私：', 'Privacy: ')}{status.privacy.dataResidency}
      </Tag>
      <Tag color={status.imageLeavesHost ? 'red' : 'green'}>{text('图像不上传', 'Images stay local')}</Tag>
      <span className="ai-suggestion-count">{text('建议记录', 'Suggestions')} {status.suggestionCount}</span>
    </div>}

    <Tabs activeKey={activeTab} onChange={setActiveTab} items={[
      {
        key: 'diagnose', label: text('参数诊断', 'Parameter diagnosis'),
        children: <Row gutter={10}>
          <Col span={9}>
            <Card size="small" title={text('1 · 选择圆拟合节点', '1 · Circle fit node')}>
              <Select style={{ width: '100%' }} value={diagnoseNodeId} onChange={setDiagnoseNodeId}
                placeholder={text('选择节点', 'Select node')}
                options={circleNodes.map((node) => ({ value: node.id, label: `${node.name ?? node.id} · ${node.type}` }))} />
              {circleNodes.length === 0 && <Typography.Paragraph type="warning" style={{ marginTop: 8 }}>
                {text('当前工作流没有 measure.caliperCircle / measure.fitCircle 节点。', 'The current workflow has no measure.caliperCircle / measure.fitCircle node.')}
              </Typography.Paragraph>}
            </Card>
            <Card size="small" title={text('2 · 本次观测', '2 · Observation')} style={{ marginTop: 10 }}>
              <div className="ai-field-grid">
                <label>{text('有效卡尺', 'Valid calipers')}<InputNumber min={0} max={361} value={diagnoseForm.validCaliperCount} onChange={(value) => updateDiagnosis({ validCaliperCount: value ?? 0 })} /></label>
                <label>{text('卡尺总数', 'Caliper count')}<InputNumber min={3} max={361} value={diagnoseForm.caliperCount} onChange={(value) => updateDiagnosis({ caliperCount: value ?? 72 })} /></label>
                <label>{text('拟合残差 (px)', 'Fit error (px)')}<InputNumber min={0} step={0.1} value={diagnoseForm.fitError} onChange={(value) => updateDiagnosis({ fitError: value ?? 0 })} /></label>
                <label>{text('名义半径 (px)', 'Nominal radius (px)')}<InputNumber min={1} value={diagnoseForm.nominalRadius} onChange={(value) => updateDiagnosis({ nominalRadius: value ?? 100 })} /></label>
                <label>{text('平均边缘对比度', 'Mean edge contrast')}<InputNumber min={0} value={diagnoseForm.meanEdgeContrast} onChange={(value) => updateDiagnosis({ meanEdgeContrast: value ?? 0 })} /></label>
                <label>{text('最小对比度', 'Min contrast')}<InputNumber min={0} value={diagnoseForm.minContrast} onChange={(value) => updateDiagnosis({ minContrast: value ?? 8 })} /></label>
                <label>{text('径向带宽 (px)', 'Radial band (px)')}<InputNumber min={1} value={diagnoseForm.radialBand} onChange={(value) => updateDiagnosis({ radialBand: value ?? 8 })} /></label>
                <label>{text('Sigma', 'Sigma')}<InputNumber min={0.4} step={0.1} value={diagnoseForm.sigma} onChange={(value) => updateDiagnosis({ sigma: value ?? 1 })} /></label>
                <label>{text('过曝比例', 'Overexposed ratio')}<InputNumber min={0} max={1} step={0.01} value={diagnoseForm.overexposedRatio} onChange={(value) => updateDiagnosis({ overexposedRatio: value ?? 0 })} /></label>
                <label>{text('角度覆盖 (deg)', 'Coverage (deg)')}<InputNumber min={0} max={360} value={diagnoseForm.coverageDeg ?? undefined} onChange={(value) => updateDiagnosis({ coverageDeg: value })} /></label>
                <label>{text('运行失败原因', 'Failure reason')}<Select allowClear value={diagnoseForm.failureReason || undefined}
                  onChange={(value) => updateDiagnosis({ failureReason: value ?? '' })}
                  options={[
                    { value: 'insufficient-valid-calipers', label: 'insufficient-valid-calipers' },
                    { value: 'too-few-edge-points', label: 'too-few-edge-points' },
                    { value: 'fit-error-exceeds-tolerance', label: 'fit-error-exceeds-tolerance' },
                    { value: 'fitted-radius-outside-tolerance', label: 'fitted-radius-outside-tolerance' },
                    { value: 'degenerate-circle-fit', label: 'degenerate-circle-fit' }
                  ]} /></label>
              </div>
              <Space style={{ marginTop: 10 }}>
                <Button type="primary" loading={diagnosing} disabled={!diagnoseNode} onClick={() => void runDiagnosis()}>{text('开始诊断', 'Diagnose')}</Button>
                {diagnosis && <Button onClick={() => void applyDiagnosis()}>{text('应用建议到设计器', 'Apply advice to designer')}</Button>}
              </Space>
            </Card>
          </Col>
          <Col span={15}>
            <Card size="small" title={text('诊断结果', 'Diagnosis result')}>
              {!diagnosis && <Empty description={text('填写观测值后开始诊断', 'Enter observations and start diagnosis')} />}
              {diagnosis && <>
                <Space wrap><Tag color={severityColor(diagnosis.analysis.severity)}>{diagnosis.analysis.severity}</Tag>
                  <Typography.Text strong>{diagnosis.analysis.summary}</Typography.Text></Space>
                <Divider style={{ margin: '10px 0' }} />
                <Typography.Text strong>{text('发现的问题', 'Findings')}</Typography.Text>
                <ul className="ai-findings">
                  {diagnosis.analysis.findings.map((finding) => <li key={finding.reasonCode}>
                    <Tag color={severityColor(finding.severity)}>{finding.severity}</Tag>{finding.message}
                  </li>)}
                </ul>
                <Typography.Text strong>{text('参数建议（当前值 → 建议值）', 'Parameter advice (current → suggested)')}</Typography.Text>
                <Table size="small" rowKey="parameter" pagination={false} style={{ marginTop: 6 }}
                  dataSource={diagnosis.analysis.recommendations} columns={recommendationColumns} />
                <Divider style={{ margin: '10px 0' }} />
                <Typography.Text strong>{text('诊断叙述', 'Narrative')}
                  <Tag style={{ marginLeft: 8 }} color={diagnosis.narrative.aiUsed ? 'purple' : 'default'}>{diagnosis.narrative.source}</Tag>
                </Typography.Text>
                <pre className="ai-narrative">{diagnosis.narrative.text}</pre>
                <Typography.Text type="secondary">{text('建议编号', 'Suggestion')}：{diagnosis.suggestionId}</Typography.Text>
              </>}
            </Card>
          </Col>
        </Row>
      },
      {
        key: 'workflow', label: text('自然语言生成流程', 'Natural-language workflow'),
        children: <Row gutter={10}>
          <Col span={10}>
            <Card size="small" title={text('描述检测需求', 'Describe the inspection')}>
              <Input.TextArea rows={5} value={requirement} onChange={(event) => setRequirement(event.target.value)} />
              <Space style={{ marginTop: 8 }} wrap>
                <InputNumber min={1} max={8} placeholder={text('孔数（可选）', 'Hole count (optional)')} value={holeCount} onChange={setHoleCount} />
                <Input style={{ width: 180 }} placeholder={text('相机 ID（可选）', 'Camera ID (optional)')} value={cameraId} onChange={(event) => setCameraId(event.target.value)} />
                <Button type="primary" loading={drafting} onClick={() => void runDraft()}>{text('生成候选流程', 'Generate draft')}</Button>
              </Space>
              <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
                {text('生成结果必须通过现有编译器校验；示例公差与像素单位会作为假设列在结果中。',
                  'The result must pass the existing compiler; example tolerances and pixel units are listed as assumptions.')}
              </Typography.Paragraph>
              {draftError && <Alert type="error" showIcon title={draftError} />}
            </Card>
          </Col>
          <Col span={14}>
            <Card size="small" title={text('候选流程', 'Candidate workflow')}>
              {!draft && <Empty description={text('输入需求后生成候选流程', 'Generate a draft from the requirement')} />}
              {draft && <>
                <Descriptions size="small" column={2} bordered>
                  <Descriptions.Item label={text('名称', 'Name')}>{draft.name}</Descriptions.Item>
                  <Descriptions.Item label={text('节点数', 'Nodes')}>{draft.workflow.nodes.length}</Descriptions.Item>
                  <Descriptions.Item label={text('编译校验', 'Compile')}>
                    <Tag color={draft.validation.status === 'Passed' ? 'green' : 'red'}>{draft.validation.status}</Tag>
                  </Descriptions.Item>
                  <Descriptions.Item label={text('草案编号', 'Draft')}>{draft.draftId}</Descriptions.Item>
                </Descriptions>
                {draft.validation.errors.length > 0 && <Alert type="error" showIcon style={{ marginTop: 8 }}
                  title={text('编译失败', 'Compile failed')} description={<ul>{draft.validation.errors.map((item) => <li key={item}>{item}</li>)}</ul>} />}
                {draft.validation.warnings.length > 0 && <Alert type="warning" showIcon style={{ marginTop: 8 }}
                  title={text('编译警告', 'Compile warnings')} description={<ul>{draft.validation.warnings.map((item) => <li key={item}>{item}</li>)}</ul>} />}
                <Typography.Text strong>{text('生成步骤', 'Steps')}</Typography.Text>
                <ol className="ai-steps">{draft.steps.map((step) => <li key={step}>{step}</li>)}</ol>
                <Typography.Text strong>{text('假设（必须核实）', 'Assumptions (must verify)')}</Typography.Text>
                <ul className="ai-findings">{draft.assumptions.map((assumption) => <li key={assumption.code}>{assumption.message}</li>)}</ul>
                <Typography.Text strong>{text('应用前确认项', 'Required confirmations')}</Typography.Text>
                <ul className="ai-findings">{draft.requiredConfirmations.map((item) => <li key={item}>{item}</li>)}</ul>
                <Button type="primary" disabled={draft.validation.status !== 'Passed'} onClick={() => void applyDraft()}>
                  {text('载入设计器（不保存/不发布）', 'Load into designer (no save/publish)')}
                </Button>
              </>}
            </Card>
          </Col>
        </Row>
      },
      {
        key: 'optimize', label: text('参数优化', 'Parameter optimization'),
        children: <Row gutter={10}>
          <Col span={10}>
            <Card size="small" title={text('优化目标与搜索空间', 'Goal and search space')}>
              <Select style={{ width: '100%' }} value={optimizeNodeId} onChange={setOptimizeNodeId}
                placeholder={text('选择节点', 'Select node')}
                options={circleNodes.map((node) => ({ value: node.id, label: `${node.name ?? node.id} · ${node.type}` }))} />
              <Select style={{ width: '100%', marginTop: 8 }} value={objective} onChange={setObjective} options={[
                { value: 'MinimizeFalseNegatives', label: text('优先降低漏检', 'Minimize false negatives') },
                { value: 'MinimizeFalsePositives', label: text('优先降低误检', 'Minimize false positives') },
                { value: 'MaximizeStability', label: text('优先提高稳定性', 'Maximize stability') },
                { value: 'MinimizeCycleTime', label: text('优先缩短检测时间', 'Minimize cycle time') }
              ]} />
              <Table size="small" rowKey="parameter" pagination={false} style={{ marginTop: 8 }}
                dataSource={ranges} columns={[
                  { title: text('参数', 'Parameter'), dataIndex: 'parameter' },
                  { title: text('最小', 'Min'), dataIndex: 'min', width: 70 },
                  { title: text('最大', 'Max'), dataIndex: 'max', width: 70 },
                  { title: text('步进', 'Step'), dataIndex: 'step', width: 70 }
                ]} />
              <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
                {text('搜索由确定性分层网格算法生成，大模型只解释目标与结果。', 'Search is generated by a deterministic stratified grid; the model only explains goals and results.')}
              </Typography.Paragraph>
              <Button type="primary" loading={optimizing} disabled={!optimizeNode || ranges.length === 0} onClick={() => void createPlan()}>
                {text('生成搜索计划', 'Create search plan')}
              </Button>
            </Card>
          </Col>
          <Col span={14}>
            <Card size="small" title={text('候选与排名', 'Candidates and ranking')}>
              {!plan && <Empty description={text('先生成搜索计划', 'Create a search plan first')} />}
              {plan && <>
                <Space wrap><Tag color="blue">{plan.strategy}</Tag><Tag>{text('候选', 'Candidates')} {plan.candidates.length}</Tag>
                  <Typography.Text type="secondary">{plan.rationale}</Typography.Text></Space>
                <Typography.Paragraph strong style={{ marginTop: 8 }}>{text('评估结果（JSON，由数据集验证回填）', 'Trials (JSON from dataset validation)')}</Typography.Paragraph>
                <Input.TextArea rows={6} value={trialsText} onChange={(event) => setTrialsText(event.target.value)}
                  placeholder={'[{"candidateId":"c001","falseNegatives":1,"falsePositives":0,"measurementStdDevPx":0.03,"cycleTimeMs":42}]'} />
                {rankingError && <Alert type="error" showIcon style={{ marginTop: 8 }} title={rankingError} />}
                <Button style={{ marginTop: 8 }} loading={optimizing} onClick={() => void rankPlan()}>{text('计算排名', 'Rank candidates')}</Button>
                {ranking && <Table size="small" rowKey="candidateId" style={{ marginTop: 8 }} pagination={false}
                  dataSource={ranking.ranking}
                  columns={[
                    { title: '#', dataIndex: 'rank', width: 50 },
                    { title: text('候选', 'Candidate'), dataIndex: 'candidateId', width: 90 },
                    { title: text('评分（越低越好）', 'Score (lower is better)'), dataIndex: 'score', width: 140 },
                    { title: text('指标', 'Metrics'), dataIndex: 'metrics', render: (metrics: string[]) => metrics.join(' · ') }
                  ]} />}
                {ranking && <Typography.Paragraph type="secondary" style={{ marginTop: 6 }}>{ranking.note}</Typography.Paragraph>}
              </>}
            </Card>
          </Col>
        </Row>
      },
      {
        key: 'history', label: text('建议记录', 'Suggestions'),
        children: <Card size="small" title={text('AI 建议存证（可追溯 / 可撤销）', 'AI suggestion ledger (traceable / undoable)')}>
          {suggestionsError && <Alert type="warning" showIcon title={suggestionsError} style={{ marginBottom: 8 }} />}
          <Table size="small" rowKey="suggestionId" dataSource={suggestions} columns={suggestionColumns} pagination={{ pageSize: 10 }} />
          <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
            {text('“标记已应用”只记录建议处置状态，不会修改配方或设备；真正的参数/流程变更必须在设计器中确认。',
              '“Mark applied” only records the disposition; it never changes recipes or devices. Real changes must be confirmed in the designer.')}
          </Typography.Paragraph>
        </Card>
      }
    ]} />
  </Modal>;
}