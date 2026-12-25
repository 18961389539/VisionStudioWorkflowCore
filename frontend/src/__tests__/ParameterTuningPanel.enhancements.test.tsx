import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ParameterTuningPanel from '../components/ParameterTuningPanel';
import { extractPreviewMetrics } from '../domain/tuningPreviewInsights';
import { I18nProvider } from '../i18n/provider';
import { fallbackCatalog } from '../domain/catalog';
import { jsonResponse, tuningDataset, tuningRun, tuningWorkflow } from './fixtures/tuning';

const flush = async () => { await act(async () => { for (let i = 0; i < 15; i++) await Promise.resolve(); }); };

describe('ParameterTuningPanel enhancements', () => {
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
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it('extracts disposition in extractPreviewMetrics', () => {
    const metrics = extractPreviewMetrics({
      nodeId: 'n1',
      nodeType: 'test',
      success: true,
      durationMs: 4.5,
      summary: { disposition: 'NG', qualityScore: 0.91 },
    });
    expect(metrics.disposition).toBe('NG');
    expect(metrics.qualityScore).toBe(0.91);
  });

  it('renders slider for bounded numbers, gates Apply button, steps samples, and cancels Queued validation', async () => {
    const cancelSpy = vi.fn();
    const dataset = tuningDataset('ds-1');
    const twoSampleDataset = {
      ...dataset,
      items: [
        { ...dataset.items[0], itemId: 'item-ok', displayName: 'ok-sample', expectedDisposition: 'OK', replayReady: true },
        { ...dataset.items[0], itemId: 'item-ng', displayName: 'ng-sample', expectedDisposition: 'NG', replayReady: true },
      ],
    };
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url === '/api/validation/datasets') return Promise.resolve(jsonResponse([twoSampleDataset.dataset]));
      if (url === '/api/validation/datasets/ds-1') return Promise.resolve(jsonResponse(twoSampleDataset));
      if (url === '/api/validation/datasets/ds-1/runs') {
        return Promise.resolve(jsonResponse([
          { ...tuningRun('ds-1', 'queued-run-1', 'Queued'), completedCount: 0, requestedCount: 2 },
        ]));
      }
      if (url === '/api/validation/runs/queued-run-1/cancel' && init?.method === 'POST') {
        cancelSpy();
        return Promise.resolve(jsonResponse({ ok: true }));
      }
      return Promise.resolve(jsonResponse({
        datasetId: 'ds-1',
        itemId: 'item-ok',
        sourceKind: 'TRACE',
        sourceRef: 't1',
        expectedDisposition: 'OK',
        actualDisposition: 'OK',
        classification: 'TRUE_OK',
        fullWorkflow: false,
        selectedNodeReport: { nodeId: 'thresh-1', nodeType: 'opencv.threshold', success: true, durationMs: 3.2, summary: { disposition: 'OK' } },
        replay: { runId: 'preview-1', success: true, totalDurationMs: 5, overlays: [], nodeReports: [] },
      }));
    }));

    const boundedCatalog = fallbackCatalog.map((item) => ({
      ...item,
      parameters: item.parameters.map((p) => (p.name === 'threshold' || p.name === 'width' ? { ...p, min: 0, max: 255, step: 1 } : p)),
    }));

    render(
      <I18nProvider>
        <ParameterTuningPanel
          open
          onClose={() => undefined}
          currentWorkflow={tuningWorkflow}
          catalog={boundedCatalog}
          initialNodeId={tuningWorkflow.nodes[0].id}
          prepareWorkflowChange={() => ({ apply: async () => true, cancel: () => undefined, isCurrent: () => true, isSameDocument: () => true })}
          onApplied={() => undefined}
        />
      </I18nProvider>
    );

    await flush();

    // Slider rendered for bounded number parameter
    expect(screen.getAllByRole('slider').length).toBeGreaterThan(0);

    // Apply button disabled when no unapplied changes
    const applyBtn = screen.getByRole('button', { name: '应用到设计器' }) as HTMLButtonElement;
    expect(applyBtn.disabled).toBe(true);

    // Edit parameter enables Apply with change count
    const numericInput = screen.getAllByRole('spinbutton')[0];
    fireEvent.change(numericInput, { target: { value: '140' } });
    await waitFor(() => {
      expect(screen.getByRole('button', { name: '应用到设计器 (1)' })).toBeTruthy();
    });

    // Sample stepper and NG-only filter
    expect(screen.getByText('1/2')).toBeTruthy();
    fireEvent.click(screen.getByRole('button', { name: '下一张' }));
    expect(screen.getByText('2/2')).toBeTruthy();
    fireEvent.click(screen.getByLabelText('仅看 NG'));
    expect(screen.getByText('1/1')).toBeTruthy();

    // Queued run cancellation
    await screen.findByText(/验证进度/);
    fireEvent.click(screen.getByRole('button', { name: /取\s*消/ }));
    await waitFor(() => expect(cancelSpy).toHaveBeenCalledTimes(1));

    // Collapse/expand candidates column
    fireEvent.click(screen.getByRole('button', { name: '收起候选区' }));
    expect(screen.getByRole('button', { name: '展开候选区' })).toBeTruthy();
  });
});
