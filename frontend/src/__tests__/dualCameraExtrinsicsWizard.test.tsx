import '@testing-library/jest-dom/vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import DualCameraExtrinsicsWizard, {
  DualCameraExtrinsicsResults,
  previewSyncPairs,
  type DualCameraSolveView
} from '../components/DualCameraExtrinsicsWizard';

function stubBrowserApis() {
  vi.stubGlobal('matchMedia', vi.fn((query: string) => ({
    matches: false, media: query, onchange: null,
    addListener: vi.fn(), removeListener: vi.fn(),
    addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn()
  })));
  vi.stubGlobal('ResizeObserver', class {
    observe() { /* jsdom 无布局 */ }
    unobserve() { /* no-op */ }
    disconnect() { /* no-op */ }
  });
}

const view: DualCameraSolveView = {
  baseline: 80,
  translationRms: 0.01,
  rotationRmsDeg: 0,
  pairs: [
    {
      index: 0, frameA: 10, frameB: 10, frameDelta: 0, timeDelta: 0.001,
      timestampA: 1, timestampB: 1.001,
      boardPoseA: { x: 0, y: 0, z: 400, distance: 400, rotationDeg: 2 },
      boardPoseB: { x: 80, y: 0, z: 400, distance: 407.921, rotationDeg: 2.1 },
      pairBaseline: 80, translationError: 0.01, rotationErrorDeg: 0.02,
      boardDisagreementTranslation: 0.2, boardDisagreementRotationDeg: 0.1,
      role: 'fit', suspectedMismatch: false, mismatchReasons: []
    },
    {
      index: 1, frameA: 12, frameB: 16, frameDelta: 4, timeDelta: 0.2,
      timestampA: 2, timestampB: 2.2,
      boardPoseA: { x: 0, y: 0, z: 400, distance: 400, rotationDeg: 8 },
      boardPoseB: { x: 70, y: 10, z: 390, distance: 396.232, rotationDeg: 14 },
      pairBaseline: 81, translationError: 4, rotationErrorDeg: 3,
      boardDisagreementTranslation: 12, boardDisagreementRotationDeg: 6,
      role: 'fit', suspectedMismatch: true, mismatchReasons: ['timeDelta', 'frameDelta']
    }
  ],
  axes: {
    unit: 'mm', sourceFrame: 'CameraA', targetFrame: 'CameraB',
    aToB: {
      baseline: 80, translation: { x: 80, y: 0, z: 0 }, axis: { x: 1, y: 0, z: 0 },
      axisDefined: true, rotationAxis: { x: 0, y: 0, z: 0 }, rotationDeg: 0
    },
    bToA: {
      baseline: 80, translation: { x: -80, y: 0, z: 0 }, axis: { x: -1, y: 0, z: 0 },
      axisDefined: true, rotationAxis: { x: 0, y: 0, z: 0 }, rotationDeg: 0
    }
  },
  heldOut: {
    heldOutPairCount: 1, reprojectionAvailable: true, reprojectionRms: 0.12,
    scaleDeviation: 0.004, scaleBasis: 'triangulated',
    pairs: [{
      index: 4, reprojectionAvailable: true, reprojectionRmsA: 0.1, reprojectionRmsB: 0.13,
      dualViewRms: 0.12, scaleDeviation: 0.004, scaleBasis: 'triangulated'
    }]
  },
  comparison: {
    applied: true, excludedPairIndices: [5],
    before: { baseline: 100, translationRms: 4, rotationRmsDeg: 0.2, pairCount: 6, rawBaseline: 105 },
    after: { baseline: 100, translationRms: 0.2, rotationRmsDeg: 0.05, pairCount: 5, rawBaseline: 100 },
    baselineDelta: 0, translationRmsDelta: -3.8, rotationRmsDelta: -0.15,
    rawBaselineBefore: 105, rawBaselineAfter: 100, rawBaselineDelta: -5
  },
  support: {
    supportingPairCount: 6, fitPairCount: 9, supportRatio: 6 / 9,
    minoritySupported: false, ambiguousSupport: true,
    clusters: [
      { majority: true, minoritySolution: false, pairCount: 6, pairIndices: [0, 1, 2, 3, 4, 5], baseline: 200, internalTranslationRms: 0.1, internalRotationRmsDeg: 0.05 },
      { majority: false, minoritySolution: true, pairCount: 3, pairIndices: [6, 7, 8], baseline: 100, internalTranslationRms: 0.2, internalRotationRmsDeg: 0.1 }
    ],
    influences: [{
      index: 5, baseline: 96, baselineDelta: -4.2, translationRms: 1,
      translationRmsDelta: -3, rotationRmsDeg: 0.1, rotationRmsDelta: -0.05
    }]
  }
};

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('dual-camera extrinsics wizard', () => {
  it('previews time delta and frame numbers from the pair list before solving', () => {
    stubBrowserApis();
    render(<DualCameraExtrinsicsWizard canApplyToSelectedNode={false} onApplyToSelectedNode={() => undefined} />);
    const pairs = JSON.stringify({
      pairs: [{ timestampA: 1, timestampB: 1.2, frameA: 12, frameB: 16 }]
    });
    fireEvent.change(screen.getAllByRole('textbox')[0], { target: { value: pairs } });
    const preview = previewSyncPairs(pairs)[0];
    expect(preview.frameDelta).toBe(4);
    expect(preview.timeDelta).toBeCloseTo(0.2);
    expect(screen.getByText('12 / 16')).toBeInTheDocument();
    expect(screen.getAllByText('0.200').length).toBeGreaterThan(0);
  });

  it('shows mismatch marks, both baselines, held-out checks and exclusion comparison', () => {
    stubBrowserApis();
    render(<DualCameraExtrinsicsResults view={view} />);
    expect(screen.getByText('12 / 16')).toBeInTheDocument();
    expect(screen.getAllByText('0.200').length).toBeGreaterThan(0);
    expect(screen.getByText('时间差、帧号')).toBeInTheDocument();
    expect(screen.getByText('(1.000, 0.000, 0.000)')).toBeInTheDocument();
    expect(screen.getByText('(-1.000, 0.000, 0.000)')).toBeInTheDocument();
    expect(screen.getAllByText('80.000').length).toBeGreaterThan(0);
    expect(screen.getByText(/0\.120 px/)).toBeInTheDocument();
    expect(screen.getAllByText(/0\.0040/).length).toBeGreaterThan(0);
    expect(screen.getByText('105.000')).toBeInTheDocument();
    expect(screen.getByText('-5.000')).toBeInTheDocument();
    expect(screen.getByText('少数支撑')).toBeInTheDocument();
    expect(screen.getByText('-4.200')).toBeInTheDocument();
  });
});
