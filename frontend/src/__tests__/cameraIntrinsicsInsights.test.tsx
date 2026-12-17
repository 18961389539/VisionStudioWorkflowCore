import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  CameraWorkingProfileFields,
  IntrinsicsInsightsPanel,
  WorkingProfileSummary
} from '../components/CameraIntrinsicsInsightsPanel';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function stubBrowserApis() {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* no layout in jsdom */ }
    unobserve() { /* no-op */ }
    disconnect() { /* no-op */ }
  });
}

const completeProfile = {
  workingMode: 'freeRun',
  roiMode: 'fullSensor',
  roiOffsetX: 0,
  roiOffsetY: 0,
  roiWidth: 640,
  roiHeight: 480,
  imageWidth: 640,
  imageHeight: 480,
  lensType: 'pinhole' as const,
  lensSetting: 'focal 8mm, F4'
};

function summaryWithReports() {
  return {
    rms: 0.12,
    coverageHeatmapJson: JSON.stringify({
      imageWidth: 640, imageHeight: 480, gridColumns: 2, gridRows: 2,
      totalCells: 4, edgeCells: 4, coveredCells: 3, coveredEdgeCells: 3,
      coveredRatio: 0.75, edgeCoverageRatio: 0.75,
      heatmap: [[2, 0], [1, 4]],
      blindCells: [{ column: 1, row: 0, x0: 0, y0: 0, x1: 0, y1: 0, edge: true }],
      edgeBlindCells: [{ column: 1, row: 0, x0: 0, y0: 0, x1: 0, y1: 0, edge: true }],
      views: []
    }),
    heldOutReportJson: JSON.stringify({
      heldOutViewIndices: [6, 7], trainingViewCount: 6, heldOutViewCount: 2, edgeRatio: 0.6,
      aggregate: {
        overallRms: 0.31,
        center: { rms: 0.12, count: 40 },
        edge: { rms: 0.55, count: 24 },
        edgeToCenterRatio: 4.5833,
        worstEdgeViewIndex: 7,
        worstEdgeRms: 0.62
      },
      views: [
        { index: 6, available: true, method: 'pinhole', pointCount: 32, overallRms: 0.24, center: { rms: 0.1, count: 20 }, edge: { rms: 0.44, count: 12 } },
        { index: 7, available: false, reason: 'no pose' }
      ]
    }),
    candidateComparisonJson: JSON.stringify({
      selectedCameraModel: 'pinhole', autoSwitched: false, edgeRatio: 0.6,
      note: 'Report only; the configured cameraModel output is never replaced automatically.',
      candidates: [
        { cameraModel: 'pinhole', available: true, selected: true, rms: 0.12, worstViewRms: 0.21, center: { rms: 0.1, count: 40 }, edge: { rms: 0.55, count: 24 }, heldOutOverallRms: 0.31, heldOutEdgeRms: 0.55, fovCoverageRatio: 0.8, sensorCornerCoverageRatio: 0.75, lensModel: 'brown_conrady' },
        { cameraModel: 'fisheye', available: true, selected: false, rms: 0.2, heldOutEdgeRms: 0.4, fovCoverageRatio: 0.95 },
        { cameraModel: 'telecentric', available: false, selected: false, error: 'telecentric seed missing' }
      ]
    })
  };
}

describe('camera intrinsic insights panel', () => {
  it('renders coverage, held-out zone residuals and report-only candidate comparison', () => {
    stubBrowserApis();
    render(<IntrinsicsInsightsPanel summary={summaryWithReports()} />);
    expect(screen.getByText(/传感器覆盖热图与边缘盲区/)).toBeInTheDocument();
    expect(screen.getByText(/边缘盲区格数/)).toBeInTheDocument();
    expect(screen.getByText(/留出视图中心 \/ 边缘分区残差/)).toBeInTheDocument();
    expect(screen.getByText(/4\.583/)).toBeInTheDocument();
    expect(screen.getByText(/镜头候选对比/)).toBeInTheDocument();
    expect(screen.getByText(/不会自动替换镜头模型/)).toBeInTheDocument();
    expect(screen.getByText('telecentric')).toBeInTheDocument();
    expect(screen.getByText(/telecentric seed missing/)).toBeInTheDocument();
  });

  it('warns until a working profile is complete and embedded in the model', () => {
    stubBrowserApis();
    const { rerender } = render(<WorkingProfileSummary solvedProfile={undefined} />);
    expect(screen.getByText(/发布前需要完整的相机工作配置/)).toBeInTheDocument();
    rerender(<WorkingProfileSummary profile={completeProfile} solvedProfile={undefined} />);
    expect(screen.getByText(/工作配置尚未写入当前标定模型/)).toBeInTheDocument();
    rerender(<WorkingProfileSummary profile={completeProfile} solvedProfile={completeProfile} />);
    expect(screen.getByText(/已记录相机工作配置/)).toBeInTheDocument();
  });

  it('records ROI and resolution with the working profile before solving', () => {
    stubBrowserApis();
    const onChange = vi.fn();
    render(<CameraWorkingProfileFields lensType="pinhole" defaultWidth={640} defaultHeight={480}
      value={undefined} onChange={onChange} />);
    fireEvent.change(screen.getByPlaceholderText(/freeRun/), { target: { value: 'freeRun' } });
    expect(onChange.mock.calls[0][0]).toMatchObject({ workingMode: 'freeRun', roiMode: 'fullSensor', roiWidth: 640, roiHeight: 480 });
    fireEvent.change(screen.getByPlaceholderText(/F4/), { target: { value: 'focal 8mm, F4' } });
    const profile = onChange.mock.calls[onChange.mock.calls.length - 1][0];
    expect(profile).toMatchObject({ lensSetting: 'focal 8mm, F4', roiMode: 'fullSensor',
      roiWidth: 640, roiHeight: 480, imageWidth: 640, imageHeight: 480, lensType: 'pinhole' });
  });
});
