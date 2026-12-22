import { describe, expect, it } from 'vitest';
import { buildWorkflowDiffView } from '../domain/workflowDiffView';
import { diffWorkflowPayloads, diffWorkflows } from '../domain/workflowDiff';

function makeDiff() {
  return diffWorkflows(
    {
      nodes: [
        { id: 'cam', type: 'camera.acquire', parameters: { exposure: 10 } },
        { id: 'match', type: 'match.template', parameters: { score: 0.8 } },
      ],
      edges: [{ id: 'e', source: 'cam', sourcePort: 'image', target: 'match', targetPort: 'image' }],
    },
    {
      nodes: [
        { id: 'cam', type: 'camera.acquire', parameters: { exposure: 20 } },
        { id: 'match', type: 'match.template', parameters: { score: 0.8 } },
      ],
      edges: [{ id: 'e', source: 'cam', sourcePort: 'image', target: 'match', targetPort: 'found' }],
    },
  );
}

describe('workflowDiffView', () => {
  it('surfaces changed nodes with parameter keys and changed edges with fields', () => {
    const view = buildWorkflowDiffView(makeDiff());
    expect(view.hasChanges).toBe(true);
    expect(view.summary).toContain('节点');
    const cam = view.nodes.find((node) => node.id === 'cam');
    expect(cam?.change).toBe('changed');
    expect(cam?.parameterKeys).toEqual(['exposure']);
    const edge = view.edges.find((row) => row.key === 'id:e');
    expect(edge?.change).toBe('changed');
    expect(edge?.fields).toEqual(['targetPort']);
    expect(edge?.fieldChanges).toEqual([{ field: 'targetPort', before: 'image', after: 'found' }]);
    expect(cam?.parameterChanges).toEqual([{ key: 'exposure', before: 10, after: 20 }]);
  });

  it('adapts backend WorkflowPayload node/edge field names for parameter and connection diff', () => {
    const before = {
      nodes: [{ id: 'cam', type: 'camera.acquire', parameters: { exposure: 10 } }, { id: 'match', type: 'match.template', parameters: { score: 0.8 } }],
      edges: [{ id: 'e', sourceNodeId: 'cam', sourcePort: 'image', targetNodeId: 'match', targetPort: 'image' }],
    };
    const after = {
      nodes: [{ id: 'cam', type: 'camera.acquire', parameters: { exposure: 25 } }, { id: 'match', type: 'match.template', parameters: { score: 0.8 } }],
      edges: [{ id: 'e', sourceNodeId: 'cam', sourcePort: 'image', targetNodeId: 'match', targetPort: 'found' }],
    };
    const diff = diffWorkflowPayloads(before, after);
    const view = buildWorkflowDiffView(diff);
    expect(view.nodes.find((node) => node.id === 'cam')?.parameterChanges).toEqual([{ key: 'exposure', before: 10, after: 25 }]);
    expect(view.edges[0]?.fieldChanges).toEqual([{ field: 'targetPort', before: 'image', after: 'found' }]);
  });
});