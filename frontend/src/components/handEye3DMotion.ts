/**
 * Pure SE(3) motion helpers for the 3D hand-eye wizard. Extracted from the wizard component so the
 * rotation-axis coverage rule (same 3-degree / 0.95-parallel thresholds as the engine gate) can be
 * unit-tested and shared between the sampling preview and the post-solve fallback.
 */

export type Mat4 = number[];
export type AxisVector = [number, number, number];

export type MotionReading = {
  index: number;
  angleDeg: number;
  axis: AxisVector | null;
};

export type AxisDirection = {
  axis: AxisVector;
  count: number;
  maxAngleDeg: number;
  share: number;
  sampleIndices: number[];
};

export type MotionCoverage = {
  sampleCount: number;
  referenceIndex: number;
  motionCount: number;
  axisCount: number;
  maxSeparationDeg: number;
  valid: boolean;
  singleAxis: boolean;
  axes: AxisDirection[];
  readings: MotionReading[];
};

const MIN_MOTION_DEG = 3;
const PARALLEL_DOT = 0.95;
const EPSILON = 1e-9;

export const matInverse = (t: Mat4): Mat4 => {
  const r = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
  for (let i = 0; i < 3; i += 1) for (let j = 0; j < 3; j += 1) r[i * 4 + j] = t[j * 4 + i];
  for (let i = 0; i < 3; i += 1) r[i * 4 + 3] = -(r[i * 4] * t[3] + r[i * 4 + 1] * t[7] + r[i * 4 + 2] * t[11]);
  return r;
};

export const matMultiply = (a: Mat4, b: Mat4): Mat4 => {
  const r = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
  for (let i = 0; i < 3; i += 1) {
    for (let j = 0; j < 3; j += 1) r[i * 4 + j] = a[i * 4] * b[j] + a[i * 4 + 1] * b[4 + j] + a[i * 4 + 2] * b[8 + j];
    r[i * 4 + 3] = a[i * 4] * b[3] + a[i * 4 + 1] * b[7] + a[i * 4 + 2] * b[11] + a[i * 4 + 3];
  }
  return r;
};

export const rotationAngle = (t: Mat4) => Math.acos(Math.max(-1, Math.min(1, (t[0] + t[5] + t[10] - 1) / 2)));

const rotationAxis = (t: Mat4, angle: number): AxisVector | null => {
  const s = 2 * Math.sin(angle);
  if (Math.abs(s) < 1e-7) return null;
  const axis: AxisVector = [(t[9] - t[6]) / s, (t[2] - t[8]) / s, (t[4] - t[1]) / s];
  const len = Math.hypot(axis[0], axis[1], axis[2]);
  return len < EPSILON ? null : [axis[0] / len, axis[1] / len, axis[2] / len];
};

const dot3 = (a: AxisVector, b: AxisVector) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];

const canonicalize = (axis: AxisVector): AxisVector => {
  const len = Math.hypot(axis[0], axis[1], axis[2]);
  if (len < EPSILON) return [0, 0, 0];
  const n: AxisVector = [axis[0] / len, axis[1] / len, axis[2] / len];
  const dominant = Math.abs(n[1]) > Math.abs(n[0]) ? (Math.abs(n[2]) > Math.abs(n[1]) ? 2 : 1) : (Math.abs(n[2]) > Math.abs(n[0]) ? 2 : 0);
  return n[dominant] < 0 ? [-n[0], -n[1], -n[2]] : n;
};

type Cluster = {
  axis: AxisVector;
  sum: AxisVector;
  count: number;
  maxAngleDeg: number;
  sampleIndices: number[];
};

/**
 * Analyze robot-pose rotation coverage relative to the first sample. Matches the engine motion gate:
 * relative rotations >= 3 degrees are grouped into axis directions with |dot| >= 0.95; at least two
 * groups with a non-parallel pair are required to determine a unique 3D hand-eye transform.
 */
export function analyzeHandEye3DMotion(matrices: Mat4[]): MotionCoverage {
  const readings: MotionReading[] = matrices.map((_, index) => ({ index, angleDeg: 0, axis: null }));
  if (matrices.length === 0) {
    return {
      sampleCount: 0, referenceIndex: -1, motionCount: 0, axisCount: 0, maxSeparationDeg: 0,
      valid: false, singleAxis: false, axes: [], readings
    };
  }
  const origin = matrices[0];
  const motionIndices: number[] = [];
  for (let i = 1; i < matrices.length; i += 1) {
    const relative = matMultiply(matInverse(origin), matrices[i]);
    const angle = rotationAngle(relative);
    const angleDeg = angle * 180 / Math.PI;
    const axis = angleDeg >= MIN_MOTION_DEG ? rotationAxis(relative, angle) : null;
    readings[i] = { index: i, angleDeg, axis: axis ? canonicalize(axis) : null };
    if (axis) motionIndices.push(i);
  }

  const clusters: Cluster[] = [];
  for (const index of motionIndices) {
    const reading = readings[index];
    const axis = reading.axis as AxisVector;
    let match = clusters.find((c) => Math.abs(dot3(c.axis, axis)) >= PARALLEL_DOT);
    if (!match) {
      const canonical = canonicalize(axis);
      match = { axis: canonical, sum: [...canonical] as AxisVector, count: 0, maxAngleDeg: 0, sampleIndices: [] };
      clusters.push(match);
    }
    const aligned: AxisVector = dot3(match.axis, axis) >= 0 ? axis : [-axis[0], -axis[1], -axis[2]];
    match.sum = [match.sum[0] + aligned[0], match.sum[1] + aligned[1], match.sum[2] + aligned[2]];
    match.count += 1;
    match.maxAngleDeg = Math.max(match.maxAngleDeg, reading.angleDeg);
    match.sampleIndices.push(index);
  }
  const axes: AxisDirection[] = clusters
    .map((cluster) => {
      const len = Math.hypot(cluster.sum[0], cluster.sum[1], cluster.sum[2]);
      const axis = canonicalize(len > EPSILON ? [cluster.sum[0] / len, cluster.sum[1] / len, cluster.sum[2] / len] : cluster.axis);
      return {
        axis, count: cluster.count, maxAngleDeg: cluster.maxAngleDeg,
        share: motionIndices.length ? cluster.count / motionIndices.length : 0,
        sampleIndices: cluster.sampleIndices
      };
    })
    .sort((a, b) => b.count - a.count || b.maxAngleDeg - a.maxAngleDeg);

  let maxSeparationDeg = 0;
  let hasNonParallelPair = false;
  for (let i = 0; i < axes.length; i += 1) {
    for (let j = i + 1; j < axes.length; j += 1) {
      const dot = Math.abs(dot3(axes[i].axis, axes[j].axis));
      if (dot < PARALLEL_DOT) hasNonParallelPair = true;
      maxSeparationDeg = Math.max(maxSeparationDeg, Math.acos(Math.max(-1, Math.min(1, dot))) * 180 / Math.PI);
    }
  }
  return {
    sampleCount: matrices.length,
    referenceIndex: 0,
    motionCount: motionIndices.length,
    axisCount: axes.length,
    maxSeparationDeg,
    valid: axes.length >= 2 && hasNonParallelPair,
    singleAxis: axes.length === 1,
    axes,
    readings
  };
}
