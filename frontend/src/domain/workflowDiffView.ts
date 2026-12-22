import type { WorkflowDiff } from './workflowDiff';

/** 版本对比视图模型：把 diffWorkflows 的引擎结果转成 UI 可直接渲染的行。 */

export interface NodeDiffRow {
  id: string;
  change: string;
  typeChanged: boolean;
  parameterKeys: string[];
  attributeKeys: string[];
}

export interface EdgeDiffRow {
  key: string;
  change: string;
  fields: string[];
}

export interface WorkflowDiffCounts {
  added: number;
  removed: number;
  changed: number;
  unchanged: number;
  edgeAdded: number;
  edgeRemoved: number;
  edgeChanged: number;
}

export interface WorkflowDiffView {
  hasChanges: boolean;
  summary: string;
  nodes: NodeDiffRow[];
  edges: EdgeDiffRow[];
  counts: WorkflowDiffCounts;
}

/** 只保留发生变化的节点（unchanged 不占版面），并把参数/属性变化压成键名列表。 */
export function buildWorkflowDiffView(diff: WorkflowDiff): WorkflowDiffView {
  const nodes: NodeDiffRow[] = diff.nodes
    .filter((node) => node.change !== 'unchanged')
    .map((node) => ({
      id: node.id,
      change: node.change,
      typeChanged: node.typeChanged,
      parameterKeys: (node.parameterChanges ?? []).map((change) => change.key),
      attributeKeys: (node.attributeChanges ?? []).map((change) => change.key),
    }));

  const edges: EdgeDiffRow[] = diff.edges.map((edge) => ({
    key: edge.key,
    change: edge.change,
    fields: edge.changedFields ?? [],
  }));

  const counts = diff.summary;
  const hasChanges =
    counts.added + counts.removed + counts.changed + counts.edgeAdded + counts.edgeRemoved + counts.edgeChanged > 0;
  const summary = `节点 +${counts.added}/-${counts.removed}/~${counts.changed}，连线 +${counts.edgeAdded}/-${counts.edgeRemoved}/~${counts.edgeChanged}`;

  return { hasChanges, summary, nodes, edges, counts };
}