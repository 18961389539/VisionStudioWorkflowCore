import { describe, expect, it } from 'vitest';
import type { Connection, Edge, Node } from '@xyflow/react';
import { planControlFanout } from '../domain/smartBranching';

const node = (id: string, typeKey: string, x: number, controls: string[] = ['next']): Node => ({
  id,
  position: { x, y: x / 2 },
  data: {
    typeKey,
    inputs: [{ name: 'exec', dataType: 'Control' }],
    outputs: controls.map((name) => ({ name, dataType: 'Control' }))
  }
});
const controlEdge = (id: string, source: string, target: string, sourceHandle = 'next'): Edge => ({
  id, source, target, sourceHandle, targetHandle: 'exec', data: { kind: 'control' }
});
const connection = (source: string, target: string): Connection => ({
  source, sourceHandle: 'next', target, targetHandle: 'exec'
});

describe('smart control branching', () => {
  it('keeps the first control connection direct', () => {
    const nodes = [node('source', 'image.synthetic', 0), node('branch', 'measure.blobs', 300)];
    expect(planControlFanout(connection('source', 'branch'), nodes, [])).toEqual({ kind: 'direct' });
  });

  it('keeps a direct fanout for two independent leaf branches', () => {
    const nodes = [
      node('source', 'region.fromRange', 100),
      node('branch-a', 'measure.blobs', 500),
      node('branch-b', 'region.morphology', 520)
    ];
    const existing = controlEdge('existing', 'source', 'branch-a');
    const plan = planControlFanout(connection('source', 'branch-b'), nodes, [existing]);

    expect(plan).toEqual({ kind: 'direct' });
  });

  it('allows direct fanout when a branch already has independent downstream control flow', () => {
    const nodes = [
      node('source', 'region.fromRange', 0),
      node('branch-a', 'measure.blobs', 300),
      node('after-a', 'flow.result', 600, []),
      node('branch-b', 'region.morphology', 320, [])
    ];
    const plan = planControlFanout(connection('source', 'branch-b'), nodes, [
      controlEdge('source-a', 'source', 'branch-a'),
      controlEdge('a-next', 'branch-a', 'after-a')
    ]);

    expect(plan).toEqual({ kind: 'direct' });
  });

  it('allows direct fanout when both branches converge at a flow.join node', () => {
    const nodes = [
      node('source', 'region.fromRange', 0),
      node('branch-a', 'measure.blobs', 300),
      node('branch-b', 'region.morphology', 320),
      node('join', 'flow.join', 600)
    ];
    const plan = planControlFanout(connection('source', 'branch-b'), nodes, [
      controlEdge('source-a', 'source', 'branch-a'),
      controlEdge('a-join', 'branch-a', 'join'),
      controlEdge('b-join', 'branch-b', 'join')
    ]);

    expect(plan).toEqual({ kind: 'direct' });
  });

  it('blocks fanout when both branches converge at a non-join node', () => {
    const nodes = [
      node('source', 'region.fromRange', 0),
      node('branch-a', 'measure.blobs', 300),
      node('branch-b', 'region.morphology', 320),
      node('result', 'flow.result', 600, [])
    ];
    const plan = planControlFanout(connection('source', 'branch-b'), nodes, [
      controlEdge('source-a', 'source', 'branch-a'),
      controlEdge('a-res', 'branch-a', 'result'),
      controlEdge('b-res', 'branch-b', 'result')
    ]);

    expect(plan.kind).toBe('manual');
    if (plan.kind === 'manual') expect(plan.reason).toContain('非 Join 节点');
  });

  it('blocks fanout when branches have a cross-branch data dependency', () => {
    const nodes = [
      node('source', 'region.fromRange', 0),
      node('branch-a', 'measure.blobs', 300),
      node('branch-b', 'region.morphology', 320)
    ];
    const dataEdge: Edge = {
      id: 'd1',
      source: 'branch-a',
      target: 'branch-b',
      sourceHandle: 'region',
      targetHandle: 'region',
      data: { kind: 'data' }
    };
    const plan = planControlFanout(connection('source', 'branch-b'), nodes, [
      controlEdge('source-a', 'source', 'branch-a'),
      dataEdge
    ]);

    expect(plan.kind).toBe('manual');
    if (plan.kind === 'manual') expect(plan.reason).toContain('跨分支数据连线');
  });

  it('blocks fanout when the new branch reaches the existing branch sequentially', () => {
    const nodes = [
      node('source', 'region.fromRange', 0),
      node('branch-b', 'region.morphology', 300),
      node('branch-a', 'measure.blobs', 500)
    ];
    const plan = planControlFanout(connection('source', 'branch-b'), nodes, [
      controlEdge('source-a', 'source', 'branch-a'),
      controlEdge('b-a', 'branch-b', 'branch-a')
    ]);

    expect(plan.kind).toBe('manual');
    if (plan.kind === 'manual') expect(plan.reason).toContain('串联关系');
  });

  it('does not reinterpret dedicated branch outputs as a normal next fanout', () => {
    const nodes = [
      node('if', 'flow.if', 0, ['true', 'false']),
      node('branch-a', 'measure.blobs', 300),
      node('branch-b', 'region.morphology', 320)
    ];
    const plan = planControlFanout({
      source: 'if', sourceHandle: 'true', target: 'branch-b', targetHandle: 'exec'
    }, nodes, [controlEdge('true-a', 'if', 'branch-a', 'true')]);

    expect(plan.kind).toBe('manual');
  });
});
