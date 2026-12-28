import type { NodeRunReport, WorkflowPayload } from '../domain/types';

export type DiagnosisForm = {
  caliperCount: number;
  validCaliperCount: number | null;
  fitError: number | null;
  nominalRadius: number;
  fittedRadius: number | null;
  minContrast: number;
  meanEdgeContrast: number | null;
  radialBand: number;
  sigma: number;
  overexposedRatio: number | null;
  coverageDeg: number | null;
  maxAngularGapDeg: number | null;
  found: boolean | null;
  failureReason: string;
};

export const circleTypes = ['measure.caliperCircle', 'measure.fitCircle'];

export const numberValue = (value: unknown, fallback: number): number => {
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? parsed : fallback;
};

const optionalNumber = (source: Record<string, unknown>, keys: string[]): number | undefined => {
  for (const key of keys) {
    const raw = source[key];
    if (typeof raw === 'number' && Number.isFinite(raw)) return raw;
    if (typeof raw === 'string' && raw.trim() !== '') {
      const parsed = Number(raw);
      if (Number.isFinite(parsed)) return parsed;
    }
  }
  return undefined;
};

const optionalString = (source: Record<string, unknown>, keys: string[]): string | undefined => {
  for (const key of keys) {
    const raw = source[key];
    if (typeof raw === 'string' && raw.trim() !== '') return raw.trim();
  }
  return undefined;
};

const optionalBoolean = (source: Record<string, unknown>, keys: string[]): boolean | undefined => {
  for (const key of keys) {
    const raw = source[key];
    if (typeof raw === 'boolean') return raw;
    if (typeof raw === 'number' && Number.isFinite(raw)) return raw > 0.5;
    if (typeof raw === 'string') {
      const normalized = raw.trim().toLowerCase();
      if (normalized === 'true' || normalized === '1' || normalized === 'yes') return true;
      if (normalized === 'false' || normalized === '0' || normalized === 'no') return false;
    }
  }
  return undefined;
};

/** 从最近一次节点运行报告中提取圆拟合诊断指标，避免工程师手工抄写；缺失观测值保留为 undefined/null，不默认填 0。 */
export function extractCircleTelemetry(
  report: NodeRunReport | undefined,
  parameters: Record<string, unknown>
): Partial<DiagnosisForm> | undefined {
  if (!report) return undefined;
  const summary = (report.summary ?? {}) as Record<string, unknown>;
  const explicitFound = optionalBoolean(summary, ['found', 'fitFound']);
  const patch: Partial<DiagnosisForm> = {
    found: explicitFound ?? report.success,
    caliperCount: optionalNumber(summary, ['caliperCount', 'totalCalipers']) ?? numberValue(parameters.caliperCount, 72),
    nominalRadius: optionalNumber(summary, ['nominalRadius', 'expectedRadius']) ?? numberValue(parameters.radius, 100),
    minContrast: optionalNumber(summary, ['minContrast']) ?? numberValue(parameters.minContrast, 8),
    radialBand: optionalNumber(summary, ['radialBand']) ?? numberValue(parameters.radialBand, 8),
    sigma: optionalNumber(summary, ['sigma']) ?? numberValue(parameters.sigma, 1),
  };
  const validCalipers = optionalNumber(summary, [
    'validCaliperCount', 'validCalipers', 'validCount',
    'sampleCount', 'inlierCount', 'fittedPointCount', 'edgePoints', 'pointCount'
  ]);
  if (validCalipers !== undefined) patch.validCaliperCount = validCalipers;
  const fitError = optionalNumber(summary, ['fitError', 'rmsError', 'residual']);
  if (fitError !== undefined) patch.fitError = fitError;
  const fittedRadius = optionalNumber(summary, ['fittedRadius', 'fittedFreeRadius', 'radius']);
  if (fittedRadius !== undefined) patch.fittedRadius = fittedRadius;
  const meanContrast = optionalNumber(summary, ['meanEdgeContrast', 'meanContrast', 'edgeContrast']);
  if (meanContrast !== undefined) patch.meanEdgeContrast = meanContrast;
  const overexposed = optionalNumber(summary, ['overexposedRatio']);
  if (overexposed !== undefined) patch.overexposedRatio = overexposed;
  const coverageDeg = optionalNumber(summary, ['coverageDeg', 'angleCoverageDeg', 'angularCoverageDeg', 'arcCoverageDeg']);
  if (coverageDeg !== undefined) patch.coverageDeg = coverageDeg;
  // caliperCircle 将实际缺口存在 maxGapDeg，而 summary.maxAngularGapDeg 存的是允许上限参数。
  const maxGap = optionalNumber(summary, ['maxGapDeg', 'actualMaxAngularGapDeg'])
    ?? (report.nodeType === 'measure.caliperCircle' ? undefined : optionalNumber(summary, ['maxAngularGapDeg']));
  if (maxGap !== undefined) patch.maxAngularGapDeg = maxGap;
  const failure = optionalString(summary, ['failureReason', 'reasonCode', 'reason']) ?? (report.error ? String(report.error) : undefined);
  if (failure) patch.failureReason = failure;
  return patch;
}

