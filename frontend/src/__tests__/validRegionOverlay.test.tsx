import { describe, expect, it, vi, afterEach } from 'vitest';
import { act, renderHook, waitFor } from '@testing-library/react';
import type { Edge, Node } from '@xyflow/react';
import type { RunResult } from '../domain/types';
import { useValidRegionOverlay } from '../components/useValidRegionOverlay';

const undistortNode: Node = { id: 'undistort', position: { x: 0, y: 0 }, data: { typeKey: 'image.undistort', label: '镜头校正' } };
const measureNode: Node = { id: 'measure', position: { x: 0, y: 0 }, data: { typeKey: 'measure.caliper', label: '卡尺' } };
const edges: Edge[] = [{ id: 'e', source: 'undistort', sourceHandle: 'image', target: 'measure', targetHandle: 'image' }];
const catalog = { runId: 'run-1', images: {
  undistort: {
    image: { portName: 'image', width: 16, height: 16 },
    validMask: { portName: 'validMask', width: 16, height: 16 }
  }
} };
const result = {
  runId: 'run-1', success: true, totalDurationMs: 1, previewAvailable: false, previewWidth: 0, previewHeight: 0,
  nodeReports: [{ nodeId: 'undistort', nodeType: 'image.undistort', success: true, durationMs: 1,
    summary: { validRatio: 0.5, validPixelCount: 128, invalidPixelCount: 128, validMeanIntensity: 200, meanIntensity: 100 } }]
} as RunResult;

afterEach(() => { vi.restoreAllMocks(); });

describe('useValidRegionOverlay', () => {
  it('reports the valid ratio label and stats from the undistortion node report', () => {
    const { result: hook } = renderHook(() => useValidRegionOverlay({
      enabled: true, displayedSource: { nodeId: 'undistort', portName: 'image', width: 16, height: 16 },
      nodes: [undistortNode], edges: [], preservingTypes: new Set(), result, runImageCatalog: catalog,
      lang: 'zh', checkUsage: false
    }));
    expect(hook.current.undistortNodeId).toBe('undistort');
    expect(hook.current.validRatio).toBe(0.5);
    expect(hook.current.overlay?.label).toBe('有效区 50.0% · 黑边 50.0%');
    expect(hook.current.overlay?.width).toBe(16);
  });

  it('loads the validMask, tints invalid pixels and flags measurement geometry outside the valid area', async () => {
    const maskPixels = new Uint8ClampedArray(16 * 16 * 4);
    for (let y = 0; y < 16; y++) for (let x = 0; x < 16; x++) {
      const value = x < 8 ? 255 : 0;
      const offset = (y * 16 + x) * 4;
      maskPixels[offset] = value; maskPixels[offset + 1] = value; maskPixels[offset + 2] = value; maskPixels[offset + 3] = 255;
    }
    const tintedPixels = new Uint8ClampedArray(16 * 16 * 4);
    const context = {
      drawImage: vi.fn(), getImageData: vi.fn(() => ({ data: maskPixels })),
      createImageData: vi.fn(() => ({ data: tintedPixels })),
      putImageData: vi.fn()
    };
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(context as unknown as CanvasRenderingContext2D);
    vi.stubGlobal('Image', class {
      naturalWidth = 16; naturalHeight = 16; onload: (() => void) | null = null; onerror: (() => void) | null = null;
      set src(_value: string) { queueMicrotask(() => this.onload?.()); }
    });

    const { result: hook } = renderHook(() => useValidRegionOverlay({
      enabled: true, displayedSource: { nodeId: 'measure', portName: 'image', width: 16, height: 16 },
      nodes: [undistortNode, measureNode], edges, preservingTypes: new Set(['measure.caliper']), result, runImageCatalog: catalog,
      lang: 'zh',
      roi: { type: 'Rectangle', x: 10, y: 2, width: 4, height: 4 },
      geometry: { type: 'line', start: { x: 10, y: 10 }, end: { x: 14, y: 10 } },
      checkUsage: true
    }));
    await waitFor(() => expect(hook.current.usage?.hasOverlap).toBe(true));
    expect(hook.current.undistortNodeId).toBe('undistort');
    expect(hook.current.usage!.roiInvalid).toBeGreaterThan(0);
    expect(hook.current.usage!.geometryInvalid).toBeGreaterThan(0);
    expect(hook.current.overlay?.image).toBeDefined();
    // Invalid half is tinted red-ish with non-zero alpha, valid half stays transparent.
    expect(tintedPixels[3]).toBe(0);
    expect(tintedPixels[(4 * 16 + 12) * 4 + 3]).toBeGreaterThan(0);
    expect(context.putImageData).toHaveBeenCalledOnce();
  });
});
