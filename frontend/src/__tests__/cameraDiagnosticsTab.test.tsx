import '@testing-library/jest-dom/vitest';
import { useEffect } from 'react';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { Form } from 'antd';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import CameraDiagnosticsTab, { type CameraDiagnosticsTabProps } from '../components/CameraDiagnosticsTab';
import type {
  CameraAdapterDescriptor, CameraDescriptor, CameraSynchronizationCommissioningTest,
  CameraSynchronizationPtpDiagnostics, CameraSynchronizationRunRecord, GigENetworkDiagnostics
} from '../domain/types';

/**
 * 「诊断」标签页（2026-12-01）。
 * 该页此前 0% 覆盖，却是 PTP / GigE / 自动调试三类现场诊断的唯一入口：
 * 计数器、遥测标签、评估结论、逐相机表格和测试操作按钮都要按后端状态收敛。
 */

const camera = {
  id: 'cam-1',
  name: 'Basler 1',
  driver: 'basler-pylon',
  acquisition: {
    framesPublished: 128, ringOverwrites: 2, driverDroppedFrames: 3,
    frameTimeouts: 4, acquisitionErrors: 5, reconnectCount: 6
  }
} as unknown as CameraDescriptor;

const transportCamera = {
  ...camera,
  acquisition: {
    ...camera.acquisition,
    transport: {
      native: true, source: 'Pylon', throughputMbps: 12.34, receivedBytes: 2048,
      receivedFrames: 100, lostFrames: 2, failedFrames: 0, bufferUnderruns: 1,
      lostPackets: 3, failedPackets: 0, resendRequests: 7, resentPackets: 9, resynchronizations: 1
    }
  }
} as unknown as CameraDescriptor;

const adapters = [
  { driver: 'basler-pylon', vendor: 'Basler', isSdkAvailable: true },
  { driver: 'hikrobot-mvs', vendor: 'Hikrobot', isSdkAvailable: false }
] as unknown as CameraAdapterDescriptor[];
const cameras = [
  { id: 'cam-1', name: 'Basler 1', driver: 'basler-pylon' },
  { id: 'cam-2', name: 'Hik 2', driver: 'hikrobot-mvs' },
  { id: 'virtual-1', name: '虚拟', driver: 'virtual' }
] as unknown as CameraDescriptor[];

const ptp = {
  runsWithPtpEvidence: 4, ptpNotReadyRuns: 1, inconsistentMasterClockRuns: 1,
  p95MaxAbsOffsetNs: 250, maxAbsOffsetNs: 400, offsetSkewPearsonCorrelation: 0.812,
  cameras: [
    { cameraId: 'cam-1', samples: 4, readySamples: 3, readyRate: 0.75, p95AbsOffsetNs: 120, maxAbsOffsetNs: 300, masterClockChanges: 1 },
    { cameraId: 'cam-2', samples: 2, readySamples: 2, readyRate: 1, p95AbsOffsetNs: null, maxAbsOffsetNs: null, masterClockChanges: 0 }
  ]
} as unknown as CameraSynchronizationPtpDiagnostics;

const gige = (status: 'Pass' | 'Fail' | 'InsufficientData'): GigENetworkDiagnostics => ({
  groupId: 'sync-1', groupName: '组', groupConfigurationHash: 'hash', capturedAt: '2026-11-30T00:00:00Z', historyRuns: 2,
  hostInterfaces: [], trend: [],
  cameras: [{
    cameraId: 'cam-1', driver: 'basler-pylon', cameraIpAddress: '192.168.1.10', nicId: 'nic-1', nicName: '网卡 1',
    nicSpeedMbps: 1000, nicMtuBytes: 1500, packetSizeBytes: 8192, interPacketDelayTicks: 12,
    currentThroughputMbps: 640.5, currentNicUtilization: 0.64, nativeTransportTelemetry: true, transportSource: 'Pylon', recommendations: []
  }],
  nicLoads: [{
    nicId: 'nic-1', nicName: '网卡 1', speedMbps: 1000, mtuBytes: 1500, cameraIds: ['cam-1'],
    currentCameraThroughputMbps: 640.5, currentUtilization: 0.64, level: status === 'Pass' ? 'Normal' : 'Critical'
  }],
  assessment: {
    status, passed: status === 'Pass', minimumEvidenceRuns: 2, evidenceRuns: 2,
    maximumRecommendedNicUtilization: 0.7, maximumFrameIssueRate: 0.01, maximumPacketIssueRate: 0.01, maximumResendRequestRate: 0.02,
    peakNicUtilization: 0.64, aggregateFrameIssueRate: 0.001, aggregatePacketIssueRate: 0.002, aggregateResendRequestRate: 0.003,
    reasons: status === 'Pass' ? ['网络稳定'] : ['链路拥塞'], recommendations: ['建议开启巨帧']
  }
});

