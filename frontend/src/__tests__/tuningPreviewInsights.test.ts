import { describe, expect, it } from 'vitest';
import {
  PREVIEW_LATENCY_BUDGET_MS, appendPreviewHistory, createPreviewHistoryEntry, diffParameterValues,
  extractPreviewMetrics, formatMetricValue, formatQualityScore, readReportField, restoreHistoryParameters,
} from '../domain/tuningPreviewInsights';
import { tuningPreview } from './fixtures/tuning';

describe('tuningPreviewInsights', () => {
  it('extracts quality score, duration, edge points and highlight metrics from summary or outputs', () => {
    const report = {
      nodeId: 'caliper', nodeType: 'measure.caliperWidth', success: true, durationMs: 12.5,
      summary: { width: 42.125, edgePoints: 36, disposition: 'OK', qualityScore: 0.875, inlierRatio: 1 },
    };
    const metrics = extractPreviewMetrics(report as never);
    expect(metrics.success).toBe(true);
    expect(metrics.qualityScore).toBe(0.875);
    expect(metrics.edgePointCount).toBe(36);
    expect(metrics.nodeDurationMs).toBe(12.5);
    expect(metrics.keyMetrics.map((metric) => metric.key)).toEqual(expect.arrayContaining(['disposition', 'width', 'edgePoints', 'inlierRatio']));
    expect(formatQualityScore(0.875)).toBe('87.5%');

    const fromOutputs = readReportField({ nodeId: 'n', nodeType: 'x', success: true, durationMs: 1, summary: {}, outputs: { width: { type: 'Double', display: '12.5', value: 12.5 } } } as never, 'width');
    expect(fromOutputs).toBe(12.5);
  });

  it('formats parameter values compactly and diffs only changed keys', () => {
    expect(formatMetricValue(true)).toBe('true');
    expect(formatMetricValue(12.34567)).toBe('12.3457');
    expect(formatMetricValue(2048.4)).toBe('2048.4');
    expect(formatMetricValue('x'.repeat(60))).toHaveLength(34);
    expect(diffParameterValues({ threshold: 96, ro: { x: 1 } }, { threshold: 128, ro: { x: 1 }, kernel: 5 })).toEqual([
      { key: 'kernel', before: undefined, after: 5 },
      { key: 'threshold', before: 96, after: 128 },
    ]);
  });

  it('records preview history with latency budget, de-duplicates and restores parameters immutably', () => {
    const preview = tuningPreview(false);
    preview.selectedNodeReport = { ...preview.selectedNodeReport!, durationMs: 8, summary: { width: 320, qualityScore: 0.9, edgePoints: 18 } };
    const entry = createPreviewHistoryEntry({
      runId: 'run-a', at: 1000, nodeId: 'source', nodeLabel: 'Source',
      parameters: { width: 640, height: 240 }, previousParameters: { width: 320, height: 240 },
      preview, roundTripMs: PREVIEW_LATENCY_BUDGET_MS - 10,
    });
    expect(entry.budgetMet).toBe(true);
    expect(entry.qualityScore).toBe(0.9);
    expect(entry.edgePointCount).toBe(18);
    expect(entry.changes).toEqual([{ key: 'width', before: 320, after: 640 }]);
    expect(appendPreviewHistory([entry], { ...entry })).toHaveLength(1);
    const second = createPreviewHistoryEntry({ runId: 'run-b', at: 2000, nodeId: 'source', parameters: { width: 800, height: 240 }, preview, roundTripMs: 180 });
    expect(second.budgetMet).toBe(false);
    const history = appendPreviewHistory([entry], second);
    expect(history.map((item) => item.id)).toEqual(['run-b', 'run-a']);
    const nodes = [{ id: 'source', parameters: { width: 320, height: 240 } }];
    const restored = restoreHistoryParameters(nodes, entry);
    expect(restored?.[0].parameters).toEqual({ width: 640, height: 240 });
    expect(nodes[0].parameters).toEqual({ width: 320, height: 240 });
    expect(restoreHistoryParameters(nodes, { ...second, nodeId: 'missing' })).toBeUndefined();
  });
});
