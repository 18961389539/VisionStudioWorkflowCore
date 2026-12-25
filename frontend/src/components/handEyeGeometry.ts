import type { Lang } from '../i18n/lang';
import { angularCoverage, splitNumericRows, translationSpan, type HandEyeResidualRow } from './handEyeWizardShared';
import type { HandEyeFrameSummary } from './CalibrationHandEyePanels';

export type SampleRow = {
  key: string;
  robotX: number;
  robotY: number;
  robotThetaDeg: number;
  visionX: number;
  visionY: number;
  visionThetaDeg: number;
};

export type Pose = { x: number; y: number; thetaDeg: number };

export type Se2Pose = { x: number; y: number; theta: number };

export type ClosurePoint = { x: number; y: number };

export type ClosureScatterStats = {
  minX: number;
  maxX: number;
  minY: number;
  maxY: number;
  pad: number;
  meanX: number;
  meanY: number;
  spread: number;
};

export type HandEyePrecheck = {
  robotCoverage: number;
  visionCoverage: number;
  robotSpan: number;
  visionSpan: number;
  issues: string[];
  ok: boolean;
  duplicate: [number, number] | null;
};

type TextFn = (zh: string, en: string) => string;

const langText = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

export const rad = (deg: number): number => (deg * Math.PI) / 180;

export const mul = (a: Se2Pose, b: Se2Pose): Se2Pose => ({
  x: a.x + Math.cos(a.theta) * b.x - Math.sin(a.theta) * b.y,
  y: a.y + Math.sin(a.theta) * b.x + Math.cos(a.theta) * b.y,
  theta: a.theta + b.theta
});

export const inv = (p: Se2Pose): Se2Pose => ({
  x: -Math.cos(p.theta) * p.x - Math.sin(p.theta) * p.y,
  y: Math.sin(p.theta) * p.x - Math.cos(p.theta) * p.y,
  theta: -p.theta
});

export const formatRange = (values: number[]): string => (values.length === 0
  ? '-'
  : `${Math.min(...values).toFixed(3)} ~ ${Math.max(...values).toFixed(3)}`);

export const toSamplesJson = (samples: SampleRow[]): string => JSON.stringify({
  samples: samples.map((s) => ({
    robot: { x: s.robotX, y: s.robotY, thetaDeg: s.robotThetaDeg },
    vision: { x: s.visionX, y: s.visionY, thetaDeg: s.visionThetaDeg }
  }))
}, null, 2);

export const rowsFromSamplesJson = (json: string, lang: Lang): SampleRow[] => {
  const parsed = JSON.parse(json) as { samples?: Array<{ robot: Pose; vision: Pose }> };
  if (!Array.isArray(parsed.samples)) {
    throw new Error(langText(lang, 'JSON 需包含 samples 数组', 'JSON must contain a samples array'));
  }
  return parsed.samples.map((s, i) => {
    const values = [s.robot?.x, s.robot?.y, s.robot?.thetaDeg, s.vision?.x, s.vision?.y, s.vision?.thetaDeg];
    if (values.some((v) => typeof v !== 'number' || !Number.isFinite(v))) {
      throw new Error(langText(lang, `样本 ${i} 含非有限数值`, `Sample ${i} contains a non-finite value`));
    }
    return {
      key: String(i),
      robotX: s.robot.x,
      robotY: s.robot.y,
      robotThetaDeg: s.robot.thetaDeg,
      visionX: s.vision.x,
      visionY: s.vision.y,
      visionThetaDeg: s.vision.thetaDeg
    };
  });
};

export const rowsFromCsv = (csvText: string): SampleRow[] => splitNumericRows(csvText, 6, /robotx/i)
  .map(([robotX, robotY, robotThetaDeg, visionX, visionY, visionThetaDeg], index) => ({
    key: String(index),
    robotX,
    robotY,
    robotThetaDeg,
    visionX,
    visionY,
    visionThetaDeg
  }));

export const computeHandEyeClosures = (
  samples: SampleRow[],
  pose: Pose | undefined,
  mode: string,
  visionScale: number
): ClosurePoint[] => {
  if (!pose || typeof pose.x !== 'number') return [];
  const handEye = { x: pose.x, y: pose.y, theta: rad(pose.thetaDeg) };
  return samples.map((s) => {
    const robot = { x: s.robotX, y: s.robotY, theta: rad(s.robotThetaDeg) };
    const vision = { x: s.visionX * visionScale, y: s.visionY * visionScale, theta: rad(s.visionThetaDeg) };
    const closure = mode === 'eyeToHand' ? mul(mul(inv(robot), handEye), vision) : mul(mul(robot, handEye), vision);
    return { x: closure.x, y: closure.y };
  });
};

export const computeClosureScatterStats = (closures: ClosurePoint[]): ClosureScatterStats | null => {
  if (closures.length === 0) return null;
  const xs = closures.map((p) => p.x);
  const ys = closures.map((p) => p.y);
  const minX = Math.min(...xs);
  const maxX = Math.max(...xs);
  const minY = Math.min(...ys);
  const maxY = Math.max(...ys);
  const pad = Math.max(maxX - minX, maxY - minY, 1e-6) * 0.15 + 1e-6;
  const meanX = xs.reduce((a, b) => a + b, 0) / xs.length;
  const meanY = ys.reduce((a, b) => a + b, 0) / ys.length;
  const spread = Math.max(...closures.map((p) => Math.hypot(p.x - meanX, p.y - meanY)));
  return { minX, maxX, minY, maxY, pad, meanX, meanY, spread };
};