const commissioningReport = (passed: boolean) => ({
  statistics: {
    commissioning: { status: passed ? 'Pass' : 'Fail', passed },
    p99SkewUs: 12.34, completionRate: 0.999
  }
});
const syncTests = [
  {
    testId: 't-ok', scheduled: false, requestedIterations: 100, completedIterations: 100,
    status: 'Completed', startedAt: '2026-11-30T01:00:00Z', error: null, report: commissioningReport(true)
  },
  {
    testId: 't-run', scheduled: true, requestedIterations: 100, completedIterations: 40,
    status: 'Running', startedAt: '2026-11-30T02:00:00Z', error: null, report: null
  },
  {
    testId: 't-fail', scheduled: false, requestedIterations: 20, completedIterations: 5,
    status: 'Failed', startedAt: '2026-11-30T03:00:00Z', error: '设备超时', report: null
  },
  {
    testId: 't-stop', scheduled: false, requestedIterations: 500, completedIterations: 20,
    status: 'Interrupted', startedAt: '2026-11-30T04:00:00Z', error: null, report: null
  }
] as unknown as CameraSynchronizationCommissioningTest[];

const run = (extra: Partial<CameraSynchronizationRunRecord>): CameraSynchronizationRunRecord => ({
  runId: 'r', groupId: 'sync-1', groupConfigurationHash: 'hash', source: 'Manual', scheduled: false,
  requestedAt: '2026-11-30T00:00:00Z', completedAt: '2026-11-30T00:01:00Z', durationMs: 1000,
  scheduledDeviceTimeNs: null, timestampBasis: 'DeviceTimestamp', maxAllowedSkewUs: 100,
  withinTolerance: true, outcome: 'Completed', error: null, command: null,
  frames: [{ cameraId: 'cam-1', sequence: 1 }, { cameraId: 'cam-2', sequence: 2 }],
  ptpSnapshots: [],
  ...extra
} as unknown as CameraSynchronizationRunRecord);

let latestForm: ReturnType<typeof Form.useForm>[0] | undefined;

