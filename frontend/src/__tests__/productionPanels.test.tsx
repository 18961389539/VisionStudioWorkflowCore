import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AlarmPanel } from '../pages/production/AlarmPanel';
import { DeviceStatusPanel } from '../pages/production/DeviceStatusPanel';
import { InspectionImagePanel } from '../pages/production/InspectionImagePanel';
import { InspectionResultPanel } from '../pages/production/InspectionResultPanel';
import { MeasurementResultPanel } from '../pages/production/MeasurementResultPanel';
import ProductionPage from '../pages/production/ProductionPage';
import { RecipeSwitchPanel } from '../pages/production/RecipeSwitchPanel';
import type { OperatorConsoleSnapshot } from '../pages/production/productionConsole';
import type { NodeRunReport } from '../domain/types';

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

class ResizeObserverStub {
  observe() { /* jsdom 不提供布局，测试只验证渲染结果 */ }
  unobserve() { /* no-op */ }
  disconnect() { /* no-op */ }
}

beforeEach(() => vi.stubGlobal('ResizeObserver', ResizeObserverStub));

const snapshot: OperatorConsoleSnapshot = {
  status: {
    stationId: 'default',
    state: 'Stopped',
    jobId: 'job-a',
    lockedJobVersion: null,
    cycleCount: 12,
    okCount: 10,
    ngCount: 2,
    errorCount: 0,
    consecutiveFailures: 0,
    watchdogTrips: 0,
    lastDurationMs: 38.2,
    lastDisposition: 'NG',
    productionLocked: false,
  },
  job: { name: 'Bracket inspection', publishedVersion: 3 },
  config: { jobId: 'job-a' },
  latestTrace: {
    runId: 'run-1',
    startedAt: '2026-12-22T08:00:00Z',
    disposition: 'NG',
    executionStatus: 'Completed',
    totalDurationMs: 38.2,
    hasPreview: true,
    previewWidth: 1920,
    previewHeight: 1080,
    nodeReports: [{
      nodeId: 'width-1',
      nodeType: 'measure.caliperWidth',
      success: true,
      durationMs: 4,
      summary: { value: 10.02, nominal: 10, tolerance: 0.05, deviation: 0.02, unit: 'mm', passed: false, found: true },
    } as unknown as NodeRunReport],
    overlays: [],
  },
  recentTraces: [
    { runId: 'run-1', startedAt: '2026-12-22T08:00:00Z', disposition: 'NG', totalDurationMs: 38.2 },
    { runId: 'run-2', startedAt: '2026-12-22T07:59:00Z', disposition: 'OK', totalDurationMs: 37.8 },
    { runId: 'run-3', startedAt: '2026-12-22T07:58:00Z', disposition: 'REVIEW', totalDurationMs: 39.1 },
    { runId: 'run-4', startedAt: '2026-12-22T07:57:00Z', disposition: 'ERROR', totalDurationMs: 12.0 },
  ],
  activeAlarms: [{ id: 'a1', code: 'PROD-RUN-FAILURE', severity: 'Error', source: 'ProductionRuntime',
    message: 'Cycle failed: width over tolerance', active: true, acknowledged: false,
    raisedAt: '2026-12-22T08:00:00Z', occurrenceCount: 1 }],
  alarmSummary: { activeCount: 1, criticalCount: 0, pendingCount: 1 },
  assets: [
    { kind: 'Camera', id: 'cam-1', name: 'Camera 1', driver: 'basler', level: 'Healthy', state: 'Connected',
      connected: true, activity: 'running', updatedAt: '2026-12-22T08:00:00Z' },
    { kind: 'Device', id: 'plc-1', name: 'S7 PLC', driver: 'S7NetPlusDeviceDriver', level: 'Degraded',
      state: 'Connected', connected: true, activity: 'polling', error: 'retry count 2',
      updatedAt: '2026-12-22T08:00:00Z' },
  ],
  inference: { backend: 'ONNX Runtime', version: '1.20', available: true, detail: 'ready' },
  consecutiveNg: 1,
  capturedAt: '2026-12-22T08:00:00Z',
};

