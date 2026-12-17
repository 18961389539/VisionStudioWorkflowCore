export type PlanePoint = { x: number; y: number };

export type PlanarTransform = {
  targetFrame: string;
  targetUnit: string;
  h00: number; h01: number; h02: number;
  h10: number; h11: number; h12: number;
  h20: number; h21: number; h22: number;
};

export type PlaneFrameSignature = {
  targetFrame: string;
  targetUnit: string;
  originFinite: boolean;
  originImageX: number;
  originImageY: number;
  axisXDeg: number;
  axisYDeg: number;
  handedness: 'preserved' | 'mirrored' | 'undefined';
};

export type PlaneFrameConflict =
  | { kind: 'unit'; current: string; incoming: string }
  | { kind: 'origin'; distancePx: number; currentX: number; currentY: number; incomingX: number; incomingY: number }
  | { kind: 'originUndefined'; currentFinite: boolean; incomingFinite: boolean }
  | { kind: 'axisX'; deltaDeg: number; currentDeg: number; incomingDeg: number }
  | { kind: 'axisY'; deltaDeg: number; currentDeg: number; incomingDeg: number }
  | { kind: 'handedness'; current: PlaneFrameSignature['handedness']; incoming: PlaneFrameSignature['handedness'] };

export type ErrorArrow = {
  index: number;
  x1: number;
  y1: number;
  x2: number;
  y2: number;
  error: number;
  worst: boolean;
  gain: number;
};

const ORIGIN_TOLERANCE_PX = 5;
const AXIS_TOLERANCE_DEG = 1;

export function convexHull(points: PlanePoint[]): PlanePoint[] {
  const ordered = unique(points).sort((a, b) => a.x - b.x || a.y - b.y);
  if (ordered.length < 3) return ordered;
  const lower: PlanePoint[] = [];
  for (const point of ordered) {
    while (lower.length >= 2 && cross(lower[lower.length - 2], lower[lower.length - 1], point) <= 0) lower.pop();
    lower.push(point);
  }
  const upper: PlanePoint[] = [];
  for (let i = ordered.length - 1; i >= 0; i -= 1) {
    const point = ordered[i];
    while (upper.length >= 2 && cross(upper[upper.length - 2], upper[upper.length - 1], point) <= 0) upper.pop();
    upper.push(point);
  }
  lower.pop();
  upper.pop();
  return lower.concat(upper);
}

export function pointInConvex(point: PlanePoint, hull: PlanePoint[]): boolean {
  if (hull.length < 3) return false;
  for (let i = 0; i < hull.length; i += 1) {
    const a = hull[i];
    const b = hull[(i + 1) % hull.length];
    const side = (b.x - a.x) * (point.y - a.y) - (b.y - a.y) * (point.x - a.x);
    if (side < -1e-7) return false;
  }
  return true;
}

export function planeFrameSignature(transform: PlanarTransform): PlaneFrameSignature {
  const inverse = invert([
    transform.h00, transform.h01, transform.h02,
    transform.h10, transform.h11, transform.h12,
    transform.h20, transform.h21, transform.h22
  ]);
  const origin = inverse ? apply(inverse, 0, 0) : undefined;
  const xTip = inverse ? apply(inverse, 1, 0) : undefined;
  const yTip = inverse ? apply(inverse, 0, 1) : undefined;
  const finite = Boolean(origin && xTip && yTip);
  if (!finite || !origin || !xTip || !yTip) {
    return {
      targetFrame: transform.targetFrame,
      targetUnit: transform.targetUnit,
      originFinite: false,
      originImageX: 0,
      originImageY: 0,
      axisXDeg: 0,
      axisYDeg: 0,
      handedness: 'undefined'
    };
  }
  const xx = xTip.x - origin.x;
  const xy = xTip.y - origin.y;
  const yx = yTip.x - origin.x;
  const yy = yTip.y - origin.y;
  return {
    targetFrame: transform.targetFrame,
    targetUnit: transform.targetUnit,
    originFinite: true,
    originImageX: origin.x,
    originImageY: origin.y,
    axisXDeg: angleDeg(xx, xy),
    axisYDeg: angleDeg(yx, yy),
    handedness: xx * yy - xy * yx < 0 ? 'mirrored' : 'preserved'
  };
}

