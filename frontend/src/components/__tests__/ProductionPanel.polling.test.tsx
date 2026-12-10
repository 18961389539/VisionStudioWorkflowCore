import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ProductionPanel from '../ProductionPanel';
import { defaultProductionConfig } from '../../domain/productionConfig';

// 生产状态由 /hubs/monitor 推送；本文件只验证轮询兜底与失败降级（2026-11-13 起 10 s）。
vi.mock('../../hooks/useMonitorStream', () => ({ useMonitorSnapshot: () => undefined }));

function okResponse(data: unknown): Response {
  return { ok: true, status: 200, headers: new Headers({ 'X-Total-Count': '0', ETag: '"config-test"' }), json: async () => data } as Response;
}

const emptyAlarmSummary = { activeCount: 0, criticalCount: 0, latestActiveMessage: null, pendingCount: 0 };

function failedResponse(status: number, body: unknown = {}): Response {
  return { ok: false, status, json: async () => body } as Response;
}

const statusBody = { state: 'Stopped', productionLocked: false, cycleCount: 0, okCount: 0, ngCount: 0,
  errorCount: 0, consecutiveFailures: 0, watchdogTrips: 0, lastDurationMs: 0 };

/**
 * R04 回归（2026-10-11 复审报告）：生产界面此前把 HTTP 失败当作刷新成功——四个接口只在
 * response.ok 时更新数据，随后**无条件**更新 lastUpdatedAt 并清 stale，于是 503/401/500 时
 * 旧产量/运行状态仍显示"数据更新于当前时间"。维护/待重启期间可稳定触发全部 503。
 */