describe('production panels', () => {
  it('shows the current judgement and OK/NG/error/review counts', () => {
    render(<InspectionResultPanel snapshot={snapshot} />);
    expect(screen.getByText('当前判定')).toBeTruthy();
    expect(screen.getAllByText('NG').length).toBeGreaterThan(0);
    expect(screen.getAllByText(/异常/).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/待复检/).length).toBeGreaterThan(0);
  });

  it('renders measured value, limits, deviation and unit', () => {
    render(<MeasurementResultPanel trace={snapshot.latestTrace} />);
    expect(screen.getByText('10.020')).toBeTruthy();
    expect(screen.getByText('9.950')).toBeTruthy();
    expect(screen.getByText('10.050')).toBeTruthy();
    expect(screen.getByText('mm')).toBeTruthy();
    expect(screen.getAllByText('超差').length).toBeGreaterThan(0);
  });

  it('shows residual, valid edge points, coverage and quality grade for unreliable fits', () => {
    const trace = {
      ...snapshot.latestTrace!,
      nodeReports: [{
        nodeId: 'circle-1',
        nodeType: 'measure.fitCircle',
        success: true,
        durationMs: 5,
        summary: {
          value: 10.013, nominal: 10, tolerance: 0.05, deviation: 0.013, unit: 'mm',
          passed: false, found: true, qualityGrade: 'Uncertain', reasonCode: 'rmsExceeded',
          residualRms: 0.42, coverageRatio: 0.962, inlierCount: 186, sampleCount: 200,
          calibrationStatus: 'Valid',
          decision: 'Review', isReliable: false, conditionsMet: false, requiresManualReview: true,
          failureReason: 'rmsExceeded', fitResidual: 0.42, inlierRatio: 0.93, edgeStrength: 0.75,
          coverage: 0.962, calibrationId: 'cal-1', calibrationVersion: '3', uncertaintyKind: 'AlgorithmEstimate',
        },
      } as unknown as NodeRunReport],
    };
    render(<MeasurementResultPanel trace={trace} />);
    expect(screen.queryByText('0.420')).toBeNull();
    expect(screen.getAllByText('需人工复核').length).toBeGreaterThan(0);
    expect(screen.getAllByText('可信判定').length).toBeGreaterThan(0);

    fireEvent.click(screen.getByRole('switch', { name: '详细列' }));
    expect(screen.getByText('0.420')).toBeTruthy();
    expect(screen.getByText('186/200')).toBeTruthy();
    expect(screen.getByText('96.2%')).toBeTruthy();
    expect(screen.getByText('需复检')).toBeTruthy();
    expect(screen.getByText('rmsExceeded')).toBeTruthy();
  });

  it('highlights asymmetric tolerance violations using passed/bounds instead of symmetric half-width', () => {
    const trace = {
      ...snapshot.latestTrace!,
      nodeReports: [{
        nodeId: 'asym-1',
        nodeType: 'measure.caliperWidth',
        success: true,
        durationMs: 4,
        summary: {
          value: 10.02, nominal: 10.0, lowerLimit: 9.99, upperLimit: 10.01,
          deviation: 0.02, unit: 'mm', passed: false, found: true,
        },
      } as unknown as NodeRunReport],
    };
    render(<MeasurementResultPanel trace={trace} />);
    const dev = screen.getByText('0.020');
    expect(dev.style.color).toBe('var(--vs-text-danger)');
  });

  it('hides action buttons and alarm acknowledge buttons in kiosk mode', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).includes('/api/production/operator-console')) {
        return new Response(JSON.stringify(snapshot), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      return new Response('{}', { status: 404 });
    }));
    render(<ProductionPage kiosk />);
    await waitFor(() => expect(screen.getByText('Bracket inspection')).toBeTruthy());
    expect(screen.queryByRole('button', { name: '启动' })).toBeNull();
    expect(screen.queryByRole('button', { name: '换型' })).toBeNull();
    expect(screen.queryByRole('button', { name: '确认' })).toBeNull();
  });

  it('supports frame freeze and measurement-to-overlay highlight', () => {
    const onSelect = vi.fn();
    const trace = {
      ...snapshot.latestTrace!,
      overlays: [{ id: 'ov-1', nodeId: 'width-1', type: 'Rectangle' as const, x: 10, y: 10, width: 50, height: 20 }],
    };
    const { container } = render(
      <>
        <InspectionImagePanel trace={trace} highlightedNodeId="width-1" />
        <MeasurementResultPanel trace={trace} selectedNodeId="width-1" onSelectNode={onSelect} />
      </>,
    );
    fireEvent.click(screen.getByRole('button', { name: '冻结画面 (F)' }));
    expect(screen.getByText(/画面已冻结/)).toBeTruthy();
    expect(screen.getByRole('button', { name: '恢复实时 (F)' })).toBeTruthy();
    expect(container.querySelector('.production-measurement-row-selected')).toBeTruthy();
    const rect = container.querySelector('svg.production-overlay rect');
    expect(rect?.getAttribute('stroke-width')).toBe('4');
  });

  it('supports batch acknowledging non-critical alarms and viewing all alarms when over 8', () => {
    const manyAlarms = Array.from({ length: 10 }, (_, idx) => ({
      id: `alarm-${idx + 1}`,
      code: `CODE-${idx + 1}`,
      severity: idx === 0 ? ('Critical' as const) : ('Warning' as const),
      source: 'ProductionRuntime',
      message: `Alarm message ${idx + 1}`,
      active: true,
      acknowledged: false,
      raisedAt: '2026-12-22T08:00:00Z',
      occurrenceCount: 1,
    }));
    const onBatchAck = vi.fn();
    render(
      <AlarmPanel
        snapshot={{
          ...snapshot,
          activeAlarms: manyAlarms,
          alarmSummary: { activeCount: 10, criticalCount: 1, pendingCount: 10 },
        }}
        onAck={() => undefined}
        onBatchAck={onBatchAck}
      />,
    );
    fireEvent.click(screen.getByRole('button', { name: '批量确认(9)' }));
    fireEvent.click(document.querySelector('.ant-popconfirm-buttons .ant-btn-primary') as HTMLElement);
    expect(onBatchAck).toHaveBeenCalledWith(manyAlarms.slice(1).map((a) => a.id));
    fireEvent.click(screen.getByRole('button', { name: '查看全部' }));
    expect(screen.getByText('全部活动报警（10）')).toBeTruthy();
  });

  it('shows manual review buttons when current judgement is Review and calls review handler', () => {
    const onReview = vi.fn();
    render(
      <InspectionResultPanel
        snapshot={{
          ...snapshot,
          status: { ...snapshot.status, lastDisposition: 'REVIEW' },
          latestTrace: { ...snapshot.latestTrace!, disposition: 'REVIEW' },
        }}
        onReviewDecision={onReview}
      />,
    );
    fireEvent.click(screen.getByRole('button', { name: '复判 OK' }));
    fireEvent.click(screen.getByRole('button', { name: '确认 OK' }));
    expect(onReview).toHaveBeenCalledWith('run-1', 'OK');
  });

  it('filters history records by disposition and runId search in ProductionPage', async () => {
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/production/operator-console')) {
        return new Response(JSON.stringify(snapshot), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      if (url.includes('/api/production/stations')) {
        return new Response(JSON.stringify([{ stationId: 'default', name: '主工位' }, { stationId: 'st-2', name: '二号工位' }]),
          { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      return new Response('{}', { status: 404 });
    }));
    render(<ProductionPage />);
    await waitFor(() => expect(screen.getByText('Bracket inspection')).toBeTruthy());
    fireEvent.click(screen.getByRole('button', { name: '历史查询 (H)' }));
    expect(screen.getByText('run-1')).toBeTruthy();
    expect(screen.getByText('run-2')).toBeTruthy();

    fireEvent.change(screen.getByPlaceholderText('搜索运行 ID'), { target: { value: 'run-2' } });
    expect(screen.queryByText('run-1')).toBeNull();
    expect(screen.getByText('run-2')).toBeTruthy();

    fireEvent.click(screen.getByRole('button', { name: '暂停' }));
    expect(screen.getByRole('button', { name: '恢复刷新' })).toBeTruthy();
  });

  it('marks unconfigured equipment categories instead of hiding them', () => {
    render(<DeviceStatusPanel snapshot={snapshot} />);
    expect(screen.getByText('相机')).toBeTruthy();
    expect(screen.getByText('PLC')).toBeTruthy();
    expect(screen.getAllByText('光源').length).toBeGreaterThan(0);
    expect(screen.getByText('推理设备')).toBeTruthy();
    expect(screen.getAllByText('未配置').length).toBeGreaterThan(0);
  });

  it('runs the recipe dependency preflight and exposes camera/calibration/model categories', async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url === '/api/jobs') {
        return new Response(JSON.stringify([{ id: 'job-a', name: 'Bracket inspection', publishedVersion: 3 }]),
          { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      if (url === '/api/production/recipe-preflight') {
        return new Response(JSON.stringify({
          compatible: true, jobId: 'job-a', version: 3, workflowHash: 'wf', manifestHash: 'manifest',
          checks: [
            { category: 'Camera', expectedItems: 1, passed: true, drifts: [] },
            { category: 'Calibration', expectedItems: 2, passed: true, drifts: [] },
            { category: 'ModelAsset', expectedItems: 1, passed: true, drifts: [] },
          ],
          blockers: [],
        }), { status: 200, headers: { 'Content-Type': 'application/json' } });
      }
      return new Response('{}', { status: 404 });
    });
    vi.stubGlobal('fetch', fetchMock);

    render(<RecipeSwitchPanel snapshot={snapshot} />);
    await act(async () => { await Promise.resolve(); });
    fireEvent.click(screen.getByRole('button', { name: '校验依赖' }));
    await waitFor(() => expect(screen.getByText('依赖校验通过，可以换型')).toBeTruthy());
    expect(screen.getByText('相机')).toBeTruthy();
    expect(screen.getByText('标定')).toBeTruthy();
    expect(screen.getByText('模型依赖')).toBeTruthy();
  });
});