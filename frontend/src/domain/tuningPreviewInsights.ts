import type { NodeRunReport, ParameterTuningPreviewResult } from './types';

/** 轻量节点实时预览目标：端到端响应不超过 100ms（超时只提示，不阻断预览）。 */
export const PREVIEW_LATENCY_BUDGET_MS = 100;

export interface PreviewKeyMetric {
  key: string;
  value: string;
}

export interface PreviewMetrics {
  success: boolean;
  disposition?: string;
  qualityScore?: number;
  qualityText?: string;
  nodeDurationMs?: number;
  edgePointCount?: number;
  keyMetrics: PreviewKeyMetric[];
}

const QUALITY_KEYS = ['qualityScore', 'overallQualityScore', 'quality', 'confidence', 'score'] as const;

const HIGHLIGHT_KEYS = [
  'disposition', 'found', 'pass', 'width', 'value', 'mean', 'stdDev', 'edgePointCount', 'edgePoints',
  'validPointCount', 'inlierRatio', 'fitResidual', 'fitRms', 'rmse', 'edgeStrength', 'coverage',
  'saturationRatio', 'uniformity', 'contrast', 'snr'
] as const;

const asRecord = (value: unknown): Record<string, unknown> | undefined =>
  value && typeof value === 'object' && !Array.isArray(value) ? value as Record<string, unknown> : undefined;

/** 读取节点摘要字段；摘要缺失时回退到输出快照（outputs[key].value / display）。 */
export function readReportField(report: NodeRunReport | null | undefined, key: string): unknown {
  if (!report) return undefined;
  const summary = asRecord(report.summary);
  if (summary && key in summary) return summary[key];
  const outputs = asRecord(report.outputs);
  const snapshot = asRecord(outputs?.[key]);
  if (!snapshot) return undefined;
  return snapshot.value ?? snapshot.display;
}

const finiteNumber = (value: unknown): number | undefined => {
  if (typeof value === 'number') return Number.isFinite(value) ? value : undefined;
  if (typeof value === 'string' && value.trim() !== '') {
    const parsed = Number(value);
    return Number.isFinite(parsed) ? parsed : undefined;
  }
  return undefined;
};

export function formatQualityScore(score: number): string {
  if (!Number.isFinite(score)) return '—';
  if (score >= 0 && score <= 1) return `${(score * 100).toFixed(1)}%`;
  if (score > 1 && score <= 100) return `${score.toFixed(1)}%`;
  return score.toFixed(2);
}

export function formatMetricValue(value: unknown): string {
  if (typeof value === 'number') {
    if (!Number.isFinite(value)) return '—';
    if (Number.isInteger(value)) return String(value);
    return Number(Math.abs(value) >= 1000 ? value.toFixed(1) : value.toFixed(4)).toString();
  }
  if (typeof value === 'boolean') return value ? 'true' : 'false';
  if (typeof value === 'string') return value.length > 36 ? `${value.slice(0, 33)}…` : value;
  if (value == null) return 'null';
  try {
    const text = JSON.stringify(value);
    return text.length > 36 ? `${text.slice(0, 33)}…` : text;
  } catch {
    return String(value);
  }
}

/** 从节点报告中提取质量评分、耗时、边缘点数量与可读关键指标（卡尺/拟合结果等）。 */
export function extractPreviewMetrics(report: NodeRunReport | null | undefined): PreviewMetrics {
  if (!report) return { success: false, keyMetrics: [] };
  let qualityScore: number | undefined;
  for (const key of QUALITY_KEYS) {
    const value = finiteNumber(readReportField(report, key));
    if (value !== undefined) { qualityScore = value; break; }
  }
  const qualityLabel = readReportField(report, 'qualityGrade') ?? readReportField(report, 'qualityLevel');
  const rawDisposition = readReportField(report, 'disposition');
  const disposition = typeof rawDisposition === 'string' && rawDisposition.trim() ? rawDisposition.trim() : undefined;
  const edgePointCount = ['edgePointCount', 'edgePoints', 'validPointCount', 'inlierCount', 'foundCount', 'sampleCount']
    .map((key) => finiteNumber(readReportField(report, key)))
    .find((value) => value !== undefined);
  const keyMetrics: PreviewKeyMetric[] = [];
  for (const key of HIGHLIGHT_KEYS) {
    if (keyMetrics.length >= 6) break;
    const value = readReportField(report, key);
    if (value === undefined) continue;
    keyMetrics.push({ key, value: formatMetricValue(value) });
  }
  return {
    success: Boolean(report.success),
    disposition,
    qualityScore,
    qualityText: typeof qualityLabel === 'string' && qualityLabel.trim() ? qualityLabel.trim() : undefined,
    nodeDurationMs: Number.isFinite(report.durationMs) ? report.durationMs : undefined,
    edgePointCount,
    keyMetrics
  };
}

