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
};

export type AiStatus = {
  enabled: boolean;
  providers: AiProviderStatus[];
  privacy: AiPrivacyPolicy;
  imageLeavesHost: boolean;
  suggestionCount: number;
  guardrails: string[];
};

export type CircleDiagnosticFinding = {
  reasonCode: string;
  severity: string;
  message: string;
};

export type CircleParameterRecommendation = {
  parameter: string;
  currentValue: string;
  recommendedValue: string;
  reason: string;
  confidence: number;
  risk: string;
};

export type CircleDiagnosticAnalysis = {
  nodeId: string;
  nodeType: string;
  severity: string;
  summary: string;
  findings: CircleDiagnosticFinding[];
  recommendations: CircleParameterRecommendation[];
  evidence: string[];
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

export type OptimizationTrial = {
  candidateId: string;
  falseNegatives?: number;
  falsePositives?: number;
  truePositives?: number;
  trueNegatives?: number;
  measurementStdDevPx?: number | null;
  cycleTimeMs?: number | null;
};

export type OptimizationRankEntry = {
  rank: number;
  candidateId: string;
  values: Record<string, number>;
  score: number;
  metrics: string[];
  rationale: string;
};

export type OptimizationRanking = {
  planId: string;
  objective: OptimizationObjective;
  ranking: OptimizationRankEntry[];
  note: string;
};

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
  undoneAt?: string | null;
};

export function isCircleDiagnosticResponse(value: unknown): value is CircleDiagnosticResponse {
  if (!value || typeof value !== 'object') return false;
  const candidate = value as Partial<CircleDiagnosticResponse>;
  return typeof candidate.suggestionId === 'string'
    && Boolean(candidate.analysis)
    && typeof candidate.analysis?.summary === 'string'
    && Array.isArray(candidate.analysis?.recommendations);
}

export function isWorkflowDraftResult(value: unknown): value is WorkflowDraftResult {
  if (!value || typeof value !== 'object') return false;
  const candidate = value as Partial<WorkflowDraftResult>;
  return typeof candidate.draftId === 'string'
    && Boolean(candidate.workflow)
    && typeof candidate.workflow?.id === 'string'
    && Array.isArray(candidate.workflow?.nodes)
    && typeof candidate.validation?.status === 'string';
}