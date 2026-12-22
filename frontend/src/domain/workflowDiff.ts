/**
 * 工作流版本差异比较（纯函数、可单测）。
 * 用于“工作流版本差异比较 / 参数修改前后对比”：比较两份工作流快照的节点增删、参数/属性变化与连线增删改。
 *
 * 关键修正（2026-12）：连线身份不能只依赖连线 ID。PLC/检测配方里同一条连线 ID 的来源/目标端口
 * （例如 sourcePort 由 pass 改为 found）发生变化时，检测逻辑已改变，但旧逻辑按 `id:` 判等会漏报为“未修改”。
 * 现按“连接结构（source/sourcePort/target/targetPort）”比较，同一 ID 下结构变化标记为 changed 并给出变化字段。
 */

export interface DiffNode {
  id: string;
  type?: string;
  name?: string;
  parameters?: Record<string, unknown>;
  /** 其余节点级属性（enabled、algorithmVersion、timeout、retryPolicy、schemaVersion 等）按未知字段参与比较。 */
  [key: string]: unknown;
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
  /** 参数以外的节点级语义属性变化（启用/禁用、算法版本、超时/重试、schemaVersion 等）。 */
  attributeChanges: ParameterChange[];
}

export type EdgeChangeKind = 'added' | 'removed' | 'changed';

export type EdgeField = 'source' | 'sourcePort' | 'target' | 'targetPort';