describe('ProductionPanel polling (R04)', () => {
  beforeEach(() => {
    // antd 的 Table/Tabs 需要 ResizeObserver（jsdom 不实现）。
    vi.stubGlobal('ResizeObserver', class {
      observe() { /* noop */ }
      unobserve() { /* noop */ }
      disconnect() { /* noop */ }
    });
    Object.defineProperty(window, 'matchMedia', {
      configurable: true,
      value: vi.fn(() => ({
        matches: false, media: '', onchange: null,
        addListener: vi.fn(), removeListener: vi.fn(),
        addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
      }))
    });
  });
  afterEach(() => {
    // 显式卸载：同一文件内多次 render 时 body 断言不能被上一个测试的 DOM 污染。
    cleanup();
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  const flush = async () => {
    await act(async () => {
      for (let i = 0; i < 6; i++) await Promise.resolve();
    });
  };

  it('marks the panel stale when the status endpoint starts failing (instead of showing current time)', async () => {
    vi.useFakeTimers();
    let statusCalls = 0;
    vi.stubGlobal('fetch', vi.fn((url: string) => {
      if (url.includes('/api/production/status')) {
        statusCalls++;
        return Promise.resolve(statusCalls === 1 ? okResponse(statusBody) : failedResponse(503, { detail: 'Restart required', code: 'restart_required' }));
      }
      if (url.includes('/api/production/device-actions/pending')) return Promise.resolve(failedResponse(204));
      if (url.endsWith('/api/alarms/summary')) return Promise.resolve(okResponse(emptyAlarmSummary));
      if (url.includes('/api/jobs') || url.includes('/api/alarms')) return Promise.resolve(okResponse([]));
      return Promise.resolve(okResponse({}));
    }));

    render(<ProductionPanel open onClose={() => undefined} embedded />);
    await flush();
    expect(screen.getByText(/数据更新于/)).toBeTruthy();

    // 第二次轮询返回 503：必须显示"数据已过期"并给出最后成功时间，绝不能再显示"数据更新于当前时间"。
    await act(async () => { vi.advanceTimersByTime(10_100); });
    await flush();
    const header = screen.getByText(/数据已过期|数据更新于/).textContent ?? '';
    expect(header).toContain('数据已过期');
    expect(header).toContain('最后成功更新');
    expect(statusCalls).toBeGreaterThanOrEqual(2);
  });

  it('keeps a healthy slow response alive instead of cancelling it every tick (F04)', async () => {
    vi.useFakeTimers();
    let resolveFirst: ((response: Response) => void) | undefined;
    let statusCalls = 0;
    vi.stubGlobal('fetch', vi.fn((url: string) => {
      if (url.includes('/api/production/status')) {
        statusCalls++;
        if (statusCalls === 1) return new Promise<Response>((resolve) => { resolveFirst = resolve; });
        return Promise.resolve(okResponse(statusBody));
      }
      if (url.endsWith('/api/alarms/summary')) return Promise.resolve(okResponse(emptyAlarmSummary));
      if (url.includes('/api/jobs') || url.includes('/api/alarms')) return Promise.resolve(okResponse([]));
      return Promise.resolve(okResponse({}));
    }));

    render(<ProductionPanel open onClose={() => undefined} embedded />);
    // 慢但健康的响应（3 秒 < 10 秒轮询间隔）：在途期间跳过 tick，绝不取消上一次请求。
    await act(async () => { vi.advanceTimersByTime(3000); });
    expect(statusCalls).toBe(1);

    await act(async () => { resolveFirst?.(okResponse(statusBody)); await Promise.resolve(); });
    await flush();
    expect(document.body.textContent).toContain('数据更新于'); // 慢响应最终显示为新鲜数据

    await act(async () => { vi.advanceTimersByTime(10_100); });
    await flush();
    expect(statusCalls).toBeGreaterThanOrEqual(2); // 完成后下一轮正常开始
  });

  it('never claims fresh data while the very first status request is failing', async () => {
    vi.useFakeTimers();
    vi.stubGlobal('fetch', vi.fn((url: string) => {
      if (url.includes('/api/production/status')) return Promise.resolve(failedResponse(401, { detail: 'session expired' }));
      if (url.includes('/api/production/device-actions/pending')) return Promise.resolve(failedResponse(204));
      if (url.endsWith('/api/alarms/summary')) return Promise.resolve(okResponse(emptyAlarmSummary));
      if (url.includes('/api/jobs') || url.includes('/api/alarms')) return Promise.resolve(okResponse([]));
      return Promise.resolve(okResponse({}));
    }));

    render(<ProductionPanel open onClose={() => undefined} embedded />);
    await flush();
    const text = document.body.textContent ?? '';
    expect(text).toContain('数据已过期');
    expect(text).not.toContain('数据更新于');
  });

  it('reads and controls the station selected by the operator URL', async () => {
    const urls: string[] = [];
    const running = { ...statusBody, state: 'Running', productionLocked: true };
    const stopped = { ...statusBody, state: 'Stopped', productionLocked: false };
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      urls.push(`${init?.method ?? 'GET'} ${url}`);
      if (url.includes('/api/production/runtimes/station-b/status')) return Promise.resolve(okResponse(running));
      if (url.includes('/api/production/runtimes/station-b/config')) return Promise.resolve(okResponse(defaultProductionConfig));
      if (url.includes('/api/production/runtimes/station-b/device-actions/pending')) return Promise.resolve(failedResponse(204));
      if (url.includes('/api/alarms/summary?stationId=station-b')) return Promise.resolve(okResponse(emptyAlarmSummary));
      if (url.includes('/api/alarms?') && url.includes('stationId=station-b')) return Promise.resolve(okResponse([]));
      if (url.includes('/api/jobs')) return Promise.resolve(okResponse([]));
      if (url.includes('/api/production/runtimes/station-b/stop')) return Promise.resolve(okResponse(stopped));
      return Promise.resolve(okResponse({}));
    }));

    render(<ProductionPanel open onClose={() => undefined} embedded stationId="station-b" />);
    await waitFor(() => expect(urls.some(url => url.includes('/api/production/runtimes/station-b/status'))).toBe(true));
    expect(urls.some(url => url.includes('/api/production/runtimes/station-b/config'))).toBe(true);
    expect(urls.some(url => url.includes('/api/alarms/summary?stationId=station-b'))).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: /停.*止/ }));
    await waitFor(() => expect(screen.getAllByRole('button', { name: /停.*止/ })).toHaveLength(2));
    fireEvent.click(screen.getAllByRole('button', { name: /停.*止/ })[1]!);
    await waitFor(() => expect(urls.some(url => url.startsWith('POST /api/production/runtimes/station-b/stop'))).toBe(true));
  });

  it('renders headerActions inside the embedded runtime header and hides them in kiosk mode', async () => {
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/production/status')) return Promise.resolve(okResponse(statusBody));
      if (url.includes('/api/production/config')) return Promise.resolve(okResponse(defaultProductionConfig));
      if (url.endsWith('/api/alarms/summary')) return Promise.resolve(okResponse(emptyAlarmSummary));
      return Promise.resolve(okResponse([]));
    }));

    const { rerender } = render(
      <ProductionPanel open onClose={() => undefined} embedded headerActions={<button type="button">诊断入口</button>} />
    );
    await flush();
    const header = document.querySelector('.runtime-only-header');
    expect(header).toBeTruthy();
    expect(header?.textContent).toContain('VisionStudio · 生产运行');
    expect(screen.getByRole('button', { name: '诊断入口' })).toBeTruthy();

    rerender(
      <ProductionPanel open onClose={() => undefined} embedded kiosk headerActions={<button type="button">诊断入口</button>} />
    );
    expect(document.querySelector('.runtime-only-header')).toBeNull();
    expect(screen.queryByRole('button', { name: '诊断入口' })).toBeNull();
  });
});
