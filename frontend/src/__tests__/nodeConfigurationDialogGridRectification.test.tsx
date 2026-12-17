/**
 * 网格畸变校正：原图行优先编号、求解前标记，以及校正误差与目标间距并排。
 */
import './nodeConfigurationDialogHarness';
import { describe, expect, it, vi } from 'vitest';
import { fireEvent, waitFor } from '@testing-library/react';
import type { Node } from '@xyflow/react';
import type { RunResult, VisionOverlay } from '../domain/types';
import { fallbackCatalog } from '../domain/catalog';
import { mount } from './nodeConfigurationDialogHarness';

describe('grid rectification workspace', () => {
  const catalogItem = fallbackCatalog.find(item => item.type === 'calibration.gridRectification')!;
  const source: Node = { id: 'source', position: { x: 0, y: 0 }, data: { typeKey: 'image.synthetic', label: '原图', outputs: [{ name: 'image', dataType: 'Image', required: true }] } };
  const grid: Node = { id: 'grid', position: { x: 0, y: 0 }, data: {
    typeKey: 'calibration.gridRectification', label: '网格畸变校正', inputs: catalogItem.inputs,
    parameters: { columns: 2, rows: 1, spacing: 16 }
  } };
  const overlays: VisionOverlay[] = [
    { id: 'grid-src-label-0', type: 'Text', nodeId: 'grid', x: 8, y: 8, label: '0' },
    { id: 'grid-src-boundary', type: 'Polygon', nodeId: 'grid', points: [{ x: 8, y: 8 }, { x: 24, y: 8 }, { x: 24, y: 24 }] },
    { id: 'grid-src-order-hint', type: 'Text', nodeId: 'grid', x: 8, y: 0, label: '行列颠倒' }
  ];
  const result: RunResult = {
    runId: 'grid-run', success: true, totalDurationMs: 4, previewAvailable: false, previewWidth: 0, previewHeight: 0,
    overlays,
    nodeReports: [{ nodeId: 'grid', nodeType: 'calibration.gridRectification', success: true, durationMs: 4,
      summary: {
        found: true, orderHint: 'row-column-swapped', targetSpacing: 16, maxPointError: 0.01, rmsPointError: 0.01,
        pointErrors: [0.01, 0.02], gridColumns: 2, gridRows: 1, duplicateCount: 1, flippedCellCount: 2,
        nonUniformEdgeCount: 3, outsideGridGuaranteed: false, validRatio: 1
      } }]
  };

  it('shows source indices, pre-solve marks, and position error beside the target spacing', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => ({ ok: true, json: async () => ({ images: [
      { nodeId: 'source', portName: 'image', width: 80, height: 80 },
      { nodeId: 'grid', portName: 'image', width: 17, height: 1 },
      { nodeId: 'grid', portName: 'validMask', width: 17, height: 1 }
    ] }) })));
    const { dialog } = mount({
      node: grid, catalogItem, nodes: [source, grid],
      edges: [{ id: 'in', source: 'source', sourceHandle: 'image', target: 'grid', targetHandle: 'image' }],
      result
    });

    expect(await dialog.findByTestId('grid-order-hint')).toBeTruthy();
    expect(dialog.getByTestId('grid-order-hint').textContent).toContain('行列颠倒');
    expect(dialog.getByTestId('grid-presolve-marks').textContent).toContain('重复点 1');
    expect(dialog.getByTestId('grid-presolve-marks').textContent).toContain('翻转或压扁单元 2');
    const beside = dialog.getByTestId('grid-error-beside-spacing').textContent ?? '';
    expect(beside).toContain('0.010 px');
    expect(beside).toContain('目标间距 16 px');
    expect(dialog.getByText('校正后误差 (px)')).toBeTruthy();
    expect(dialog.getByText('目标间距 (px)')).toBeTruthy();
    expect((await dialog.findByTestId('overlay-ids')).textContent).toContain('grid-src-label-0');
    expect(dialog.getByTestId('overlay-ids').textContent).toContain('grid-src-boundary');

    fireEvent.click(await dialog.findByRole('button', { name: '查看校正图与有效掩膜' }));
    await waitFor(() => expect(dialog.getByTestId('overlay-ids').textContent).not.toContain('grid-src-'));
    fireEvent.click(dialog.getByRole('button', { name: '查看原图编号' }));
    await waitFor(() => expect(dialog.getByTestId('overlay-ids').textContent).toContain('grid-src-label-0'));
  });
});
