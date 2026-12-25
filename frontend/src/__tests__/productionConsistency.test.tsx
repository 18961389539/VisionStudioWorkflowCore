import { fireEvent, render, screen, within } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import type { NodeRunReport } from '../domain/types';
import { InspectionImagePanel } from '../pages/production/InspectionImagePanel';
import { InspectionResultPanel } from '../pages/production/InspectionResultPanel';
import { MeasurementResultPanel } from '../pages/production/MeasurementResultPanel';
import { ProductionStatisticsPanel } from '../pages/production/ProductionStatisticsPanel';
import {
  isSnapshotStale,
  traceForCurrentCycle,
  type OperatorConsoleSnapshot,
  type OperatorCycleSnapshot,
  type OperatorTrace,
} from '../pages/production/productionConsole';

const measurementReport = {
  nodeId: 'width-1',
  nodeType: 'measure.caliperWidth',
  success: true,
  durationMs: 4,
  summary: { value: 10.02, nominal: 10, tolerance: 0.05, deviation: 0.02, unit: 'mm', passed: false, found: true },
} as unknown as NodeRunReport;

function trace(runId: string): OperatorTrace {
  return {
    runId,
    startedAt: '2026-12-22T08:00:00Z',
    disposition: 'NG',
    executionStatus: 'Complete',
    totalDurationMs: 38.2,
    hasPreview: true,
    previewWidth: 1920,
    previewHeight: 1080,
    nodeReports: [measurementReport],
    overlays: [],
  };
}

function cycle(runId: string, overrides: Partial<OperatorCycleSnapshot> = {}): OperatorCycleSnapshot {
  return {
    runId,
    cycleId: `default:session-1:7`,
    productSn: 'SN-0007',
    stationId: 'default',
    jobId: 'job-a',
    jobVersion: 2,
    captureId: 'default:session-1:7:capture',
    disposition: 'NG',
    executionStatus: 'Complete',
    imageReference: `/api/traces/${runId}/preview`,
    imageReady: true,
    imagePending: false,
    timestamp: '2026-12-22T08:00:00Z',
    measurementCount: 1,
    defectTypes: ['scratch'],
    sessionId: 'session-1',
    ...overrides,
  };
}

function snapshot(overrides: Partial<OperatorConsoleSnapshot> = {}): OperatorConsoleSnapshot {
  return {
    status: {
      stationId: 'default',
      state: 'Running',
      jobId: 'job-a',
      lockedJobVersion: 2,
      cycleCount: 1000,
      okCount: 0,
      ngCount: 1000,
      errorCount: 0,
      consecutiveFailures: 0,
      watchdogTrips: 0,
      lastDurationMs: 38.2,
      lastDisposition: 'NG',
      productionLocked: true,
    },
    job: { name: 'Bracket inspection', publishedVersion: 2 },
    config: { jobId: 'job-a' },
    latestTrace: trace('run-new'),
    recentTraces: [
      { runId: 'run-new', startedAt: '2026-12-22T08:00:00Z', disposition: 'NG', totalDurationMs: 38.2 },
    ],
    activeAlarms: [],
    alarmSummary: { activeCount: 0, criticalCount: 0, pendingCount: 0 },
    assets: [],
    inference: { backend: 'ONNX Runtime', version: '1.20', available: true, detail: 'ready' },
    consecutiveNg: 1000,
    capturedAt: '2026-12-22T08:00:00Z',
    currentCycle: cycle('run-new'),
    maxConsecutiveNg: 1000,
    consecutiveError: 0,
    consecutiveNgWarning: true,
    consecutiveNgStopRequested: false,
    consecutiveDefects: [{ defectType: 'scratch', count: 1000 }],
    ...overrides,
  };
}

