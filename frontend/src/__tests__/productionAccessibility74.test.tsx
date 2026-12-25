import { act, cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '../editor/theme';
import { I18nProvider } from '../i18n/provider';
import { AccessibilityToolbar } from '../components/AccessibilityToolbar';
import { DispositionBadge } from '../components/DispositionBadge';
import { ConnectionStatusBanner, DataFreshnessIndicator, SignalRStatusBadge } from '../components/ConnectionStatusBanner';
import { useNetworkStatus } from '../hooks/useNetworkStatus';
import { useProductionShortcuts } from '../hooks/useProductionShortcuts';

function NetworkProbe() {
  const network = useNetworkStatus();
  return (
    <ConnectionStatusBanner
      network={network}
      stale={false}
      signalr={{ state: 'reconnecting', retryAttempt: 2 }}
      onReconnect={vi.fn()}
    />
  );
}

function ShortcutProbe({ onFreeze, onRefresh, onHelp }: { onFreeze: () => void; onRefresh: () => void; onHelp: () => void }) {
  useProductionShortcuts({
    enabled: true,
    onToggleFreeze: onFreeze,
    onRefresh,
    onOpenHelp: onHelp,
  });
  return <input data-testid="shortcut-input" />;
}

describe('7.4 Accessibility and field operation UX', () => {
  beforeEach(() => {
    window.localStorage.clear();
    delete document.documentElement.dataset.vsTheme;
    delete document.documentElement.dataset.vsFontScale;
    delete document.documentElement.dataset.vsTouch;
    vi.stubGlobal('ResizeObserver', class {
      observe() { /* noop */ }
      unobserve() { /* noop */ }
      disconnect() { /* noop */ }
    });
    Object.defineProperty(window, 'matchMedia', {
      configurable: true,
      writable: true,
      value: vi.fn().mockImplementation((query: string) => ({
        matches: false,
        media: query,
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

  it('renders DispositionBadge with icon, text, and status code for OK/NG/Review/Error', () => {
    render(
      <I18nProvider>
        <div>
          <DispositionBadge disposition="OK" />
          <DispositionBadge disposition="NG" />
          <DispositionBadge disposition="Review" />
          <DispositionBadge disposition="Error" />
        </div>
      </I18nProvider>
    );

    expect(screen.getByText('[OK-00]')).toBeTruthy();
    expect(screen.getByText('[NG-01]')).toBeTruthy();
    expect(screen.getByText('[REV-02]')).toBeTruthy();
    expect(screen.getByText('[ERR-03]')).toBeTruthy();
    expect(screen.getByText('✓')).toBeTruthy();
    expect(screen.getByText('✕')).toBeTruthy();
  });

  it('switches high-contrast theme, font scale, and touch mode via AccessibilityToolbar', async () => {
    render(
      <I18nProvider>
        <ThemeProvider>
          <AccessibilityToolbar />
        </ThemeProvider>
      </I18nProvider>
    );

    fireEvent.click(screen.getByTestId('accessibility-toolbar-btn'));
    fireEvent.click(await screen.findByText('高对比度'));
    expect(document.documentElement.dataset.vsTheme).toBe('high-contrast');

    fireEvent.click(screen.getByText('特大字号'));
    expect(document.documentElement.dataset.vsFontScale).toBe('xlarge');

    fireEvent.click(screen.getByRole('switch', { name: '切换触摸屏大按钮模式' }));
    expect(document.documentElement.dataset.vsTouch).toBe('true');
  });

  it('shows offline banner on network loss and SignalR reconnecting status when online', () => {
    render(
      <I18nProvider>
        <NetworkProbe />
      </I18nProvider>
    );

    expect(screen.getByTestId('signalr-reconnect-banner')).toBeTruthy();

    act(() => {
      Object.defineProperty(window.navigator, 'onLine', { configurable: true, value: false });
      window.dispatchEvent(new Event('offline'));
    });

    expect(screen.getByTestId('network-offline-banner')).toBeTruthy();

    act(() => {
      Object.defineProperty(window.navigator, 'onLine', { configurable: true, value: true });
      window.dispatchEvent(new Event('online'));
    });

    expect(screen.queryByTestId('network-offline-banner')).toBeNull();
    expect(screen.getByTestId('signalr-reconnect-banner')).toBeTruthy();
  });

  it('renders SignalRStatusBadge and DataFreshnessIndicator with status codes', () => {
    render(
      <I18nProvider>
        <div>
          <SignalRStatusBadge connection={{ state: 'connected', retryAttempt: 0 }} />
          <DataFreshnessIndicator lastUpdatedAt={new Date()} stale={true} />
        </div>
      </I18nProvider>
    );

    expect(screen.getByText('[WS-OK]')).toBeTruthy();
    expect(screen.getByText(/已过期 \[STALE\]/)).toBeTruthy();
  });

  it('handles production keyboard shortcuts outside inputs and ignores keys inside inputs', () => {
    const onFreeze = vi.fn();
    const onRefresh = vi.fn();
    const onHelp = vi.fn();

    render(<ShortcutProbe onFreeze={onFreeze} onRefresh={onRefresh} onHelp={onHelp} />);

    fireEvent.keyDown(window, { key: 'f', code: 'KeyF' });
    fireEvent.keyDown(window, { key: 'r', code: 'KeyR' });
    fireEvent.keyDown(window, { key: '?' });
    expect(onFreeze).toHaveBeenCalledTimes(1);
    expect(onRefresh).toHaveBeenCalledTimes(1);
    expect(onHelp).toHaveBeenCalledTimes(1);

    const input = screen.getByTestId('shortcut-input');
    fireEvent.keyDown(input, { key: 'f', code: 'KeyF' });
    expect(onFreeze).toHaveBeenCalledTimes(1);
  });
});
