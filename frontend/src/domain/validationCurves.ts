/**
 * 检测验证中心 · ROC/PR 视图模型（2026-12）。纯函数，无 React/DOM 依赖，便于单测。
 * 与后端 DetectionValidationAnalyzer 的 RocPoint/PrPoint/Auc/ValidationMetrics 对齐，
 * 负责把曲线点映射到 SVG 坐标、生成混淆矩阵行与导出摘要。
 */
import { getInitialLang, type Lang } from '../i18n';

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

export interface RocPointView {
  threshold: number;
  falsePositiveRate: number;
  truePositiveRate: number;
}

export interface PrPointView {
  threshold: number;
  recall: number;
  precision: number;
}

export interface ValidationMetricsView {
  total: number;
  truePositive: number;
  falsePositive: number;
  trueNegative: number;
  falseNegative: number;
  accuracy: number;
  missRate: number;
  falseAlarmRate: number;
  precision: number;
  recall: number;
  f1: number;
  invalid?: number;
  missRateDefined?: boolean;
  falseAlarmRateDefined?: boolean;
}

export interface ValidationCurveData {
  metrics: ValidationMetricsView;
  roc: RocPointView[];
  pr: PrPointView[];
  rocAuc?: number | null;
}

export interface CurvePoint {
  x: number;
  y: number;
}

export interface ConfusionMatrixRow {
  label: string;
  predictedNg: number;
  predictedOk: number;
}

const VIEW_WIDTH = 240;
const VIEW_HEIGHT = 160;
const PADDING = 10;

const clamp01 = (value: number): number => (Number.isFinite(value) ? Math.max(0, Math.min(1, value)) : 0);

/** ROC 点 → SVG 坐标（FPR 为 x 向右，TPR 为 y 向上，故 y 取反）。 */
export function rocCoordinates(points: readonly RocPointView[]): CurvePoint[] {
  return points.map((point) => ({ x: clamp01(point.falsePositiveRate), y: clamp01(point.truePositiveRate) }));
}

/** PR 点 → SVG 坐标（Recall 为 x，Precision 为 y 取反）。 */
export function prCoordinates(points: readonly PrPointView[]): CurvePoint[] {
  return points.map((point) => ({ x: clamp01(point.recall), y: clamp01(point.precision) }));
}

/** 曲线点（0..1）→ SVG path；点不足 2 个时返回空串。 */
export function buildCurvePath(
  points: readonly CurvePoint[],
  width = VIEW_WIDTH,
  height = VIEW_HEIGHT,
  padding = PADDING,
): string {
  if (points.length < 2) return '';
  const innerWidth = Math.max(1, width - padding * 2);
  const innerHeight = Math.max(1, height - padding * 2);
  return points
    .map((point, index) => {
      const x = padding + clamp01(point.x) * innerWidth;
      const y = height - padding - clamp01(point.y) * innerHeight;
      return `${index === 0 ? 'M' : 'L'} ${x.toFixed(2)} ${y.toFixed(2)}`;
    })
    .join(' ');
}

/** 混淆矩阵（2×2）行：实际 NG/OK × 预测 NG/OK。 */
export function confusionMatrixRows(metrics: ValidationMetricsView, lang: Lang = getInitialLang()): ConfusionMatrixRow[] {
  return [
    { label: text(lang, '实际 NG', 'Actual NG'), predictedNg: metrics.truePositive, predictedOk: metrics.falseNegative },
    { label: text(lang, '实际 OK', 'Actual OK'), predictedNg: metrics.falsePositive, predictedOk: metrics.trueNegative },
  ];
}

/** 比率显示：未定义（如无 NG 样本）显示 N/A，避免 0 被误解为“无漏检”。 */
export function formatPercent(value: number, defined = true): string {
  if (!defined) return 'N/A';
  return `${(Number.isFinite(value) ? value * 100 : 0).toFixed(2)}%`;
}

/** 无后端报告时的前端导出摘要（fallback）。 */
export function buildAcceptanceSummary(
  data: ValidationCurveData,
  title = text(getInitialLang(), '检测验收报告', 'Detection acceptance report'),
  lang: Lang = getInitialLang(),
): string {
  const m = data.metrics;
  const lines = [
    `# ${title}`,
    '',
    text(lang, `- 图片总数: ${m.total + (m.invalid ?? 0)}（有效 ${m.total}，数据无效 ${m.invalid ?? 0}）`,
      `- Total images: ${m.total + (m.invalid ?? 0)} (valid ${m.total}, invalid ${m.invalid ?? 0})`),
    text(lang, `- 准确率: ${(m.accuracy * 100).toFixed(2)}%`, `- Accuracy: ${(m.accuracy * 100).toFixed(2)}%`),
    text(lang, `- 漏检率: ${formatPercent(m.missRate, m.missRateDefined !== false)}（漏检 ${m.falseNegative}）`,
      `- Miss rate: ${formatPercent(m.missRate, m.missRateDefined !== false)} (missed ${m.falseNegative})`),
    text(lang, `- 误检率: ${formatPercent(m.falseAlarmRate, m.falseAlarmRateDefined !== false)}（误检 ${m.falsePositive}）`,
      `- False alarm rate: ${formatPercent(m.falseAlarmRate, m.falseAlarmRateDefined !== false)} (false alarms ${m.falsePositive})`),
    text(lang, `- 精确率: ${(m.precision * 100).toFixed(2)}%  召回率: ${(m.recall * 100).toFixed(2)}%  F1: ${(m.f1 * 100).toFixed(2)}%`,
      `- Precision: ${(m.precision * 100).toFixed(2)}%  Recall: ${(m.recall * 100).toFixed(2)}%  F1: ${(m.f1 * 100).toFixed(2)}%`),
    `- ROC AUC: ${data.rocAuc == null ? 'N/A' : data.rocAuc.toFixed(4)}`,
    '',
    text(lang, '## 混淆矩阵', '## Confusion matrix'),
    text(lang, '| 实际\\预测 | 预测 NG | 预测 OK |', '| Actual \\ Predicted | Predicted NG | Predicted OK |'),
    '|---|---|---|',
    ...confusionMatrixRows(m, lang).map((row) => `| ${row.label} | ${row.predictedNg} | ${row.predictedOk} |`),
  ];
  return lines.join('\n');
}

/** 浏览器下载文本文件（供“一键导出验收报告”）。 */
export function downloadTextFile(filename: string, content: string): void {
  if (typeof document === 'undefined' || typeof URL === 'undefined' || typeof URL.createObjectURL !== 'function') return;
  const blob = new Blob([content], { type: 'text/markdown;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement('a');
  anchor.href = url;
  anchor.download = filename;
  anchor.click();
  URL.revokeObjectURL(url);
}