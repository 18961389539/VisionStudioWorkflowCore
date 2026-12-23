import { useCallback, useEffect, useEffectEvent, useMemo, useRef, useState } from 'react';
import {
  Alert, Button, Card, Col, Divider, Empty, Input, InputNumber, Modal, Row, Select, Space,
  Spin, Table, Tabs, Tag, Typography, message
} from 'antd';
import type { ColumnsType } from 'antd/es/table';
import { apiJson } from '../services/apiClient';
import { ai, validation } from '../services/endpoints';
import { useI18n } from '../i18n/provider';
import type {
  AiStatus, AiSuggestionSummary, CircleDiagnosticResponse,
  NodeDiagnosisAdvisorDescriptor, OptimizationAdoptionResult, OptimizationPlan, OptimizationRankResponse,
  OptimizationRanking, OptimizationSession, OptimizationTrial, ParameterRange,
  StartOptimizationSessionRequest, WorkflowDraftResult
} from '../domain/aiAssistant';
import {
  isCircleDiagnosticResponse, isOptimizationSession, isWorkflowDraftResult
} from '../domain/aiAssistant';
import type { NodeCatalogItem, WorkflowPayload } from '../domain/types';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';
import AiManualOptimizationSection from './AiManualOptimizationSection';
import AiNodeDiagnosisGenericPanel from './AiNodeDiagnosisGenericPanel';
import AiOptimizationReportCard from './AiOptimizationReportCard';
import AiSuggestionUndoModal from './AiSuggestionUndoModal';
import AiSolutionProposalTab from './AiSolutionProposalTab';
import AiWorkflowDraftTab from './AiWorkflowDraftTab';
import { useAiSuggestionUndo } from './useAiSuggestionUndo';
import {
  autoSessionColor, circleTypes, numberValue, parseSuggestedValue, severityColor, statusColor, type DiagnosisForm
} from './aiAssistantSupport';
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

