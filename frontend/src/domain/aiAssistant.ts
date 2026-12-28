import type { WorkflowPayload } from './types';

/**
 * AI 视觉调试助手的前端契约。
 * 字段名与后端 ASP.NET camelCase 序列化保持一致；枚举值使用 PascalCase（Pass/Fail 风格）。
 */
export type AiProviderDescriptor = {
  id: string;
  displayName: string;
  kind: string;
  isLocal: boolean;
  model: string;
  supportsNarrative: boolean;
};

export type AiProviderHealth = {
  providerId: string;
  online: boolean;
  isLocal: boolean;
  latencyMs: number;
  detail?: string | null;
};

export type AiProviderStatus = {
  descriptor: AiProviderDescriptor;
  health: AiProviderHealth;
};

export type AiPrivacyPolicy = {
  allowCloudProviders: boolean;
  allowImageUpload: boolean;
  dataResidency: string;
  mode?: string;
};

export type AiStatus = {
  enabled: boolean;
  providers: AiProviderStatus[];
  privacy: AiPrivacyPolicy;
  imageLeavesHost: boolean;
  suggestionCount: number;
  guardrails: string[];
  effectiveMode?: string;
  effectiveModeLabel?: string;
  activeModelName?: string;
  allowedDataFields?: string[];
};

export type CircleDiagnosticFinding = {
  reasonCode: string;
  severity: string;
  message: string;
};

export type AiRecommendationActionKind = 'DirectApply' | 'CanvasManual' | 'FieldReference';

export type CircleParameterRecommendation = {
  parameter: string;
  currentValue: string;
  recommendedValue: string;
  reason: string;
  confidence: number;
  risk: string;
  actionKind?: AiRecommendationActionKind;
  canOneClickApply?: boolean;
  validationNote?: string | null;
};

export type CircleDiagnosticMetric = {
  name: string;
  actualValue?: string | null;
  allowedValue?: string | null;
  deviation?: string | null;
  dataSource: string;
  validity: string;
  isOutOfLimit: string;
};

export type CircleDiagnosticAnalysis = {
  nodeId: string;
  nodeType: string;
  severity: string;
  summary: string;
  findings: CircleDiagnosticFinding[];
  recommendations: CircleParameterRecommendation[];
  evidence: string[];
  metrics?: CircleDiagnosticMetric[] | null;
};

export type CircleDiagnosticNarrative = {
  text: string;
  source: string;
  aiUsed: boolean;
  modelError?: string | null;
};

export type CircleDiagnosticResponse = {
  suggestionId: string;
  analysis: CircleDiagnosticAnalysis;
  narrative: CircleDiagnosticNarrative;
};

export type NodeDiagnosisFinding = CircleDiagnosticFinding;
export type NodeDiagnosisRecommendation = CircleParameterRecommendation;
export type NodeDiagnosisNarrative = CircleDiagnosticNarrative;

export type NodeDiagnosisResult = {
  nodeId: string;
  nodeType: string;
  advisorId: string;
  family: string;
  severity: string;
  summary: string;
  findings: NodeDiagnosisFinding[];
  recommendations: NodeDiagnosisRecommendation[];
  evidence: string[];
};

export type NodeDiagnosisResponse = {
  suggestionId: string;
  result: NodeDiagnosisResult;
  narrative: NodeDiagnosisNarrative;
};

export type NodeDiagnosisAdvisorDescriptor = {
  advisorId: string;
  family: string;
  title: string;
  nodeType: string;
  nodeTypes: string[];
  metrics: string[];
  parameters: string[];
  capabilities: string[];
};

export function isNodeDiagnosisResponse(value: unknown): value is NodeDiagnosisResponse {
  if (!value || typeof value !== 'object') return false;
  const candidate = value as Partial<NodeDiagnosisResponse>;
  return typeof candidate.suggestionId === 'string'
    && Boolean(candidate.result)
    && typeof candidate.result?.summary === 'string'
    && Array.isArray(candidate.result?.findings)
    && Array.isArray(candidate.result?.recommendations);
}