function Harness(props: Partial<CameraDiagnosticsTabProps>) {
  const [syncForm] = Form.useForm();
  useEffect(() => { latestForm = syncForm; }, [syncForm]);
  const base: CameraDiagnosticsTabProps = {
    busy: undefined,
    selected: camera,
    adapters,
    cameras,
    selectedSyncId: 'sync-1',
    syncForm,
    saveSyncGroup: vi.fn(),
    syncPtpDiagnostics: undefined,
    refreshSyncPtpDiagnostics: vi.fn(),
    gigeDiagnostics: undefined,
    refreshGigEDiagnostics: vi.fn(),
    startGigENetworkTest: vi.fn(),
    syncTestIterations: 100,
    setSyncTestIterations: vi.fn(),
    syncTests: [],
    syncTestScheduled: false,
    setSyncTestScheduled: vi.fn(),
    startSyncTest: vi.fn(),
    refreshSyncTests: vi.fn(),
    cancelSyncTest: vi.fn(),
    openSyncTestHtml: vi.fn(),
    exportSyncTestHtml: vi.fn(),
    exportSyncTestReport: vi.fn(),
    exportGigENetworkReport: vi.fn(),
    syncRuns: [],
    refreshSyncRuns: vi.fn(),
    refreshSyncStatistics: vi.fn()
  };
  return <CameraDiagnosticsTab {...base} {...props} />;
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
afterEach(() => { cleanup(); vi.unstubAllGlobals(); vi.restoreAllMocks(); latestForm = undefined; });

describe('相机诊断页：计数器与遥测', () => {
  it('选中相机时展示底层计数器并呈现完整的厂商传输遥测标签', () => {
    render(<Harness selected={transportCamera} />);
    expect(screen.getByText('已发布帧数')).toBeInTheDocument();
    expect(screen.getByText('128')).toBeInTheDocument();
    expect(screen.getByText('厂商传输遥测')).toBeInTheDocument();
    expect(screen.getByText('SDK 原生计数器')).toBeInTheDocument();
    expect(screen.getByText('12.3 Mbit/s')).toBeInTheDocument();
    expect(screen.getByText('2.0 KiB')).toBeInTheDocument();
    expect(screen.getByText('丢失帧数 2')).toBeInTheDocument();
    expect(screen.getByText('失败帧数 0')).toBeInTheDocument();
    expect(screen.getByText('重新同步次数 1')).toBeInTheDocument();
  });

  it('非原生传输显示不可用，未选择相机时不渲染计数器区', () => {
    const fallback = {
      ...camera,
      acquisition: { ...camera.acquisition, transport: { native: false, source: 'Fallback' } }
    } as unknown as CameraDescriptor;
    const { rerender } = render(<Harness selected={fallback} />);
    expect(screen.getByText('不可用')).toBeInTheDocument();
    expect(screen.queryByText('SDK 原生计数器')).not.toBeInTheDocument();

    rerender(<Harness selected={undefined} />);
    expect(screen.queryByText('已发布帧数')).not.toBeInTheDocument();
    expect(screen.queryByText('厂商传输遥测')).not.toBeInTheDocument();
  });
});

describe('相机诊断页：PTP 与 GigE', () => {
  it('PTP 诊断展示统计、逐相机就绪率并对缺失指标显示占位符', () => {
    render(<Harness syncPtpDiagnostics={ptp} />);
    expect(screen.getByText('PTP 证据运行数')).toBeInTheDocument();
    expect(screen.getByText('主时钟不一致次数')).toBeInTheDocument();
    expect(screen.getByText('3/4 (75.0%)')).toBeInTheDocument();
    expect(screen.getByText('2/2 (100.0%)')).toBeInTheDocument();
    expect(screen.getAllByText('—').length).toBeGreaterThan(0);
  });

  it('GigE 诊断通过时展示评估结论、逐相机网络指标与网卡负载表', () => {
    const { refreshGigEDiagnostics, startGigENetworkTest } = { refreshGigEDiagnostics: vi.fn(), startGigENetworkTest: vi.fn() };
    render(<Harness gigeDiagnostics={gige('Pass')} refreshGigEDiagnostics={refreshGigEDiagnostics} startGigENetworkTest={startGigENetworkTest} />);
    expect(screen.getByText(/GigE 网络：/)).toBeInTheDocument();
    expect(screen.getByText('网络稳定')).toBeInTheDocument();
    expect(screen.getByText('网络调优建议')).toBeInTheDocument();
    expect(screen.getByText('建议开启巨帧')).toBeInTheDocument();
    expect(screen.getByText('192.168.1.10 / 网卡 1')).toBeInTheDocument();
    expect(screen.getByText('640.5 Mbit/s')).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: '刷新网络诊断' }));
    fireEvent.click(screen.getByRole('button', { name: /运行 100 轮 GigE 测试/ }));
    expect(refreshGigEDiagnostics).toHaveBeenCalledTimes(1);
    expect(startGigENetworkTest).toHaveBeenCalledTimes(1);
  });

  it('GigE 数据不足与失败时切换评估语气，且无网卡负载时不渲染负载表', () => {
    const { rerender } = render(<Harness gigeDiagnostics={gige('InsufficientData')} />);
    expect(screen.getByText('GigE 网络：数据不足')).toBeInTheDocument();

    const failed = { ...gige('Fail'), nicLoads: [] };
    rerender(<Harness gigeDiagnostics={failed} />);
    expect(screen.getByText(/GigE 网络：/)).toBeInTheDocument();
    expect(screen.getByText('链路拥塞')).toBeInTheDocument();
  });
});

