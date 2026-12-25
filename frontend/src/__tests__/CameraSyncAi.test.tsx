import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import CameraSyncTab, { type CameraSyncAiDiagnoseResponse, type CameraSyncTabProps } from '../components/CameraSyncTab';
import type { CameraSynchronizationGroup } from '../domain/types';
import { apiJson } from '../services/apiClient';
import { ai } from '../services/endpoints';

vi.mock('../services/apiClient', () => ({
  apiJson: vi.fn(),
}));

const mockedApiJson = vi.mocked(apiJson);

const groups = [
  { id: 'sync-1', name: '双相机同步', cameraIds: ['cam-1', 'cam-2'], driver: 'basler-pylon' },
] as unknown as CameraSynchronizationGroup[];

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
    refreshSyncStatistics: vi.fn(),
  };
  return render(<CameraSyncTab {...base} {...props} />);
}

const sampleDiagnosis = (overrides: Partial<CameraSyncAiDiagnoseResponse> = {}): CameraSyncAiDiagnoseResponse => ({
  diagnosisId: 'camsync-diag-001',
  groupId: 'sync-1',
  groupName: '双相机同步',
  driver: 'basler-pylon',
  cameraIds: ['cam-1', 'cam-2'],
  overallHealth: 'Critical',
  hardwareCommandIssued: false,
  findings: [
    {
      severity: 'Critical',
      category: 'PTP',
      title: 'PTP 时钟未锁定',
      detail: 'cam-2 处于 FreeRun 状态，导致触发偏差波动超过阈值。',
      recommendedFix: '检查交换机 PTP 边界时钟配置并重新锁定从站时钟。',
      affectedCameraIds: ['cam-2'],
    },
    {
      severity: 'Warning',
      category: 'GigE',
      title: '巨帧配置建议检查',
      detail: '部分相机数据包重传率偏高。',
      recommendedFix: '确认网卡与相机 PacketSize 均设置为 9000。',
      affectedCameraIds: ['cam-1', 'cam-2'],
    },
  ],
  summary: '存在 PTP 未锁定与 GigE 重传风险',
  narrative: '当前同步组健康状态为 Critical，主要原因为 cam-2 PTP 未锁定及 GigE 网络重传偏高，建议优先排查 PTP 主从同步。',
  providerId: 'local-rules',
  modelVersion: 'camera-sync-diag-v1',
  aiUsed: false,
  auditTraceId: 'ai-camsync-trace-1',
  createdAt: '2026-12-25T07:50:00Z',
  ...overrides,
});

beforeEach(() => {
  mockedApiJson.mockReset();
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn(),
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* jsdom 无布局 */ }
    disconnect() { /* jsdom 无布局 */ }
  });
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('相机同步页：AI 同步与网络诊断', () => {
  it('未选中同步组时禁用诊断按钮，选中后可用并调用诊断接口', async () => {
    const { rerender } = renderTab({ selectedSyncId: undefined });
    expect(screen.getByRole('button', { name: 'AI 同步与网络诊断' })).toBeDisabled();

    mockedApiJson.mockResolvedValueOnce(sampleDiagnosis());
    rerender(
      <CameraSyncTab
        selectedSyncId="sync-1"
        setSelectedSyncId={vi.fn()}
        syncGroups={groups}
        refreshSyncGroups={vi.fn()}
        refreshSyncStatus={vi.fn()}
        runSyncTrigger={vi.fn()}
        refreshSyncStatistics={vi.fn()}
      />
    );

    const diagnoseButton = screen.getByRole('button', { name: 'AI 同步与网络诊断' });
    expect(diagnoseButton).toBeEnabled();
    fireEvent.click(diagnoseButton);

    await waitFor(() => {
      expect(mockedApiJson).toHaveBeenCalledTimes(1);
    });
    expect(mockedApiJson).toHaveBeenCalledWith(
      ai.cameraSyncDiagnose('sync-1'),
      expect.objectContaining({ method: 'POST' })
    );

    expect(screen.getAllByText('Critical').length).toBeGreaterThan(0);
    expect(screen.getByText('只读分析 · 未下发硬件指令')).toBeInTheDocument();
    expect(screen.getByText(/只读诊断模式/)).toBeInTheDocument();
    expect(screen.getByText(/当前同步组健康状态为 Critical/)).toBeInTheDocument();
    expect(screen.getByText('PTP')).toBeInTheDocument();
    expect(screen.getByText('PTP 时钟未锁定')).toBeInTheDocument();
    expect(screen.getByText(/cam-2 处于 FreeRun 状态/)).toBeInTheDocument();
    expect(screen.getByText(/检查交换机 PTP 边界时钟配置/)).toBeInTheDocument();
    expect(screen.getByText('受影响相机：cam-2')).toBeInTheDocument();
    expect(screen.getByText('GigE')).toBeInTheDocument();
    expect(screen.getByText('Warning')).toBeInTheDocument();
    expect(screen.getByText('受影响相机：cam-1、cam-2')).toBeInTheDocument();
  });

  it('健康且无异常发现时展示 Healthy 标签与空列表提示', async () => {
    mockedApiJson.mockResolvedValueOnce(
      sampleDiagnosis({
        overallHealth: 'Healthy',
        findings: [],
        narrative: '同步组运行稳定，未检测到 PTP 或 GigE 异常。',
      })
    );

    renderTab({ selectedSyncId: 'sync-1' });
    fireEvent.click(screen.getByRole('button', { name: 'AI 同步与网络诊断' }));

    await waitFor(() => {
      expect(screen.getByText('Healthy')).toBeInTheDocument();
    });
    expect(screen.getByText('同步组运行稳定，未检测到 PTP 或 GigE 异常。')).toBeInTheDocument();
    expect(screen.getByText('未发现异常项。')).toBeInTheDocument();
  });

  it('诊断接口请求失败时展示错误提示', async () => {
    mockedApiJson.mockRejectedValueOnce(new Error('服务暂不可用 (503)'));

    renderTab({ selectedSyncId: 'sync-1' });
    fireEvent.click(screen.getByRole('button', { name: 'AI 同步与网络诊断' }));

    await waitFor(() => {
      expect(screen.getByText('AI 同步与网络诊断失败')).toBeInTheDocument();
    });
    expect(screen.getByText('服务暂不可用 (503)')).toBeInTheDocument();
  });
});
