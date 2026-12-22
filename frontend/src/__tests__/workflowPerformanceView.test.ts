import { describe, expect, it } from 'vitest';
import {
  buildComparisonRows,
  buildRanking,
  buildTimeline,
  cycleAlert,
  formatMs,
  isParallelOpportunity,
  severityColor,
  type WorkflowPerformanceReportView,
} from '../domain/workflowPerformanceView';

const report = (): WorkflowPerformanceReportView => ({
  sampleCount: 60,
  nodeCount: 4,
  totalAvgMs: 100,
  totalCpuMs: 60,
  totalGpuMs: 40,
  totalAvgMemoryBytes: 4096,
  nodes: [
    { nodeId: 'cam', nodeType: 'camera.acquire', samples: 20, avgMs: 12, p95Ms: 15, p99Ms: 18, maxMs: 20, sharePct: 12, heatLevel: 1, cpuMs: 12, gpuMs: 0 },
    { nodeId: 'match', nodeType: 'match.template', samples: 20, avgMs: 48, p95Ms: 55, p99Ms: 62, maxMs: 70, sharePct: 48, heatLevel: 4, cpuMs: 0, gpuMs: 48 },
    { nodeId: 'ai', nodeType: 'inference.detection', samples: 20, avgMs: 40, p95Ms: 46, p99Ms: 52, maxMs: 60, sharePct: 40, heatLevel: 3, cpuMs: 0, gpuMs: 40 },
  ],
  criticalPath: ['cam', 'match'],
  timeline: ['cam', 'match', 'ai'],
  cycleTargetMs: 80,
  cycleOverTarget: true,
});

describe('workflowPerformanceView', () => {
  it('orders ranking by average duration and scales bars to the slowest node', () => {
    const rows = buildRanking(report());
    expect(rows.map((row) => row.nodeId)).toEqual(['match', 'ai', 'cam']);
    expect(rows[0].barPct).toBe(100); // match 最慢
    expect(rows[1].barPct).toBe(Math.round((40 / 48) * 100));
  });

  it('builds a cumulative timeline in execution order', () => {
    const segments = buildTimeline(report());
    expect(segments.map((segment) => segment.nodeId)).toEqual(['cam', 'match', 'ai']);
    expect(segments[0]).toMatchObject({ startMs: 0, endMs: 12 });
    expect(segments[1]).toMatchObject({ startMs: 12, endMs: 60 });
    expect(segments[2].endMs).toBe(100);
    const totalWidth = segments.reduce((sum, segment) => sum + segment.widthPct, 0);
    expect(totalWidth).toBeCloseTo(100, 5);
  });

  it('reports cycle overrun with a readable message', () => {
    const alert = cycleAlert(report());
    expect(alert.over).toBe(true);
    expect(alert.message).toContain('超过目标');

    const within = cycleAlert({ ...report(), cycleOverTarget: false });
    expect(within.over).toBe(false);
    expect(within.message).toBe('');
  });

  it('marks slower/faster directions and sorts by absolute delta', () => {
    const rows = buildComparisonRows({
      beforeTotalAvgMs: 100,
      afterTotalAvgMs: 120,
      deltaMs: 20,
      deltaPct: 20,
      nodes: [
        { nodeId: 'a', nodeType: 'x', beforeAvgMs: 10, afterAvgMs: 12, deltaMs: 2, deltaPct: 20 },
        { nodeId: 'b', nodeType: 'y', beforeAvgMs: 30, afterAvgMs: 20, deltaMs: -10, deltaPct: -33.3 },
      ],
    });
    expect(rows[0].nodeId).toBe('b'); // 绝对变化更大
    expect(rows[0].direction).toBe('faster');
    expect(rows[1].direction).toBe('slower');
  });

  it('flags off-critical-path nodes as parallel opportunities and maps severity colors', () => {
    const r = report();
    expect(isParallelOpportunity('ai', r)).toBe(true);
    expect(isParallelOpportunity('match', r)).toBe(false);
    expect(severityColor('critical')).toBe('red');
    expect(severityColor('warning')).toBe('orange');
    expect(formatMs(12.345)).toBe('12.35 ms');
  });
});