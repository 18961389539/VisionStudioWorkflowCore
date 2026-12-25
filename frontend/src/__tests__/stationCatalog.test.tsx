import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ProductionShell from '../editor/ProductionShell';
import ProductionPage from '../pages/production/ProductionPage';
import { I18nProvider } from '../i18n/provider';
import {
  canAccessStation,
  getCachedStations,
  loadStationsOnDemand,
  resetStationCatalogCache,
  validateStationId,
} from '../services/stationCatalog';

const mockSecurity = vi.fn<() => { enabled: boolean; user?: { role: string; username: string } }>(() => ({ enabled: false, user: undefined }));

vi.mock('../services/security', () => ({
  useSecurityAccount: () => mockSecurity(),
  SecurityAccountBadge: () => <span data-testid="security-badge">badge</span>,
}));

vi.mock('../hooks/useMonitorStream', () => ({
  useMonitorSnapshot: () => undefined,
  useMonitorConnectionState: () => ({ state: 'connected', retryAttempt: 0 }),
  reconnectMonitorStream: () => undefined,
}));

function okResponse(data: unknown): Response {
  return {
    ok: true,
    status: 200,
    headers: new Headers({ 'X-Total-Count': '0', ETag: '"etag-1"' }),
    json: async () => data,
  } as Response;
}

describe('工站按需加载、格式校验与本地缓存', () => {
  beforeEach(() => {
    resetStationCatalogCache();
    window.localStorage.clear();
    mockSecurity.mockReturnValue({ enabled: false, user: undefined });
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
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
    window.localStorage.clear();
  });

  it('校验 stationId 格式与权限，拒绝非法路径透传', () => {
    expect(validateStationId('line-a')).toBe('line-a');
    expect(validateStationId('station_01.main')).toBe('station_01.main');
    expect(validateStationId('../etc/passwd')).toBeUndefined();
    expect(validateStationId('line/a')).toBeUndefined();
    expect(validateStationId('<script>')).toBeUndefined();
    expect(validateStationId('')).toBeUndefined();
    expect(validateStationId('undefined')).toBeUndefined();

    expect(canAccessStation('line-a', { role: 'Operator' }, true)).toBe(true);
    expect(canAccessStation('../bad', { role: 'Administrator' }, true)).toBe(false);
    expect(canAccessStation('line-a', undefined, true)).toBe(false);
  });

  it('看板模式不请求工站列表，生产模式初始化不主动请求，打开选择器时按需加载且不重复请求', async () => {
    const stationCalls: string[] = [];
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/production/stations')) {
        stationCalls.push(url);
        return Promise.resolve(okResponse([
          { stationId: 'line-a', displayName: 'A线工位' },
          { stationId: 'line-b', displayName: 'B线工位' },
        ]));
      }
      if (url.includes('/api/production/status')) {
        return Promise.resolve(okResponse({
          state: 'Stopped',
          productionLocked: false,
          cycleCount: 0,
          okCount: 0,
          ngCount: 0,
          errorCount: 0,
          consecutiveFailures: 0,
          watchdogTrips: 0,
          lastDurationMs: 0,
        }));
      }
      if (url.includes('/api/alarms/summary')) {
        return Promise.resolve(okResponse({ activeCount: 0, criticalCount: 0, latestActiveMessage: null, pendingCount: 0 }));
      }
      if (url.includes('/api/jobs') || url.includes('/api/alarms')) {
        return Promise.resolve(okResponse([]));
      }
      return Promise.resolve(okResponse({}));
    }));

    // 1. 看板模式不请求工站列表
    render(
      <I18nProvider>
        <ProductionShell runtimeOnly initialView="operator" stationId="line-a" kiosk />
      </I18nProvider>
    );
    await waitFor(() => expect(screen.getByText('line-a')).toBeTruthy());
    expect(stationCalls).toHaveLength(0);
    cleanup();

    // 2. 非看板模式初始化不请求工站列表；打开选择器后按需请求一次并缓存
    render(
      <I18nProvider>
        <ProductionShell runtimeOnly initialView="operator" stationId="line-a" kiosk={false} />
      </I18nProvider>
    );
    await waitFor(() => expect(screen.getByText('生产运行界面')).toBeTruthy());
    expect(stationCalls).toHaveLength(0);

    const select = screen.getByRole('combobox', { name: '工位' });
    fireEvent.mouseDown(select);
    await waitFor(() => expect(stationCalls).toHaveLength(1));
    await waitFor(() => expect(screen.getByText('B线工位')).toBeTruthy());

    // 切换工位或再次打开不会重复请求
    fireEvent.click(screen.getByText('B线工位'));
    fireEvent.mouseDown(select);
    await loadStationsOnDemand();
    expect(stationCalls).toHaveLength(1);
  });

  it('断网/接口失败时读取本地缓存，且无效 stationId 不会被透传到后端', async () => {
    window.localStorage.setItem(
      'visionstudio.production-stations',
      JSON.stringify([{ id: 'line-cached', name: '缓存工位' }]),
    );
    expect(getCachedStations()).toEqual([{ id: 'line-cached', name: '缓存工位' }]);

    const requestedUrls: string[] = [];
    vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      requestedUrls.push(url);
      if (url.includes('/api/production/stations')) {
        return Promise.reject(new Error('network offline'));
      }
      return Promise.resolve(okResponse({}));
    }));

    render(
      <I18nProvider>
        <ProductionPage stationId="../invalid-station" />
      </I18nProvider>
    );

    await waitFor(() => expect(requestedUrls.some((u) => u.includes('/api/production/'))).toBe(true));
    // 无效 stationId 不得出现在任何后端请求 URL 中
    expect(requestedUrls.some((u) => u.includes('invalid-station'))).toBe(false);
    // 断网时本地缓存仍然可用
    expect(await loadStationsOnDemand()).toEqual([{ id: 'line-cached', name: '缓存工位' }]);
  });
});