describe('production console cycle correlation', () => {
  it('only returns the trace bound to the current cycle and hides stale traces while pending', () => {
    expect(traceForCurrentCycle({ currentCycle: cycle('run-new'), latestTrace: trace('run-old') })).toBeNull();
    expect(traceForCurrentCycle({ currentCycle: cycle('run-new'), latestTrace: trace('run-new') })?.runId).toBe('run-new');
    // 兼容没有 currentCycle 的旧快照响应
    expect(traceForCurrentCycle({ currentCycle: null, latestTrace: trace('run-legacy') })?.runId).toBe('run-legacy');
  });

  it('treats failed or old snapshots as stale', () => {
    const now = Date.parse('2026-12-22T08:02:00Z');
    expect(isSnapshotStale('2026-12-22T08:00:00Z', now, 60_000)).toBe(true);
    expect(isSnapshotStale('2026-12-22T08:01:30Z', now, 60_000)).toBe(false);
    expect(isSnapshotStale(undefined, now)).toBe(true);
  });

  it('shows the explicit loading state instead of a previous part image when a new cycle image is not ready', () => {
    const pending = snapshot({
      currentCycle: cycle('run-new', { imagePending: true, imageReady: false, imageReference: null, disposition: 'NG' }),
      latestTrace: trace('run-old'),
    });
    render(<InspectionImagePanel trace={traceForCurrentCycle(pending)} cycle={pending.currentCycle} />);
    expect(screen.getByText('当前图片加载中…')).toBeTruthy();
    expect(screen.queryByRole('img')).toBeNull();

    render(<MeasurementResultPanel trace={traceForCurrentCycle(pending)} cycle={pending.currentCycle} />);
    expect(screen.getByText('当前周期测量结果加载中…')).toBeTruthy();
  });

  it('uses the current-cycle disposition as the single judgement source over status.lastDisposition', () => {
    const inconsistent = snapshot({
      status: { ...snapshot().status, lastDisposition: 'OK' },
      currentCycle: cycle('run-new', { disposition: 'NG' }),
    });
    const { container } = render(<InspectionResultPanel snapshot={inconsistent} cycle={inconsistent.currentCycle} />);
    expect(container.querySelector('.production-current-result strong')?.textContent).toContain('NG');
  });

  it('renders a 1000-part consecutive NG count with warning, defect statistics and recovery record', () => {
    const withRecovery = snapshot({
      consecutiveNg: 0,
      status: { ...snapshot().status, lastDisposition: 'OK' },
      currentCycle: cycle('run-ok', { disposition: 'OK' }),
      lastNgRecovery: {
        previousConsecutiveNg: 1000,
        lastNgRunId: 'run-999',
        recoveredByRunId: 'run-ok',
        recoveredByDisposition: 'OK',
        recoveredAt: '2026-12-22T08:10:00Z',
      },
    });
    withRecovery.consecutiveNg = 1000; // 统计卡片仍展示当前值 1000（对应验收场景）
    render(<ProductionStatisticsPanel snapshot={withRecovery} />);
    expect(screen.getByTestId('consecutive-ng-count').textContent).toBe('1000');
    expect(screen.getByText('连续 NG 预警')).toBeTruthy();
    expect(screen.getByText('scratch × 1000')).toBeTruthy();
    expect(screen.getAllByText(/连续 NG 已恢复/).length).toBeGreaterThan(0);
  });

  it('displays product SN and defect types in result and image panels', () => {
    const s = snapshot();
    const { container } = render(<InspectionResultPanel snapshot={s} cycle={s.currentCycle} />);
    expect(within(container).getByText('SN: SN-0007')).toBeTruthy();
    expect(within(container).getByText('scratch')).toBeTruthy();
  });

  it('supports touch zoom buttons and shows background cycle delta while frozen', () => {
    const s = snapshot();
    const { container, rerender } = render(
      <InspectionImagePanel trace={traceForCurrentCycle(s)} cycle={s.currentCycle} frozen={false} liveCycleCount={10} />,
    );
    const zoomIn = within(container).getByRole('button', { name: '放大图像' });
    fireEvent.click(zoomIn);
    expect(within(container).getAllByText(/125%/).length).toBeGreaterThan(0);

    rerender(
      <InspectionImagePanel trace={traceForCurrentCycle(s)} cycle={s.currentCycle} frozen liveCycleCount={10} />,
    );
    rerender(
      <InspectionImagePanel trace={traceForCurrentCycle(s)} cycle={s.currentCycle} frozen liveCycleCount={13} />,
    );
    expect(within(container).getByText(/后台新增 3 件/)).toBeTruthy();
  });
});
