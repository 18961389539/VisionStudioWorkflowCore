import { getInitialLang } from '../i18n';
import type { DiffEdge, EdgeField, ParameterChange, WorkflowDiff } from './workflowDiff';

const text = (zh: string, en: string) => (getInitialLang() === 'en' ? en : zh);

/** 版本对比视图模型：把 diffWorkflows 的引擎结果转成 UI 可直接渲染的行。 */

export interface NodeDiffRow {
  id: string;
  change: string;
  typeChanged: boolean;
  parameterKeys: string[];
  attributeKeys: string[];
  parameterChanges: ParameterChange[];
  attributeChanges: ParameterChange[];
}

export interface EdgeDiffRow {
  key: string;
  change: string;
  fields: string[];
  fieldChanges: { field: EdgeField; before: unknown; after: unknown }[];
  before?: DiffEdge;
  after?: DiffEdge;
}

export function formatDiffValue(value: unknown): string {
  if (value === undefined) return '—';
  if (typeof value === 'string') return value.length > 48 ? `${value.slice(0, 45)}…` : value;
  if (typeof value === 'number' || typeof value === 'boolean' || value === null) return String(value);
  try {
    const serialized = JSON.stringify(value);
    return serialized.length > 48 ? `${serialized.slice(0, 45)}…` : serialized;
  } catch {
    return String(value);
  }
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
      parameterChanges: node.parameterChanges ?? [],
      attributeChanges: node.attributeChanges ?? [],
    }));

  const edges: EdgeDiffRow[] = diff.edges.map((edge) => ({
    key: edge.key,
    change: edge.change,
    fields: edge.changedFields ?? [],
    fieldChanges: (edge.changedFields ?? []).map((field) => ({
      field, before: edge.before?.[field], after: edge.after?.[field],
    })),
    before: edge.before,
    after: edge.after,
  }));

  const counts = diff.summary;
  const hasChanges =
    counts.added + counts.removed + counts.changed + counts.edgeAdded + counts.edgeRemoved + counts.edgeChanged > 0;
  const summary = text(`节点 +${counts.added}/-${counts.removed}/~${counts.changed}，连线 +${counts.edgeAdded}/-${counts.edgeRemoved}/~${counts.edgeChanged}`,
    `Nodes +${counts.added}/-${counts.removed}/~${counts.changed}, edges +${counts.edgeAdded}/-${counts.edgeRemoved}/~${counts.edgeChanged}`);

  return { hasChanges, summary, nodes, edges, counts };
}