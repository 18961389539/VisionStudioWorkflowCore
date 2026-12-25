import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ProductionShell from '../editor/ProductionShell';
import { I18nProvider } from '../i18n/provider';
import { resetStationCatalogCache } from '../services/stationCatalog';

const mockSecurity = vi.fn<() => { enabled: boolean; user?: { role: string; username: string } }>(() => ({ enabled: false, user: undefined }));

vi.mock('../services/security', () => ({
  useSecurityAccount: () => mockSecurity(),
  SecurityAccountBadge: () => <span data-testid="security-badge">badge</span>,
}));

vi.mock('../hooks/useMonitorStream', () => ({ useMonitorSnapshot: () => undefined }));

function okResponse(data: unknown): Response {
  return {
    ok: true,
    status: 200,
    headers: new Headers({ 'X-Total-Count': '0', ETag: '"etag-1"' }),
    json: async () => data,
  } as Response;
}

describe('ProductionShell', () => {
  beforeEach(() => {
    resetStationCatalogCache();
    window.localStorage.removeItem('visionstudio.production-stations');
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
    mockSecurity.mockReturnValue({ enabled: false, user: undefined });
    window.history.replaceState(null, '', '/?view=operator');
    vi.stubGlobal('fetch', vi.fn((url: string) => {
      if (url.includes('/api/production/stations')) {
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
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
    window.history.replaceState(null, '', '/');
  });

  it('hides admin controls in runtimeOnly mode when security is disabled and navigates without reload', async () => {
    const pushSpy = vi.spyOn(window.history, 'pushState');
    render(
      <I18nProvider>
        <ProductionShell runtimeOnly initialView="operator" stationId="line-a" kiosk={false} />
      </I18nProvider>
    );

    await waitFor(() => {
      expect(screen.getByText('生产运行界面')).toBeTruthy();
    });
    expect(screen.queryByText('安全管理')).toBeNull();
    expect(screen.queryByText('存储与备份')).toBeNull();
    expect(screen.getByRole('button', { name: /诊\s*断/ })).toBeTruthy();

    fireEvent.click(screen.getByRole('tab', { name: '多工位' }));
    expect(window.location.search).toContain('view=stations');

    fireEvent.click(screen.getByText('生产运行界面'));
    expect(pushSpy).toHaveBeenCalled();
    expect(window.location.search).toContain('view=production');
    expect(window.location.search).toContain('stationId=line-a');
    pushSpy.mockRestore();
  });

  it('hides deliveries tab in runtimeOnly mode even for engineers', async () => {
    mockSecurity.mockReturnValue({ enabled: true, user: { role: 'Engineer', username: 'eng' } });
    render(
      <I18nProvider>
        <ProductionShell runtimeOnly initialView="operator" stationId="line-a" kiosk={false} />
      </I18nProvider>
    );

    await waitFor(() => {
      expect(screen.getByRole('tab', { name: '多工位' })).toBeTruthy();
    });
    expect(screen.queryByRole('tab', { name: '配方收件箱' })).toBeNull();
    expect(screen.queryByText('安全管理')).toBeNull();
  });

  it('renders localized English labels and kiosk read-only status strip without fetching station list', async () => {
    window.localStorage.setItem('visionstudio.lang', 'en');
    render(
      <I18nProvider>
        <ProductionShell runtimeOnly initialView="operator" stationId="line-b" kiosk />
      </I18nProvider>
    );

    await waitFor(() => {
      expect(screen.getByText('Kiosk display')).toBeTruthy();
    });
    expect(document.querySelector('.runtime-only-header')).toBeNull();
    expect(document.querySelector('.runtime-only-kiosk-strip')).not.toBeNull();
    expect(screen.getByText('line-b')).toBeTruthy();
    const fetchMock = vi.mocked(fetch);
    expect(fetchMock.mock.calls.some(([url]) => String(url).includes('/api/production/stations'))).toBe(false);
    window.localStorage.removeItem('visionstudio.lang');
  });
});