export default function AiAssistantPanel({
  open, onClose, currentWorkflow, initialNodeId, prepareWorkflowChange, onApplied
}: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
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
  const [diagnosisAdvisors, setDiagnosisAdvisors] = useState<NodeDiagnosisAdvisorDescriptor[]>([]);

  // ── 自然语言流程 ───────────────────────────────────────────────────────────
  const [requirement, setRequirement] = useState(() =>
    text('我需要检测一个金属零件上的四个圆孔，测量孔径和孔间距，判断是否超差，并将结果发送给PLC。',
      'I need to inspect four circular holes on a metal part, measure hole diameters and spacing, check tolerances, and send the result to the PLC.'));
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

  // 自动调参闭环：自然语言 + 已标注数据集，后端隔离回放并生成前后对比报告。
  const [datasets, setDatasets] = useState<Array<{ id: string; name: string; itemCount?: number }>>([]);
  const [datasetsError, setDatasetsError] = useState<string>();
  const [datasetId, setDatasetId] = useState<string>();
  const [autoRequirement, setAutoRequirement] = useState(() =>
    text('帮我优化圆拟合节点，优先降低漏检率，单次执行时间不能超过15ms，重复测量标准差小于0.05像素。',
      'Optimize the circle fit node: minimize false negatives, cycle time <= 15ms, repeatability std < 0.05px.'));
  const [autoMaxCandidates, setAutoMaxCandidates] = useState(16);
  const [autoSession, setAutoSession] = useState<OptimizationSession>();
  const [autoError, setAutoError] = useState<string>();
  const [autoRunning, setAutoRunning] = useState(false);
  const [autoSessions, setAutoSessions] = useState<OptimizationSession[]>([]);
  const [adoptJobId, setAdoptJobId] = useState('');

  // ── 建议记录 ───────────────────────────────────────────────────────────────
  const [suggestions, setSuggestions] = useState<AiSuggestionSummary[]>([]);
  const [suggestionsError, setSuggestionsError] = useState<string>();
  const sourceChange = useRef<ReturnType<PrepareWorkflowChange> | undefined>(undefined);

  const circleNodes = useMemo(() => currentWorkflow.nodes.filter((node) => circleTypes.includes(node.type)), [currentWorkflow.nodes]);
  const optimizationNodes = useMemo(() => currentWorkflow.nodes.filter((node) =>
    Object.values((node.parameters ?? {}) as Record<string, unknown>).some((value) =>
      (typeof value === 'number' && Number.isFinite(value))
      || (typeof value === 'string' && value.trim() !== '' && Number.isFinite(Number(value))))), [currentWorkflow.nodes]);
  const diagnosableNodes = useMemo(() => currentWorkflow.nodes.filter((node) =>
    diagnosisAdvisors.length === 0
      ? circleTypes.includes(node.type)
      : diagnosisAdvisors.some((advisor) => advisor.nodeTypes.some((nodeType) => nodeType.toLowerCase() === node.type.toLowerCase()))),
    [currentWorkflow.nodes, diagnosisAdvisors]);
  const diagnoseNode = circleNodes.find((node) => node.id === diagnoseNodeId);
  const diagnosisNode = currentWorkflow.nodes.find((node) => node.id === diagnoseNodeId);
  const diagnosisDescriptor = diagnosisAdvisors.find((advisor) =>
    advisor.nodeTypes.some((nodeType) => nodeType.toLowerCase() === (diagnosisNode?.type ?? '').toLowerCase()));
  const isCircleDiagnosisNode = Boolean(diagnosisNode && circleTypes.includes(diagnosisNode.type)
    && (diagnosisAdvisors.length === 0 || diagnosisDescriptor));
  const optimizeNode = optimizationNodes.find((node) => node.id === optimizeNodeId);

  const refreshSuggestions = useCallback(async () => {
    try {
      setSuggestions(await apiJson<AiSuggestionSummary[]>(ai.suggestions(), { errorLabel: text('读取 AI 建议失败', 'Failed to read AI suggestions') }));
      setSuggestionsError(undefined);
    } catch (error) {
      setSuggestionsError(error instanceof Error ? error.message : text('读取 AI 建议失败', 'Failed to read AI suggestions'));
    }
  }, [text]);

  const {
    undoTarget, undoPlan, undoPreviewing, undoBusy, undoError, undoConfirmManual,
    setUndoConfirmManual, closeUndo, startUndo, confirmUndo, changeSuggestionStatus,
    undoStatusLabel, undoStatusColor
  } = useAiSuggestionUndo({
    currentWorkflow, prepareWorkflowChange, sourceChange, refreshSuggestions, text,
    notifySuccess: (msg) => messageApi.success(msg),
    notifyError: (msg) => messageApi.error(msg)
  });

  const initialize = useEffectEvent(async () => {
    setStatusError(undefined);
    try {
      setStatus(await apiJson<AiStatus>(ai.status, { errorLabel: text('读取 AI 状态失败', 'Failed to read AI status') }));
    } catch (error) {
      setStatusError(error instanceof Error ? error.message : text('读取 AI 状态失败', 'Failed to read AI status'));
    }
    await refreshSuggestions();
    try {
      const loadedAdvisors = await apiJson<NodeDiagnosisAdvisorDescriptor[]>(ai.diagnosisAdvisors, {
        errorLabel: text('读取诊断顾问失败', 'Failed to read diagnosis advisors')
      });
      setDiagnosisAdvisors(Array.isArray(loadedAdvisors) ? loadedAdvisors : []);
    } catch {
      // 顾问列表读取失败时退回圆拟合诊断（兼容离线/旧后端）。
      setDiagnosisAdvisors([]);
    }
    try {
      const loadedDatasets = await apiJson<Array<{ id: string; name: string; itemCount?: number }>>(validation.datasets, {
        errorLabel: text('读取已标注数据集失败', 'Failed to read labelled datasets')
      });
      setDatasets(loadedDatasets);
      setDatasetsError(undefined);
      setDatasetId((current) => current && loadedDatasets.some((item) => item.id === current) ? current : loadedDatasets[0]?.id);
    } catch (error) {
      setDatasetsError(error instanceof Error ? error.message : text('读取已标注数据集失败', 'Failed to read labelled datasets'));
    }
    try {
      const loadedSessions = await apiJson<OptimizationSession[]>(ai.optimizationSessions, {
        errorLabel: text('读取调参历史失败', 'Failed to read optimization history')
      });
      setAutoSessions(Array.isArray(loadedSessions) ? loadedSessions.slice(0, 20) : []);
      const latest = Array.isArray(loadedSessions) ? loadedSessions[0] : undefined;
      if (latest) setAutoSession((current) => current ?? latest);
    } catch {
      // 历史读取失败不影响新调参；页面不展示历史列表即可。
      setAutoSessions([]);
    }
  });

  useEffect(() => {
    if (!open) return;
    void initialize();
    const preferredNode = diagnosableNodes.some((node) => node.id === initialNodeId) ? initialNodeId : undefined;
    const preferredOptimize = optimizationNodes.some((node) => node.id === initialNodeId) ? initialNodeId : undefined;
    const preferred = preferredOptimize
      ?? optimizationNodes.find((node) => circleTypes.includes(node.type))?.id
      ?? optimizationNodes[0]?.id;
    setDiagnoseNodeId((current) => diagnosableNodes.some((node) => node.id === current)
      ? current
      : preferredNode ?? diagnosableNodes.find((node) => circleTypes.includes(node.type))?.id ?? diagnosableNodes[0]?.id ?? circleNodes[0]?.id);
    setOptimizeNodeId((current) => optimizationNodes.some((node) => node.id === current) ? current : preferred);
    return () => { sourceChange.current?.cancel(); sourceChange.current = undefined; };
  }, [open, circleNodes, optimizationNodes, diagnosableNodes, initialNodeId]);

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
        errorLabel: text('AI 诊断失败', 'AI diagnosis failed')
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
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          note: 'engineer applied to designer',
          workflowId: updated.id,
          nodeId: diagnoseNode.id,
          beforeWorkflow: currentWorkflow,
          afterWorkflow: updated
        })
      });
      messageApi.success(text('参数建议已应用到设计器，并记录可撤销的参数变更事务。',
        'Advice applied to the designer and a restorable change transaction recorded.'));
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
        errorLabel: text('AI 生成流程失败', 'AI workflow draft failed')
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
        errorLabel: text('生成优化计划失败', 'Optimization plan failed')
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
        errorLabel: text('参数排名失败', 'Ranking failed')
      });
      setRanking(response.ranking);
      await refreshSuggestions();
    } catch (error) {
      setRankingError(error instanceof Error ? error.message : text('参数排名失败', 'Ranking failed'));
    } finally {
      setOptimizing(false);
    }
  };

  const startAutoOptimization = async () => {
    if (!optimizeNode || !datasetId || !autoRequirement.trim()) return;
    setAutoRunning(true);
    setAutoError(undefined);
    setAutoSession(undefined);
    try {
      const payload: StartOptimizationSessionRequest = {
        nodeId: optimizeNode.id,
        datasetId,
        requirementText: autoRequirement.trim(),
        workflow: currentWorkflow,
        maxCandidates: autoMaxCandidates,
      };
      let session = await apiJson<OptimizationSession>(ai.optimizationSessions, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload),
        errorLabel: text('启动自动调参失败', 'Failed to start auto-tuning')
      });
      if (!isOptimizationSession(session)) throw new Error(text('调参会话响应格式无效', 'Invalid optimization session response'));
      setAutoSession(session);
      for (let attempt = 0; attempt < 600 && (session.status === 'Pending' || session.status === 'Running'); attempt += 1) {
        await new Promise((resolve) => window.setTimeout(resolve, 700));
        session = await apiJson<OptimizationSession>(ai.optimizationSession(session.sessionId), {
          errorLabel: text('读取自动调参进度失败', 'Failed to read auto-tuning progress')
        });
        if (!isOptimizationSession(session)) throw new Error(text('调参会话响应格式无效', 'Invalid optimization session response'));
        setAutoSession(session);
      }
      setAutoSessions((previous) => [session, ...previous.filter((item) => item.sessionId !== session.sessionId)].slice(0, 20));
      await refreshSuggestions();
      if (session.status === 'Failed') setAutoError(session.error ?? text('自动调参失败', 'Auto-tuning failed'));
    } catch (error) {
      setAutoError(error instanceof Error ? error.message : text('启动自动调参失败', 'Failed to start auto-tuning'));
    } finally {
      setAutoRunning(false);
    }
  };

  const loadOptimizationSession = async (id: string) => {
    setAutoError(undefined);
    try {
      const session = await apiJson<OptimizationSession>(ai.optimizationSession(id), {
        errorLabel: text('读取调参会话失败', 'Failed to read optimization session')
      });
      if (!isOptimizationSession(session)) throw new Error(text('调参会话响应格式无效', 'Invalid optimization session response'));
      setAutoSession(session);
      setOptimizeNodeId(session.request.nodeId);
      if (session.request.datasetId) setDatasetId(session.request.datasetId);
      if (session.request.requirementText) setAutoRequirement(session.request.requirementText);
    } catch (error) {
      setAutoError(error instanceof Error ? error.message : text('读取调参会话失败', 'Failed to read optimization session'));
    }
  };

  const adoptAutoSession = async () => {
    const session = autoSession;
    if (!session?.report?.recommended) return;
    setAutoRunning(true);
    setAutoError(undefined);
    try {
      const response = await apiJson<OptimizationAdoptionResult>(ai.optimizationSessionAdopt(session.sessionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ note: 'engineer adopted from AI panel', jobId: adoptJobId.trim() || null }),
        errorLabel: text('采用调参方案失败', 'Failed to adopt tuned parameters')
      });
      if (response.session) setAutoSession(response.session);
      if (response.patchedWorkflow) {
        sourceChange.current?.cancel();
        const change = prepareWorkflowChange(text('采用 AI 自动调参方案', 'Adopt AI auto-tuned parameters'), 'edit');
        sourceChange.current = change;
        const applied = await change.apply(response.patchedWorkflow as WorkflowPayload);
        if (!applied) return;
        messageApi.success(response.createdJobVersion
          ? text(`已采用并生成配方新版本 V${response.createdJobVersion}（尚未发布），推荐参数已载入设计器。`,
            `Adopted and created recipe version V${response.createdJobVersion} (not published); recommended parameters loaded into the designer.`)
          : text('推荐参数已载入设计器并记录采用；尚未保存或发布。',
            'Recommended parameters loaded into the designer and adoption recorded; not saved or published.'));
        onApplied();
      } else {
        messageApi.success(text('已记录采用方案。', 'Adoption recorded.'));
      }
      await refreshSuggestions();
    } catch (error) {
      setAutoError(error instanceof Error ? error.message : text('采用调参方案失败', 'Failed to adopt tuned parameters'));
    } finally {
      setAutoRunning(false);
    }
  };

  const rejectAutoSession = async () => {
    const session = autoSession;
    if (!session) return;
    setAutoRunning(true);
    setAutoError(undefined);
    try {
      const updated = await apiJson<OptimizationSession>(ai.optimizationSessionReject(session.sessionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ note: 'engineer rejected from AI panel' }),
        errorLabel: text('拒绝调参方案失败', 'Failed to reject tuned parameters')
      });
      if (isOptimizationSession(updated)) setAutoSession(updated);
      messageApi.info(text('已记录拒绝方案。', 'Rejection recorded.'));
    } catch (error) {
      setAutoError(error instanceof Error ? error.message : text('拒绝调参方案失败', 'Failed to reject tuned parameters'));
    } finally {
      setAutoRunning(false);
    }
  };

  const autoSessionLabel = (status: string) => {
    const labels: Record<string, string> = {
      Pending: text('排队中', 'Pending'),
      Running: text('隔离验证中', 'Running'),
      AwaitingApproval: text('待工程师确认', 'Awaiting approval'),
      Adopted: text('已采用', 'Adopted'),
      Rejected: text('已拒绝', 'Rejected'),
      NoUsableCandidate: text('无可用方案', 'No usable candidate'),
      Failed: text('失败', 'Failed'),
    };
    return labels[status] ?? status;
  };
  const autoReport = autoSession?.report ?? null;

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
    {
      title: text('撤销状态', 'Undo status'), key: 'undoStatus', width: 130,
      render: (_value, record) => <Tag color={undoStatusColor(record)}>{undoStatusLabel(record)}</Tag>
    },
    { title: text('提供者', 'Provider'), dataIndex: 'providerId', width: 160, ellipsis: true },
    { title: text('创建时间', 'Created'), dataIndex: 'createdAt', width: 180, render: (value: string) => new Date(value).toLocaleString() },
    {
      title: text('操作', 'Actions'), key: 'actions', width: 300,
      render: (_value, record) => <Space size={4}>
        {(record.status === 'Proposed' || record.status === 'Undone') && <Button size="small" onClick={() => void changeSuggestionStatus(record.suggestionId, 'apply')}>{text('标记已应用', 'Mark applied')}</Button>}
        {record.status === 'Applied' && (record.hasChangeTransaction
          ? <Button size="small" type="primary"
              loading={undoPreviewing && undoTarget?.suggestionId === record.suggestionId}
              onClick={() => void startUndo(record)}>{text('撤销并恢复参数', 'Undo & restore')}</Button>
          : <Button size="small" onClick={() => void changeSuggestionStatus(record.suggestionId, 'undo')}>{text('标记已撤销', 'Mark undone')}</Button>)}
        {record.status === 'Proposed' && <Button size="small" danger onClick={() => void changeSuggestionStatus(record.suggestionId, 'reject')}>{text('拒绝', 'Reject')}</Button>}
      </Space>
    }
  ];

  return <><Modal open={open} width="min(1520px, calc(100vw - 32px))" mask={false}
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
        children: <>
          <Card size="small" title={text('1 · 选择诊断节点', '1 · Select diagnosis node')} style={{ marginBottom: 10 }}>
            <Select style={{ width: '100%' }} value={diagnoseNodeId} onChange={setDiagnoseNodeId}
              placeholder={text('选择节点', 'Select node')}
              options={diagnosableNodes.map((node) => ({ value: node.id, label: `${node.name ?? node.id} · ${node.type}` }))} />
            {diagnosisDescriptor && <Space wrap style={{ marginTop: 8 }}>
              <Tag color="blue">{diagnosisDescriptor.title}</Tag>
              {diagnosisDescriptor.capabilities.map((capability) => <Tag key={capability} color="cyan">{capability}</Tag>)}
              <Typography.Text type="secondary">{text('适用节点', 'Node types')}：{diagnosisDescriptor.nodeTypes.join(', ')}</Typography.Text>
            </Space>}
            {diagnosableNodes.length === 0 && <Typography.Paragraph type="warning" style={{ marginTop: 8 }}>
              {text('当前工作流没有可诊断节点（支持卡尺、直线/圆拟合、模板匹配、Blob、二值化、划痕、缺陷对比、OCR、ONNX 检测、相机采集与标定）。',
                'No diagnosable node in the current workflow (caliper, line/circle fit, template match, blob, threshold, scratch, defect compare, OCR, ONNX detection, camera acquisition, calibration).')}
            </Typography.Paragraph>}
          </Card>
          {diagnosisNode && diagnosisDescriptor && !isCircleDiagnosisNode
            ? <AiNodeDiagnosisGenericPanel workflow={currentWorkflow} node={diagnosisNode} descriptor={diagnosisDescriptor}
                prepareWorkflowChange={prepareWorkflowChange} onApplied={onApplied} />
            : <Row gutter={10}>
              <Col span={9}>
                <Card size="small" title={text('2 · 本次观测', '2 · Observation')}>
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
            </Row>}
        </>
      },
      {
        key: 'solution', label: text('AI 自动生成方案', 'AI Solution Pipeline'),
        children: <AiSolutionProposalTab
          text={text}
          datasets={datasets}
          prepareWorkflowChange={prepareWorkflowChange}
          onApplied={onApplied} />
      },
      {
        key: 'workflow', label: text('自然语言生成流程', 'Natural-language workflow'),
        children: <AiWorkflowDraftTab
          text={text} requirement={requirement} setRequirement={setRequirement}
          holeCount={holeCount} setHoleCount={setHoleCount}
          cameraId={cameraId} setCameraId={setCameraId}
          drafting={drafting} draft={draft} draftError={draftError}
          runDraft={() => void runDraft()} applyDraft={() => void applyDraft()} />
      },
      {
        key: 'optimize', label: text('参数优化', 'Parameter optimization'),
        children: <>
          <Row gutter={10}>
            <Col span={10}>
              <Card size="small" title={text('自动调参（自然语言 + 已标注数据集）', 'Auto-tuning (natural language + labelled dataset)')}>
                <Select style={{ width: '100%' }} value={optimizeNodeId} onChange={setOptimizeNodeId}
                  placeholder={text('选择视觉节点', 'Select vision node')}
                  options={optimizationNodes.map((node) => ({ value: node.id, label: `${node.name ?? node.id} · ${node.type}` }))} />
                <Select style={{ width: '100%', marginTop: 8 }} value={datasetId} onChange={setDatasetId}
                  placeholder={text('选择已标注数据集', 'Select labelled dataset')}
                  notFoundContent={text('暂无已标注数据集', 'No labelled dataset')}
                  options={datasets.map((dataset) => ({
                    value: dataset.id,
                    label: `${dataset.name} (${dataset.itemCount ?? 0} ${text('样本', 'samples')})`,
                  }))} />
                {datasetsError && <Alert type="warning" showIcon style={{ marginTop: 8 }} title={datasetsError} />}
                <Input.TextArea rows={4} style={{ marginTop: 8 }} value={autoRequirement}
                  onChange={(event) => setAutoRequirement(event.target.value)}
                  placeholder={text('例如：帮我优化圆拟合节点，优先降低漏检率，单次执行时间不能超过15ms，重复测量标准差小于0.05像素。',
                    'Example: optimize the circle fit node, minimize false negatives, cycle time <= 15ms, repeatability std < 0.05px')} />
                <Space style={{ marginTop: 8 }} wrap>
                  <span>{text('最多候选', 'Max candidates')}</span>
                  <InputNumber min={2} max={64} value={autoMaxCandidates}
                    onChange={(value) => setAutoMaxCandidates(value ?? 16)} />
                  <Button type="primary" loading={autoRunning}
                    disabled={!optimizeNode || !datasetId || !autoRequirement.trim()}
                    onClick={() => void startAutoOptimization()}>
                    {text('开始自动调参', 'Start auto-tuning')}
                  </Button>
                </Space>
                {autoSessions.length > 0 && <Select style={{ width: '100%', marginTop: 8 }}
                  value={autoSession?.sessionId} onChange={(id) => void loadOptimizationSession(id)}
                  placeholder={text('历史调参会话', 'Recent optimization sessions')}
                  options={autoSessions.map((item) => ({
                    value: item.sessionId,
                    label: `${item.sessionId.slice(0, 18)} · ${autoSessionLabel(item.status)}`,
                  }))} />}
                {autoError && <Alert type="error" showIcon style={{ marginTop: 8 }} title={autoError} />}
                {autoSession && <Space wrap style={{ marginTop: 8 }}>
                  <span>{text('会话状态', 'Session')}</span>
                  <Tag color={autoSessionColor(autoSession.status)}>{autoSessionLabel(autoSession.status)}</Tag>
                  <span className="ai-mono">{autoSession.sessionId}</span>
                </Space>}
                {(autoRunning || autoSession?.status === 'Pending' || autoSession?.status === 'Running') && <div className="ai-loading" style={{ marginTop: 8 }} role="status">
                  <Spin size="small" />
                  <span>{text('正在隔离执行候选参数验证与独立复核…', 'Running isolated candidate trials and holdout validation…')}</span>
                </div>}
                {autoSession?.status === 'Failed' && <Alert type="error" showIcon style={{ marginTop: 8 }}
                  title={text('调参会话失败', 'Optimization session failed')} description={autoSession.error} />}
                <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
                  {text('流程：解析自然语言目标/约束 → 生成候选 → 隔离离线回放批量验证 → 证据/约束评估 → Pareto 前沿 → 独立验证集复核。不会发布配方或触发设备动作。',
                    'Flow: parse goal/constraints → generate candidates → isolated offline replay validation → evidence/constraint evaluation → Pareto front → holdout validation. No recipe publication or device action.')}
                </Typography.Paragraph>
              </Card>
            </Col>
            <Col span={14}>
              <AiOptimizationReportCard report={autoReport} session={autoSession}
                adoptJobId={adoptJobId} onAdoptJobIdChange={setAdoptJobId} busy={autoRunning}
                onAdopt={() => void adoptAutoSession()} onReject={() => void rejectAutoSession()} />
            </Col>
          </Row>
          <AiManualOptimizationSection
            optimizeNodeId={optimizeNodeId} setOptimizeNodeId={setOptimizeNodeId}
            optimizationNodes={optimizationNodes} optimizeNodePresent={Boolean(optimizeNode)}
            objective={objective} setObjective={setObjective} ranges={ranges} plan={plan}
            trialsText={trialsText} setTrialsText={setTrialsText} ranking={ranking} rankingError={rankingError}
            optimizing={optimizing} createPlan={() => void createPlan()} rankPlan={() => void rankPlan()} />
        </>
      },
      {
        key: 'history', label: text('建议记录', 'Suggestions'),
        children: <Card size="small" title={text('AI 建议存证（可追溯 / 可撤销）', 'AI suggestion ledger (traceable / undoable)')}>
          {suggestionsError && <Alert type="warning" showIcon title={suggestionsError} style={{ marginBottom: 8 }} />}
          <Table size="small" rowKey="suggestionId" dataSource={suggestions} columns={suggestionColumns} pagination={{ pageSize: 10 }} />
          <Typography.Paragraph type="secondary" style={{ marginTop: 8 }}>
            {text('“标记已应用 / 标记已撤销”只记录建议处置状态，不会修改参数；通过诊断“应用建议到设计器”会记录参数变更事务，“撤销并恢复参数”将检查节点与人工修改、展示差异、恢复原始参数并重新编译。没有事务的旧记录只能“标记已撤销”。',
              '“Mark applied / Mark undone” only record disposition status and never change parameters. Applying diagnosis advice to the designer records a parameter change transaction; “Undo & restore” checks the node and manual edits, shows the diff, restores original parameters and recompiles. Legacy records without a transaction can only be marked undone.')}
          </Typography.Paragraph>
        </Card>
      }
    ]} />
  </Modal>
  <AiSuggestionUndoModal
    text={text} undoTarget={undoTarget} undoPlan={undoPlan}
    undoPreviewing={undoPreviewing} undoBusy={undoBusy} undoError={undoError}
    undoConfirmManual={undoConfirmManual} setUndoConfirmManual={setUndoConfirmManual}
    onClose={closeUndo} onConfirm={() => void confirmUndo()} />
  </>;
}
