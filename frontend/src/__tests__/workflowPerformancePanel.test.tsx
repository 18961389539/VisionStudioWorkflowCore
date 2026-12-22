import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { WorkflowPerformancePanel } from '../components/WorkflowPerformancePanel';
import type { WorkflowPerformanceReportView } from '../domain/workflowPerformanceView';

const report = (): WorkflowPerformanceReportView => ({
  sampleCount: 60,
  nodeCount: 3,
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
  parallelLevels: [['cam'], ['match', 'ai']],
  memoryTrend: [
    { nodeId: 'cam', avgMemoryBytes: 1024, cumulativeMemoryBytes: 1024 },
    { nodeId: 'match', avgMemoryBytes: 2048, cumulativeMemoryBytes: 3072 },
  ],
  cycleTargetMs: 80,
  cycleOverTarget: true,
  suggestions: [
    { code: 'bottleneck', severity: 'warning', nodeId: 'match', message: '节点 match 是主要瓶颈' },
    { code: 'cycle-over', severity: 'critical', nodeId: null, message: '平均节拍超过目标' },
  ],
});

describe('WorkflowPerformancePanel', () => {
  it('renders cycle alert, ranking table, timeline and suggestions', () => {
    render(<WorkflowPerformancePanel report={report()} />);

    expect(screen.getByText('节拍超限')).toBeTruthy();
    expect(screen.getByText('节点耗时排行榜（Avg / P95 / P99 / 占比）')).toBeTruthy();
    expect(screen.getAllByText('match.template').length).toBeGreaterThan(0);
    expect(screen.getByText('执行时间轴')).toBeTruthy();
    expect(screen.getByText('关键路径与并行分支')).toBeTruthy();
    expect(screen.getByText('优化建议')).toBeTruthy();
    expect(screen.getByText('节点 match 是主要瓶颈')).toBeTruthy();
  });
});