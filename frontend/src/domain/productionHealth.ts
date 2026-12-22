/**
 * 产线健康看板视图模型（2026-12）。纯函数，无 React 依赖。
 * 聚合四个已在后端具备数据源的健康维度：标定到期巡检、光源衰减、相机采集健康、生产节拍，
 * 输出总体健康等级/评分/问题清单与可导出的 Markdown 报告。
 */
import { getInitialLang, type Lang } from '../i18n';

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

export type HealthSeverity = 'critical' | 'warning' | 'info';
export type HealthCategory = 'calibration' | 'illumination' | 'camera' | 'cycle';
export type OverallHealth = 'critical' | 'warning' | 'normal';

export interface CalibrationHealthInput {
  total: number;
  expired: number;
  expiringSoon: number;
  notYetValid: number;
}

export interface IlluminationHealthInput {
  lampId: string;
  decayPercent: number;
  /** Normal / Warning / Critical / InsufficientData */
  risk: string;
}

export interface CameraHealthInput {
  stationId?: string;
  connected: boolean;
  actualFps: number;
  targetFps?: number;
  droppedFrames: number;
  frameTimeouts: number;
}

export interface CycleHealthInput {
  totalAvgMs: number;
  cycleTargetMs?: number | null;
  overTarget: boolean;
}

export interface ProductionHealthInput {
  calibration: CalibrationHealthInput;
  illumination: IlluminationHealthInput[];
  cameras: CameraHealthInput[];
  cycle: CycleHealthInput;
}

export interface HealthIssue {
  code: string;
  severity: HealthSeverity;
  category: HealthCategory;
  message: string;
}

export interface ProductionHealthSummary {
  overall: OverallHealth;
  score: number;
  issues: HealthIssue[];
}

export const categoryLabel: Record<HealthCategory, string> = {
  get calibration() { return text(getInitialLang(), '标定', 'Calibration'); },
  get illumination() { return text(getInitialLang(), '光源', 'Illumination'); },
  get camera() { return text(getInitialLang(), '相机', 'Camera'); },
  get cycle() { return text(getInitialLang(), '节拍', 'Cycle'); },
};

export const severityColor: Record<HealthSeverity, string> = {
  critical: 'red',
  warning: 'orange',
  info: 'blue',
};

