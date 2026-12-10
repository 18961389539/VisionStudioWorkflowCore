import { describe, expect, it } from 'vitest';
import { hasWorkflowChanges, summarizeWorkflowChanges } from '../domain/workflowChangeSummary';
import type { WorkflowPayload } from '../domain/types';

const node = (id: string, type: string, name: string, parameters: Record<string, unknown>) =>
  ({ id, type, name, position: { x: 0, y: 0 }, parameters });
const edge = (id: string, sourceNodeId: string, sourcePort: string, targetNodeId: string, targetPort: string, kind: 'control' | 'data') =>
  ({ id, sourceNodeId, sourcePort, targetNodeId, targetPort, kind });

const before: WorkflowPayload = {
  id: 'wf', name: '流程',
  nodes: [
    node('source-1', 'image.synthetic', '合成图', { radius: 80 }),
    node('threshold-1', 'image.threshold', '阈值', { threshold: 128 }),
  ],
  edges: [edge('e1', 'source-1', 'next', 'threshold-1', 'exec', 'control')],
};

describe('工作流变更摘要', () => {
  it('识别新增、删除、参数修改和连线变化', () => {
    const after: WorkflowPayload = {
      ...before,
      nodes: [
        node('source-1', 'image.synthetic', '合成图', { radius: 80 }),
        node('threshold-1', 'image.threshold', '阈值', { threshold: 255, invert: true }),
        node('blob-1', 'measure.blobs', '斑点', { minArea: 1000 }),
      ],
      edges: [
        edge('e2', 'threshold-1', 'next', 'blob-1', 'exec', 'control'),
      ],
    };
    const summary = summarizeWorkflowChanges(before, after);
    expect(summary?.addedNodes.map((item) => item.id)).toEqual(['blob-1']);
    expect(summary?.removedNodes).toHaveLength(0);
    expect(summary?.changedNodes[0]).toMatchObject({ id: 'threshold-1' });
    expect(summary?.changedNodes[0].changedKeys.sort()).toEqual(['invert', 'threshold']);
    expect(summary?.addedEdges).toBe(1);
    expect(summary?.removedEdges).toBe(1);
    expect(hasWorkflowChanges(summary)).toBe(true);
  });

  it('删除节点后能识别，未变化时返回空摘要', () => {
    const after: WorkflowPayload = { ...before, nodes: [before.nodes[0]], edges: [] };
    const summary = summarizeWorkflowChanges(before, after);
    expect(summary?.removedNodes.map((item) => item.id)).toEqual(['threshold-1']);
    expect(hasWorkflowChanges(summarizeWorkflowChanges(before, before))).toBe(false);
    expect(summarizeWorkflowChanges(undefined, before)).toBeUndefined();
  });

  it('收集资产/标定依赖', () => {
    const after: WorkflowPayload = {
      ...before,
      nodes: [
        before.nodes[0],
        node('threshold-1', 'image.threshold', '阈值', { threshold: 128, calibrationId: 'calib-v3', modelAssetId: 'model-7' }),
      ],
    };
    const summary = summarizeWorkflowChanges(before, after);
    expect(summary?.dependencies).toEqual(expect.arrayContaining(['calibrationId=calib-v3', 'modelAssetId=model-7']));
  });
});
