import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import CameraSyncTab, { type CameraSyncTabProps } from '../components/CameraSyncTab';
import type {
  CameraSynchronizationCaptureResult, CameraSynchronizationGroup,
  CameraSynchronizationGroupStatus, CameraSynchronizationStatistics
} from '../domain/types';

/**
 * 「同步」标签页（2026-12-01）。
 * 该页原先 0% 覆盖：同步组选择、PTP/偏差状态、采集回执与调试统计的
 * 就绪/未就绪、容差内/超差、Pass/Fail/数据不足等分支都要按后端状态呈现。
 */

const groups = [
  { id: 'sync-1', name: '双相机同步', cameraIds: ['cam-1', 'cam-2'], driver: 'basler-pylon' },
  { id: 'sync-2', name: '单相机', cameraIds: ['cam-1'], driver: 'basler-pylon' }
] as unknown as CameraSynchronizationGroup[];

const groupStatus = (overrides: Partial<CameraSynchronizationGroupStatus> = {}): CameraSynchronizationGroupStatus => ({
  group: { id: 'sync-1', name: '双相机同步', configurationHash: 'abcdef1234567890' } as never,
  ready: true,
  ptpReady: true,
  error: null,
  latestSkewUs: 12.34,
  timestampBasis: 'DeviceTimestamp',
  members: [
    {
      cameraId: 'cam-1', driver: 'basler-pylon', cameraState: 'Open', acquisitionState: 'Running',
      timeSync: { cameraId: 'cam-1', state: 'Locked', offsetFromMasterNs: 100 }, latestFrame: { sequence: 7 }
    },
    {
      cameraId: 'cam-2', driver: 'basler-pylon', cameraState: 'Open', acquisitionState: 'Running',
      timeSync: { cameraId: 'cam-2', state: 'FreeRun', offsetFromMasterNs: null }, latestFrame: null
    }
  ],
  ...overrides
} as unknown as CameraSynchronizationGroupStatus);

const capture = (withinTolerance: boolean, scheduled: boolean): CameraSynchronizationCaptureResult => ({
  groupId: 'sync-1', scheduled, scheduledDeviceTimeNs: null,
  command: { acknowledgedDevices: 2 }, frames: [], triggerSkewUs: 45, timestampBasis: 'DeviceTimestamp',
  withinTolerance, maxAllowedSkewUs: 100, completedAt: '2026-11-30T00:00:00Z'
} as unknown as CameraSynchronizationCaptureResult);

const statistics = (status: string): CameraSynchronizationStatistics => ({
  groupId: 'sync-1', sampleLimit: 20, totalRuns: 12, completedRuns: 10, failedRuns: 1, cancelledRuns: 1,
  measuredRuns: 10, withinToleranceRuns: 9, completionRate: 0.95, tolerancePassRate: 0.9,
  averageSkewUs: 10, p50SkewUs: 8, p95SkewUs: 20, p99SkewUs: 30, maxSkewUs: 42,
  averageDurationMs: 100, p95DurationMs: 180, devicePtpRuns: 2, hostArrivalRuns: 1,
  firstCompletedAt: '2026-11-30T00:00:00Z', lastCompletedAt: '2026-11-30T01:00:00Z',
  commissioning: {
    status, passed: status === 'Pass', minimumSamples: 20,
    requiredCompletionRate: 0.9, requiredTolerancePassRate: 0.9,
    reasons: status === 'Pass' ? ['样本充足'] : ['完成率不足']
  }
} as unknown as CameraSynchronizationStatistics);

function renderTab(props: Partial<CameraSyncTabProps> = {}) {
  const base: CameraSyncTabProps = {
    busy: undefined,
    selectedSyncId: undefined,
    setSelectedSyncId: vi.fn(),
    syncGroups: groups,
    refreshSyncGroups: vi.fn(),
    refreshSyncStatus: vi.fn(),
    runSyncTrigger: vi.fn(),
    syncStatus: undefined,
    syncCapture: undefined,
    syncStatistics: undefined,
    refreshSyncStatistics: vi.fn()
  };
  return render(<CameraSyncTab {...base} {...props} />);
}

beforeEach(() => {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* jsdom 无布局 */ }
    disconnect() { /* jsdom 无布局 */ }
  });
});
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

