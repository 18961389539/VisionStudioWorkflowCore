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
});