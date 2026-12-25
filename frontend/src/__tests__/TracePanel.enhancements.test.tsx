import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import TracePanel from '../components/TracePanel';
import { I18nProvider } from '../i18n/provider';

const mockReload = vi.fn();
const mockQueryState = {
  data: {
    total: 2,
    items: [
      {
        runId: 'run-ng-1',
        workflowId: 'wf-1',
        workflowName: 'DefectCheck',
        workflowHash: 'hash123',
        source: 'Production',
        executionStatus: 'Completed',
        disposition: 'NG',
        errorCode: null,
        totalDurationMs: 12.5,
        startedAt: '2026-12-25T10:00:00Z',
        hasPreview: true,
        hasReplayInput: true,
        hasReplayFrameSet: false,
        nodeCount: 1,
        overlayCount: 0,
        nodeReports: [
          { nodeId: 'n-defect', nodeType: 'defect.scratch', phase: 'Run', success: false, durationMs: 8.2, summary: {}, error: 'Threshold exceeded' },
        ],
      },
      {
        runId: 'run-ok-2',
        workflowId: 'wf-1',
        workflowName: 'DefectCheck',
        workflowHash: 'hash123',
        source: 'Production',
        executionStatus: 'Completed',
        disposition: 'OK',
        errorCode: null,
        totalDurationMs: 9.1,
        startedAt: '2026-12-25T09:55:00Z',
        hasPreview: false,
        hasReplayInput: false,
        hasReplayFrameSet: false,
        nodeCount: 1,
        overlayCount: 0,
        nodeReports: [],
      },
    ],
  },
  stats: { total: 2, ok: 1, ng: 1, review: 0, errors: 0, averageDurationMs: 10.8 },
  storage: null,
  error: undefined,
  warnings: [],
  loading: false,
  stale: false,
  rangeDescription: 'Today',
  loadedAt: new Date('2026-12-25T10:01:00Z'),
  reload: mockReload,
};

vi.mock('../hooks/useTraceQuery', () => ({
  useTraceQuery: () => mockQueryState,
}));

vi.mock('../components/StoragePanel', () => ({ default: () => null }));
vi.mock('../components/ReplayDebuggerPanel', () => ({
  default: ({ open, initialNodeId }: { open: boolean; initialNodeId?: string }) =>
    open ? <div data-testid="replay-modal">{initialNodeId ?? 'all'}</div> : null,
}));
vi.mock('../components/RunObservabilityPanel', () => ({ default: () => null }));
vi.mock('../components/TraceAnalysisPanel', () => ({ default: () => null }));
vi.mock('../components/InvestigationPanel', () => ({ default: () => null }));

describe('TracePanel enhancements', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class {
      observe() { /* noop */ }
      unobserve() { /* noop */ }
      disconnect() { /* noop */ }
    });
    Object.defineProperty(window, 'matchMedia', {
      configurable: true,
      value: vi.fn(() => ({
        matches: false,
        media: '',
        onchange: null,
        addListener: vi.fn(),
        removeListener: vi.fn(),
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
        dispatchEvent: vi.fn(),
      })),
    });
    mockReload.mockReset();
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  it('stabilizes preview URL across rerenders, supports node-level replay, replayable filter, and links to FailureAnalysisCenter', async () => {
    vi.stubGlobal('fetch', vi.fn(() =>
      Promise.resolve({ ok: true, status: 200, json: async () => ({}) } as Response)
    ));
    const openFailureAnalysis = vi.fn();

    render(
      <I18nProvider>
        <TracePanel open onClose={() => undefined} onOpenFailureAnalysis={openFailureAnalysis} />
      </I18nProvider>
    );

    const previewImg = document.querySelector('img.trace-preview') as HTMLImageElement;
    expect(previewImg).not.toBeNull();
    const initialSrc = previewImg.getAttribute('src');

    fireEvent.click(screen.getByLabelText('仅看可回放'));
    expect(screen.queryByText('run-ok-2')).toBeNull();
    expect((document.querySelector('img.trace-preview') as HTMLImageElement).getAttribute('src')).toBe(initialSrc);

    expect(screen.getByText('Threshold exceeded')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '回放' }));
    expect(screen.getByTestId('replay-modal').textContent).toBe('n-defect');

    fireEvent.click(screen.getByRole('button', { name: '标记合格' }));
    const linkBtn = await screen.findByRole('button', { name: '前往失败分析中心' });
    fireEvent.click(linkBtn);
    await waitFor(() => expect(openFailureAnalysis).toHaveBeenCalledTimes(1));
  });
});
