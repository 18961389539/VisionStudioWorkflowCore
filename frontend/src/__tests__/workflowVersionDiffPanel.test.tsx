import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { WorkflowVersionDiffPanel } from '../components/WorkflowVersionDiffPanel';
import { diffWorkflows } from '../domain/workflowDiff';

describe('WorkflowVersionDiffPanel', () => {
  it('renders node and edge change sections', () => {
    const diff = diffWorkflows(
      {
        nodes: [{ id: 'a', type: 'x', parameters: { p: 1 } }],
        edges: [{ id: 'e', source: 'a', sourcePort: 'out', target: 'b', targetPort: 'in' }],
      },
      {
        nodes: [{ id: 'a', type: 'x', parameters: { p: 2 } }],
        edges: [{ id: 'e', source: 'a', sourcePort: 'out', target: 'b', targetPort: 'other' }],
      },
    );
    render(<WorkflowVersionDiffPanel diff={diff} />);
    expect(screen.getByText('节点变更')).toBeTruthy();
    expect(screen.getByText('连线变更')).toBeTruthy();
    expect(screen.getAllByText('p').length).toBeGreaterThan(0);
    expect(screen.getAllByText('targetPort').length).toBeGreaterThan(0);
  });

  it('shows empty state when there are no changes', () => {
    const same = { nodes: [{ id: 'a', type: 'x' }], edges: [] };
    const diff = diffWorkflows(same, same);
    render(<WorkflowVersionDiffPanel diff={diff} />);
    expect(screen.getByText('两个版本没有差异')).toBeTruthy();
  });
});