/** Same target-frame name with a different unit, origin or axis is a different plane. */
export function comparePlaneFrames(current: PlaneFrameSignature, incoming: PlaneFrameSignature): PlaneFrameConflict[] {
  if (current.targetFrame.trim().toLowerCase() !== incoming.targetFrame.trim().toLowerCase()) return [];
  const conflicts: PlaneFrameConflict[] = [];
  if (current.targetUnit.trim().toLowerCase() !== incoming.targetUnit.trim().toLowerCase()) {
    conflicts.push({ kind: 'unit', current: current.targetUnit, incoming: incoming.targetUnit });
  }
  if (!current.originFinite || !incoming.originFinite) {
    if (current.originFinite !== incoming.originFinite) {
      conflicts.push({ kind: 'originUndefined', currentFinite: current.originFinite, incomingFinite: incoming.originFinite });
    }
    return conflicts;
  }
  const distance = Math.hypot(incoming.originImageX - current.originImageX, incoming.originImageY - current.originImageY);
  if (distance > ORIGIN_TOLERANCE_PX) {
    conflicts.push({
      kind: 'origin',
      distancePx: distance,
      currentX: current.originImageX,
      currentY: current.originImageY,
      incomingX: incoming.originImageX,
      incomingY: incoming.originImageY
    });
  }
  const axisX = angleDelta(current.axisXDeg, incoming.axisXDeg);
  if (axisX > AXIS_TOLERANCE_DEG) conflicts.push({ kind: 'axisX', deltaDeg: axisX, currentDeg: current.axisXDeg, incomingDeg: incoming.axisXDeg });
  const axisY = angleDelta(current.axisYDeg, incoming.axisYDeg);
  if (axisY > AXIS_TOLERANCE_DEG) conflicts.push({ kind: 'axisY', deltaDeg: axisY, currentDeg: current.axisYDeg, incomingDeg: incoming.axisYDeg });
  if (current.handedness !== incoming.handedness) conflicts.push({ kind: 'handedness', current: current.handedness, incoming: incoming.handedness });
  return conflicts;
}

export function errorArrows(residuals: Array<{ index: number; worldX: number; worldY: number; dx: number; dy: number; error: number }>, worstIndex: number): { arrows: ErrorArrow[]; gain: number } {
  if (residuals.length === 0) return { arrows: [], gain: 1 };
  const xs = residuals.map((point) => point.worldX);
  const ys = residuals.map((point) => point.worldY);
  const span = Math.max(Math.max(...xs) - Math.min(...xs), Math.max(...ys) - Math.min(...ys), 1e-6);
  const maxError = Math.max(...residuals.map((point) => point.error));
  const gain = maxError > 0 && maxError < span * 0.02 ? (span * 0.08) / maxError : 1;
  return {
    gain,
    arrows: residuals.map((point) => ({
      index: point.index,
      x1: point.worldX,
      y1: point.worldY,
      x2: point.worldX + point.dx * gain,
      y2: point.worldY + point.dy * gain,
      error: point.error,
      worst: point.index === worstIndex,
      gain
    }))
  };
}

export function worstResidualIndex(residuals: Array<{ index: number; error: number }>): number | undefined {
  if (residuals.length === 0) return undefined;
  return residuals.reduce((worst, point) => point.error >= worst.error ? point : worst).index;
}

function unique(points: PlanePoint[]): PlanePoint[] {
  const seen = new Set<string>();
  const result: PlanePoint[] = [];
  for (const point of points) {
    const key = `${point.x}:${point.y}`;
    if (seen.has(key)) continue;
    seen.add(key);
    result.push(point);
  }
  return result;
}

function cross(a: PlanePoint, b: PlanePoint, c: PlanePoint) {
  return (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);
}

function invert(m: number[]): number[] | undefined {
  const [a, b, c, d, e, f, g, h, i] = m;
  const A = e * i - f * h;
  const B = f * g - d * i;
  const C = d * h - e * g;
  const det = a * A + b * B + c * C;
  if (!Number.isFinite(det) || Math.abs(det) < 1e-14) return undefined;
  return [
    A / det, (c * h - b * i) / det, (b * f - c * e) / det,
    B / det, (a * i - c * g) / det, (c * d - a * f) / det,
    C / det, (b * g - a * h) / det, (a * e - b * d) / det
  ];
}

function apply(m: number[], x: number, y: number): PlanePoint | undefined {
  const w = m[6] * x + m[7] * y + m[8];
  if (!Number.isFinite(w) || Math.abs(w) < 1e-12) return undefined;
  const px = (m[0] * x + m[1] * y + m[2]) / w;
  const py = (m[3] * x + m[4] * y + m[5]) / w;
  return Number.isFinite(px) && Number.isFinite(py) ? { x: px, y: py } : undefined;
}

function angleDeg(x: number, y: number) {
  let angle = Math.atan2(y, x) * 180 / Math.PI;
  while (angle > 180) angle -= 360;
  while (angle <= -180) angle += 360;
  return angle;
}

function angleDelta(a: number, b: number) {
  return Math.abs(angleDeg(Math.cos((a - b) * Math.PI / 180), Math.sin((a - b) * Math.PI / 180)));
}
