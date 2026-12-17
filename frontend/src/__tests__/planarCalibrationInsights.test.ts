import { describe, expect, it } from 'vitest';
import { comparePlaneFrames, convexHull, errorArrows, planeFrameSignature, pointInConvex, type PlanarTransform } from '../domain/planarCalibrationInsights';

function affine(h00: number, h01: number, h02: number, h10: number, h11: number, h12: number, frame = 'Workpiece', unit = 'mm'): PlanarTransform {
  return { targetFrame: frame, targetUnit: unit, h00, h01, h02, h10, h11, h12, h20: 0, h21: 0, h22: 1 };
}

describe('planar calibration insights', () => {
  const frame = affine(0.1, 0, -10, 0, 0.1, -10);

  it('reads the world origin and axis directions from the homography', () => {
    const signature = planeFrameSignature(frame);
    expect(signature.originFinite).toBe(true);
    expect(signature.originImageX).toBeCloseTo(100);
    expect(signature.originImageY).toBeCloseTo(100);
    expect(signature.axisXDeg).toBeCloseTo(0);
    expect(signature.axisYDeg).toBeCloseTo(90);
    expect(signature.handedness).toBe('preserved');
  });

  it('flags a same-named plane whose unit, origin or axis differs, and ignores a different frame name', () => {
    const current = planeFrameSignature(frame);
    expect(comparePlaneFrames(current, planeFrameSignature(affine(0.1, 0, -10, 0, 0.1, -10, 'Fixture')))).toEqual([]);
    expect(comparePlaneFrames(current, current)).toEqual([]);
    expect(comparePlaneFrames(current, planeFrameSignature(affine(0.1, 0, -10, 0, 0.1, -10, 'Workpiece', 'cm'))).map((item) => item.kind)).toContain('unit');
    const shifted = comparePlaneFrames(current, planeFrameSignature(affine(0.1, 0, -12, 0, 0.1, -10)));
    expect(shifted.some((item) => item.kind === 'origin' && item.distancePx > 5)).toBe(true);
    const mirrored = comparePlaneFrames(current, planeFrameSignature(affine(0.1, 0, -10, 0, -0.1, 10)));
    expect(mirrored.map((item) => item.kind)).toEqual(expect.arrayContaining(['axisY', 'handedness']));
  });

  it('keeps the worst index and magnifies a tiny residual arrow', () => {
    const { arrows, gain } = errorArrows([
      { index: 3, worldX: 0, worldY: 0, dx: 0.001, dy: 0, error: 0.001 },
      { index: 4, worldX: 40, worldY: 20, dx: 0, dy: 0.01, error: 0.01 }
    ], 4);
    expect(gain).toBeGreaterThan(1);
    expect(arrows.find((arrow) => arrow.worst)?.index).toBe(4);
    expect(arrows.find((arrow) => arrow.index === 4)?.y2).toBeGreaterThan(20);
  });

  it('treats the hull interior as covered and the outside as extrapolation', () => {
    const hull = convexHull([{ x: 0, y: 0 }, { x: 10, y: 0 }, { x: 10, y: 8 }, { x: 0, y: 8 }]);
    expect(pointInConvex({ x: 5, y: 4 }, hull)).toBe(true);
    expect(pointInConvex({ x: 0, y: 0 }, hull)).toBe(true);
    expect(pointInConvex({ x: 12, y: 4 }, hull)).toBe(false);
  });
});
