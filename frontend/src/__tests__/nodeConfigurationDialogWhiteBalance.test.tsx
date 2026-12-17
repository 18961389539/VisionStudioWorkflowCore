/**
 * 白平衡「锁定本次增益」：预览后把实际应用增益写入锁定模式参数，供后续复现。
 */
import './nodeConfigurationDialogHarness';
import { fireEvent, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import type { Node } from '@xyflow/react';
import NodeConfigurationDialog from '../components/NodeConfigurationDialog';
import type { RunResult } from '../domain/types';
import { fallbackCatalog } from '../domain/catalog';
import { report, mount } from './nodeConfigurationDialogHarness';

describe('white balance lock gains', () => {
  it('exposes ROI capability and scope options, and locks previewed applied gains', async () => {
    const item = fallbackCatalog.find(entry => entry.type === 'image.whiteBalance')!;
    expect(item.capabilities?.supportsRoi).toBe(true);
    expect(item.parameters.find(parameter => parameter.name === 'roiMode')?.options?.map(option => option.value))
      .toEqual(['estimateOnly', 'estimateAndApply', 'estimateAndApplyFullImage']);
    const wbNode: Node = {
      id: 'wb', position: { x: 0, y: 0 },
      data: { typeKey: item.type, parameters: { mode: 'grayWorld', preserveBrightness: true, roiMode: 'estimateAndApplyFullImage' } }
    };
    const onPreview = vi.fn(async (): Promise<RunResult> => ({
      ...report,
      nodeReports: [{
        nodeId: wbNode.id,
        nodeType: item.type,
        success: true,
        durationMs: 2,
        summary: { mode: 'grayworld', gainR: 0.75, gainG: 1, gainB: 1.5, inputGainR: 0.75, inputGainG: 1, inputGainB: 1.5 },
        outputs: {
          gainR: { type: 'Double', display: '0.75', value: 0.75 },
          gainG: { type: 'Double', display: '1', value: 1 },
          gainB: { type: 'Double', display: '1.5', value: 1.5 }
        }
      }]
    }));
    const onApply = vi.fn();
    const { dialog } = mount({ node: wbNode, nodes: [wbNode], catalogItem: item, onPreview, onApply });
    const lockButton = dialog.getByRole('button', { name: '锁定本次增益' }) as HTMLButtonElement;
    expect(lockButton.disabled).toBe(true);

    fireEvent.click(dialog.getByRole('button', { name: /运行此节点/ }));
    await waitFor(() => expect(lockButton.disabled).toBe(false));
    expect(dialog.getByText(/预览实际增益 R 0\.7500 · G 1\.0000 · B 1\.5000/)).toBeTruthy();

    fireEvent.click(lockButton);
    fireEvent.click(dialog.getByRole('button', { name: /应\s*用/ }));
    await waitFor(() => expect(onApply).toHaveBeenCalledOnce());
    expect(onApply.mock.calls[0][0]).toMatchObject({
      mode: 'locked', lockedR: 0.75, lockedG: 1, lockedB: 1.5, roiMode: 'estimateAndApplyFullImage'
    });
  });
});
