import { useCallback, useEffect, useEffectEvent, useMemo, useRef, useState } from 'react';
import { apiJson } from '../services/apiClient';
import { ai, validation } from '../services/endpoints';
import type {
  AiModificationPlan, AiStatus, AiSuggestionSummary, CircleDiagnosticResponse,
  NodeDiagnosisAdvisorDescriptor, OptimizationAdoptionResult, OptimizationPlan, OptimizationRankResponse,
  OptimizationRanking, OptimizationSession, OptimizationTrial, ParameterRange,
  StartOptimizationSessionRequest, WorkflowDraftResult
} from '../domain/aiAssistant';
import {
  isCircleDiagnosticResponse, isOptimizationSession, isWorkflowDraftResult
} from '../domain/aiAssistant';
import type { NodeRunReport, RunResult, WorkflowPayload } from '../domain/types';
import type { PrepareWorkflowChange } from '../hooks/useWorkflowChanges';
import { useAiSuggestionUndo } from './useAiSuggestionUndo';
import {
  circleTypes, extractCircleTelemetry, numberValue, parseSuggestedValue, pollUntilDone, type DiagnosisForm
} from './aiAssistantSupport';

type Notify = {
  success: (msg: string) => void;
  error: (msg: string) => void;
  warning: (msg: string) => void;
  info: (msg: string) => void;
};

