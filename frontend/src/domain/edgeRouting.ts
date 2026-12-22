/**
 * 连线正交避让（2026-12）。纯函数、无 React 依赖，便于单测。
 *
 * React Flow 默认是贝塞尔连线，没有正交路由、也不绕开节点。本模块为每条边计算一条
 * 正交（横平竖直）折线路径：从源节点侧边锚点出发，尽量直线连接；若中间被节点挡住，
 * 则在阻塞节点上方/下方选一条“净空车道”绕行，避免连线穿过节点。
 * 结果可通过 toPathString 转成 SVG path 供自定义边组件渲染。
 */

export interface Pt {
  x: number;
  y: number;
}

export interface RoutableNode {
  id: string;
  position: Pt;
  /** 未提供时用默认尺寸估算。 */
  width?: number;
  height?: number;
}

export interface RoutableEdge {
  id?: string;
  source: string;
  target: string;
}

export interface RoutedEdge {
  id?: string;
  source: string;
  target: string;
  points: Pt[];
}

interface Box {
  id: string;
  x: number;
  y: number;
  width: number;
  height: number;
}

const DEFAULT_WIDTH = 180;
const DEFAULT_HEIGHT = 70;
const STUB = 16;
const LANE_GAP = 20;

function toBox(node: RoutableNode): Box {
  return {
    id: node.id,
    x: node.position.x,
    y: node.position.y,
    width: node.width ?? DEFAULT_WIDTH,
    height: node.height ?? DEFAULT_HEIGHT,
  };
}

function isHorizontal(a: Pt, b: Pt): boolean {
  return Math.abs(a.y - b.y) < 1e-6;
}

function isVertical(a: Pt, b: Pt): boolean {
  return Math.abs(a.x - b.x) < 1e-6;
}

/** 轴对齐线段与矩形是否相交（含边界）。 */
function segmentHitsBox(a: Pt, b: Pt, box: Box): boolean {
  const x1 = box.x;
  const y1 = box.y;
  const x2 = box.x + box.width;
  const y2 = box.y + box.height;
  if (isHorizontal(a, b)) {
    const y = a.y;
    if (y < y1 || y > y2) return false;
    const left = Math.min(a.x, b.x);
    const right = Math.max(a.x, b.x);
    return right >= x1 && left <= x2;
  }
  if (isVertical(a, b)) {
    const x = a.x;
    if (x < x1 || x > x2) return false;
    const top = Math.min(a.y, b.y);
    const bottom = Math.max(a.y, b.y);
    return bottom >= y1 && top <= y2;
  }
  return false;
}

function dedupe(points: Pt[]): Pt[] {
  const out: Pt[] = [];
  for (const point of points) {
    const last = out[out.length - 1];
    if (last && Math.abs(last.x - point.x) < 1e-6 && Math.abs(last.y - point.y) < 1e-6) continue;
    out.push(point);
  }
  return out;
}

function routeOne(source: Box, target: Box, obstacles: Box[]): Pt[] {
  const dir = target.x + target.width / 2 >= source.x + source.width / 2 ? 1 : -1;
  const sourceY = source.y + source.height / 2;
  const targetY = target.y + target.height / 2;
  const exit: Pt = { x: dir > 0 ? source.x + source.width : source.x, y: sourceY };
  const enter: Pt = { x: dir > 0 ? target.x : target.x + target.width, y: targetY };
  const sourceStub: Pt = { x: exit.x + dir * STUB, y: sourceY };
  const targetStub: Pt = { x: enter.x - dir * STUB, y: targetY };

  // 与连接走廊（源桩到目标桩的包围盒）相交的阻塞节点。
  const minX = Math.min(sourceStub.x, targetStub.x);
  const maxX = Math.max(sourceStub.x, targetStub.x);
  const minY = Math.min(sourceY, targetY);
  const maxY = Math.max(sourceY, targetY);
  const blockers = obstacles.filter(
    (box) => !(box.x + box.width < minX || box.x > maxX || box.y + box.height < minY || box.y > maxY),
  );

  if (blockers.length === 0) {
    const midX = (sourceStub.x + targetStub.x) / 2;
    return dedupe([
      exit,
      sourceStub,
      { x: midX, y: sourceY },
      { x: midX, y: targetY },
      targetStub,
      enter,
    ]);
  }

  const top = Math.min(...blockers.map((box) => box.y));
  const bottom = Math.max(...blockers.map((box) => box.y + box.height));
  const above = top - LANE_GAP;
  const below = bottom + LANE_GAP;
  const laneY =
    Math.abs(above - sourceY) + Math.abs(above - targetY) <= Math.abs(below - sourceY) + Math.abs(below - targetY)
      ? above
      : below;

  const detour: Pt[] = [
    exit,
    sourceStub,
    { x: sourceStub.x, y: laneY },
    { x: targetStub.x, y: laneY },
    targetStub,
    enter,
  ];

  const segments: Array<[Pt, Pt]> = [];
  for (let i = 0; i + 1 < detour.length; i += 1) segments.push([detour[i], detour[i + 1]]);
  const blocked = segments.some(([a, b]) => blockers.some((box) => segmentHitsBox(a, b, box)));
  if (blocked) {
    // 兜底：净空车道也受阻时仍返回正交路径（保证横平竖直），由调用方接受轻微重叠。
    const midX = (sourceStub.x + targetStub.x) / 2;
    return dedupe([exit, sourceStub, { x: midX, y: sourceY }, { x: midX, y: targetY }, targetStub, enter]);
  }
  return dedupe(detour);
}

/** 为一批连线计算正交避让路径；找不到源/目标节点时给出退化两段直线。 */
export function routeOrthogonalEdges(
  nodes: readonly RoutableNode[],
  edges: readonly RoutableEdge[],
): RoutedEdge[] {
  const boxes = new Map<string, Box>();
  for (const node of nodes) boxes.set(node.id, toBox(node));

  return edges.map((edge) => {
    const source = boxes.get(edge.source);
    const target = boxes.get(edge.target);
    if (!source || !target) {
      return { id: edge.id, source: edge.source, target: edge.target, points: [] };
    }
    const obstacles = [...boxes.values()].filter((box) => box.id !== source.id && box.id !== target.id);
    return { id: edge.id, source: edge.source, target: edge.target, points: routeOne(source, target, obstacles) };
  });
}

/** 把折线点序列转成 SVG path（M/L）。 */
export function toPathString(points: readonly Pt[]): string {
  if (points.length === 0) return '';
  const [first, ...rest] = points;
  return `M ${first.x} ${first.y} ` + rest.map((point) => `L ${point.x} ${point.y}`).join(' ');
}