/** 节点耗时热力图分级：按节点累计耗时占最慢节点的比例映射到 0..4 级。 */
export type DurationHeatLevel = 0 | 1 | 2 | 3 | 4;

export interface DurationHeatResult {
  levels: Record<string, DurationHeatLevel>;
  percents: Record<string, number>;
  maxDurationMs: number;
}

export function computeNodeHeatLevels(reports: readonly { nodeId: string; durationMs?: number | null }[]): DurationHeatResult {
  const totals = new Map<string, number>();
  for (const report of reports) {
    const duration = typeof report.durationMs === 'number' && Number.isFinite(report.durationMs) && report.durationMs > 0
      ? report.durationMs : 0;
    if (!report.nodeId || duration <= 0) continue;
    totals.set(report.nodeId, (totals.get(report.nodeId) ?? 0) + duration);
  }
  const maxDurationMs = [...totals.values()].reduce((max, value) => Math.max(max, value), 0);
  const levels: Record<string, DurationHeatLevel> = {};
  const percents: Record<string, number> = {};
  if (maxDurationMs <= 0) return { levels, percents, maxDurationMs: 0 };
  for (const [nodeId, duration] of totals) {
    const ratio = duration / maxDurationMs;
    const level: DurationHeatLevel = ratio >= 0.75 ? 4 : ratio >= 0.5 ? 3 : ratio >= 0.25 ? 2 : 1;
    levels[nodeId] = level;
    percents[nodeId] = Math.round(ratio * 1000) / 10;
  }
  return { levels, percents, maxDurationMs };
}

/** 热力图图例（冷→热），供画布图例与测试共用。 */
export const DURATION_HEAT_LEGEND = [
  { level: 1, label: 'low' },
  { level: 2, label: 'mid' },
  { level: 3, label: 'high' },
  { level: 4, label: 'slowest' },
] as const;