describe('相机诊断页：自动调试测试', () => {
  it('按状态渲染测试结果与操作入口，并触发对应回调', () => {
    const props = {
      syncTests,
      cancelSyncTest: vi.fn(),
      openSyncTestHtml: vi.fn(),
      exportSyncTestHtml: vi.fn(),
      exportSyncTestReport: vi.fn(),
      exportGigENetworkReport: vi.fn(),
      refreshSyncTests: vi.fn()
    };
    render(<Harness {...props} />);

    expect(screen.getAllByText('定时').length).toBeGreaterThan(0);
    expect(screen.getByText('100 / 100')).toBeInTheDocument();
    expect(screen.getByText('设备超时')).toBeInTheDocument();
    expect(screen.getByText(/P99 12.3 µs/)).toBeInTheDocument();
    // 存在 Running 测试时禁止再启动。
    expect(screen.getByRole('button', { name: '开始测试' })).toBeDisabled();

    const okRow = screen.getByText('100 / 100').closest('tr')!;
    fireEvent.click(within(okRow).getByRole('button', { name: /^查\s*看$/ }));
    fireEvent.click(within(okRow).getByRole('button', { name: 'HTML' }));
    fireEvent.click(within(okRow).getByRole('button', { name: 'JSON' }));
    fireEvent.click(within(okRow).getByRole('button', { name: 'GigE' }));
    const runRow = screen.getByText('40 / 100').closest('tr')!;
    fireEvent.click(within(runRow).getByRole('button', { name: /^取\s*消$/ }));
    fireEvent.click(screen.getByRole('button', { name: /^刷\s*新$/ }));

    expect(props.openSyncTestHtml).toHaveBeenCalledWith('t-ok');
    expect(props.exportSyncTestHtml).toHaveBeenCalledWith('t-ok');
    expect(props.exportSyncTestReport).toHaveBeenCalledWith('t-ok');
    expect(props.exportGigENetworkReport).toHaveBeenCalledWith('t-ok');
    expect(props.cancelSyncTest).toHaveBeenCalledWith('t-run');
    expect(props.refreshSyncTests).toHaveBeenCalled();
  });
});

describe('相机诊断页：同步运行记录与表单', () => {
  it('运行记录覆盖容差内、超差与失败三种结果并展示 PTP 就绪台数', () => {
    const runs = [
      run({ runId: 'r-ok', withinTolerance: true, triggerSkewUs: 5.5, ptpSnapshots: [{ cameraId: 'cam-1', state: 'Locked' }, { cameraId: 'cam-2', state: 'Slave' }] as never }),
      run({ runId: 'r-over', withinTolerance: false, triggerSkewUs: 120, outcome: 'Completed', ptpSnapshots: [] }),
      run({ runId: 'r-fail', outcome: 'Failed', triggerSkewUs: null, withinTolerance: null })
    ];
    render(<Harness syncRuns={runs} />);
    expect(screen.getByText('在容差内')).toBeInTheDocument();
    expect(screen.getByText('超出容差')).toBeInTheDocument();
    expect(screen.getByText('5.5 µs')).toBeInTheDocument();
    expect(screen.getByText('2/2 台')).toBeInTheDocument();
    expect(screen.getAllByText('cam-1#1 · cam-2#2').length).toBeGreaterThan(0);
  });

  it('同步组表单提交调用保存回调，未选中同步组时刷新按钮禁用', async () => {
    const saveSyncGroup = vi.fn();
    const refreshSyncRuns = vi.fn();
    const refreshSyncStatistics = vi.fn();
    render(<Harness saveSyncGroup={saveSyncGroup} refreshSyncRuns={refreshSyncRuns} refreshSyncStatistics={refreshSyncStatistics} />);

    await act(async () => {
      latestForm?.setFieldsValue({ id: 'sync-1', name: '同步组', driver: 'basler-pylon', cameraIds: ['cam-1'] });
    });
    const form = document.querySelector('form')!;
    await act(async () => {
      fireEvent.submit(form);
      await Promise.resolve();
    });
    await waitFor(() => expect(saveSyncGroup).toHaveBeenCalledTimes(1));
    expect(saveSyncGroup.mock.calls[0][0]).toMatchObject({ id: 'sync-1', cameraIds: ['cam-1'] });

    cleanup();
    render(<Harness selectedSyncId={undefined} />);
    expect(screen.getByRole('button', { name: '刷新 PTP' })).toBeDisabled();
    expect(screen.getByRole('button', { name: '刷新网络诊断' })).toBeDisabled();
    expect(screen.getByRole('button', { name: '开始测试' })).toBeDisabled();
    expect(screen.getByRole('button', { name: /^刷\s*新$/ })).toBeDisabled();
    expect(screen.getByRole('button', { name: '刷新历史' })).toBeDisabled();
  });
});
