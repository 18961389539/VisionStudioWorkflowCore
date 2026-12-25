import '@testing-library/jest-dom/vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import RobotPanel, { type HandshakeAiDiagnoseResponse } from '../components/RobotPanel';
import DatasetValidationPanel, { type DatasetHealthCheckResponse } from '../components/DatasetValidationPanel';
import { ai } from '../services/endpoints';
import { jsonResponse, tuningDataset } from './fixtures/tuning';

const flush = async () => {
  await act(async () => {
    for (let i = 0; i < 20; i++) await Promise.resolve();
  });
};

function stubBrowserApis() {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false,
    media: query,
    onchange: null,
    addListener: vi.fn(),
    removeListener: vi.fn(),
    addEventListener: vi.fn(),
    removeEventListener: vi.fn(),
    dispatchEvent: vi.fn(),
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* no-op */ }
    disconnect() { /* no-op */ }
  });
}

const sampleRobot = {
  id: 'virtual-abb-1',
  vendor: 'ABB',
  driver: 'virtual-abb',
  simulated: true,
  connectionState: 'Connected',
  handshakeState: 'Ready',
  lastCommandId: 12,
  baseFrame: 'Base',
  unit: 'mm',
  currentPose: { x: 10, y: 20, thetaDeg: 0 },
  handshake: {
    targetReady: false,
    execute: false,
    busy: false,
    complete: false,
    error: false,
    ack: false,
  },
  settings: {
    linearSpeedMmPerSec: 100,
    angularSpeedDegPerSec: 45,
    positionToleranceMm: 0.1,
    angleToleranceDeg: 0.5,
  },
  capabilities: {
    maxLinearSpeedMmPerSec: 500,
    maxAngularSpeedDegPerSec: 180,
  },
};

const sampleHandshakeDiagnosis = (
  overrides: Partial<HandshakeAiDiagnoseResponse> = {},
): HandshakeAiDiagnoseResponse => ({
  diagnosisId: 'handshake-diag-001',
  stationId: null,
  overallHealth: 'Critical',
  writeOperationIssued: false,
  totalStations: 2,
  faultedStations: 1,
  pendingAckStations: 1,
  persistenceMetrics: {
    totalWrites: 120,
    failedWrites: 2,
    readOnlyQueries: 48,
    lastWriteDurationMs: 14.5,
    averageWriteDurationMs: 12.1,
    maxWriteDurationMs: 88.4,
    p95WriteDurationMs: 68.5,
  },
  stations: [
    {
      stationId: 'station-1',
      state: 'Faulted',
      connected: true,
      recipeVersion: 'v1',
      faultCode: 'PERSISTENCE_ERR',
      lastStatusCode: '500',
      updatedAt: '2026-12-25T08:00:00Z',
      busy: false,
      ack: false,
      done: false,
      ready: false,
    },
    {
      stationId: 'station-2',
      state: 'AwaitingResultAck',
      connected: false,
      recipeVersion: 'v1',
      faultCode: null,
      lastStatusCode: '200',
      updatedAt: '2026-12-25T08:00:00Z',
      busy: false,
      ack: false,
      done: true,
      ready: false,
    },
  ],
  findings: [
    {
      severity: 'Critical',
      category: 'StationFault',
      title: '工位 station-1 处于 Faulted 故障状态',
      detail: 'FaultCode=PERSISTENCE_ERR，Connected=true。',
      recommendedAction: '排查相机/PLC 通信或持久化异常原因，确认现场机械手处于安全位置后，由人工显式执行 Reset 恢复。',
      stationId: 'station-1',
    },
    {
      severity: 'Warning',
      category: 'PersistenceLatency',
      title: '握手持久化 P95 写入延迟过高（68.50ms > 50ms）',
      detail: 'P95=68.50ms，总写入=120 次。',
      recommendedAction: '检查磁盘 I/O 负载并确认握手数据库部署在本地高速 SSD 上。',
      stationId: null,
    },
  ],
  recommendations: [
    '排查相机/PLC 通信或持久化异常原因，确认现场机械手处于安全位置后，由人工显式执行 Reset 恢复。',
    '检查磁盘 I/O 负载并确认握手数据库部署在本地高速 SSD 上。',
  ],
  summary: '共 2 个工位握手健康度=Critical，Faulted=1，未确认结果积压=1，持久化失败=2，P95 写入延迟=68.50ms，共识别 2 项发现。',
  narrative: '[机器人/工位握手只读诊断] station-1 故障且存在持久化延迟异常，未执行任何运动或 ACK 写操作。',
  providerId: 'local-rules',
  modelVersion: 'deterministic-v1',
  aiUsed: false,
  auditTraceId: 'ai-handshake-trace-1',
  createdAt: '2026-12-25T08:00:00Z',
  ...overrides,
});