export type WorkflowDraftAssumption = { code: string; message: string };
export type WorkflowDraftValidation = { status: string; errors: string[]; warnings: string[] };
export type WorkflowDraftResult = {
  draftId: string;
  workflowId: string;
  name: string;
  workflow: WorkflowPayload;
  steps: string[];
  assumptions: WorkflowDraftAssumption[];
  requiredConfirmations: string[];
  validation: WorkflowDraftValidation;
  rationale: string;
};

export type OptimizationObjective =
  | 'MinimizeFalseNegatives'
  | 'MinimizeFalsePositives'
  | 'MaximizeStability'
  | 'MinimizeCycleTime';

export type ParameterRange = {
  parameter: string;
  min: number;
  max: number;
  step: number;
  current: number;
};

export type OptimizationCandidate = { candidateId: string; values: Record<string, number> };

export type OptimizationPlan = {
  planId: string;
  nodeId: string;
  objective: OptimizationObjective;
  parameters: ParameterRange[];
  candidates: OptimizationCandidate[];
  maxCandidates: number;
  strategy: string;
  rationale: string;
};

export type EvaluationEvidenceStatus = 'Missing' | 'Insufficient' | 'Invalid' | 'Valid';

export type OptimizationTrial = {
  candidateId: string;
  falseNegatives?: number;
  falsePositives?: number;
  truePositives?: number;
  trueNegatives?: number;
  measurementStdDevPx?: number | null;
  cycleTimeMs?: number | null;
  expectedDefectTypes?: number;
  coveredDefectTypes?: number;
  measurementBiasPx?: number | null;
  p95CycleTimeMs?: number | null;
  p99CycleTimeMs?: number | null;
  parameterSensitivity?: number | null;
  positiveSamples?: number | null;
  negativeSamples?: number | null;
  validationSampleCount?: number | null;
};

export type OptimizationRankEntry = {
  rank: number;
  candidateId: string;
  values: Record<string, number>;
  score: number;
  metrics: string[];
  rationale: string;
  evidenceStatus?: EvaluationEvidenceStatus;
  evidenceIssues?: string[] | null;
};

export type OptimizationRanking = {
  planId: string;
  objective: OptimizationObjective;
  ranking: OptimizationRankEntry[];
  note: string;
  recommendedCandidateId?: string | null;
};

export type OptimizationSessionStatus =
  | 'Pending' | 'Running' | 'AwaitingApproval' | 'Adopted' | 'Rejected' | 'NoUsableCandidate' | 'Failed';

export type OptimizationConstraints = {
  maxCycleTimeMs?: number | null;
  maxP95CycleTimeMs?: number | null;
  maxP99CycleTimeMs?: number | null;
  maxMeasurementStdDevPx?: number | null;
  maxMeasurementBiasPx?: number | null;
  maxParameterSensitivity?: number | null;
  minPositiveSamples?: number | null;
  minNegativeSamples?: number | null;
  requiredDefectTypes?: number | null;
};

export type OptimizationMetricsSnapshot = {
  candidateId?: string | null;
  sampleCount: number;
  positiveSamples: number;
  negativeSamples: number;
  falseNegatives: number;
  falsePositives: number;
  errors: number;
  falseNegativeRate?: number | null;
  falsePositiveRate?: number | null;
  measurementStdDevPx?: number | null;
  measurementBiasPx?: number | null;
  averageCycleTimeMs?: number | null;
  p95CycleTimeMs?: number | null;
  p99CycleTimeMs?: number | null;
  validationAccuracy?: number | null;
  expectedDefectTypes: number;
  coveredDefectTypes: number;
  evidenceStatus: EvaluationEvidenceStatus;
};

export type OptimizationBeforeAfterMetric = { metric: string; before: string; after: string };