export function buildProductionHealth(input: ProductionHealthInput, lang: Lang = getInitialLang()): ProductionHealthSummary {
  const issues: HealthIssue[] = [];

  if (input.calibration.expired > 0)
    issues.push({ code: 'calibration-expired', severity: 'critical', category: 'calibration', message: text(lang, `${input.calibration.expired} 个标定已过期，测量结果可能失真。`, `${input.calibration.expired} expired calibration(s); measurements may be invalid.`) });
  if (input.calibration.notYetValid > 0)
    issues.push({ code: 'calibration-not-yet-valid', severity: 'warning', category: 'calibration', message: text(lang, `${input.calibration.notYetValid} 个标定尚未生效。`, `${input.calibration.notYetValid} calibration(s) are not yet valid.`) });
  if (input.calibration.expiringSoon > 0)
    issues.push({ code: 'calibration-expiring', severity: 'warning', category: 'calibration', message: text(lang, `${input.calibration.expiringSoon} 个标定临近到期，请安排复标。`, `${input.calibration.expiringSoon} calibration(s) expiring soon; schedule recalibration.`) });

  for (const lamp of input.illumination) {
    if (lamp.risk === 'Critical')
      issues.push({ code: 'illumination-critical', severity: 'critical', category: 'illumination', message: text(lang, `光源 ${lamp.lampId} 衰减 ${lamp.decayPercent.toFixed(1)}%，请检查/更换光源。`, `Light source ${lamp.lampId} decayed ${lamp.decayPercent.toFixed(1)}%; inspect or replace it.`) });
    else if (lamp.risk === 'Warning')
      issues.push({ code: 'illumination-warning', severity: 'warning', category: 'illumination', message: text(lang, `光源 ${lamp.lampId} 衰减 ${lamp.decayPercent.toFixed(1)}%，建议维护。`, `Light source ${lamp.lampId} decayed ${lamp.decayPercent.toFixed(1)}%; maintenance recommended.`) });
    else if (lamp.risk === 'InsufficientData')
      issues.push({ code: 'illumination-insufficient', severity: 'info', category: 'illumination', message: text(lang, `光源 ${lamp.lampId} 采样不足，暂无法评估衰减。`, `Light source ${lamp.lampId} has insufficient samples; decay cannot be evaluated yet.`) });
  }

  for (const camera of input.cameras) {
    const label = camera.stationId ?? text(lang, '未命名相机', 'Unnamed camera');
    if (!camera.connected)
      issues.push({ code: 'camera-disconnected', severity: 'critical', category: 'camera', message: text(lang, `相机 ${label} 未连接。`, `Camera ${label} is disconnected.`) });
    if (camera.frameTimeouts > 0)
      issues.push({ code: 'camera-timeouts', severity: 'warning', category: 'camera', message: text(lang, `相机 ${label} 触发超时 ${camera.frameTimeouts} 次。`, `Camera ${label} had ${camera.frameTimeouts} trigger timeout(s).`) });
    if (camera.droppedFrames > 0)
      issues.push({ code: 'camera-dropped', severity: 'warning', category: 'camera', message: text(lang, `相机 ${label} 丢帧 ${camera.droppedFrames} 帧。`, `Camera ${label} dropped ${camera.droppedFrames} frame(s).`) });
    if (camera.targetFps && camera.targetFps > 0 && camera.actualFps < camera.targetFps * 0.9)
      issues.push({ code: 'camera-fps-low', severity: 'warning', category: 'camera', message: text(lang, `相机 ${label} 实际帧率 ${camera.actualFps.toFixed(1)}fps 低于目标 ${camera.targetFps}fps 的 90%。`, `Camera ${label} actual frame rate ${camera.actualFps.toFixed(1)}fps is below 90% of target ${camera.targetFps}fps.`) });
  }

  if (input.cycle.overTarget)
    issues.push({
      code: 'cycle-over', severity: 'warning', category: 'cycle',
      message: text(lang, `平均节拍 ${input.cycle.totalAvgMs.toFixed(1)}ms 超过目标 ${input.cycle.cycleTargetMs ?? 0}ms。`, `Average cycle ${input.cycle.totalAvgMs.toFixed(1)}ms exceeds target ${input.cycle.cycleTargetMs ?? 0}ms.`),
    });

  const critical = issues.filter((issue) => issue.severity === 'critical').length;
  const warning = issues.filter((issue) => issue.severity === 'warning').length;
  const info = issues.filter((issue) => issue.severity === 'info').length;
  const overall: OverallHealth = critical > 0 ? 'critical' : warning > 0 ? 'warning' : 'normal';
  const score = Math.max(0, Math.min(100, 100 - critical * 25 - warning * 10 - info * 2));
  return { overall, score, issues };
}

/** 生成可导出的产线健康报告（Markdown）。 */
export function renderHealthReport(summary: ProductionHealthSummary, generatedAt = new Date(), lang: Lang = getInitialLang()): string {
  const lines = [
    text(lang, '# 产线健康报告', '# Production health report'),
    '',
    text(lang, `- 生成时间: ${generatedAt.toISOString()}`, `- Generated at: ${generatedAt.toISOString()}`),
    text(lang, `- 总体状态: ${overallLabel(summary.overall, lang)}`, `- Overall status: ${overallLabel(summary.overall, lang)}`),
    text(lang, `- 健康评分: ${summary.score}/100`, `- Health score: ${summary.score}/100`),
    text(lang, `- 问题数: ${summary.issues.length}`, `- Issues: ${summary.issues.length}`),
    '',
    text(lang, '## 问题清单', '## Issues'),
    text(lang, '| 级别 | 分类 | 说明 |', '| Severity | Category | Description |'),
    '|---|---|---|',
    ...summary.issues.map((issue) => `| ${issue.severity} | ${categoryLabel[issue.category]} | ${issue.message} |`),
  ];
  return lines.join('\n');
}

export function overallLabel(overall: OverallHealth, lang: Lang = getInitialLang()): string {
  return overall === 'critical' ? text(lang, '严重', 'Critical') : overall === 'warning' ? text(lang, '预警', 'Warning') : text(lang, '正常', 'Normal');
}