const sampleDatasetHealth = (
  overrides: Partial<DatasetHealthCheckResponse> = {},
): DatasetHealthCheckResponse => ({
  checkId: 'dataset-health-001',
  collection: null,
  overallHealth: 'Warning',
  healthScore: 72,
  totalItems: 45,
  sampledItems: 45,
  labelDistribution: {
    OK: 40,
    NG: 5,
  },
  missingOrCorruptCount: 3,
  duplicateCount: 5,
  duplicateRate: 0.1111,
  abnormalResolutionCount: 2,
  abnormalResolutionRate: 0.0444,
  findings: [
    {
      severity: 'Critical',
      category: 'Integrity',
      title: '检测到 3 个缺失或损坏样本',
      detail: '完整性扫描发现缺失/无法解码样本 3 个（示例：batch/img_01.png(missing-file)）。',
      recommendedAction: '对损坏或缺失路径执行样本清洗，剔除无效索引记录并从原始归档重新补采或导入。',
    },
    {
      severity: 'Warning',
      category: 'LabelBalance',
      title: 'OK/NG 样本分布失衡（比例 8.0:1）',
      detail: '当前采样中 OK=40，NG=5，少数类（NG）占比过低。',
      recommendedAction: '针对少数类（NG）补充真实产线样本或从历史 Trace 中筛选典型样本入库。',
    },
  ],
  recommendations: [
    '对损坏或缺失路径执行样本清洗，剔除无效索引记录并从原始归档重新补采或导入。',
    '针对少数类（NG）补充真实产线样本或从历史 Trace 中筛选典型样本入库。',
  ],
  summary: '全局媒体库健康评分=72/100（Warning），样本总数=45，缺失/损坏=3，重复率=11.1%，异常分辨率占比=4.4%，共识别 2 项问题。',
  narrative: '[媒体库与数据集质量体检] 建议优先清洗 3 个损坏路径并补充 NG 样本。',
  providerId: 'local-rules',
  modelVersion: 'deterministic-v1',
  aiUsed: false,
  auditTraceId: 'ai-dataset-trace-1',
  createdAt: '2026-12-25T08:05:00Z',
  ...overrides,
});

