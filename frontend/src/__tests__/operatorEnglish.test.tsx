import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { I18nProvider } from '../i18n/provider';
import { OperatorDashboard } from '../components/OperatorDashboard';
import OperatorLayoutDialog from '../components/OperatorLayoutDialog';
import EnglishCoverageNotice from '../components/EnglishCoverageNotice';
import type { ContractDto, ProductionRuntimeStatus } from '../domain/types';

beforeEach(() => {
  localStorage.setItem('visionstudio.lang', 'en');
  vi.stubGlobal('matchMedia', () => ({
    matches: false, media: '', onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  }));
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  localStorage.clear();
});

const status = {
  state: 'Running', productionLocked: true, cycleCount: 12, okCount: 11, ngCount: 1,
  errorCount: 0, consecutiveFailures: 0, watchdogTrips: 0, lastDurationMs: 35.2,
  lastCycleAt: '2026-12-01T08:00:00Z', lastDisposition: 'OK',
  startedAt: '2026-12-01T07:00:00Z', jobId: 'job-a', lockedJobVersion: 1
} as unknown as ProductionRuntimeStatus;

const alarmSummary = {
  activeCount: 1, criticalCount: 1, pendingCount: 1, latestActiveMessage: 'E-stop pressed'
} as unknown as ContractDto<'AlarmSummary'>;

describe('English operator experience', () => {
  it('renders the operator dashboard labels in English', () => {
    render(<I18nProvider>
      <OperatorDashboard status={status} statusFresh alarmSummary={alarmSummary} alarmFresh />
    </I18nProvider>);

    expect(screen.getByRole('region', { name: /Operator workstation/ })).toBeTruthy();
    expect(screen.getByText('Latest result')).toBeTruthy();
    expect(screen.getByText('Counts and yield')).toBeTruthy();
    expect(screen.getByText('Cycle time')).toBeTruthy();
    expect(screen.getByText('Active alarms')).toBeTruthy();
    expect(screen.queryByText('最近判定')).toBeNull();
  });

  it('renders the operator layout dialog in English', () => {
    render(<I18nProvider>
      <OperatorLayoutDialog jobs={[]} onClose={vi.fn()} onSaved={vi.fn()} />
    </I18nProvider>);

    expect(screen.getByText('Configure operator screen')).toBeTruthy();
    expect(screen.getByText('Recipe')).toBeTruthy();
  });

  it('warns that some panels are still Chinese-only', () => {
    render(<I18nProvider><EnglishCoverageNotice /></I18nProvider>);
    fireEvent.click(screen.getByRole('button', { name: /Some panels are Chinese-only/ }));
    expect(screen.getByText('English mode is partial')).toBeTruthy();
    expect(screen.getByText(/calibration, camera, plugins, multi-station/)).toBeTruthy();
  });
});
