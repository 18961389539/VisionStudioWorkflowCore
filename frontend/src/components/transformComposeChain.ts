import type { Edge, Node } from '@xyflow/react';

/** 【coordinate.transformCompose】静态组合链预览：按当前 order 与已连线的变换输入推导帧链路。 */
export type TransformComposeChainSegment = {
  port: string;
  nodeId: string;
  label: string;
  from?: string;
  to?: string;
};

export type TransformComposeChain = {
  order: 'outerInner' | 'innerOuter';
  segments: TransformComposeChainSegment[];
  inputFrame?: string;
  outputFrame?: string;
  path: string;
  mismatch: boolean;
  tooFew: boolean;
};

const COMPOSE_PORTS = ['transformA', 'transformB', 'transformC', 'transformD'] as const;

function inputSource(edges: Edge[], nodeId: string, port: string): string | undefined {
  return edges.find((edge) => edge.target === nodeId
    && String(edge.targetHandle ?? '').toLowerCase() === port.toLowerCase())?.source;
}

function explicitOrder(parameters: Record<string, unknown>): 'outerInner' | 'innerOuter' {
  return String(parameters.order ?? 'outerInner').trim().toLowerCase() === 'innerouter' ? 'innerOuter' : 'outerInner';
}

function orderedConnectedPorts(edges: Edge[], nodeId: string, order: 'outerInner' | 'innerOuter'): string[] {
  const connected = COMPOSE_PORTS.filter((port) => Boolean(inputSource(edges, nodeId, port)));
  return order === 'innerOuter' ? [...connected].reverse() : connected;
}

function staticText(parameters: Record<string, unknown>, key: string): string | undefined {
  const value = parameters[key];
  return typeof value === 'string' && value.trim() ? value.trim() : undefined;
}

/** 从上游节点参数静态推导 source/target 坐标系；无法静态得知时留空（界面显示 ?）。 */
function frameEndpoints(nodes: Node[], edges: Edge[], nodeId: string, visited: Set<string>): { from?: string; to?: string } {
  if (visited.has(nodeId)) return {};
  visited.add(nodeId);
  const node = nodes.find((item) => item.id === nodeId);
  const type = String(node?.data?.typeKey ?? '').toLowerCase();
  const parameters = ((node?.data?.parameters ?? {}) as Record<string, unknown>);
  switch (type) {
    case 'coordinate.transformconstant':
      return { from: staticText(parameters, 'sourceFrame') ?? 'Workpiece', to: staticText(parameters, 'targetFrame') ?? 'RobotBase' };
    case 'coordinate.transformaffine':
      return { from: staticText(parameters, 'sourceFrame') ?? 'Image', to: staticText(parameters, 'targetFrame') ?? 'World' };
    case 'coordinate.frameresolve':
      return { from: staticText(parameters, 'sourceFrame') ?? 'Workpiece', to: staticText(parameters, 'targetFrame') ?? 'RobotBase' };
    case 'coordinate.poseToTransform'.toLowerCase(): {
      const target = explicitPoseFrame(nodes, edges, nodeId);
      return { from: staticText(parameters, 'sourceFrame') ?? 'Tool', to: target };
    }
    case 'coordinate.transforminverse': {
      const upstream = inputSource(edges, nodeId, 'transform');
      if (!upstream) return {};
      const inner = frameEndpoints(nodes, edges, upstream, visited);
      return { from: inner.to, to: inner.from };
    }
    case 'coordinate.transformcompose': {
      const order = explicitOrder(parameters);
      const ports = orderedConnectedPorts(edges, nodeId, order);
      let from: string | undefined;
      let to: string | undefined;
      for (const port of ports) {
        const upstream = inputSource(edges, nodeId, port);
        if (!upstream) continue;
        const inner = frameEndpoints(nodes, edges, upstream, new Set(visited));
        if (!from) from = inner.from;
        to = inner.to ?? to;
      }
      return { from, to };
    }
    default:
      return {};
  }
}

/** poseToTransform 的 pose 来自上游位姿节点；仅当上游为坐标位姿字面量时静态读取 frame。 */
function explicitPoseFrame(nodes: Node[], edges: Edge[], nodeId: string): string | undefined {
  const poseEdge = edges.find((edge) => edge.target === nodeId && String(edge.targetHandle ?? '').toLowerCase() === 'pose');
  if (!poseEdge) return undefined;
  const poseNode = nodes.find((item) => item.id === poseEdge.source);
  const type = String(poseNode?.data?.typeKey ?? '').toLowerCase();
  if (type !== 'coordinate.pose' && type !== 'coordinate.pose3d') return undefined;
  const parameters = ((poseNode?.data?.parameters ?? {}) as Record<string, unknown>);
  return staticText(parameters, 'frame') ?? 'RobotBase';
}

export function buildTransformComposeChain(
  nodes: Node[],
  edges: Edge[],
  node: Node,
  draft?: Record<string, unknown>
): TransformComposeChain {
  const parameters = (draft ?? (node.data?.parameters as Record<string, unknown>) ?? {});
  const order = explicitOrder(parameters);
  const ports = orderedConnectedPorts(edges, node.id, order);
  const segments: TransformComposeChainSegment[] = ports.map((port) => {
    const nodeId = inputSource(edges, node.id, port)!;
    const sourceNode = nodes.find((item) => item.id === nodeId);
    const label = String(sourceNode?.data?.label ?? nodeId);
    const frames = frameEndpoints(nodes, edges, nodeId, new Set());
    return { port, nodeId, label, from: frames.from, to: frames.to };
  });
  let mismatch = false;
  for (let index = 0; index + 1 < segments.length; index++) {
    const current = segments[index];
    const next = segments[index + 1];
    if (current.to && next.from && current.to.toLowerCase() !== next.from.toLowerCase()) mismatch = true;
  }
  const path = segments.length > 0 && segments.every((segment) => segment.from && segment.to)
    ? [segments[0].from!, ...segments.map((segment) => segment.to!)].join(' -> ')
    : segments.map((segment) => `${segment.from ?? '?'} -> ${segment.to ?? '?'}`).join(' -> ');
  return {
    order,
    segments,
    inputFrame: segments[0]?.from,
    outputFrame: segments[segments.length - 1]?.to,
    path,
    mismatch,
    tooFew: segments.length < 2
  };
}