/** 从最近一次节点运行报告中提取通用节点诊断指标。 */
export function extractGenericNodeMetrics(
  report: NodeRunReport | undefined,
  metricNames: string[]
): Record<string, number> {
  if (!report) return {};
  const summary = (report.summary ?? {}) as Record<string, unknown>;
  const result: Record<string, number> = {};
  for (const metric of metricNames) {
    if (metric === 'durationMs' || metric === 'cycleTimeMs') {
      if (typeof report.durationMs === 'number' && Number.isFinite(report.durationMs)) {
        result[metric] = report.durationMs;
        continue;
      }
    }
    const found = optionalNumber(summary, [metric]);
    if (found !== undefined) result[metric] = found;
  }
  return result;
}

/** 支持 AbortController 取消与显式超时的通用轮询器。 */
export async function pollUntilDone<T>({
  initial,
  fetchStep,
  isTerminal,
  onProgress,
  intervalMs = 750,
  maxAttempts = 240,
  signal,
  timeoutMessage
}: {
  initial: T;
  fetchStep: (signal?: AbortSignal) => Promise<T>;
  isTerminal: (value: T) => boolean;
  onProgress?: (value: T) => void;
  intervalMs?: number;
  maxAttempts?: number;
  signal?: AbortSignal;
  timeoutMessage: string;
}): Promise<T> {
  let current = initial;
  for (let attempt = 0; attempt < maxAttempts; attempt += 1) {
    if (isTerminal(current)) return current;
    if (signal?.aborted) throw new DOMException('Aborted', 'AbortError');
    await new Promise<void>((resolve, reject) => {
      const timer = window.setTimeout(() => {
        signal?.removeEventListener('abort', onAbort);
        resolve();
      }, intervalMs);
      const onAbort = () => {
        window.clearTimeout(timer);
        reject(new DOMException('Aborted', 'AbortError'));
      };
      signal?.addEventListener('abort', onAbort, { once: true });
    });
    if (signal?.aborted) throw new DOMException('Aborted', 'AbortError');
    current = await fetchStep(signal);
    onProgress?.(current);
    if (isTerminal(current)) return current;
  }
  throw new Error(timeoutMessage);
}

export type WorkflowDiffSummary = {
  addedNodes: string[];
  removedNodes: string[];
  modifiedNodes: string[];
};

export function computeWorkflowDiffSummary(before?: WorkflowPayload, after?: WorkflowPayload): WorkflowDiffSummary | undefined {
  if (!before || !after) return undefined;
  const beforeMap = new Map(before.nodes.map((n) => [n.id, n]));
  const afterMap = new Map(after.nodes.map((n) => [n.id, n]));
  const addedNodes = after.nodes.filter((n) => !beforeMap.has(n.id)).map((n) => `${n.name ?? n.id} (${n.type})`);
  const removedNodes = before.nodes.filter((n) => !afterMap.has(n.id)).map((n) => `${n.name ?? n.id} (${n.type})`);
  const modifiedNodes = after.nodes
    .filter((n) => {
      const prev = beforeMap.get(n.id);
      return prev && JSON.stringify(prev.parameters ?? {}) !== JSON.stringify(n.parameters ?? {});
    })
    .map((n) => `${n.name ?? n.id} (${n.type})`);
  return { addedNodes, removedNodes, modifiedNodes };
}

export const parseSuggestedValue = (value: string): unknown => {
  if (value === 'true') return true;
  if (value === 'false') return false;
  const number = Number(value);
  return Number.isFinite(number) ? number : value;
};

export const severityColor = (severity: string) => severity === 'Critical' ? 'red'
  : severity === 'Warning' ? 'orange' : severity === 'Pass' ? 'green' : 'blue';

export const statusColor = (status: string) => status === 'Applied' ? 'green'
  : status === 'Undone' ? 'default' : status === 'Rejected' ? 'red' : 'blue';

export const autoEvidenceColor = (status: string) => status === 'Valid' ? 'green'
  : status === 'Invalid' ? 'red' : status === 'Insufficient' ? 'orange' : 'default';

export const autoSessionColor = (status: string) => status === 'AwaitingApproval' ? 'blue'
  : status === 'Adopted' ? 'green' : status === 'Rejected' ? 'default'
    : status === 'Failed' || status === 'NoUsableCandidate' ? 'red' : 'processing';
