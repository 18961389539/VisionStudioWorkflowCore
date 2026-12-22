import { describe, expect, it } from 'vitest';
import { diffWorkflows, type WorkflowSnapshotLike } from '../domain/workflowDiff';

const base = (): WorkflowSnapshotLike => ({
  nodes: [
    { id: 'a', type: 'camera.acquire', parameters: { exposure: 1000, gain: 1 } },
    { id: 'b', type: 'match.template', parameters: { score: 0.7 } },
  ],
  edges: [{ id: 'e1', source: 'a', sourcePort: 'image', target: 'b', targetPort: 'image' }],
});

describe('diffWorkflows', () => {
  it('reports unchanged when snapshots are identical', () => {
    const diff = diffWorkflows(base(), base());
    expect(diff.summary).toEqual({
      added: 0,
      removed: 0,
      changed: 0,
      unchanged: 2,
      edgeAdded: 0,
      edgeRemoved: 0,
      edgeChanged: 0,
    });
  });

  it('detects parameter changes with before/after values', () => {
    const after = base();
    after.nodes = [
      { id: 'a', type: 'camera.acquire', parameters: { exposure: 1500, gain: 1 } },
      { id: 'b', type: 'match.template', parameters: { score: 0.7 } },
    ];
    const diff = diffWorkflows(base(), after);
    const nodeA = diff.nodes.find((node) => node.id === 'a')!;
    expect(nodeA.change).toBe('changed');
    expect(nodeA.parameterChanges).toEqual([{ key: 'exposure', before: 1000, after: 1500 }]);
    expect(diff.summary.changed).toBe(1);
    expect(diff.summary.unchanged).toBe(1);
  });

  it('detects added and removed nodes and edges', () => {
    const before: WorkflowSnapshotLike = base();
    const after: WorkflowSnapshotLike = {
      nodes: [
        { id: 'a', type: 'camera.acquire', parameters: { exposure: 1000, gain: 1 } },
        { id: 'c', type: 'defect.referenceCompare', parameters: {} },
      ],
      edges: [{ id: 'e2', source: 'a', sourcePort: 'image', target: 'c', targetPort: 'image' }],
    };
    const diff = diffWorkflows(before, after);
    const byId = new Map(diff.nodes.map((node) => [node.id, node.change]));
    expect(byId.get('b')).toBe('removed');
    expect(byId.get('c')).toBe('added');
    expect(diff.summary.removed).toBe(1);
    expect(diff.summary.added).toBe(1);
    expect(diff.summary.edgeAdded).toBe(1);
    expect(diff.summary.edgeRemoved).toBe(1);
  });

  it('flags node type changes', () => {
    const after = base();
    after.nodes = [
      { id: 'a', type: 'camera.acquire', parameters: { exposure: 1000, gain: 1 } },
      { id: 'b', type: 'match.shape', parameters: { score: 0.7 } },
    ];
    const diff = diffWorkflows(base(), after);
    const nodeB = diff.nodes.find((node) => node.id === 'b')!;
    expect(nodeB.typeChanged).toBe(true);
    expect(nodeB.change).toBe('changed');
  });

  it('detects an edge port change under the same edge id (regression)', () => {
    // 连线 ID 相同、仅来源端口 pass→found：检测逻辑已变，必须报 changed，而不是 0 修改。
    const before: WorkflowSnapshotLike = {
      nodes: base().nodes,
      edges: [{ id: 'e', source: 'A', sourcePort: 'pass', target: 'B', targetPort: 'image' }],
    };
    const after: WorkflowSnapshotLike = {
      nodes: base().nodes,
      edges: [{ id: 'e', source: 'A', sourcePort: 'found', target: 'B', targetPort: 'image' }],
    };
    const diff = diffWorkflows(before, after);
    expect(diff.summary.edgeChanged).toBe(1);
    expect(diff.summary.edgeAdded).toBe(0);
    expect(diff.summary.edgeRemoved).toBe(0);
    const changed = diff.edges.find((edge) => edge.key === 'id:e')!;
    expect(changed.change).toBe('changed');
    expect(changed.changedFields).toEqual(['sourcePort']);
    expect(changed.before?.sourcePort).toBe('pass');
    expect(changed.after?.sourcePort).toBe('found');
  });

  it('detects edge source/target changes under the same id', () => {
    const before: WorkflowSnapshotLike = {
      nodes: base().nodes,
      edges: [{ id: 'e', source: 'A', sourcePort: 'image', target: 'B', targetPort: 'image' }],
    };
    const after: WorkflowSnapshotLike = {
      nodes: base().nodes,
      edges: [{ id: 'e', source: 'C', sourcePort: 'image', target: 'D', targetPort: 'image' }],
    };
    const changed = diffWorkflows(before, after).edges.find((edge) => edge.key === 'id:e')!;
    expect(changed.change).toBe('changed');
    expect(changed.changedFields).toEqual(['source', 'target']);
  });

  it('detects node enable/disable and other attribute changes', () => {
    const before: WorkflowSnapshotLike = {
      nodes: [{ id: 'a', type: 'camera.acquire', enabled: true, algorithmVersion: 'v1' }],
      edges: [],
    };
    const after: WorkflowSnapshotLike = {
      nodes: [{ id: 'a', type: 'camera.acquire', enabled: false, algorithmVersion: 'v2' }],
      edges: [],
    };
    const nodeA = diffWorkflows(before, after).nodes.find((node) => node.id === 'a')!;
    expect(nodeA.change).toBe('changed');
    expect(nodeA.attributeChanges).toEqual([
      { key: 'algorithmVersion', before: 'v1', after: 'v2' },
      { key: 'enabled', before: true, after: false },
    ]);
  });

  it('detects ROI/template/model/calibration/algorithm/timeout/retry parameter changes', () => {
    const before: WorkflowSnapshotLike = {
      nodes: [{
        id: 'b',
        type: 'match.template',
        parameters: {
          roiX: 1, templateId: 't1', modelFile: 'm1.onnx', calibrationId: 'cal1',
          algorithm: 'patchcore', timeoutMs: 1000, retryPolicy: 'none',
        },
      }],
      edges: [],
    };
    const after: WorkflowSnapshotLike = {
      nodes: [{
        id: 'b',
        type: 'match.template',
        parameters: {
          roiX: 2, templateId: 't2', modelFile: 'm2.onnx', calibrationId: 'cal2',
          algorithm: 'efficientad', timeoutMs: 2000, retryPolicy: 'retry2',
        },
      }],
      edges: [],
    };
    const nodeB = diffWorkflows(before, after).nodes.find((node) => node.id === 'b')!;
    expect(nodeB.change).toBe('changed');
    expect(nodeB.parameterChanges.map((change) => change.key).sort()).toEqual(
      ['algorithm', 'calibrationId', 'modelFile', 'retryPolicy', 'roiX', 'templateId', 'timeoutMs'],
    );
  });

  it('detects added/removed id-less edges by structure', () => {
    const before: WorkflowSnapshotLike = {
      nodes: base().nodes,
      edges: [{ source: 'a', sourcePort: 'image', target: 'b', targetPort: 'image' }],
    };
    const after: WorkflowSnapshotLike = {
      nodes: base().nodes,
      edges: [{ source: 'a', sourcePort: 'image', target: 'b', targetPort: 'mask' }],
    };
    const diff = diffWorkflows(before, after);
    expect(diff.summary.edgeAdded).toBe(1);
    expect(diff.summary.edgeRemoved).toBe(1);
  });
});