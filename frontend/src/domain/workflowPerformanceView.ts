/**
 * 工作流性能分析可视化视图模型（2026-12）。
 *
 * 把后端 WorkflowPerformanceAnalyzer 的 report 转成画布组件可直接渲染的数据：
 * 节点耗时排行（Avg/P95/P99/占比）、执行时间轴、内存趋势、节拍超限告警、修改前后对比。
 * 纯函数、无 React 依赖，便于单测；展示组件见 WorkflowPerformancePanel。
 */
import { getInitialLang } from '../i18n';

const text = (zh: string, en: string) => (getInitialLang() === 'en' ? en : zh);

export interface PerfNodeView {
  nodeId: string;
  nodeType: string;
  samples: number;
  avgMs: number;
  p95Ms: number;
  p99Ms: number;
  maxMs: number;
  sharePct: number;
  heatLevel: number;
  cpuMs: number;
  gpuMs: number;
  avgMemoryBytes?: number;
}

export interface PerfSuggestionView {
  code: string;
  severity: string;
  nodeId?: string | null;
  message: string;
}

export interface MemoryTrendView {
  nodeId: string;
  avgMemoryBytes: number;
  cumulativeMemoryBytes: number;
}

export interface WorkflowPerformanceReportView {
  sampleCount: number;
  nodeCount: number;
  totalAvgMs: number;
  nodes: PerfNodeView[];
  slowest?: PerfNodeView[];
  criticalPath?: string[];
  totalCpuMs: number;
  totalGpuMs: number;
  totalAvgMemoryBytes: number;
  cycleTargetMs?: number | null;
  cycleOverTarget?: boolean;
  suggestions?: PerfSuggestionView[] | null;
  timeline?: string[] | null;
  memoryTrend?: MemoryTrendView[] | null;
  parallelLevels?: string[][] | null;
}

export interface PerformanceDeltaView {
  nodeId: string;
  nodeType: string;
  beforeAvgMs: number;
  afterAvgMs: number;
  deltaMs: number;
  deltaPct: number;
}

export interface PerformanceComparisonView {
  beforeTotalAvgMs: number;
  afterTotalAvgMs: number;
  deltaMs: number;
  deltaPct: number;
  nodes: PerformanceDeltaView[];
}

export interface PerformanceRankingRow extends PerfNodeView {
  /** 相对最慢节点的条形占比（0..100），用于排行榜条形。 */
  barPct: number;
}

export interface TimelineSegmentView {
  nodeId: string;
  startMs: number;
  endMs: number;
  avgMs: number;
  widthPct: number;
}

export interface ComparisonRowView extends PerformanceDeltaView {
  direction: 'slower' | 'faster' | 'same';
}

const safe = (value: number): number => (Number.isFinite(value) ? value : 0);

export const formatMs = (value: number): string => `${safe(value).toFixed(2)} ms`;

export const formatPct = (value: number): string => `${safe(value).toFixed(1)}%`;

export function severityColor(severity: string): string {
  switch (severity) {
    case 'critical':
      return 'red';
    case 'warning':
      return 'orange';
    case 'info':
      return 'blue';
    default:
      return 'default';
  }
}

/** 节点耗时排行榜：按平均耗时降序，附带相对最慢节点的条形占比。 */
export function buildRanking(report: WorkflowPerformanceReportView): PerformanceRankingRow[] {
  const maxAvg = report.nodes.reduce((max, node) => Math.max(max, safe(node.avgMs)), 0);
  return [...report.nodes]
    .sort((left, right) => safe(right.avgMs) - safe(left.avgMs) || left.nodeId.localeCompare(right.nodeId))
    .map((node) => ({ ...node, barPct: maxAvg <= 0 ? 0 : Math.round((safe(node.avgMs) / maxAvg) * 100) }));
}

/** 执行时间轴：按执行顺序把各节点平均耗时铺成累计区段（甘特式条形）。 */
export function buildTimeline(report: WorkflowPerformanceReportView): TimelineSegmentView[] {
  const avgById = new Map(report.nodes.map((node) => [node.nodeId, safe(node.avgMs)]));
  const order = report.timeline && report.timeline.length > 0 ? report.timeline : report.nodes.map((node) => node.nodeId);
  const segments = order.map((nodeId) => ({ nodeId, avgMs: avgById.get(nodeId) ?? 0 }));
  const total = segments.reduce((sum, segment) => sum + segment.avgMs, 0);
  let cursor = 0;
  return segments.map((segment) => {
    const startMs = cursor;
    cursor += segment.avgMs;
    return {
      nodeId: segment.nodeId,
      startMs,
      endMs: cursor,
      avgMs: segment.avgMs,
      widthPct: total <= 0 ? 0 : (segment.avgMs / total) * 100,
    };
  });
}

/** 节拍超限告警：返回是否超限与可读消息。 */
export function cycleAlert(report: WorkflowPerformanceReportView): { over: boolean; message: string } {
  if (!report.cycleOverTarget) return { over: false, message: '' };
  const target = safe(report.cycleTargetMs ?? 0);
  const overPct = target > 0 ? ((safe(report.totalAvgMs) - target) / target) * 100 : 0;
  return {
    over: true,
    message: text(`平均节拍 ${formatMs(report.totalAvgMs)} 超过目标 ${formatMs(target)}（超 ${overPct.toFixed(1)}%）`,
      `Average cycle ${formatMs(report.totalAvgMs)} exceeds target ${formatMs(target)} (by ${overPct.toFixed(1)}%)`),
  };
}

/** 修改前后对比行：按绝对变化量降序，并给出方向（变慢/变快/持平）。 */
export function buildComparisonRows(comparison: PerformanceComparisonView): ComparisonRowView[] {
  return [...comparison.nodes]
    .map((node) => ({
      ...node,
      direction: node.deltaMs > 0 ? ('slower' as const) : node.deltaMs < 0 ? ('faster' as const) : ('same' as const),
    }))
    .sort((left, right) => Math.abs(right.deltaMs) - Math.abs(left.deltaMs) || left.nodeId.localeCompare(right.nodeId));
}

/** 关键路径与并行层级是否把某节点标记为“并行机会”（不在关键路径上）。 */
export function isParallelOpportunity(nodeId: string, report: WorkflowPerformanceReportView): boolean {
  const path = report.criticalPath ?? [];
  return path.length > 0 && !path.includes(nodeId);
}