beforeEach(stubBrowserApis);
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('RobotPanel 与 DatasetValidationPanel 只读 AI 诊断 UI', () => {
  it('RobotPanel 点击「AI 握手与通信诊断」后调用只读诊断接口并展示工位、持久化指标与排障建议，绝不触发运动或 ACK', async () => {
    const fetchMock = vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url === '/api/robots') return Promise.resolve(jsonResponse([sampleRobot]));
      if (url.startsWith('/api/robot-traces')) return Promise.resolve(jsonResponse([]));
      if (url === ai.devicesHandshakeDiagnose) return Promise.resolve(jsonResponse(sampleHandshakeDiagnosis()));
      return Promise.resolve(jsonResponse({}));
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<RobotPanel open onClose={() => undefined} />);
    await flush();

    const btn = await screen.findByRole('button', { name: 'AI 握手与通信诊断' });
    fireEvent.click(btn);

    await waitFor(() => {
      expect(fetchMock).toHaveBeenCalledWith(
        ai.devicesHandshakeDiagnose,
        expect.objectContaining({ method: 'POST' }),
      );
    });

    // 严格只读：绝不调用任何运动、目标下发或 ACK 接口
    const calledUrls = fetchMock.mock.calls.map((c) => String(c[0]));
    expect(calledUrls.some((u) => u.includes('/target') || u.includes('/ack') || u.includes('/connect') || u.includes('/reset'))).toBe(false);

    expect(await screen.findByText('只读未写 ACK/运动')).toBeInTheDocument();
    expect(screen.getByText(/共 2 个工位握手健康度=Critical/)).toBeInTheDocument();
    expect(screen.getByText(/station-1:/)).toBeInTheDocument();
    expect(screen.getByText('写入失败: 2')).toBeInTheDocument();
    expect(screen.getByText('P95 延迟: 68.50 ms')).toBeInTheDocument();
    expect(screen.getByText('工位 station-1 处于 Faulted 故障状态')).toBeInTheDocument();
    expect(screen.getByText(/由人工显式执行 Reset 恢复/)).toBeInTheDocument();
  });

  it('RobotPanel 诊断接口失败时显示错误提示', async () => {
    const fetchMock = vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url === '/api/robots') return Promise.resolve(jsonResponse([sampleRobot]));
      if (url.startsWith('/api/robot-traces')) return Promise.resolve(jsonResponse([]));
      if (url === ai.devicesHandshakeDiagnose) {
        return Promise.resolve(new Response(JSON.stringify({ detail: '诊断服务暂不可用' }), {
          status: 503,
          headers: { 'Content-Type': 'application/json' },
        }));
      }
      return Promise.resolve(jsonResponse({}));
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<RobotPanel open onClose={() => undefined} />);
    await flush();

    fireEvent.click(await screen.findByRole('button', { name: 'AI 握手与通信诊断' }));
    expect(await screen.findByText(/诊断服务暂不可用|AI 握手与通信诊断失败/)).toBeInTheDocument();
  });

  it('DatasetValidationPanel 点击「AI 数据集质量体检」后调用体检接口并展示健康评分、标签均衡度、重复率与清洗建议', async () => {
    const fetchMock = vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url === '/api/validation/datasets') return Promise.resolve(jsonResponse([tuningDataset('A').dataset]));
      if (url === '/api/traces?take=500' || url === '/api/media/items?take=500') return Promise.resolve(jsonResponse([]));
      if (url === '/api/validation/datasets/A') return Promise.resolve(jsonResponse(tuningDataset('A')));
      if (url === '/api/validation/datasets/A/runs') return Promise.resolve(jsonResponse([]));
      if (url === ai.datasetsHealthCheck) return Promise.resolve(jsonResponse(sampleDatasetHealth()));
      return Promise.resolve(jsonResponse({}));
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<DatasetValidationPanel open onClose={() => undefined} />);
    await flush();

    const btn = await screen.findByRole('button', { name: 'AI 数据集质量体检' });
    fireEvent.click(btn);

    await waitFor(() => {
      expect(fetchMock).toHaveBeenCalledWith(
        ai.datasetsHealthCheck,
        expect.objectContaining({ method: 'POST' }),
      );
    });

    expect(await screen.findByText('健康评分 72/100')).toBeInTheDocument();
    expect(screen.getByText('OK: 40')).toBeInTheDocument();
    expect(screen.getByText('NG: 5')).toBeInTheDocument();
    expect(screen.getByText('检测到 3 个缺失或损坏样本')).toBeInTheDocument();
    expect(screen.getByText('OK/NG 样本分布失衡（比例 8.0:1）')).toBeInTheDocument();
    expect(screen.getByText(/对损坏或缺失路径执行样本清洗/)).toBeInTheDocument();
    expect(screen.getByText(/全局媒体库健康评分=72\/100/)).toBeInTheDocument();
  });
});
