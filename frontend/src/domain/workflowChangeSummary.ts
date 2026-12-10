/**
 * 工作流变更摘要（2026-12-10）。
 *
 * 在替换文档/保存前用自然语言说明"改了什么"，而不是只问"要不要保存"。
 * 纯结构化输出，不包含界面文案；中英文渲染由 WorkflowChangeSummaryView 负责。
 */
import type { WorkflowPayload } from './types';

export type WorkflowChangeSummary = {
  addedNodes: { id: string; name: string }[];
  removedNodes: { id: string; name: string }[];
  changedNodes: { id: string; name: string; changedKeys: string[] }[];
  addedEdges: number;
  removedEdges: number;
  /** 流程引用到的资产/标定/模型依赖，最多 5 个。 */
  dependencies: string[];
};

const edgeKey = (edge: WorkflowPayload['edges'][number]) =>
  `${edge.sourceNodeId}:${edge.sourcePort}->${edge.targetNodeId}:${edge.targetPort}:${edge.kind}`;

const parameterDiff = (before: Record<string, unknown> | null | undefined, after: Record<string, unknown> | null | undefined): string[] => {
  const left = before ?? {};
  const right = after ?? {};
  return [...new Set([...Object.keys(left), ...Object.keys(right)])]
    .filter((key) => JSON.stringify(left[key]) !== JSON.stringify(right[key]));
};

const DEPENDENCY_KEY = /(calibration|model|template|asset).*(id|version)$/i;

export function summarizeWorkflowChanges(before?: WorkflowPayload, after?: WorkflowPayload): WorkflowChangeSummary | undefined {
  if (!before || !after) return undefined;
  const beforeNodes = new Map(before.nodes.map((node) => [node.id, node]));
  const afterNodes = new Map(after.nodes.map((node) => [node.id, node]));
  const summary: WorkflowChangeSummary = {
    addedNodes: [], removedNodes: [], changedNodes: [], addedEdges: 0, removedEdges: 0, dependencies: [],
  };
  for (const node of after.nodes) {
    const previous = beforeNodes.get(node.id);
    if (!previous) {
      summary.addedNodes.push({ id: node.id, name: String(node.name ?? node.id) });
      continue;
    }
    const changedKeys = parameterDiff(previous.parameters, node.parameters);
    if (changedKeys.length > 0) summary.changedNodes.push({ id: node.id, name: String(node.name ?? node.id), changedKeys });
  }
  for (const node of before.nodes) {
    if (!afterNodes.has(node.id)) summary.removedNodes.push({ id: node.id, name: String(node.name ?? node.id) });
  }
  const beforeEdges = new Set(before.edges.map(edgeKey));
  const afterEdges = new Set(after.edges.map(edgeKey));
  for (const edge of afterEdges) if (!beforeEdges.has(edge)) summary.addedEdges += 1;
  for (const edge of beforeEdges) if (!afterEdges.has(edge)) summary.removedEdges += 1;
  const dependencies = new Set<string>();
  for (const node of after.nodes) {
    for (const [key, value] of Object.entries(node.parameters ?? {})) {
      if (typeof value === 'string' && value.trim() && DEPENDENCY_KEY.test(key)) dependencies.add(`${key}=${value}`);
    }
  }
  summary.dependencies = [...dependencies].slice(0, 5);
  return summary;
}

export function hasWorkflowChanges(summary: WorkflowChangeSummary | undefined): boolean {
  return Boolean(summary && (summary.addedNodes.length || summary.removedNodes.length || summary.changedNodes.length
    || summary.addedEdges || summary.removedEdges || summary.dependencies.length));
}
