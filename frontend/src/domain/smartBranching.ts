import type { Connection, Edge, Node } from '@xyflow/react';
import { getInitialLang } from '../i18n/lang';

const text = (zh: string, en: string) => (getInitialLang() === 'en' ? en : zh);

type Port = { name: string; dataType: string };

export type ControlFanoutPlan =
  | { kind: 'direct' }
  | { kind: 'manual'; reason: string };

const portsOf = (node: Node | undefined, side: 'inputs' | 'outputs'): Port[] =>
  ((node?.data?.[side] ?? []) as Port[]);

const isControlEdge = (edge: Edge, nodes: readonly Node[]): boolean => {
  if (edge.data?.kind === 'control') return true;
  if (edge.data?.kind === 'data') return false;
  const source = nodes.find((node) => node.id === edge.source);
  return portsOf(source, 'outputs').some((port) => port.name === edge.sourceHandle && port.dataType === 'Control');
};

export function planControlFanout(
  connection: Connection,
  nodes: readonly Node[],
  edges: readonly Edge[]
): ControlFanoutPlan {
  const source = nodes.find((node) => node.id === connection.source);
  const sourcePort = portsOf(source, 'outputs').find((port) => port.name === connection.sourceHandle);
  if (!source) return { kind: 'manual', reason: text('源节点已变化，请重新发起连接', 'Source node changed, please reconnect') };
  if (sourcePort?.dataType !== 'Control') return { kind: 'direct' };

  const outgoing = edges.filter((edge) =>
    edge.source === connection.source
    && edge.sourceHandle === connection.sourceHandle
    && isControlEdge(edge, nodes)
  );
  if (outgoing.length === 0) return { kind: 'direct' };
  if (outgoing.length > 1) {
    return { kind: 'manual', reason: text('该控制端口已有多条分支，先删除或重组现有连接后再操作', 'This control port already has multiple branches; remove or reorganize existing connections first') };
  }

  const existingEdge = outgoing[0]!;
  const branch1 = existingEdge.target;
  const branch2 = connection.target;
  if (branch1 === branch2) {
    return { kind: 'manual', reason: text('两个控制分支不能指向同一个节点；请先确认是否需要条件分支或并行分支', 'Two control branches cannot target the same node; confirm whether you need a conditional or parallel branch') };
  }

  const targetIncoming = edges.filter((edge) =>
    edge.target === branch2
    && edge.targetHandle === connection.targetHandle
    && isControlEdge(edge, nodes)
  );
  if (targetIncoming.length > 0) {
    return { kind: 'manual', reason: text('目标控制输入已连接，不能再自动并行；请先清理现有控制线', 'Target control input is already connected and cannot auto-parallelize; clear existing control edges first') };
  }

  const controlOutputs = portsOf(source, 'outputs').filter((port) => port.dataType === 'Control');
  if (controlOutputs.length !== 1 || sourcePort.name !== 'next' || String(source.data.typeKey) === 'flow.break') {
    return {
      kind: 'manual',
      reason: text('此节点具有特殊分支语义，无法安全猜测；请使用现有条件/循环端口或显式 Parallel 节点', 'This node has special branching semantics; use existing conditional/loop ports or an explicit Parallel node')
    };
  }

  const branchNodes = [nodes.find((node) => node.id === branch1), nodes.find((node) => node.id === branch2)];
  if (branchNodes.some((node) => !node)) {
    return { kind: 'manual', reason: text('分支目标已变化，请重新选择连接目标', 'Branch target changed, please reselect the connection target') };
  }

  const collectControlReachable = (startId: string): Map<string, number> => {
    const distances = new Map<string, number>([[startId, 0]]);
    const queue: string[] = [startId];
    for (let i = 0; i < queue.length; i += 1) {
      const current = queue[i]!;
      const dist = distances.get(current)!;
      for (const edge of edges) {
        if (edge.source !== current || !isControlEdge(edge, nodes)) continue;
        if (!distances.has(edge.target)) {
          distances.set(edge.target, dist + 1);
          queue.push(edge.target);
        }
      }
    }
    return distances;
  };

  const reach1 = collectControlReachable(branch1);
  const reach2 = collectControlReachable(branch2);
  if (reach1.has(branch2) || reach2.has(branch1)) {
    return {
      kind: 'manual',
      reason: text('两条分支存在前后串联关系，无法直接并行；请调整控制流向', 'The two branches are sequentially dependent and cannot be parallelized directly; adjust control flow')
    };
  }

  const commonIds = [...reach1.keys()].filter((id) => reach2.has(id));
  let branch1Set: Set<string>;
  let branch2Set: Set<string>;

  if (commonIds.length > 0) {
    commonIds.sort((a, b) => (reach1.get(a)! + reach2.get(a)!) - (reach1.get(b)! + reach2.get(b)!));
    const nearestJoinId = commonIds[0]!;
    const nearestJoinNode = nodes.find((node) => node.id === nearestJoinId);
    if (String(nearestJoinNode?.data?.typeKey ?? '') !== 'flow.join') {
      return {
        kind: 'manual',
        reason: text('两条分支在下游汇聚到非 Join 节点，请在汇合处添加 Join 节点后再连接', 'Both branches converge at a non-Join node downstream; add a Join node at the convergence point first')
      };
    }
    const commonSet = new Set(commonIds);
    branch1Set = new Set([...reach1.keys()].filter((id) => !commonSet.has(id)));
    branch2Set = new Set([...reach2.keys()].filter((id) => !commonSet.has(id)));
  } else {
    branch1Set = new Set(reach1.keys());
    branch2Set = new Set(reach2.keys());
  }

  const hasCrossBranchData = edges.some((edge) =>
    !isControlEdge(edge, nodes)
    && (
      (branch1Set.has(edge.source) && branch2Set.has(edge.target))
      || (branch2Set.has(edge.source) && branch1Set.has(edge.target))
    )
  );
  if (hasCrossBranchData) {
    return {
      kind: 'manual',
      reason: text('两条并行分支之间存在跨分支数据连线；并行分支在汇合前必须数据独立', 'Cross-branch data edges exist between the two parallel branches; parallel branches must be data-independent before joining')
    };
  }

  return { kind: 'direct' };
}
