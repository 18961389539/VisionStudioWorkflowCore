import { describe, expect, it } from 'vitest';
import {
  applyWindowLevel,
  computeHistogram,
  computeRoiHistogram,
  extractChannel,
  physicalLength,
  rgbToHsv,
  rgbToLab,
  sampleLineProfile,
  type PixelBuffer,
} from '../domain/imageProbe';

const rgbaBuffer = (width: number, height: number, paint: (x: number, y: number) => [number, number, number]): PixelBuffer => {
  const data = new Uint8ClampedArray(width * height * 4);
  for (let y = 0; y < height; y += 1) {
    for (let x = 0; x < width; x += 1) {
      const [r, g, b] = paint(x, y);
      const offset = (y * width + x) * 4;
      data[offset] = r;
      data[offset + 1] = g;
      data[offset + 2] = b;
      data[offset + 3] = 255;
    }
  }
  return { data, width, height, grayscale: false };
};

describe('imageProbe color spaces', () => {
  it('converts primary colors to HSV', () => {
    expect(rgbToHsv(255, 0, 0)).toEqual({ h: 0, s: 1, v: 1 });
    expect(rgbToHsv(0, 255, 0)).toEqual({ h: 120, s: 1, v: 1 });
    const gray = rgbToHsv(128, 128, 128);
    expect(gray.s).toBe(0);
    expect(gray.v).toBeCloseTo(128 / 255, 6);
  });

  it('converts white/black to Lab', () => {
    const white = rgbToLab(255, 255, 255);
    expect(white.l).toBeCloseTo(100, 1);
    expect(Math.abs(white.a)).toBeLessThan(0.5);
    expect(Math.abs(white.b)).toBeLessThan(0.5);
    const black = rgbToLab(0, 0, 0);
    expect(black.l).toBeCloseTo(0, 3);
  });
});

describe('imageProbe sampling and histograms', () => {
  it('extracts gray channel from RGBA', () => {
    const buffer = rgbaBuffer(2, 1, (x) => (x === 0 ? [10, 20, 30] : [40, 50, 60]));
    const { values } = extractChannel(buffer, 'gray');
    expect(values[0]).toBe(20);
    expect(values[1]).toBe(50);
  });

  it('samples a horizontal line profile across a gradient', () => {
    const width = 10;
    const values = Array.from({ length: width }, (_, i) => i);
    const profile = sampleLineProfile(values, width, 1, 0, 0, 9, 0, 10);
    expect(profile).toEqual([0, 1, 2, 3, 4, 5, 6, 7, 8, 9]);
  });

  it('computes a histogram with explicit range', () => {
    expect(computeHistogram([0, 1, 1, 2], { bins: 3, min: 0, max: 2 })).toEqual([1, 2, 1]);
  });

  it('computes ROI histogram from a sub-rectangle', () => {
    const width = 4;
    const values = [0, 0, 5, 5, 0, 0, 5, 5, 0, 0, 5, 5, 0, 0, 5, 5];
    const histogram = computeRoiHistogram(values, width, 4, { x: 2, y: 0, width: 2, height: 4 }, { bins: 2, min: 0, max: 5 });
    expect(histogram).toEqual([0, 8]);
  });
});

describe('imageProbe display helpers', () => {
  it('maps a 16-bit value through window level', () => {
    expect(applyWindowLevel(0, 32768, 65535)).toBe(0);
    expect(applyWindowLevel(65535, 32768, 65535)).toBe(255);
    expect(applyWindowLevel(32768, 32768, 65535)).toBe(128);
  });

  it('converts pixel length to physical size', () => {
    expect(physicalLength(100, 0.05)).toBeCloseTo(5, 9);
  });
});