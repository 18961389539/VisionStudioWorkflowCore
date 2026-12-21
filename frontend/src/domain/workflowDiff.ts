/**
 * 工作流版本差异比较（纯函数、可单测）。
 * 用于“工作流版本差异比较 / 参数修改前后对比”：比较两份工作流快照的节点增删、参数变化与连线增删。
 */

export interface DiffNode {
  id: string;
  type?: string;
  name?: string;
  parameters?: Record<string, unknown>;
}

export interface DiffEdge {
  id?: string;
  source: string;
  sourcePort?: string;
  target: string;
  targetPort?: string;
}

export interface WorkflowSnapshotLike {
  nodes: readonly DiffNode[];
  edges: readonly DiffEdge[];
}

export interface ParameterChange {
  key: string;
  before: unknown;
  after: unknown;
}

export type NodeChangeKind = 'added' | 'removed' | 'changed' | 'unchanged';

export interface NodeDiff {
  id: string;
  change: NodeChangeKind;
  before?: DiffNode;
  after?: DiffNode;
  typeChanged: boolean;
  parameterChanges: ParameterChange[];
}

export interface EdgeDiff {
  key: string;
  change: 'added' | 'removed';
}

export interface WorkflowDiff {
  nodes: NodeDiff[];
  edges: EdgeDiff[];
  summary: {
    added: number;
    removed: number;
    changed: number;
    unchanged: number;
    edgeAdded: number;
    edgeRemoved: number;
  };
}

const paramsOf = (node: DiffNode): Record<string, unknown> => node.parameters ?? {};

const sameValue = (a: unknown, b: unknown): boolean => {
  if (a === b) return true;
  try {
    return JSON.stringify(a) === JSON.stringify(b);
  } catch {
    return false;
  }
};

const diffParameters = (before: DiffNode, after: DiffNode): ParameterChange[] => {
  const beforeParams = paramsOf(before);
  const afterParams = paramsOf(after);
  const keys = new Set([...Object.keys(beforeParams), ...Object.keys(afterParams)]);
  const changes: ParameterChange[] = [];
  for (const key of keys) {
    if (!sameValue(beforeParams[key], afterParams[key])) {
      changes.push({ key, before: beforeParams[key], after: afterParams[key] });
    }
  }
  return changes.sort((left, right) => left.key.localeCompare(right.key));
};

const edgeKey = (edge: DiffEdge): string =>
  edge.id && edge.id.length > 0
    ? `id:${edge.id}`
    : `${edge.source}:${edge.sourcePort ?? ''}->${edge.target}:${edge.targetPort ?? ''}`;

export function diffWorkflows(before: WorkflowSnapshotLike, after: WorkflowSnapshotLike): WorkflowDiff {
  const beforeNodes = new Map(before.nodes.map((node) => [node.id, node] as const));
  const afterNodes = new Map(after.nodes.map((node) => [node.id, node] as const));
  const ids = new Set<string>([...beforeNodes.keys(), ...afterNodes.keys()]);

  const nodes: NodeDiff[] = [];
  for (const id of [...ids].sort()) {
    const previous = beforeNodes.get(id);
    const next = afterNodes.get(id);
    if (!previous) {
      nodes.push({ id, change: 'added', after: next, typeChanged: false, parameterChanges: [] });
      continue;
    }
    if (!next) {
      nodes.push({ id, change: 'removed', before: previous, typeChanged: false, parameterChanges: [] });
      continue;
    }
    const typeChanged = (previous.type ?? '') !== (next.type ?? '');
    const parameterChanges = diffParameters(previous, next);
    nodes.push({
      id,
      change: typeChanged || parameterChanges.length > 0 ? 'changed' : 'unchanged',
      before: previous,
      after: next,
      typeChanged,
      parameterChanges,
    });
  }

  const beforeEdges = new Set(before.edges.map(edgeKey));
  const afterEdges = new Set(after.edges.map(edgeKey));
  const edges: EdgeDiff[] = [];
  for (const key of [...afterEdges].sort()) {
    if (!beforeEdges.has(key)) edges.push({ key, change: 'added' });
  }
  for (const key of [...beforeEdges].sort()) {
    if (!afterEdges.has(key)) edges.push({ key, change: 'removed' });
  }

  const summary = {
    added: nodes.filter((node) => node.change === 'added').length,
    removed: nodes.filter((node) => node.change === 'removed').length,
    changed: nodes.filter((node) => node.change === 'changed').length,
    unchanged: nodes.filter((node) => node.change === 'unchanged').length,
    edgeAdded: edges.filter((edge) => edge.change === 'added').length,
    edgeRemoved: edges.filter((edge) => edge.change === 'removed').length,
  };

  return { nodes, edges, summary };
}