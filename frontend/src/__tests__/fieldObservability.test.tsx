import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { normalizeFieldObservabilityReport } from '../domain/fieldObservability';

const { apiFetch } = vi.hoisted(() => ({ apiFetch: vi.fn() }));
vi.mock('../services/apiClient', () => ({ apiFetch, readJsonResponse: (res: Response) => res.json() }));

vi.mock('@microsoft/signalr', () => {
  const connection = {
    state: 'Disconnected',
    on: vi.fn(),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    start: () => Promise.resolve(),
    stop: () => Promise.resolve()
  };
  const builder: Record<string, unknown> = {};
  builder.withUrl = () => builder;
  builder.withAutomaticReconnect = () => builder;
  builder.configureLogging = () => builder;
  builder.build = () => connection;
  return {
    HubConnectionBuilder: function HubConnectionBuilder() { return builder; },
    HubConnectionState: { Disconnected: 'Disconnected' },
    LogLevel: { Warning: 'Warning' }
  };
});

import DiagnosticsPanel from '../components/DiagnosticsPanel';

function respond(body: unknown, ok = true, status = 200) {
  return Promise.resolve({ ok, status, json: () => Promise.resolve(body) } as Response);
}

describe('FieldObservabilityReport 归一化与诊断面板容错', () => {
  beforeEach(() => {
    apiFetch.mockReset();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    vi.stubGlobal('matchMedia', vi.fn(() => ({ matches: false, addEventListener() {}, removeEventListener() {} })));
  });

  afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

  it('空对象或非法 JSON 结构返回 undefined', () => {
    expect(normalizeFieldObservabilityReport(undefined)).toBeUndefined();
    expect(normalizeFieldObservabilityReport(null)).toBeUndefined();
    expect(normalizeFieldObservabilityReport({})).toBeUndefined();
    expect(normalizeFieldObservabilityReport('bad')).toBeUndefined();
    expect(normalizeFieldObservabilityReport({ sampledAt: '2026-12-25T00:00:00Z' })).toBeUndefined();
  });

  it('旧版本宿主缺少新增字段时使用安全默认值归一化', () => {
    const legacy = normalizeFieldObservabilityReport({
      sampledAt: '2026-12-25T00:00:00Z',
      resources: { memoryBytes: 1024 * 1024 * 64 },
      quality: { falsePositivesSinceStart: 2, manualReviewsSinceStart: 1 },
    });
    expect(legacy).toBeDefined();
    expect(legacy?.resources.cpuUsagePercent).toBe(0);
    expect(legacy?.resources.memoryBytes).toBe(1024 * 1024 * 64);
    expect(legacy?.quality.falseNegativesSinceStart).toBe(0);
    expect(legacy?.recentExecutions).toEqual([]);
    expect(legacy?.signals.deviceTimeouts).toEqual({});
  });

  it('DiagnosticsPanel 收到空对象 {} 时展示局部错误提示且不白屏', async () => {
    apiFetch.mockImplementation((input?: RequestInfo | URL) => {
      const url = String(input ?? '');
      if (url.includes('diagnostics/assets')) return respond([]);
      if (url.includes('diagnostics/events')) return respond([]);
      if (url.includes('diagnostics/summary')) return respond({ total: 3, healthy: 3, degraded: 0, faulted: 0, offline: 0 });
      if (url.includes('observability/field')) return respond({});
      return respond({});
    });

    render(<DiagnosticsPanel open onClose={() => {}} />);

    expect(await screen.findByText('现场观测数据格式无效')).toBeTruthy();
    expect(screen.getByText('资产总数')).toBeTruthy();
  });

  it('DiagnosticsPanel 收到完整现代响应时正常渲染观测指标', async () => {
    apiFetch.mockImplementation((input?: RequestInfo | URL) => {
      const url = String(input ?? '');
      if (url.includes('diagnostics/assets')) return respond([]);
      if (url.includes('diagnostics/events')) return respond([]);
      if (url.includes('diagnostics/summary')) return respond({ total: 1, healthy: 1, degraded: 0, faulted: 0, offline: 0 });
      if (url.includes('diagnostics/run-counters')) return respond(undefined, false, 404);
      if (url.includes('diagnostics/node-spans')) return respond(undefined, false, 404);
      if (url.includes('diagnostics/log-level')) return respond(undefined, false, 404);
      if (url.includes('observability/field')) {
        return respond({
          sampledAt: '2026-12-25T00:00:00Z',
          runtime: { state: 'Running', cycleCount: 10 },
          lastFailure: null,
          recentExecutions: [],
          deviceReconnects: [],
          nodeDurationRanking: [],
          recipeChanges: [],
          algorithmBackends: [],
          resources: {
            memoryBytes: 128 * 1024 * 1024,
            managedHeapBytes: 32 * 1024 * 1024,
            sqliteWalBytes: 0,
            diskFreeBytes: 1024,
            cpuUsagePercent: 12.5,
          },
          quality: { falsePositivesSinceStart: 1, falseNegativesSinceStart: 2, manualReviewsSinceStart: 0 },
          signals: { deviceTimeouts: { cam1: 3 }, traceWriteFailures: { sqlite: 1 }, aiOperations: { plan: 4 } },
        });
      }
      return respond({});
    });

    render(<DiagnosticsPanel open onClose={() => {}} />);

    expect(await screen.findByText('CPU 使用率')).toBeTruthy();
    expect(screen.getByText('128')).toBeTruthy();
    expect(screen.getByText('1 / 2')).toBeTruthy();
    expect(screen.queryByText('现场观测数据格式无效')).toBeNull();
    expect(document.body.textContent).toContain('12.5%');
  });
});