export interface ParameterValueChange {
  key: string;
  before: unknown;
  after: unknown;
}

const stable = (value: unknown): string => {
  try { return JSON.stringify(value ?? null); } catch { return String(value); }
};

/** 参数差异：用于参数历史显示每一步改了什么。 */
export function diffParameterValues(before: Record<string, unknown> | undefined, after: Record<string, unknown> | undefined): ParameterValueChange[] {
  const left = before ?? {};
  const right = after ?? {};
  const keys = [...new Set([...Object.keys(left), ...Object.keys(right)])].sort((a, b) => a.localeCompare(b));
  const changes: ParameterValueChange[] = [];
  for (const key of keys) {
    if (key.startsWith('__')) continue;
    if (stable(left[key]) !== stable(right[key])) changes.push({ key, before: left[key], after: right[key] });
  }
  return changes;
}

export interface PreviewHistoryEntry {
  id: string;
  at: number;
  workflowScope?: string;
  nodeId: string;
  nodeLabel?: string;
  parameters: Record<string, unknown>;
  changes: ParameterValueChange[];
  success: boolean;
  durationMs?: number;
  roundTripMs?: number;
  budgetMet?: boolean;
  qualityScore?: number;
  edgePointCount?: number;
  error?: string;
}

export interface PreviewHistoryInput {
  runId: string;
  at: number;
  nodeId: string;
  nodeLabel?: string;
  parameters: Record<string, unknown>;
  previousParameters?: Record<string, unknown>;
  preview: ParameterTuningPreviewResult;
  roundTripMs?: number;
}

export function createPreviewHistoryEntry(input: PreviewHistoryInput): PreviewHistoryEntry {
  const metrics = extractPreviewMetrics(input.preview.selectedNodeReport);
  const parameters = JSON.parse(JSON.stringify(input.parameters ?? {})) as Record<string, unknown>;
  const roundTripMs = input.roundTripMs !== undefined && Number.isFinite(input.roundTripMs)
    ? Math.max(0, Math.round(input.roundTripMs)) : undefined;
  return {
    id: input.runId,
    at: input.at,
    nodeId: input.nodeId,
    nodeLabel: input.nodeLabel,
    parameters,
    changes: diffParameterValues(input.previousParameters, parameters),
    success: Boolean(input.preview.replay.success && input.preview.selectedNodeReport?.success !== false),
    durationMs: metrics.nodeDurationMs ?? (Number.isFinite(input.preview.replay.totalDurationMs) ? input.preview.replay.totalDurationMs : undefined),
    roundTripMs,
    budgetMet: roundTripMs === undefined ? undefined : roundTripMs <= PREVIEW_LATENCY_BUDGET_MS,
    qualityScore: metrics.qualityScore,
    edgePointCount: metrics.edgePointCount,
    error: input.preview.replay.error ?? input.preview.selectedNodeReport?.error ?? undefined
  };
}

const sameParameters = (left: Record<string, unknown>, right: Record<string, unknown>) => stable(left) === stable(right);

/** 新记录放最前；相同 runId 或同节点同参数连续结果去重，保留最近 limit 条。 */
export function appendPreviewHistory(history: PreviewHistoryEntry[], entry: PreviewHistoryEntry, limit = 12): PreviewHistoryEntry[] {
  const latest = history[0];
  if (latest && (latest.id === entry.id || (latest.nodeId === entry.nodeId && sameParameters(latest.parameters, entry.parameters)))) {
    return [entry, ...history.slice(1)].slice(0, Math.max(1, limit));
  }
  return [entry, ...history].slice(0, Math.max(1, limit));
}

/** 把参数历史中的一条记录恢复为当前节点参数（不可变更新，供调优草稿使用）。 */
export function restoreHistoryParameters(
  workflowNodes: { id: string; parameters?: Record<string, unknown> | null; [key: string]: unknown }[],
  entry: PreviewHistoryEntry
): { id: string; parameters?: Record<string, unknown> | null; [key: string]: unknown }[] | undefined {
  if (!workflowNodes.some((node) => node.id === entry.nodeId)) return undefined;
  const parameters = JSON.parse(JSON.stringify(entry.parameters)) as Record<string, unknown>;
  return workflowNodes.map((node) => node.id === entry.nodeId ? { ...node, parameters } : node);
}
