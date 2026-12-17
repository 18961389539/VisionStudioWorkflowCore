/**
 * 去畸变节点工作区：有效区叠加/比例告警，以及旧配方 sizeMapping 兼容回填。
 */
import './nodeConfigurationDialogHarness';
import { describe, expect, it, vi } from 'vitest';
import type { Node } from '@xyflow/react';
import type { RunResult } from '../domain/types';
import { fallbackCatalog } from '../domain/catalog';
import { configurationParameters, hydrateNodeParameters } from '../editor/nodeConfigurationState';
import { mount } from './nodeConfigurationDialogHarness';

describe('undistort valid region workspace', () => {
  const undistortCatalog = fallbackCatalog.find(item => item.type === 'image.undistort')!;
  const undistortNode: Node = { id: 'undistort', position: { x: 0, y: 0 }, data: {
    typeKey: 'image.undistort', label: '镜头校正', inputs: undistortCatalog.inputs, parameters: { sizeMapping: 'strict', fisheyeBalance: 1 }
  } };

  it('overlays the valid ratio and shows valid-region statistics alongside whole-image stats', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => ({ images: [
      { nodeId: 'undistort', portName: 'image', width: 100, height: 100 },
      { nodeId: 'undistort', portName: 'validMask', width: 100, height: 100 }
    ] }) })));
    const result: RunResult = {
      runId: 'undistort-run', success: true, totalDurationMs: 5, previewAvailable: false, previewWidth: 0, previewHeight: 0,
      nodeReports: [{ nodeId: 'undistort', nodeType: 'image.undistort', success: true, durationMs: 5,
        summary: { validRatio: 0.9, validPixelCount: 9000, invalidPixelCount: 1000, meanIntensity: 100,
          validMeanIntensity: 180, validMinIntensity: 120, validMaxIntensity: 255, fisheyeBalance: 1 } }]
    };
    const { dialog } = mount({ node: undistortNode, catalogItem: undistortCatalog, nodes: [undistortNode], edges: [], result });
    await dialog.findByText(/去畸变输出有效区 90\.0%/);
    expect(dialog.getByTestId('valid-mask-overlay').getAttribute('data-label')).toBe('有效区 90.0% · 黑边 10.0%');
    expect(dialog.getAllByText(/仅统计有效区/).length).toBeGreaterThan(0);
    expect(dialog.getAllByText(/仍按整图计算/).length).toBeGreaterThan(0);
  });

  it('keeps legacy nodes on proportional scaling while new recipes default to strict', () => {
    expect(configurationParameters({}, undistortCatalog).sizeMapping).toBe('scale');
    expect(configurationParameters({ sizeMapping: 'crop' }, undistortCatalog).sizeMapping).toBe('crop');
    expect(hydrateNodeParameters({}, undistortCatalog, { sizeMapping: 'strict' }).sizeMapping).toBe('scale');
    expect(hydrateNodeParameters({ sizeMapping: 'cameraRoi' }, undistortCatalog, { sizeMapping: 'strict' }).sizeMapping).toBe('cameraRoi');
  });
});
