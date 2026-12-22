import { describe, expect, it } from 'vitest';
import {
  clampRoi,
  classifyExposure,
  editRoiField,
  exposureStats,
  magnifier,
  readPixel16,
  readPixel8,
  syncViewports,
  toPhysical,
  type Calibration2D,
} from '../domain/imageDebug';
import type { PixelBuffer } from '../domain/imagePixels';

const buffer = (width: number, height: number, paint: (x: number, y: number) => number): PixelBuffer => {
  const data = new Uint8ClampedArray(width * height * 4);
  for (let y = 0; y < height; y += 1) {
    for (let x = 0; x < width; x += 1) {
      const v = paint(x, y);
      const offset = (y * width + x) * 4;
      data[offset] = v;
      data[offset + 1] = v;
      data[offset + 2] = v;
      data[offset + 3] = 255;
    }
  }
  return { data, width, height, grayscale: false };
};

describe('imageDebug pointer readout', () => {
  it('reads gray + rgb and rejects out-of-bounds', () => {
    const image = buffer(4, 2, (x, y) => x * 10 + y);
    expect(readPixel8(image, 2, 1)?.gray).toBe(21);
    expect(readPixel8(image, 2, 1)?.rgb).toEqual({ r: 21, g: 21, b: 21 });
    expect(readPixel8(image, 9, 9)).toBeNull();
  });

  it('reads 16-bit raw value and applies window level for display', () => {
    const raw = new Uint16Array([0, 32768, 65535]);
    const at0 = readPixel16(raw, 3, 1, 0, 0, { center: 32768, width: 65535 });
    expect(at0?.rawValue).toBe(0);
    expect(at0?.displayValue).toBe(0);
    const mid = readPixel16(raw, 3, 1, 1, 0, { center: 32768, width: 65535 });
    expect(mid?.rawValue).toBe(32768);
    expect(mid?.displayValue).toBe(128);
  });

  it('converts image coordinates to physical mm via calibration', () => {
    const calibration: Calibration2D = { mmPerPixelX: 0.05, mmPerPixelY: 0.1, originXMm: 1 };
    expect(toPhysical(100, 10, calibration)).toEqual({ xMm: 6, yMm: 1 });
    expect(toPhysical(100, 10)).toBeUndefined();
  });
});

describe('imageDebug magnifier and exposure', () => {
  it('builds a size×size neighborhood with min/max', () => {
    const image = buffer(5, 5, (x, y) => x + y);
    const patch = magnifier(image, 2, 2, 3);
    expect(patch.size).toBe(3);
    expect(patch.min).toBe(2); // (0,0) in patch → gray 2
    expect(patch.max).toBe(6); // (4,4) in patch → gray 6
  });

  it('classifies over/under/normal exposure', () => {
    expect(classifyExposure(255)).toBe('over');
    expect(classifyExposure(0)).toBe('under');
    expect(classifyExposure(128)).toBe('normal');
  });

  it('summarizes exposure counts and ratios', () => {
    const stats = exposureStats([255, 255, 0, 128], 255);
    expect(stats.over).toBe(2);
    expect(stats.under).toBe(1);
    expect(stats.total).toBe(4);
    expect(stats.overRatio).toBeCloseTo(0.5, 6);
  });
});

describe('imageDebug ROI editing and sync viewport', () => {
  it('clamps ROI into image bounds', () => {
    expect(clampRoi({ x: -5, y: -5, width: 999, height: 999 }, 10, 8)).toEqual({ x: 0, y: 0, width: 10, height: 8 });
  });

  it('clamps a single-field ROI edit', () => {
    const roi = { x: 0, y: 0, width: 10, height: 5 };
    expect(editRoiField(roi, 'x', -3, 10, 5)).toMatchObject({ x: 0 });
    expect(editRoiField(roi, 'width', 4, 10, 5)).toMatchObject({ width: 4 });
    expect(editRoiField(roi, 'width', 999, 10, 5)).toMatchObject({ width: 10 });
  });

  it('links result viewport to original when synced', () => {
    const orig = { scaleX: 2, scaleY: 2, translateX: 5, translateY: 6 };
    const res = { scaleX: 1, scaleY: 1, translateX: 0, translateY: 0 };
    expect(syncViewports(orig, res, true).result).toEqual(orig);
    expect(syncViewports(orig, res, false).result).toEqual(res);
  });
});