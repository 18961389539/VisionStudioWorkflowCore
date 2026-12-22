/**
 * 变量/端口引用追踪（2026-12）。纯函数、无 React 依赖，便于单测。
 *
 * 给定画布节点与连线，建立索引：每个节点各输入口来自哪个上游节点/端口，各输出口被哪些
 * 下游节点/端口消费；并检测悬空连线（引用了不存在的节点）。支持上游/下游传递闭包追踪，
 * 用于“变量引用追踪 / 使用点高亮 / 孤立节点识别”。
 */

export interface RefNode {
  id: string;
  label?: string;
  type?: string;
}

export interface RefEdge {
  id?: string;
  source: string;
  sourcePort?: string;
  target: string;
  targetPort?: string;
}

export interface InputRef {
  port: string;
  fromNodeId: string;
  fromPort?: string;
  edgeId?: string;
}

export interface OutputRef {
  port: string;
  toNodeId: string;
  toPort?: string;
  edgeId?: string;
}

export interface ReferenceIndex {
  /** 目标节点 id → 其各输入口的来源。 */
  inputs: Record<string, InputRef[]>;
  /** 源节点 id → 其各输出口的去向。 */
  outputs: Record<string, OutputRef[]>;
  /** 引用了不存在节点的连线。 */
  danglingEdges: RefEdge[];
}

export function buildReferenceIndex(nodes: readonly RefNode[], edges: readonly RefEdge[]): ReferenceIndex {
  const known = new Set(nodes.map((node) => node.id));
  const inputs: Record<string, InputRef[]> = {};
  const outputs: Record<string, OutputRef[]> = {};
  const danglingEdges: RefEdge[] = [];

  for (const node of nodes) {
    inputs[node.id] = inputs[node.id] ?? [];
    outputs[node.id] = outputs[node.id] ?? [];
  }

  for (const edge of edges) {
    if (!known.has(edge.source) || !known.has(edge.target)) {
      danglingEdges.push(edge);
      continue;
    }
    inputs[edge.target].push({
      port: edge.targetPort ?? '',
      fromNodeId: edge.source,
      fromPort: edge.sourcePort,
      edgeId: edge.id,
    });
    outputs[edge.source].push({
      port: edge.sourcePort ?? '',
      toNodeId: edge.target,
      toPort: edge.targetPort,
      edgeId: edge.id,
    });
  }

  return { inputs, outputs, danglingEdges };
}

/** 某节点的直接+传递上游节点 id 集合（不含自身）。 */
export function upstreamOf(index: ReferenceIndex, nodeId: string): string[] {
  return traverse(index, nodeId, 'up');
}

/** 某节点的直接+传递下游节点 id 集合（不含自身）。 */
export function downstreamOf(index: ReferenceIndex, nodeId: string): string[] {
  return traverse(index, nodeId, 'down');
}

function traverse(index: ReferenceIndex, start: string, direction: 'up' | 'down'): string[] {
  const visited = new Set<string>();
  const queue = [start];
  while (queue.length > 0) {
    const current = queue.shift()!;
    const next =
      direction === 'up'
        ? (index.inputs[current] ?? []).map((ref) => ref.fromNodeId)
        : (index.outputs[current] ?? []).map((ref) => ref.toNodeId);
    for (const id of next) {
      if (id === start || visited.has(id)) continue;
      visited.add(id);
      queue.push(id);
    }
  }
  return [...visited];
}

/** 没有任何输入也没有任何输出的孤立节点（既不消费也不产出，通常为配置遗漏）。 */
export function isolatedNodes(nodes: readonly RefNode[], index: ReferenceIndex): string[] {
  return nodes
    .filter((node) => (index.inputs[node.id]?.length ?? 0) === 0 && (index.outputs[node.id]?.length ?? 0) === 0)
    .map((node) => node.id);
}