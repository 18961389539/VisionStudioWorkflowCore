import { describe, expect, it } from 'vitest';
import { buildWorkflowDiffView } from '../domain/workflowDiffView';
import { diffWorkflows } from '../domain/workflowDiff';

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
  });
});