export const computeHandEyePrecheck = (
  samples: SampleRow[],
  visionScale: number,
  text: TextFn
): HandEyePrecheck => {
  const robotCoverage = angularCoverage(samples.map((s) => s.robotThetaDeg));
  const visionCoverage = angularCoverage(samples.map((s) => s.visionThetaDeg));
  const robotSpan = translationSpan(samples.map((s) => ({ x: s.robotX, y: s.robotY })));
  const visionSpan = translationSpan(samples.map((s) => ({ x: s.visionX * visionScale, y: s.visionY * visionScale })));
  let duplicate: [number, number] | null = null;
  for (let i = 0; i < samples.length && !duplicate; i += 1) {
    for (let j = i + 1; j < samples.length; j += 1) {
      const a = samples[i];
      const b = samples[j];
      const sameTheta = Math.abs((((a.robotThetaDeg - b.robotThetaDeg) % 360) + 540) % 360 - 180) < 1e-6;
      if (Math.abs(a.robotX - b.robotX) < 1e-9 && Math.abs(a.robotY - b.robotY) < 1e-9 && sameTheta) {
        duplicate = [i, j];
        break;
      }
    }
  }
  const issues: string[] = [];
  if (samples.length < 4) issues.push(text(`至少 4 对位姿（当前 ${samples.length}）`, `At least 4 pose pairs required (currently ${samples.length})`));
  if (robotCoverage < 8) issues.push(text(`机器人角度覆盖 ${robotCoverage.toFixed(1)}° < 8°`, `Robot angular coverage ${robotCoverage.toFixed(1)}° < 8°`));
  if (visionCoverage < 8) issues.push(text(`视觉角度覆盖 ${visionCoverage.toFixed(1)}° < 8°`, `Vision angular coverage ${visionCoverage.toFixed(1)}° < 8°`));
  if (robotSpan < 1e-3) issues.push(text('机器人平移跨度不足 0.001', 'Robot translation span below 0.001'));
  if (visionSpan < 1e-3) issues.push(text('视觉平移跨度不足 0.001（检查 visionScale）', 'Vision translation span below 0.001 (check visionScale)'));
  if (duplicate) issues.push(text(`样本 #${duplicate[0]} 与 #${duplicate[1]} 机器人位姿重复`, `Samples #${duplicate[0]} and #${duplicate[1]} have duplicate robot poses`));
  return { robotCoverage, visionCoverage, robotSpan, visionSpan, issues, ok: issues.length === 0, duplicate };
};

export const computeFrameSummary = (
  samples: SampleRow[],
  visionScale: number,
  sourceUnit: string,
  unit: string,
  text: TextFn
): HandEyeFrameSummary => {
  const robotXs = samples.map((s) => s.robotX);
  const robotYs = samples.map((s) => s.robotY);
  const visionRawXs = samples.map((s) => s.visionX);
  const visionRawYs = samples.map((s) => s.visionY);
  const visionScaledXs = visionRawXs.map((value) => value * visionScale);
  const visionScaledYs = visionRawYs.map((value) => value * visionScale);
  const sameUnit = sourceUnit.trim().toLowerCase() === unit.trim().toLowerCase();
  return {
    robotRangeX: formatRange(robotXs),
    robotRangeY: formatRange(robotYs),
    visionRawRangeX: formatRange(visionRawXs),
    visionRawRangeY: formatRange(visionRawYs),
    visionScaledRangeX: formatRange(visionScaledXs),
    visionScaledRangeY: formatRange(visionScaledYs),
    scaleLabel: sameUnit && visionScale === 1
      ? text('1:1（同单位，无需换算）', '1:1 (same unit, no conversion)')
      : `1 ${sourceUnit} → ${visionScale} ${unit}`,
    unitMismatchUnscaled: !sameUnit && visionScale === 1
  };
};

export const extractOutlierIndices = (
  result: Record<string, unknown> | undefined,
  residuals: HandEyeResidualRow[]
): number[] => {
  const indices = new Set<number>();
  if (result) {
    if (result.outlierSampleIndex != null) {
      const value = Number(result.outlierSampleIndex);
      if (Number.isInteger(value)) indices.add(value);
    }
    try {
      const parsed = JSON.parse(String(result.outlierSampleIndicesJson ?? '[]')) as unknown[];
      if (Array.isArray(parsed)) {
        parsed.forEach((value) => {
          const index = Number(value);
          if (Number.isInteger(index)) indices.add(index);
        });
      }
    } catch { /* fall back to outlierSampleIndex */ }
    residuals.forEach((row) => {
      if ((typeof row.robustWeight === 'number' && row.robustWeight <= 1e-12) || row.excluded) indices.add(row.index);
    });
  }
  return [...indices].sort((a, b) => a - b);
};
