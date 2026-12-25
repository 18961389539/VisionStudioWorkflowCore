import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import DatasetValidationPanel from '../components/DatasetValidationPanel';
import {
  buildValidationResultsCsv,
  computeAbSampleDiff,
  summarizeFailedNodes,
  validateWorkflowJson,
} from '../components/validation/validationUtils';
import { I18nProvider } from '../i18n/provider';

function okResponse(data: unknown): Response {
  return {
    ok: true,
    status: 200,
    headers: new Headers(),
    json: async () => data,
  } as Response;
}

function failedResponse(status: number, body: unknown = {}): Response {
  return {
    ok: false,
    status,
    headers: new Headers(),
    json: async () => body,
  } as Response;
}

describe('validationUtils', () => {
  it('validates and formats workflow JSON', () => {
    expect(validateWorkflowJson('')).toEqual({ valid: true });
    expect(validateWorkflowJson('{"a":1}')).toEqual({ valid: true, formatted: '{\n  "a": 1\n}' });
    expect(validateWorkflowJson('[1,2]').valid).toBe(false);
    expect(validateWorkflowJson('{bad').valid).toBe(false);
  });

  it('summarizes failed nodes, exports CSV, and computes A/B sample diff', () => {
    const base = [
      { runId: 'r1', itemId: 'i1', sourceKind: 'TRACE' as const, sourceRef: 't1', expectedDisposition: 'OK', actualDisposition: 'OK', classification: 'TRUE_OK', success: true, durationMs: 10, failedNodeIds: [], completedAt: '2026-12-25T00:00:00Z' },
      { runId: 'r1', itemId: 'i2', sourceKind: 'TRACE' as const, sourceRef: 't2', expectedDisposition: 'NG', actualDisposition: 'OK', classification: 'FALSE_OK', success: false, durationMs: 12, failedNodeIds: ['n1'], completedAt: '2026-12-25T00:00:00Z' },
    ];
    const cand = [
      { runId: 'r2', itemId: 'i1', sourceKind: 'TRACE' as const, sourceRef: 't1', expectedDisposition: 'OK', actualDisposition: 'NG', classification: 'FALSE_NG', success: false, durationMs: 11, failedNodeIds: ['n2'], error: 'mismatch', completedAt: '2026-12-25T00:01:00Z' },
      { runId: 'r2', itemId: 'i2', sourceKind: 'TRACE' as const, sourceRef: 't2', expectedDisposition: 'NG', actualDisposition: 'NG', classification: 'TRUE_NG', success: true, durationMs: 9, failedNodeIds: [], completedAt: '2026-12-25T00:01:00Z' },
    ];
    expect(summarizeFailedNodes(cand)).toEqual([{ nodeId: 'n2', count: 1 }]);
    const csv = buildValidationResultsCsv(cand);
    expect(csv).toContain('itemId,sourceKind,sourceRef');
    expect(csv).toContain('FALSE_NG');
    expect(computeAbSampleDiff(base, cand)).toEqual([
      expect.objectContaining({ itemId: 'i1', diffKind: 'regression' }),
      expect.objectContaining({ itemId: 'i2', diffKind: 'fixed' }),
    ]);
  });
});

describe('DatasetValidationPanel enhancements', () => {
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
  });

  it('keeps trace load error isolated, allows cancelling Queued runs, validates JSON, and toggles sources sidebar', async () => {
    const cancelSpy = vi.fn();
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
      if (url.endsWith('/api/validation/datasets')) {
        return Promise.resolve(okResponse([
          { id: 'ds-1', name: '产线回归集', itemCount: 1, description: 'test', topologyHash: 'abcdef1234567890' },
        ]));
      }
      if (url.includes('/api/traces')) {
        return Promise.resolve(failedResponse(500, { detail: 'Traces unavailable' }));
      }
      if (url.includes('/api/media/items')) {
        return Promise.resolve(okResponse([
          { relativePath: 'ok/a.png', name: 'a.png', label: 'OK' },
          { relativePath: 'ng/b.png', name: 'b.png', label: 'NG' },
        ]));
      }
      if (url.endsWith('/api/validation/datasets/ds-1')) {
        return Promise.resolve(okResponse({
          dataset: { id: 'ds-1', name: '产线回归集', itemCount: 1, description: 'test', topologyHash: 'abcdef1234567890' },
          items: [
            {
              itemId: 'item-1',
              datasetId: 'ds-1',
              sourceKind: 'MEDIA',
              sourceRef: 'ok/a.png',
              expectedDisposition: 'OK',
              sortOrder: 1,
              addedAt: '2026-12-25T00:00:00Z',
              sourceDisposition: 'OK',
              displayName: 'a.png',
              replayReady: true,
            },
          ],
        }));
      }
      if (url.endsWith('/api/validation/datasets/ds-1/runs')) {
        return Promise.resolve(okResponse([
          {
            runId: 'run-queued-1',
            datasetId: 'ds-1',
            status: 'Queued',
            sourceWorkflowRunId: '',
            workflowHash: 'h1',
            requestedCount: 1,
            completedCount: 0,
            startedAt: '2026-12-25T00:00:00Z',
            cancelRequested: false,
          },
        ]));
      }
      if (url.includes('/api/validation/runs/run-queued-1/cancel') && init?.method === 'POST') {
        cancelSpy();
        return Promise.resolve(okResponse({ ok: true }));
      }
      if (url.includes('/api/validation/runs/run-queued-1')) {
        return Promise.resolve(okResponse({
          runId: 'run-queued-1',
          datasetId: 'ds-1',
          status: 'Queued',
          sourceWorkflowRunId: '',
          workflowHash: 'h1',
          requestedCount: 1,
          completedCount: 0,
          startedAt: '2026-12-25T00:00:00Z',
          cancelRequested: false,
          results: [],
        }));
      }
      return Promise.resolve(okResponse({}));
    }));

    render(
      <I18nProvider>
        <DatasetValidationPanel open onClose={() => undefined} />
      </I18nProvider>
    );

    await waitFor(() => {
      expect(screen.getByText('验证数据加载失败')).toBeTruthy();
    });
    expect(screen.getByText(/Traces unavailable/)).toBeTruthy();
    expect(screen.getByText('已加入')).toBeTruthy();

    const cancelBtn = await screen.findByRole('button', { name: /取\s*消/ });
    fireEvent.click(cancelBtn);
    expect(cancelSpy).toHaveBeenCalledTimes(1);

    const textarea = screen.getByPlaceholderText(/加载来源工作流后/);
    fireEvent.change(textarea, { target: { value: '{invalid' } });
    expect(await screen.findByText('工作流 JSON 语法有误')).toBeTruthy();
    const runBtn = screen.getByRole('button', { name: '运行数据集验证' }) as HTMLButtonElement;
    expect(runBtn.disabled).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: '收起来源栏' }));
    expect(screen.getByRole('button', { name: '展开来源栏' })).toBeTruthy();
  });
});
