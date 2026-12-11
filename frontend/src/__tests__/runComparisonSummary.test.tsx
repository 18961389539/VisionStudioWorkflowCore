import '@testing-library/jest-dom/vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import RunComparisonSummary from '../components/RunComparisonSummary';

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

beforeEach(() => {
  vi.stubGlobal('matchMedia', () => ({
    matches: false, media: '', onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  }));
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
});

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

describe('RunComparisonSummary', () => {
  it('shows duration and node deltas against the passing baseline', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => json({
      runId: 'run-2', baselineRunId: 'baseline-12345678', baselineSelection: 'LatestPassing',
      baselineAvailable: true, sameWorkflowIdentity: true, workflowHashChanged: false,
      currentDisposition: 'OK', baselineDisposition: 'OK',
      currentDurationMs: 42, baselineDurationMs: 30, durationDeltaMs: 12, durationRatio: 1.4,
      changedNodeCount: 1, statusChangedNodeCount: 0, performanceRegressionNodeCount: 1,
      nodes: [{
        nodeId: 'threshold-1', nodeType: 'image.threshold', baselineSuccess: true, currentSuccess: true,
        baselineDurationMs: 5, currentDurationMs: 9, durationDeltaMs: 4, durationRatio: 1.8,
        summaryChanged: true, summaryChangedKeys: ['count'], errorChanged: false,
        performanceStatus: 'Slow', status: 'OutputChanged'
      }]
    })));

    render(<RunComparisonSummary runId="run-2" />);

    expect(await screen.findByText('与合格基线对比')).toBeInTheDocument();
    expect(screen.getByText('基线耗时')).toBeInTheDocument();
    expect(screen.getByText('性能下降节点')).toBeInTheDocument();
    expect(screen.getByText('image.threshold')).toBeInTheDocument();
    expect(screen.getByText('+4.00')).toBeInTheDocument();
  });

  it('explains when no passing baseline exists', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => json({
      runId: 'run-1', baselineRunId: null, baselineSelection: 'None', baselineAvailable: false,
      sameWorkflowIdentity: true, workflowHashChanged: false, currentDisposition: 'OK', baselineDisposition: null,
      currentDurationMs: 12, baselineDurationMs: null, durationDeltaMs: null, durationRatio: null,
      changedNodeCount: 0, statusChangedNodeCount: 0, performanceRegressionNodeCount: 0, nodes: []
    })));

    render(<RunComparisonSummary runId="run-1" />);

    expect(await screen.findByText('还没有可对比的合格基线')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByText('正在查找合格基线并对比…')).toBeNull());
  });
});