export interface EdgeDiff {
  key: string;
  change: EdgeChangeKind;
  before?: DiffEdge;
  after?: DiffEdge;
  /** change='changed' 时，发生变化的连接字段。 */
  changedFields?: EdgeField[];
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
    edgeChanged: number;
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

/** 布局/身份类字段不参与“语义属性”比较：位置移动、改名、类型变化另由 typeChanged 处理。 */
const NON_SEMANTIC_NODE_KEYS = new Set(['id', 'type', 'name', 'position', 'parameters']);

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

/** 参数以外的节点级属性变化：启用/禁用、算法版本、超时/重试策略、schemaVersion 等。 */
const diffAttributes = (before: DiffNode, after: DiffNode): ParameterChange[] => {
  const keys = new Set(
    [...Object.keys(before), ...Object.keys(after)].filter((key) => !NON_SEMANTIC_NODE_KEYS.has(key)),
  );
  const changes: ParameterChange[] = [];
  for (const key of keys) {
    if (!sameValue(before[key], after[key])) {
      changes.push({ key, before: before[key], after: after[key] });
    }
  }
  return changes.sort((left, right) => left.key.localeCompare(right.key));
};

const hasEdgeId = (edge: DiffEdge): edge is DiffEdge & { id: string } =>
  typeof edge.id === 'string' && edge.id.length > 0;

const EDGE_FIELDS: readonly EdgeField[] = ['source', 'sourcePort', 'target', 'targetPort'];

const changedEdgeFields = (before: DiffEdge, after: DiffEdge): EdgeField[] =>
  EDGE_FIELDS.filter((field) => (before[field] ?? '') !== (after[field] ?? ''));

const structuralEdgeKey = (edge: DiffEdge): string =>
  `${edge.source}:${edge.sourcePort ?? ''}->${edge.target}:${edge.targetPort ?? ''}`;

const countBy = (keys: readonly string[]): Map<string, number> => {
  const counts = new Map<string, number>();
  for (const key of keys) counts.set(key, (counts.get(key) ?? 0) + 1);
  return counts;
};

const diffEdges = (before: readonly DiffEdge[], after: readonly DiffEdge[]): EdgeDiff[] => {
  const edges: EdgeDiff[] = [];

  // 1) 有 ID 的连线：按 ID 配对，比较连接结构，同 ID 结构变化 → changed。
  const beforeById = new Map<string, DiffEdge>();
  const afterById = new Map<string, DiffEdge>();
  for (const edge of before) if (hasEdgeId(edge)) beforeById.set(edge.id, edge);
  for (const edge of after) if (hasEdgeId(edge)) afterById.set(edge.id, edge);

  for (const id of [...new Set([...beforeById.keys(), ...afterById.keys()])].sort()) {
    const previous = beforeById.get(id);
    const next = afterById.get(id);
    if (previous && next) {
      const changedFields = changedEdgeFields(previous, next);
      if (changedFields.length > 0) {
        edges.push({ key: `id:${id}`, change: 'changed', before: previous, after: next, changedFields });
      }
      continue;
    }
    if (next) edges.push({ key: `id:${id}`, change: 'added', after: next });
    else if (previous) edges.push({ key: `id:${id}`, change: 'removed', before: previous });
  }

  // 2) 无 ID 的连线：按结构键做多重集比较（无稳定身份，结构变化自然表现为 removed + added）。
  const beforeKeys = countBy(before.filter((edge) => !hasEdgeId(edge)).map(structuralEdgeKey));
  const afterKeys = countBy(after.filter((edge) => !hasEdgeId(edge)).map(structuralEdgeKey));
  for (const [key, count] of afterKeys) {
    const previousCount = beforeKeys.get(key) ?? 0;
    for (let i = previousCount; i < count; i += 1) edges.push({ key, change: 'added' });
  }
  for (const [key, count] of beforeKeys) {
    const nextCount = afterKeys.get(key) ?? 0;
    for (let i = nextCount; i < count; i += 1) edges.push({ key, change: 'removed' });
  }

  return edges;
};

export interface PayloadEdgeLike {
  id?: string;
  sourceNodeId: string;
  targetNodeId: string;
  sourcePort?: string;
  targetPort?: string;
}

/** 把后端 WorkflowPayload（边使用 sourceNodeId/targetNodeId）适配为差异引擎快照。 */
export function diffWorkflowPayloads(
  before: { nodes: readonly unknown[]; edges: readonly PayloadEdgeLike[] },
  after: { nodes: readonly unknown[]; edges: readonly PayloadEdgeLike[] },
): WorkflowDiff {
  const adapt = (value: { nodes: readonly unknown[]; edges: readonly PayloadEdgeLike[] }): WorkflowSnapshotLike => ({
    nodes: value.nodes as DiffNode[],
    edges: value.edges.map((edge) => ({
      id: edge.id, source: edge.sourceNodeId, sourcePort: edge.sourcePort,
      target: edge.targetNodeId, targetPort: edge.targetPort,
    })),
  });
  return diffWorkflows(adapt(before), adapt(after));
}

export function diffWorkflows(before: WorkflowSnapshotLike, after: WorkflowSnapshotLike): WorkflowDiff {
  const beforeNodes = new Map(before.nodes.map((node) => [node.id, node] as const));
  const afterNodes = new Map(after.nodes.map((node) => [node.id, node] as const));
  const ids = new Set<string>([...beforeNodes.keys(), ...afterNodes.keys()]);

  const nodes: NodeDiff[] = [];
  for (const id of [...ids].sort()) {
    const previous = beforeNodes.get(id);
    const next = afterNodes.get(id);
    if (!previous) {
      nodes.push({ id, change: 'added', after: next, typeChanged: false, parameterChanges: [], attributeChanges: [] });
      continue;
    }
    if (!next) {
      nodes.push({ id, change: 'removed', before: previous, typeChanged: false, parameterChanges: [], attributeChanges: [] });
      continue;
    }
    const typeChanged = (previous.type ?? '') !== (next.type ?? '');
    const parameterChanges = diffParameters(previous, next);
    const attributeChanges = diffAttributes(previous, next);
    nodes.push({
      id,
      change: typeChanged || parameterChanges.length > 0 || attributeChanges.length > 0 ? 'changed' : 'unchanged',
      before: previous,
      after: next,
      typeChanged,
      parameterChanges,
      attributeChanges,
    });
  }

  const edges = diffEdges(before.edges, after.edges);

  const summary = {
    added: nodes.filter((node) => node.change === 'added').length,
    removed: nodes.filter((node) => node.change === 'removed').length,
    changed: nodes.filter((node) => node.change === 'changed').length,
    unchanged: nodes.filter((node) => node.change === 'unchanged').length,
    edgeAdded: edges.filter((edge) => edge.change === 'added').length,
    edgeRemoved: edges.filter((edge) => edge.change === 'removed').length,
    edgeChanged: edges.filter((edge) => edge.change === 'changed').length,
  };

  return { nodes, edges, summary };
}