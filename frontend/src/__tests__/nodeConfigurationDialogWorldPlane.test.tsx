/**
 * 标定平面映射节点工作区：毫米网格/视场预估与同源有效掩膜叠加。
 */
import './nodeConfigurationDialogHarness';
import { describe, expect, it, vi } from 'vitest';
import type { Node } from '@xyflow/react';
import type { RunResult } from '../domain/types';
import { fallbackCatalog } from '../domain/catalog';
import { mount } from './nodeConfigurationDialogHarness';

describe('calibrated plane workspace', () => {
  const catalogItem = fallbackCatalog.find(item => item.type === 'jlvision.worldPlaneDirect')!;
  const planeNode: Node = { id: 'plane', position: { x: 0, y: 0 }, data: {
    typeKey: 'jlvision.worldPlaneDirect', label: '图像映射到标定平面', inputs: catalogItem.inputs,
    parameters: { width: 100, height: 100, pixelSize: 0.1, unit: 'mm' }
  } };

  it('shows the plane grid estimate and the same-frame valid-mask overlay', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => ({ images: [
      { nodeId: 'plane', portName: 'image', width: 100, height: 100 },
      { nodeId: 'plane', portName: 'validMask', width: 100, height: 100 }
    ] }) })));
    const result: RunResult = {
      runId: 'plane-run', success: true, totalDurationMs: 5, previewAvailable: false, previewWidth: 0, previewHeight: 0,
      nodeReports: [{ nodeId: 'plane', nodeType: 'jlvision.worldPlaneDirect', success: true, durationMs: 5,
        summary: { validRatio: 0.8, validPixelCount: 8000, invalidPixelCount: 2000 } }]
    };
    const { dialog } = mount({ node: planeNode, catalogItem, nodes: [planeNode], edges: [], result });
    await dialog.findByText(/80\.0% 有效/);
    expect(dialog.getByTestId('world-plane-estimate').textContent).toContain('视场 10 × 10 mm');
    expect(dialog.getByTestId('valid-mask-overlay').getAttribute('data-label')).toBe('有效区 80.0% · 源图外 20.0%');
  });
});