export function useAiAssistantSession({
  open,
  currentWorkflow,
  initialNodeId,
  lastRun,
  prepareWorkflowChange,
  onApplied,
  text,
  notify
}: {
  open: boolean;
  currentWorkflow: WorkflowPayload;
  initialNodeId?: string;
  lastRun?: RunResult;
  prepareWorkflowChange: PrepareWorkflowChange;
  onApplied: () => void;
  text: (zh: string, en: string) => string;
  notify: Notify;
}) {
  const [activeTab, setActiveTab] = useState('diagnose');
  const [planRefreshKey, setPlanRefreshKey] = useState(0);
  const [status, setStatus] = useState<AiStatus>();
  const [statusError, setStatusError] = useState<string>();

  const [diagnoseNodeId, setDiagnoseNodeId] = useState<string>();
  const [diagnoseForm, setDiagnoseForm] = useState<DiagnosisForm>({
    caliperCount: 72, validCaliperCount: null, fitError: null, nominalRadius: 100, fittedRadius: null,
    minContrast: 8, meanEdgeContrast: null, radialBand: 8, sigma: 1, overexposedRatio: null,
    coverageDeg: null, maxAngularGapDeg: null, found: null, failureReason: ''
  });
  const [diagnosing, setDiagnosing] = useState(false);
  const [diagnosis, setDiagnosis] = useState<CircleDiagnosticResponse>();
  const [diagnosisAdvisors, setDiagnosisAdvisors] = useState<NodeDiagnosisAdvisorDescriptor[]>([]);

  const [requirement, setRequirement] = useState(() =>
    text('我需要检测一个金属零件上的四个圆孔，测量孔径和孔间距，判断是否超差，并将结果发送给PLC。',
      'I need to inspect four circular holes on a metal part, measure hole diameters and spacing, check tolerances, and send the result to the PLC.'));
  const [holeCount, setHoleCount] = useState<number | null>(null);
  const [cameraId, setCameraId] = useState('');
  const [drafting, setDrafting] = useState(false);
  const [draft, setDraft] = useState<WorkflowDraftResult>();
  const [draftError, setDraftError] = useState<string>();

  const [optimizeNodeId, setOptimizeNodeId] = useState<string>();
  const [objective, setObjective] = useState('MinimizeFalseNegatives');
  const [ranges, setRanges] = useState<ParameterRange[]>([]);
  const [plan, setPlan] = useState<OptimizationPlan>();
  const [trialsText, setTrialsText] = useState('[]');
  const [ranking, setRanking] = useState<OptimizationRanking>();
  const [rankingError, setRankingError] = useState<string>();
  const [optimizing, setOptimizing] = useState(false);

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

  const [suggestions, setSuggestions] = useState<AiSuggestionSummary[]>([]);
  const [suggestionsError, setSuggestionsError] = useState<string>();
  const sourceChange = useRef<ReturnType<PrepareWorkflowChange> | undefined>(undefined);
  const autoPollAbortRef = useRef<AbortController | null>(null);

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
  const lastNodeReport: NodeRunReport | undefined = useMemo(
    () => (diagnoseNodeId ? lastRun?.nodeReports.find((r) => r.nodeId === diagnoseNodeId) : undefined),
    [lastRun, diagnoseNodeId]
  );

  const refreshSuggestions = useCallback(async () => {
    try {
      setSuggestions(await apiJson<AiSuggestionSummary[]>(ai.suggestions(), { errorLabel: text('读取 AI 建议失败', 'Failed to read AI suggestions') }));
      setSuggestionsError(undefined);
    } catch (error) {
      setSuggestionsError(error instanceof Error ? error.message : text('读取 AI 建议失败', 'Failed to read AI suggestions'));
    }
  }, [text]);

  const undo = useAiSuggestionUndo({
    currentWorkflow, prepareWorkflowChange, sourceChange, refreshSuggestions, text,
    notifySuccess: notify.success,
    notifyError: notify.error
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
    return () => {
      sourceChange.current?.cancel();
      sourceChange.current = undefined;
      autoPollAbortRef.current?.abort();
      autoPollAbortRef.current = null;
    };
  }, [open, circleNodes, optimizationNodes, diagnosableNodes, initialNodeId]);

  const initializeNodeForm = useEffectEvent((node?: (typeof circleNodes)[number], report?: NodeRunReport) => {
    if (!node) return;
    const parameters = (node.parameters ?? {}) as Record<string, unknown>;
    const telemetry = extractCircleTelemetry(report, parameters);
    setDiagnoseForm({
      caliperCount: telemetry?.caliperCount ?? numberValue(parameters.caliperCount, 72),
      validCaliperCount: telemetry?.validCaliperCount ?? null,
      fitError: telemetry?.fitError ?? null,
      nominalRadius: telemetry?.nominalRadius ?? numberValue(parameters.radius, 100),
      fittedRadius: telemetry?.fittedRadius ?? null,
      minContrast: telemetry?.minContrast ?? numberValue(parameters.minContrast, 8),
      meanEdgeContrast: telemetry?.meanEdgeContrast ?? null,
      radialBand: telemetry?.radialBand ?? numberValue(parameters.radialBand, 8),
      sigma: telemetry?.sigma ?? numberValue(parameters.sigma, 1),
      overexposedRatio: telemetry?.overexposedRatio ?? null,
      coverageDeg: telemetry?.coverageDeg ?? null,
      maxAngularGapDeg: telemetry?.maxAngularGapDeg ?? null,
      found: telemetry?.found ?? null,
      failureReason: telemetry?.failureReason ?? ''
    });
    setDiagnosis(undefined);
  });

  useEffect(() => {
    if (!open) return;
    initializeNodeForm(diagnoseNode, lastNodeReport);
  }, [open, diagnoseNodeId, diagnoseNode, lastNodeReport]);

  const fillFromLastRun = useCallback(() => {
    if (!diagnoseNode || !lastNodeReport) return;
    const parameters = (diagnoseNode.parameters ?? {}) as Record<string, unknown>;
    const telemetry = extractCircleTelemetry(lastNodeReport, parameters);
    if (!telemetry) return;
    setDiagnoseForm({
      caliperCount: telemetry.caliperCount ?? numberValue(parameters.caliperCount, 72),
      validCaliperCount: telemetry.validCaliperCount ?? null,
      fitError: telemetry.fitError ?? null,
      nominalRadius: telemetry.nominalRadius ?? numberValue(parameters.radius, 100),
      fittedRadius: telemetry.fittedRadius ?? null,
      minContrast: telemetry.minContrast ?? numberValue(parameters.minContrast, 8),
      meanEdgeContrast: telemetry.meanEdgeContrast ?? null,
      radialBand: telemetry.radialBand ?? numberValue(parameters.radialBand, 8),
      sigma: telemetry.sigma ?? numberValue(parameters.sigma, 1),
      overexposedRatio: telemetry.overexposedRatio ?? null,
      coverageDeg: telemetry.coverageDeg ?? null,
      maxAngularGapDeg: telemetry.maxAngularGapDeg ?? null,
      found: telemetry.found ?? null,
      failureReason: telemetry.failureReason ?? ''
    });
    notify.info(text('已从最近一次运行回填节点观测指标。', 'Filled node observations from the latest run.'));
  }, [diagnoseNode, lastNodeReport, notify, text]);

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
            found: diagnoseForm.found ?? false,
            failureReason: diagnoseForm.failureReason || null
          },
          useAiNarrative: true
        }),
        errorLabel: text('AI 诊断失败', 'AI diagnosis failed')
      });
      if (!isCircleDiagnosticResponse(response)) throw new Error(text('诊断响应格式无效', 'Invalid diagnosis response'));
      setDiagnosis(response);
    } catch (error) {
      notify.error(error instanceof Error ? error.message : text('AI 诊断失败', 'AI diagnosis failed'));
    } finally {
      setDiagnosing(false);
    }
  };

  const applyDiagnosis = async (selectedParameters?: string[]) => {
    if (!diagnosis || !diagnoseNode) return;
    const parameters = Object.assign({}, diagnoseNode.parameters) as Record<string, unknown>;
    const allowSet = selectedParameters ? new Set(selectedParameters) : null;
    let appliedCount = 0;
    for (const recommendation of diagnosis.analysis.recommendations) {
      if (allowSet && !allowSet.has(recommendation.parameter)) continue;
      parameters[recommendation.parameter] = parseSuggestedValue(recommendation.recommendedValue);
      appliedCount += 1;
    }
    if (appliedCount === 0) {
      notify.warning(text('请至少勾选一项要应用的参数建议。', 'Select at least one parameter recommendation to apply.'));
      return;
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
      notify.success(text('参数建议已应用到设计器，并记录可撤销的参数变更事务。',
        'Advice applied to the designer and a restorable change transaction recorded.'));
      await refreshSuggestions();
      onApplied();
    } catch (error) {
      notify.warning(error instanceof Error ? error.message : text('建议状态记录失败', 'Failed to record suggestion status'));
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
      notify.success(text('候选流程已载入设计器，尚未保存或发布。', 'Draft loaded into the designer; not saved or published.'));
      onApplied();
    } catch (error) {
      notify.warning(error instanceof Error ? error.message : text('草案状态记录失败', 'Failed to record draft status'));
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
      notify.error(error instanceof Error ? error.message : text('生成优化计划失败', 'Optimization plan failed'));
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
    autoPollAbortRef.current?.abort();
    const controller = new AbortController();
    autoPollAbortRef.current = controller;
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
        signal: controller.signal,
        errorLabel: text('启动自动调参失败', 'Failed to start auto-tuning')
      });
      if (!isOptimizationSession(session)) throw new Error(text('调参会话响应格式无效', 'Invalid optimization session response'));
      setAutoSession(session);
      session = await pollUntilDone({
        initial: session,
        fetchStep: async (signal) => {
          const next = await apiJson<OptimizationSession>(ai.optimizationSession(session.sessionId), {
            signal,
            errorLabel: text('读取自动调参进度失败', 'Failed to read auto-tuning progress')
          });
          if (!isOptimizationSession(next)) throw new Error(text('调参会话响应格式无效', 'Invalid optimization session response'));
          return next;
        },
        isTerminal: (s) => s.status !== 'Pending' && s.status !== 'Running',
        onProgress: setAutoSession,
        intervalMs: 700,
        maxAttempts: 600,
        signal: controller.signal,
        timeoutMessage: text('自动调参轮询超时，请稍后从历史会话列表查看结果。', 'Auto-tuning polling timed out; check the session history list later.')
      });
      setAutoSessions((previous) => [session, ...previous.filter((item) => item.sessionId !== session.sessionId)].slice(0, 20));
      await refreshSuggestions();
      if (session.status === 'Failed') setAutoError(session.error ?? text('自动调参失败', 'Auto-tuning failed'));
    } catch (error) {
      if (error instanceof DOMException && error.name === 'AbortError') return;
      setAutoError(error instanceof Error ? error.message : text('启动自动调参失败', 'Failed to start auto-tuning'));
    } finally {
      if (autoPollAbortRef.current === controller) {
        autoPollAbortRef.current = null;
      }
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
        notify.success(response.createdJobVersion
          ? text(`已采用并生成配方新版本 V${response.createdJobVersion}（尚未发布），推荐参数已载入设计器。`,
            `Adopted and created recipe version V${response.createdJobVersion} (not published); recommended parameters loaded into the designer.`)
          : text('推荐参数已载入设计器并记录采用；尚未保存或发布。',
            'Recommended parameters loaded into the designer and adoption recorded; not saved or published.'));
        onApplied();
      } else {
        notify.success(text('已记录采用方案。', 'Adoption recorded.'));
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
      notify.info(text('已记录拒绝方案。', 'Rejection recorded.'));
    } catch (error) {
      setAutoError(error instanceof Error ? error.message : text('拒绝调参方案失败', 'Failed to reject tuned parameters'));
    } finally {
      setAutoRunning(false);
    }
  };

  const autoSessionLabel = (value: string) => {
    const labels: Record<string, string> = {
      Pending: text('排队中', 'Pending'),
      Running: text('隔离验证中', 'Running'),
      AwaitingApproval: text('待工程师确认', 'Awaiting approval'),
      Adopted: text('已采用', 'Adopted'),
      Rejected: text('已拒绝', 'Rejected'),
      NoUsableCandidate: text('无可用方案', 'No usable candidate'),
      Failed: text('失败', 'Failed'),
    };
    return labels[value] ?? value;
  };

  const openPlanReview = (created: AiModificationPlan) => {
    setPlanRefreshKey((prev) => prev + 1);
    setActiveTab('plans');
    notify.success(text(`已生成修改计划 ${created.planId}（未执行），请审查变更清单与影响范围。`, `Modification plan ${created.planId} created (not executed). Please review changes and impact scope.`));
  };

  const createPlanFromSuggestion = async (suggestionId: string, extra?: { datasetId?: string; jobId?: string }) => {
    try {
      const created = await apiJson<AiModificationPlan>(ai.planFromSuggestion(suggestionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          currentWorkflow,
          datasetId: extra?.datasetId ?? datasetId,
          jobId: extra?.jobId
        }),
        errorLabel: text('生成修改计划失败', 'Failed to create modification plan')
      });
      openPlanReview(created);
    } catch (error) {
      notify.error(error instanceof Error ? error.message : text('生成修改计划失败', 'Failed to create modification plan'));
    }
  };

  const createPlanFromOptimization = async (sessionId: string) => {
    try {
      const created = await apiJson<AiModificationPlan>(ai.planFromOptimization(sessionId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          currentWorkflow,
          jobId: adoptJobId.trim() || undefined
        }),
        errorLabel: text('从调参会话生成修改计划失败', 'Failed to create plan from optimization session')
      });
      openPlanReview(created);
    } catch (error) {
      notify.error(error instanceof Error ? error.message : text('从调参会话生成修改计划失败', 'Failed to create plan from optimization session'));
    }
  };

  return {
    activeTab, setActiveTab, planRefreshKey, openPlanReview,
    createPlanFromSuggestion, createPlanFromOptimization,
    status, statusError,
    diagnoseNodeId, setDiagnoseNodeId, diagnoseForm, updateDiagnosis, diagnosing, diagnosis,
    diagnosableNodes, diagnoseNode, diagnosisNode, diagnosisDescriptor, isCircleDiagnosisNode,
    lastNodeReport, fillFromLastRun,
    runDiagnosis, applyDiagnosis,
    requirement, setRequirement, holeCount, setHoleCount, cameraId, setCameraId, drafting, draft, draftError,
    runDraft, applyDraft,
    optimizeNodeId, setOptimizeNodeId, optimizationNodes, optimizeNode, objective, setObjective,
    ranges, plan, trialsText, setTrialsText, ranking, rankingError, optimizing, createPlan, rankPlan,
    datasets, datasetsError, datasetId, setDatasetId, autoRequirement, setAutoRequirement,
    autoMaxCandidates, setAutoMaxCandidates, autoSession, autoError, autoRunning, autoSessions,
    adoptJobId, setAdoptJobId, startAutoOptimization, loadOptimizationSession, adoptAutoSession, rejectAutoSession,
    autoSessionLabel,
    suggestions, suggestionsError, undo
  };
}