describe('相机同步页：同步组与触发入口', () => {
  it('未选中同步组时禁用状态/触发按钮，仍可刷新分组', () => {
    const refreshSyncGroups = vi.fn();
    renderTab({ refreshSyncGroups });
    expect(screen.getByRole('button', { name: '刷新分组' })).toBeEnabled();
    expect(screen.getByRole('button', { name: '刷新状态' })).toBeDisabled();
    expect(screen.getByRole('button', { name: '立即触发' })).toBeDisabled();
    expect(screen.getByRole('button', { name: '定时触发' })).toBeDisabled();
    expect(screen.getByRole('button', { name: '刷新统计' })).toBeDisabled();

    fireEvent.click(screen.getByRole('button', { name: '刷新分组' }));
    expect(refreshSyncGroups).toHaveBeenCalledTimes(1);
  });

  it('选中同步组后立即/定时触发与刷新状态、刷新统计各自回调', () => {
    const runSyncTrigger = vi.fn();
    const refreshSyncStatus = vi.fn();
    const refreshSyncStatistics = vi.fn();
    renderTab({ selectedSyncId: 'sync-1', runSyncTrigger, refreshSyncStatus, refreshSyncStatistics });

    fireEvent.click(screen.getByRole('button', { name: '立即触发' }));
    fireEvent.click(screen.getByRole('button', { name: '定时触发' }));
    fireEvent.click(screen.getByRole('button', { name: '刷新状态' }));
    fireEvent.click(screen.getByRole('button', { name: '刷新统计' }));

    expect(runSyncTrigger.mock.calls).toEqual([[false], [true]]);
    expect(refreshSyncStatus).toHaveBeenCalledTimes(1);
    expect(refreshSyncStatistics).toHaveBeenCalledTimes(1);
  });

  it('同步状态展示就绪标签、配置哈希、成员时钟与帧序号', () => {
    renderTab({ selectedSyncId: 'sync-1', syncStatus: groupStatus({ error: '链路抖动' }) });
    expect(screen.getByText('就绪')).toBeInTheDocument();
    expect(screen.getByText('PTP 已就绪')).toBeInTheDocument();
    expect(screen.getByText(/12\.3 µs/)).toBeInTheDocument();
    expect(screen.getByText(/配置哈希 abcdef123456/)).toBeInTheDocument();
    expect(screen.getByText('链路抖动')).toBeInTheDocument();
    expect(screen.getByText('cam-1')).toBeInTheDocument();
    expect(screen.getByText('100 ns')).toBeInTheDocument();
    expect(screen.getByText('#7')).toBeInTheDocument();
    expect(screen.getAllByText('—').length).toBeGreaterThan(0);
  });

  it('同步状态未就绪且 PTP 未锁定时展示对应标签与缺失偏差占位', () => {
    renderTab({
      selectedSyncId: 'sync-1',
      syncStatus: groupStatus({ ready: false, ptpReady: false, latestSkewUs: null, members: [] })
    });
    expect(screen.getByText('未就绪')).toBeInTheDocument();
    expect(screen.getByText('PTP 未锁定')).toBeInTheDocument();
    expect(screen.getByText(/同步偏差 —/)).toBeInTheDocument();
  });
});

describe('相机同步页：采集回执与调试统计', () => {
  it('采集回执按是否在容差内切换提示，并显示确认设备数与允许偏差', () => {
    const { rerender } = renderTab({ selectedSyncId: 'sync-1', syncCapture: capture(true, false) });
    expect(screen.getByText(/立即采集 · 同步偏差 45\.0 µs/)).toBeInTheDocument();
    expect(screen.getByText(/已确认设备数：2；允许偏差：100\.0 µs/)).toBeInTheDocument();

    rerender(<CameraSyncTab
      busy={undefined} selectedSyncId="sync-1" setSelectedSyncId={vi.fn()} syncGroups={groups}
      refreshSyncGroups={vi.fn()} refreshSyncStatus={vi.fn()} runSyncTrigger={vi.fn()}
      syncCapture={capture(false, true)} syncStatistics={undefined} refreshSyncStatistics={vi.fn()}
    />);
    expect(screen.getByText(/定时采集 · 同步偏差 45\.0 µs/)).toBeInTheDocument();
  });

  it('调试统计在 Pass / 数据不足 / Fail 三种评估下切换标题并展示 PTP 统计', () => {
    const { rerender } = renderTab({ selectedSyncId: 'sync-1', syncStatistics: statistics('Pass') });
    expect(screen.getByText(/调试评估：/)).toBeInTheDocument();
    expect(screen.getByText('样本充足')).toBeInTheDocument();
    expect(screen.getByText('样本数')).toBeInTheDocument();
    expect(screen.getByText('偏差 P99')).toBeInTheDocument();
    expect(screen.getByText(/PTP 计时：2 次 · 主机接收时间回退：1 次 · 失败：1 次 · 已取消：1 次/)).toBeInTheDocument();

    rerender(<CameraSyncTab
      busy={undefined} selectedSyncId="sync-1" setSelectedSyncId={vi.fn()} syncGroups={groups}
      refreshSyncGroups={vi.fn()} refreshSyncStatus={vi.fn()} runSyncTrigger={vi.fn()}
      syncStatus={undefined} syncCapture={undefined} syncStatistics={statistics('InsufficientData')}
      refreshSyncStatistics={vi.fn()}
    />);
    expect(screen.getByText('调试评估：数据不足')).toBeInTheDocument();

    rerender(<CameraSyncTab
      busy={undefined} selectedSyncId="sync-1" setSelectedSyncId={vi.fn()} syncGroups={groups}
      refreshSyncGroups={vi.fn()} refreshSyncStatus={vi.fn()} runSyncTrigger={vi.fn()}
      syncStatus={undefined} syncCapture={undefined} syncStatistics={statistics('Fail')}
      refreshSyncStatistics={vi.fn()}
    />);
    expect(screen.getByText('完成率不足')).toBeInTheDocument();
  });
});
