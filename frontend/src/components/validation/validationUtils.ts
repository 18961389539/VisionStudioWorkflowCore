import type { ValidationResultRecord } from '../../domain/types';

export type WorkflowJsonCheck = {
  valid: boolean;
  formatted?: string;
  error?: string;
};

export function validateWorkflowJson(raw: string): WorkflowJsonCheck {
  const trimmed = raw.trim();
  if (!trimmed) return { valid: true };
  try {
    const parsed: unknown = JSON.parse(trimmed);
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
      return { valid: false, error: 'Workflow JSON must be an object' };
    }
    return { valid: true, formatted: JSON.stringify(parsed, null, 2) };
  } catch (error) {
    return { valid: false, error: error instanceof Error ? error.message : 'Invalid JSON' };
  }
}

export type FailedNodeStat = { nodeId: string; count: number };

export function summarizeFailedNodes(results: ValidationResultRecord[]): FailedNodeStat[] {
  const counts = new Map<string, number>();
  for (const row of results) {
    for (const nodeId of row.failedNodeIds ?? []) {
      counts.set(nodeId, (counts.get(nodeId) ?? 0) + 1);
    }
  }
  return Array.from(counts.entries())
    .map(([nodeId, count]) => ({ nodeId, count }))
    .sort((a, b) => b.count - a.count || a.nodeId.localeCompare(b.nodeId));
}

function escapeCsvCell(value: string): string {
  if (/[",\n\r]/.test(value)) {
    return `"${value.replace(/"/g, '""')}"`;
  }
  return value;
}

export function buildValidationResultsCsv(results: ValidationResultRecord[]): string {
  const header = ['itemId', 'sourceKind', 'sourceRef', 'expectedDisposition', 'actualDisposition', 'classification', 'durationMs', 'failedNodeIds', 'error'];
  const lines = [header.join(',')];
  for (const row of results) {
    lines.push([
      row.itemId,
      row.sourceKind,
      row.sourceRef,
      row.expectedDisposition,
      row.actualDisposition,
      row.classification,
      row.durationMs.toFixed(2),
      (row.failedNodeIds ?? []).join(';'),
      row.error ?? '',
    ].map((cell) => escapeCsvCell(String(cell))).join(','));
  }
  return `\uFEFF${lines.join('\r\n')}`;
}

export type AbDiffKind = 'regression' | 'fixed' | 'bothWrong';

export type AbSampleDiffItem = {
  itemId: string;
  sourceKind: 'TRACE' | 'MEDIA';
  sourceRef: string;
  expectedDisposition: string;
  baselineClassification: string;
  candidateClassification: string;
  diffKind: AbDiffKind;
  candidateReplayRunId?: string | null;
};

function isCorrectClassification(classification: string): boolean {
  return classification === 'TRUE_OK' || classification === 'TRUE_NG';
}

export function computeAbSampleDiff(
  baselineResults: ValidationResultRecord[],
  candidateResults: ValidationResultRecord[]
): AbSampleDiffItem[] {
  const baselineByItem = new Map(baselineResults.map((row) => [row.itemId, row]));
  const diffs: AbSampleDiffItem[] = [];
  for (const cand of candidateResults) {
    const base = baselineByItem.get(cand.itemId);
    if (!base) continue;
    const baseOk = isCorrectClassification(base.classification);
    const candOk = isCorrectClassification(cand.classification);
    if (baseOk && candOk) continue;
    const diffKind: AbDiffKind = baseOk && !candOk
      ? 'regression'
      : !baseOk && candOk
        ? 'fixed'
        : 'bothWrong';
    diffs.push({
      itemId: cand.itemId,
      sourceKind: cand.sourceKind,
      sourceRef: cand.sourceRef,
      expectedDisposition: cand.expectedDisposition,
      baselineClassification: base.classification,
      candidateClassification: cand.classification,
      diffKind,
      candidateReplayRunId: cand.replayRunId,
    });
  }
  return diffs;
}
