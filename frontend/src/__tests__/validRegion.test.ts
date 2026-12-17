import { describe, expect, it } from 'vitest';
import type { Edge, Node } from '@xyflow/react';
import type { PixelBuffer } from '../domain/imagePixels';
import { evaluateValidRegionUsage, findUndistortFrameSource } from '../domain/validRegion';

function maskBuffer(width = 10, height = 10, isValid: (x: number, y: number) => boolean): PixelBuffer {
  const data = new Uint8ClampedArray(width * height * 4);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      const value = isValid(x, y) ? 255 : 0;
      const offset = (y * width + x) * 4;
      data[offset] = value; data[offset + 1] = value; data[offset + 2] = value; data[offset + 3] = 255;
    }
  }
  return { data, width, height, grayscale: true };
}

const node = (id: string, typeKey: string): Node => ({ id, position: { x: 0, y: 0 }, data: { typeKey } });

describe('undistortion valid region tracing', () => {
  it('finds the upstream undistortion source through pixel-preserving nodes', () => {
    const nodes = [node('camera', 'image.acquire'), node('undistort', 'image.undistort'), node('filter', 'image.gaussian'), node('measure', 'measure.caliper')];
    const edges: Edge[] = [
      { id: 'a', source: 'camera', sourceHandle: 'image', target: 'undistort', targetHandle: 'image' },
      { id: 'b', source: 'undistort', sourceHandle: 'image', target: 'filter', targetHandle: 'image' },
      { id: 'c', source: 'filter', sourceHandle: 'image', target: 'measure', targetHandle: 'image' }
    ];
    const preserving = new Set(['image.gaussian', 'measure.caliper']);
    expect(findUndistortFrameSource('measure', nodes, edges, preserving)).toBe('undistort');
    expect(findUndistortFrameSource('undistort', nodes, edges, preserving)).toBe('undistort');
  });

  it('stops at frame-changing steps instead of reusing a stale mask', () => {
    const nodes = [node('camera', 'image.acquire'), node('undistort', 'image.undistort'), node('crop', 'image.crop'), node('measure', 'measure.caliper')];
    const edges: Edge[] = [
      { id: 'a', source: 'camera', sourceHandle: 'image', target: 'undistort', targetHandle: 'image' },
      { id: 'b', source: 'undistort', sourceHandle: 'image', target: 'crop', targetHandle: 'image' },
      { id: 'c', source: 'crop', sourceHandle: 'image', target: 'measure', targetHandle: 'image' }
    ];
    expect(findUndistortFrameSource('measure', nodes, edges, new Set(['measure.caliper']))).toBeUndefined();
  });

  it('also treats parameter-conditioned frame changes as a boundary', () => {
    const nodes = [node('undistort', 'image.undistort'), node('filter', 'image.filter'), node('measure', 'measure.caliper')];
    const edges: Edge[] = [
      { id: 'b', source: 'undistort', sourceHandle: 'image', target: 'filter', targetHandle: 'image' },
      { id: 'c', source: 'filter', sourceHandle: 'image', target: 'measure', targetHandle: 'image' }
    ];
    expect(findUndistortFrameSource('measure', nodes, edges, new Set(['image.filter', 'measure.caliper']), item => item.id === 'filter')).toBeUndefined();
  });
});

describe('valid region usage sampling', () => {
  const buffer = maskBuffer(10, 10, (x, y) => x >= 2 && x <= 7 && y >= 2 && y <= 7);

  it('accepts an ROI and line fully inside the valid region', () => {
    const usage = evaluateValidRegionUsage(buffer, {
      width: 10, height: 10,
      roi: { type: 'Rectangle', x: 2, y: 2, width: 4, height: 4 },
      geometry: { type: 'line', start: { x: 2, y: 5 }, end: { x: 6, y: 5 } }
    });
    expect(usage).toBeDefined();
    expect(usage!.roiSamples).toBeGreaterThan(0);
    expect(usage!.geometrySamples).toBeGreaterThan(0);
    expect(usage!.roiInvalid).toBe(0);
    expect(usage!.geometryInvalid).toBe(0);
    expect(usage!.hasOverlap).toBe(false);
  });

  it('flags an ROI or caliper geometry that reaches into the black border', () => {
    const usage = evaluateValidRegionUsage(buffer, {
      width: 10, height: 10,
      roi: { type: 'Rectangle', x: 6, y: 2, width: 4, height: 5 },
      geometry: { type: 'line', start: { x: 8, y: 2 }, end: { x: 8, y: 8 } }
    });
    expect(usage!.roiInvalid).toBeGreaterThan(0);
    expect(usage!.geometryInvalid).toBeGreaterThan(0);
    expect(usage!.hasOverlap).toBe(true);
    expect(usage!.invalidRatio).toBeGreaterThan(0);
  });

  it('samples circles and scaled mask buffers against the display frame', () => {
    const scaled = maskBuffer(20, 20, (x, y) => x >= 4 && x <= 15 && y >= 4 && y <= 15);
    const inside = evaluateValidRegionUsage(scaled, {
      width: 10, height: 10,
      geometry: { type: 'circle', center: { x: 4.5, y: 4.5 }, radius: 1.5, band: 0.5 }
    });
    expect(inside!.geometryInvalid).toBe(0);
    const outside = evaluateValidRegionUsage(scaled, {
      width: 10, height: 10,
      geometry: { type: 'circle', center: { x: 1, y: 5 }, radius: 2 }
    });
    expect(outside!.geometryInvalid).toBeGreaterThan(0);
    expect(outside!.hasOverlap).toBe(true);
  });
});
