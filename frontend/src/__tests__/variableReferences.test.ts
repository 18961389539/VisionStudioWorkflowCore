import { describe, expect, it } from 'vitest';
import {
  buildReferenceIndex,
  downstreamOf,
  isolatedNodes,
  upstreamOf,
  type RefEdge,
  type RefNode,
} from '../domain/variableReferences';

const nodes: RefNode[] = [
  { id: 'A', type: 'camera.acquire' },
  { id: 'B', type: 'match.template' },
  { id: 'C', type: 'measure.caliper' },
  { id: 'D', type: 'output.saveImage' },
];
const edges: RefEdge[] = [
  { id: 'e1', source: 'A', sourcePort: 'image', target: 'B', targetPort: 'image' },
  { id: 'e2', source: 'B', sourcePort: 'pose', target: 'C', targetPort: 'pose' },
];

describe('variableReferences', () => {
  it('indexes input sources and output consumers by port', () => {
    const index = buildReferenceIndex(nodes, edges);
    expect(index.inputs.B[0]).toMatchObject({ port: 'image', fromNodeId: 'A', fromPort: 'image' });
    expect(index.outputs.A[0]).toMatchObject({ port: 'image', toNodeId: 'B', toPort: 'image' });
    expect(index.danglingEdges).toEqual([]);
  });

  it('traces transitive upstream and downstream', () => {
    const index = buildReferenceIndex(nodes, edges);
    expect(downstreamOf(index, 'A').sort()).toEqual(['B', 'C']);
    expect(upstreamOf(index, 'C').sort()).toEqual(['A', 'B']);
  });

  it('flags dangling edges referencing unknown nodes', () => {
    const index = buildReferenceIndex(nodes, [...edges, { id: 'bad', source: 'X', target: 'B' }]);
    expect(index.danglingEdges.map((edge) => edge.id)).toContain('bad');
  });

  it('lists isolated nodes (no inputs, no outputs)', () => {
    const index = buildReferenceIndex(nodes, edges);
    expect(isolatedNodes(nodes, index)).toEqual(['D']);
  });
});