export type OptimizationCandidateReport = {
  candidateId: string;
  values: Record<string, number>;
  evidenceStatus: EvaluationEvidenceStatus;
  constraintsSatisfied: boolean;
  eligibleForRecommendation: boolean;
  onParetoFront: boolean;
  holdoutEvaluated: boolean;
  holdoutPassed: boolean;
  score: number;
  metrics: OptimizationMetricsSnapshot;
  metricNotes: string[];
  evidenceIssues: string[];
  constraintViolations: string[];
};

export type OptimizationFailedSample = {
  itemId: string;
  expectedDisposition: string;
  actualDisposition: string;
  error?: string | null;
};

export type HoldoutValidationResult = {
  candidateId: string;
  performed: boolean;
  passed: boolean;
  itemCount: number;
  evidenceStatus: EvaluationEvidenceStatus;
  constraintsSatisfied: boolean;
  violations: string[];
  trial?: OptimizationTrial | null;
  summary: string;
};

export type OptimizationReport = {
  sessionId: string;
  nodeId: string;
  datasetId: string;
  requirementText: string;
  objective: OptimizationObjective;
  objectiveReason: string;
  constraints: OptimizationConstraints;
  recognizedClauses: string[];
  warnings: string[];
  plan: OptimizationPlan;
  ranking: OptimizationRanking;
  baseline?: OptimizationCandidateReport | null;
  recommended?: OptimizationCandidateReport | null;
  beforeAfter: OptimizationBeforeAfterMetric[];
  paretoFrontCandidateIds: string[];
  holdout?: HoldoutValidationResult | null;
  baselineFailedSamples: OptimizationFailedSample[];
  candidates: OptimizationCandidateReport[];
  summary: string;
  generatedAt: string;
};

export type OptimizationSessionRequest = {
  nodeId: string;
  datasetId: string;
  requirementText: string;
  ranges?: ParameterRange[] | null;
  maxCandidates?: number;
  objectiveOverride?: OptimizationObjective | null;
  holdoutFraction?: number;
  workflowId?: string | null;
  workflowJson?: string | null;
  sessionId?: string | null;
};

export type OptimizationSession = {
  sessionId: string;
  status: OptimizationSessionStatus;
  request: OptimizationSessionRequest;
  report?: OptimizationReport | null;
  error?: string | null;
  createdAt: string;
  updatedAt: string;
  decidedBy?: string | null;
  decidedAt?: string | null;
  decisionNote?: string | null;
};

export type StartOptimizationSessionRequest = {
  nodeId: string;
  datasetId: string;
  requirementText: string;
  workflow: unknown;
  ranges?: ParameterRange[] | null;
  candidateParameters?: string[] | null;
  maxCandidates?: number;
  holdoutFraction?: number;
  objective?: OptimizationObjective | null;
  maxItems?: number | null;
};

export type OptimizationAdoptionResult = {
  session: OptimizationSession;
  patchedWorkflow?: unknown | null;
  createdJobVersion?: number | null;
};

export function isOptimizationSession(value: unknown): value is OptimizationSession {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return false;
  const session = value as Record<string, unknown>;
  return typeof session.sessionId === 'string'
    && typeof session.status === 'string'
    && ['Pending', 'Running', 'AwaitingApproval', 'Adopted', 'Rejected', 'NoUsableCandidate', 'Failed'].includes(session.status)
    && typeof session.createdAt === 'string';
}

export type OptimizationRankResponse = { suggestionId: string; ranking: OptimizationRanking };

export type AiSuggestionSummary = {
  suggestionId: string;
  kind: string;
  title: string;
  summary: string;
  nodeId?: string | null;
  workflowId?: string | null;
  providerId: string;
  isLocalProvider: boolean;
  createdAt: string;
  status: string;
  appliedAt?: string | null;
  appliedBy?: string | null;
  undoneAt?: string | null;
  beforeVersion?: string | null;
  afterVersion?: string | null;
  undoStatus?: string | null;
  hasChangeTransaction?: boolean;
};

export type AiSuggestionHistoryEvent = {
  action: string;
  at: string;
  actor?: string | null;
  note?: string | null;
};

