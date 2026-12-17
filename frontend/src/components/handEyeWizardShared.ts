import type { CalibrationHandEyeResidual } from '../domain/types';

/** Per-sample residual row extended with the robust-weight / held-out fields the planar solver emits. */
export type HandEyeResidualRow = CalibrationHandEyeResidual & {
  robustWeight?: number;
  excluded?: boolean;
  heldOutTranslationError?: number | null;
  heldOutAngleErrorDeg?: number | null;
};

/**
 * Helpers shared by the planar (`CalibrationHandEyeWizard`) and SE(3) (`CalibrationHandEye3DWizard`)
 * wizards. Both files carried their own copy of the download helper and the CSV row splitter, and the
 * planar wizard additionally duplicated the angular-coverage / translation-span prechecks.
 */

/** Circular coverage of a set of angles, i.e. 360 minus the largest gap. */
export const angularCoverage = (anglesDeg: number[]) => {
  if (anglesDeg.length < 2) return 0;
  const sorted = anglesDeg.map((a) => ((a % 360) + 360) % 360).sort((a, b) => a - b);
  let largestGap = sorted[0] + 360 - sorted[sorted.length - 1];
  for (let i = 1; i < sorted.length; i += 1) largestGap = Math.max(largestGap, sorted[i] - sorted[i - 1]);
  return 360 - largestGap;
};

/** Smallest absolute difference between two angles in degrees (0..180). */
export const angleDiffDeg = (a: number, b: number) => Math.abs((((a - b) % 360) + 540) % 360 - 180);

/** Angular coverage arc: start angle and sweep in degrees, both clockwise from +X. */
export const angularCoverageArc = (anglesDeg: number[]) => {
  if (anglesDeg.length === 0) return { startDeg: 0, sweepDeg: 0 };
  if (anglesDeg.length === 1) return { startDeg: ((anglesDeg[0] % 360) + 360) % 360, sweepDeg: 0 };
  const sorted = anglesDeg.map((a) => ((a % 360) + 360) % 360).sort((a, b) => a - b);
  let gapStart = sorted[sorted.length - 1];
  let gapEnd = sorted[0] + 360;
  let largestGap = gapEnd - gapStart;
  for (let i = 1; i < sorted.length; i += 1) {
    const gap = sorted[i] - sorted[i - 1];
    if (gap > largestGap) { largestGap = gap; gapStart = sorted[i - 1]; gapEnd = sorted[i]; }
  }
  return { startDeg: gapEnd % 360, sweepDeg: Math.max(0, 360 - largestGap) };
};

/** Diagonal of the axis-aligned bounding box of the given points. */
export const translationSpan = (points: Array<{ x: number; y: number }>) => {
  if (points.length === 0) return 0;
  const xs = points.map((p) => p.x);
  const ys = points.map((p) => p.y);
  return Math.hypot(Math.max(...xs) - Math.min(...xs), Math.max(...ys) - Math.min(...ys));
};

export type HandEyeSampleLike = {
  robotX: number; robotY: number; robotThetaDeg: number;
  visionX: number; visionY: number; visionThetaDeg: number;
};

export type NearCoincidentPair = {
  indexA: number;
  indexB: number;
  robotDistance: number;
  robotAngleDiffDeg: number;
  visionDistance: number;
  visionAngleDiffDeg: number;
  robotNear: boolean;
  visionNear: boolean;
};

/**
 * Report pose pairs that are near-coincident: translation within 1% of the sample span and
 * rotation within 1 degree (same thresholds as the backend node). Exact duplicate robot poses
 * are rejected by the pre-check separately, so they are excluded here to avoid double reporting.
 */
export const findNearCoincidentPairs = (samples: HandEyeSampleLike[], visionScale = 1): NearCoincidentPair[] => {
  const robotSpan = translationSpan(samples.map((s) => ({ x: s.robotX, y: s.robotY })));
  const visionSpan = translationSpan(samples.map((s) => ({ x: s.visionX * visionScale, y: s.visionY * visionScale })));
  const robotTolerance = Math.max(1e-9, 0.01 * robotSpan);
  const visionTolerance = Math.max(1e-9, 0.01 * visionSpan);
  const pairs: NearCoincidentPair[] = [];
  for (let i = 0; i < samples.length; i += 1) {
    for (let j = i + 1; j < samples.length; j += 1) {
      const a = samples[i];
      const b = samples[j];
      const robotDistance = Math.hypot(a.robotX - b.robotX, a.robotY - b.robotY);
      const robotAngleDiffDeg = angleDiffDeg(a.robotThetaDeg, b.robotThetaDeg);
      if (robotDistance < 1e-9 && robotAngleDiffDeg < 1e-6) continue;
      const visionDistance = Math.hypot((a.visionX - b.visionX) * visionScale, (a.visionY - b.visionY) * visionScale);
      const visionAngleDiffDeg = angleDiffDeg(a.visionThetaDeg, b.visionThetaDeg);
      const robotNear = robotDistance <= robotTolerance && robotAngleDiffDeg <= 1;
      const visionNear = visionDistance <= visionTolerance && visionAngleDiffDeg <= 1;
      if (!robotNear && !visionNear) continue;
      pairs.push({ indexA: i, indexB: j, robotDistance, robotAngleDiffDeg, visionDistance, visionAngleDiffDeg, robotNear, visionNear });
    }
  }
  return pairs;
};

export const download = (filename: string, text: string, type: string) => {
  const url = URL.createObjectURL(new Blob([text], { type }));
  const anchor = document.createElement('a');
  anchor.href = url;
  anchor.download = filename;
  anchor.click();
  URL.revokeObjectURL(url);
};

/**
 * Split comma-separated numeric rows into fixed-width chunks.
 * `headerPattern` lets the first line be a textual header (robotX,... / robot0,...) instead of data.
 * `describe` is appended to the error message so 6-column (planar) and 32-column (SE(3)) failures stay
 * self-explanatory.
 */
export const splitNumericRows = (text: string, columns: number, headerPattern: RegExp, describe = ''): number[][] => {
  const lines = text.split(/\r?\n/).map((line) => line.trim()).filter((line) => line.length > 0);
  const rows: number[][] = [];
  for (const line of lines) {
    const cells = line.split(',').map((cell) => cell.trim());
    if (cells.length !== columns || cells.some((cell) => cell === '' || Number.isNaN(Number(cell)))) {
      if (rows.length === 0 && headerPattern.test(line)) continue;
      throw new Error(`CSV 行无效（需 ${columns} 列数值${describe}）：${line.slice(0, 40)}`);
    }
    rows.push(cells.map(Number));
  }
  return rows;
};