/** 建议完整记录（含参数变更事务字段），撤销结果中的 suggestion 使用该结构。 */
export type AiSuggestionRecord = {
  suggestionId: string;
  kind: string;
  title: string;
  summary: string;
  nodeId?: string | null;
  workflowId?: string | null;
  providerId: string;
  isLocalProvider: boolean;
  createdAt: string;
  status: string;
  beforeJson: string;
  afterJson: string;
  evidenceJson: string;
  actor?: string | null;
  appliedAt?: string | null;
  appliedBy?: string | null;
  undoneAt?: string | null;
  undoneBy?: string | null;
  history?: AiSuggestionHistoryEvent[] | null;
  beforeParameters?: unknown;
  afterParameters?: unknown;
  beforeVersion?: string | null;
  afterVersion?: string | null;
  undoStatus?: string | null;
  undoMessage?: string | null;
  hasChangeTransaction?: boolean;
};

export type AiSuggestionParameterDifference = {
  parameter: string;
  currentValue?: unknown;
  restoreValue?: unknown;
  manuallyModified: boolean;
  change: string;
};

export type AiSuggestionUndoResult = {
  suggestionId: string;
  preview: boolean;
  /** Preview（已生成差异并通过编译校验）/ Blocked（被检查阻止）/ Undone（已恢复）。 */
  status: string;
  code: string;
  message: string;
  nodeExists: boolean;
  hasManualEdits: boolean;
  differences: AiSuggestionParameterDifference[];
  compileErrors: string[];
  compileWarnings: string[];
  restoredVersion?: string | null;
  restoredWorkflow?: WorkflowPayload | null;
  suggestion?: AiSuggestionRecord | null;
  history?: AiSuggestionHistoryEvent[] | null;
};

export function isAiSuggestionUndoResult(value: unknown): value is AiSuggestionUndoResult {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) return false;
  const candidate = value as Partial<AiSuggestionUndoResult>;
  return typeof candidate.suggestionId === 'string'
    && typeof candidate.status === 'string'
    && typeof candidate.code === 'string'
    && typeof candidate.message === 'string'
    && Array.isArray(candidate.differences)
    && Array.isArray(candidate.compileErrors)
    && Array.isArray(candidate.compileWarnings);
}

export type AiStructuredParameterChange = {
  changeId: string;
  nodeId: string;
  nodeType: string;
  nodeLabel?: string | null;
  parameter: string;
  beforeValue?: unknown;
  afterValue?: unknown;
  changeType: string;
  riskLevel: string;
  safetyDomain: string;
  reason: string;
  affectedNodeIds: string[];
};

export type AiPlanImpactScope = {
  affectedNodeIds: string[];
  downstreamNodeIds: string[];
  affectedDomains: string[];
  affectedWorkflowId?: string | null;
  affectedJobId?: string | null;
  highestRiskLevel: string;
  touchesProduction: boolean;
  touchesCalibration: boolean;
  touchesDataDeletion: boolean;
  touchesJudgmentThresholds: boolean;
  requiresApproval: boolean;
  requiredCriticalActionId?: string | null;
  requiredCapability?: string | null;
  summary: string;
};

export type AiRegressionResult = {
  status: string;
  compilePassed: boolean;
  compileErrors: string[];
  compileWarnings: string[];
  datasetId?: string | null;
  validationRunId?: string | null;
  totalSamples: number;
  passedSamples: number;
  accuracy?: number | null;
  falseOkRate?: number | null;
  falseNgRate?: number | null;
  p99DurationMs?: number | null;
  message: string;
  executedAt: string;
};

export type AiModificationPlan = {
  planId: string;
  sourceKind: string;
  sourceId?: string | null;
  title: string;
  summary: string;
  status: string;
  workflowId?: string | null;
  jobId?: string | null;
  datasetId?: string | null;
  changes: AiStructuredParameterChange[];
  impactScope: AiPlanImpactScope;
  requiresApproval: boolean;
  requiredCriticalActionId?: string | null;
  approvalId?: string | null;
  preExecutionVersionId?: string | null;
  preExecutionRevision?: string | null;
  postExecutionRevision?: string | null;
  regressionResult?: AiRegressionResult | null;
  auditTraceId?: string | null;
  createdBy?: string | null;
  createdAt: string;
  executedBy?: string | null;
  executedAt?: string | null;
  rolledBackBy?: string | null;
  rolledBackAt?: string | null;
  error?: string | null;
};

export type AiInvestigationEvidence = {
  category: string;
  title: string;
  detail: string;
  severity: string;
};

export type AiInvestigationReport = {
  investigationId: string;
  question: string;
  summary: string;
  narrative: string;
  evidences: AiInvestigationEvidence[];
  toolCalls: AiToolCallRecord[];
  recommendedNextSteps: string[];
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

export type AiCaseMemoryEntry = {
  caseId: string;
  title: string;
  symptomSummary: string;
  nodeTypes: string[];
  workflowId?: string | null;
  planId?: string | null;
  changes: AiStructuredParameterChange[];
  regressionAccuracy?: number | null;
  tags: string[];
  resolutionSummary: string;
  createdBy?: string | null;
  createdAt: string;
};

export type AiCaseMatchResult = {
  case: AiCaseMemoryEntry;
  similarityScore: number;
  matchedReasons: string[];
};

export type AiApprovalContextExplainResponse = {
  evaluationId: string;
  approvalId: string;
  actionId: string;
  actionDescription?: string | null;
  requiredCapability: string;
  target: string;
  payloadSha256: string;
  status: string;
  requestedBy: string;
  requestedAt: string;
  isExpired: boolean;
  riskLevel: string;
  autoDecisionBlocked: boolean;
  riskPrompts: string[];
  verificationChecklist: string[];
  recentRequesterActions: string[];
  recentRequesterFailureCount: number;
  summary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

export type AiWorkflowRefactorResult = {
  suggestionId: string;
  candidateWorkflow: WorkflowPayload;
  validation: {
    passed: boolean;
    errors: string[];
    warnings: string[];
    topologicalOrder: string[];
  };
  appliedOperations: string[];
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
};

export type AiToolCallRecord = {
  toolName: string;
  argumentsSummary?: string | null;
  status: string;
  durationMs: number;
  outputSummary?: string | null;
};

export type AiInvocationTrace = {
  traceId: string;
  purpose: string;
  planId?: string | null;
  suggestionId?: string | null;
  actor?: string | null;
  role?: string | null;
  systemPrompt?: string | null;
  userPrompt?: string | null;
  providerId: string;
  modelVersion: string;
  isLocalProvider: boolean;
  toolCalls: AiToolCallRecord[];
  finalStatus: string;
  finalResultSummary?: string | null;
  approvalId?: string | null;
  preExecutionVersionId?: string | null;
  regressionStatus?: string | null;
  createdAt: string;
  completedAt?: string | null;
};

export function isCircleDiagnosticResponse(value: unknown): value is CircleDiagnosticResponse {
  if (!value || typeof value !== 'object') return false;
  const candidate = value as Partial<CircleDiagnosticResponse>;
  return typeof candidate.suggestionId === 'string'
    && Boolean(candidate.analysis)
    && typeof candidate.analysis?.summary === 'string'
    && Array.isArray(candidate.analysis?.recommendations);
}

export type ParsedInspectionTarget = {
  targetId: string;
  name: string;
  category: string;
  defectKeywords: string[];
  requires3D: boolean;
  recommendedLocalization?: string | null;
  recommendedAlgorithms?: string[] | null;
  priority: number;
};

export type RequirementParseResult = {
  requirement: string;
  targets: ParsedInspectionTarget[];
  allowedRotationDeg: number;
  maxCycleTimeMs?: number | null;
  zeroEscapeRequired: boolean;
  minAccuracy: number;
  maxFalsePositiveRate: number;
  reasoningSource: string;
  notes: string[];
};

export type ImageQualityReport = {
  analyzedCount: number;
  averageBrightness: number;
  averageContrast: number;
  averageSharpness: number;
  maxOverexposedRatio: number;
  maxUnderexposedRatio: number;
  qualityGrade: string;
  issues: string[];
  preprocessingRecommendations: string[];
};

export type AlgorithmRecommendation = {
  targetId: string;
  targetName: string;
  localizationAlgorithm: string;
  detectionAlgorithms: string[];
  rationale: string;
};

export type FailureSampleAttribution = {
  sampleId: string;
  expectedDisposition: string;
  actualDisposition: string;
  failureKind: string;
  suspectedCause: string;
  suggestedAction: string;
  durationMs?: number | null;
  errorMessage?: string | null;
};

export type SolutionSetMetrics = {
  sampleCount: number;
  judgedCount: number;
  judgedAccuracy?: number | null;
  coverage?: number | null;
  falseNegatives: number;
  falsePositives: number;
  falseNegativeRate?: number | null;
  falsePositiveRate?: number | null;
  reviewCount: number;
  errorCount: number;
  p99CycleTimeMs?: number | null;
  evidenceIssues: string[];
};

export type SolutionIterationRecord = {
  iterationIndex: number;
  planId: string;
  candidateName: string;
  workflow: WorkflowPayload;
  parameterValues: Record<string, number>;
  tuningAccuracy?: number | null;
  holdoutAccuracy?: number | null;
  falseNegatives: number;
  falsePositives: number;
  cycleTimeMs?: number | null;
  p99CycleTimeMs?: number | null;
  accepted: boolean;
  failureSummary: string;
  failureAttributions: FailureSampleAttribution[];
  failureAnalysisSource: string;
  timestamp: string;
  validationMetrics?: SolutionSetMetrics | null;
  finalAcceptanceMetrics?: SolutionSetMetrics | null;
  workflowHash?: string | null;
};

export type SolutionParameterDiff = {
  nodeId: string;
  parameterName: string;
  oldValue?: string | null;
  newValue?: string | null;
};

export type SolutionTopologyDiff = {
  addedNodes: string[];
  removedNodes: string[];
  modifiedNodes: string[];
  addedEdges: string[];
  removedEdges: string[];
};

export type SolutionRevisionEntry = {
  revisionId: string;
  action: string;
  actor: string;
  summary: string;
  workflowHash: string;
  workflowSnapshot?: WorkflowPayload | null;
  parameterDiffs: SolutionParameterDiff[];
  topologyDiff?: SolutionTopologyDiff | null;
  iterationIndex?: number | null;
  createdJobVersion?: number | null;
  timestamp: string;
};

export type SolutionProposalSession = {
  sessionId: string;
  requirement: string;
  datasetId?: string | null;
  cameraId: string;
  jobId?: string | null;
  baseJobVersion?: number | null;
  status: string;
  currentStage: string;
  progressPercent: number;
  parsedRequirement?: RequirementParseResult | null;
  imageQuality?: ImageQualityReport | null;
  algorithmRecommendations: AlgorithmRecommendation[];
  iterations: SolutionIterationRecord[];
  recommendedPlanId?: string | null;
  recommendedWorkflow?: WorkflowPayload | null;
  revisions: SolutionRevisionEntry[];
  shadowSessionId?: string | null;
  shadowStationId?: string | null;
  adoptedJobVersion?: number | null;
  summary?: string | null;
  error?: string | null;
  adoptedIterationIndex?: number | null;
  evidenceIssues?: string[] | null;
  createdAt: string;
  updatedAt: string;
};

export type SolutionApprovalResult = {
  session: SolutionProposalSession;
  jobId?: string | null;
  createdJobVersion?: number | null;
};

export function isWorkflowDraftResult(value: unknown): value is WorkflowDraftResult {
  if (!value || typeof value !== 'object') return false;
  const candidate = value as Partial<WorkflowDraftResult>;
  return typeof candidate.draftId === 'string'
    && Boolean(candidate.workflow)
    && typeof candidate.workflow?.id === 'string'
    && Array.isArray(candidate.workflow?.nodes)
    && typeof candidate.validation?.status === 'string';
}
