/**
 * Parsers for the 3D hand-eye solve response fields that feed the wizard's insight panels.
 * Kept free of React and localized copy so both the wizard and tests can use them directly.
 */

import type { MotionCoverage } from './handEye3DMotion';

export type RejectionStep = {
  round: number;
  removedIndex: number;
  previousRms: number;
  newRms: number;
  improvementRatio: number;
  remainingSampleCount: number;
};

export type AxisCoverage = { x: number; y: number; z: number; count: number; maxAngleDeg: number; share: number };

export type PoseCoverage = {
  sampleCount: number;
  referenceIndex: number;
  motionCount: number;
  axisCount: number;
  maxSeparationDeg: number;
  valid: boolean;
  singleAxis: boolean;
  axes: AxisCoverage[];
};

export type HoldOutSample = { index: number; translationError: number; rotationErrorDeg: number };

export type HoldOutValidation = {
  available: boolean;
  reason?: string | null;
  keptCount: number;
  checkedCount: number;
  attemptedCount?: number;
  skippedIndices?: number[];
  maxTranslationError: number;
  meanTranslationError: number;
  maxRotationErrorDeg: number;
  meanRotationErrorDeg: number;
  samples: HoldOutSample[];
};

export type TransformInfo = { sourceFrame?: string; targetFrame?: string; unit?: string; matrix?: number[] };

export const formatAxis = (axis: number[]) => axis.map((v) => v.toFixed(2)).join(', ');

export const finiteOrNumber = (value: unknown, fallback = 0) => (typeof value === 'number' && Number.isFinite(value) ? value : fallback);

export const parseJsonArray = <T,>(raw: unknown): T[] => {
  if (Array.isArray(raw)) return raw as T[];
  if (typeof raw !== 'string') return [];
  try {
    const parsed = JSON.parse(raw) as unknown;
    return Array.isArray(parsed) ? parsed as T[] : [];
  } catch { return []; }
};

export const readRejectedIndices = (result?: Record<string, unknown>): number[] =>
  parseJsonArray<number>(result?.rejectedSampleIndicesJson).filter((index) => typeof index === 'number');

export const parseRejectionHistory = (result?: Record<string, unknown>): RejectionStep[] =>
  parseJsonArray<RejectionStep>(result?.rejectionHistory ?? result?.rejectionHistoryJson).map((step) => ({
    round: finiteOrNumber(step?.round),
    removedIndex: finiteOrNumber(step?.removedIndex),
    previousRms: finiteOrNumber(step?.previousRms),
    newRms: finiteOrNumber(step?.newRms),
    improvementRatio: finiteOrNumber(step?.improvementRatio),
    remainingSampleCount: finiteOrNumber(step?.remainingSampleCount)
  }));

export const asTransform = (raw: unknown): TransformInfo | undefined => {
  if (!raw || typeof raw !== 'object') return undefined;
  const value = raw as TransformInfo;
  return value;
};

export const asCoverage = (raw: unknown): PoseCoverage | undefined => {
  if (!raw || typeof raw !== 'object') return undefined;
  const value = raw as Partial<PoseCoverage>;
  if (!Array.isArray(value.axes)) return undefined;
  return {
    sampleCount: finiteOrNumber(value.sampleCount),
    referenceIndex: finiteOrNumber(value.referenceIndex, -1),
    motionCount: finiteOrNumber(value.motionCount),
    axisCount: finiteOrNumber(value.axisCount),
    maxSeparationDeg: finiteOrNumber(value.maxSeparationDeg),
    valid: value.valid === true,
    singleAxis: value.singleAxis === true,
    axes: value.axes.map((axis) => ({
      x: finiteOrNumber(axis?.x), y: finiteOrNumber(axis?.y), z: finiteOrNumber(axis?.z),
      count: finiteOrNumber(axis?.count), maxAngleDeg: finiteOrNumber(axis?.maxAngleDeg), share: finiteOrNumber(axis?.share)
    }))
  };
};

export const asHoldOut = (raw: unknown): HoldOutValidation | undefined => {
  if (!raw || typeof raw !== 'object') return undefined;
  const value = raw as Partial<HoldOutValidation>;
  if (!Array.isArray(value.samples)) return undefined;
  return {
    available: value.available === true,
    reason: typeof value.reason === 'string' ? value.reason : null,
    keptCount: finiteOrNumber(value.keptCount),
    checkedCount: finiteOrNumber(value.checkedCount),
    attemptedCount: typeof value.attemptedCount === 'number' && Number.isFinite(value.attemptedCount) ? value.attemptedCount : finiteOrNumber(value.checkedCount),
    skippedIndices: Array.isArray(value.skippedIndices) ? value.skippedIndices.filter((x): x is number => typeof x === 'number') : [],
    maxTranslationError: finiteOrNumber(value.maxTranslationError),
    meanTranslationError: finiteOrNumber(value.meanTranslationError),
    maxRotationErrorDeg: finiteOrNumber(value.maxRotationErrorDeg),
    meanRotationErrorDeg: finiteOrNumber(value.meanRotationErrorDeg),
    samples: value.samples.map((sample) => ({
      index: finiteOrNumber(sample?.index), translationError: finiteOrNumber(sample?.translationError), rotationErrorDeg: finiteOrNumber(sample?.rotationErrorDeg)
    }))
  };
};

export const coverageFromMotion = (motion: MotionCoverage): PoseCoverage => ({
  sampleCount: motion.sampleCount, referenceIndex: motion.referenceIndex, motionCount: motion.motionCount,
  axisCount: motion.axisCount, maxSeparationDeg: motion.maxSeparationDeg, valid: motion.valid, singleAxis: motion.singleAxis,
  axes: motion.axes.map((cluster) => ({
    x: cluster.axis[0], y: cluster.axis[1], z: cluster.axis[2], count: cluster.count, maxAngleDeg: cluster.maxAngleDeg, share: cluster.share
  }))
});

export const coverageAxesText = (coverage: PoseCoverage) =>
  coverage.axes.map((axis) => ({
    key: `${axis.x.toFixed(3)}|${axis.y.toFixed(3)}|${axis.z.toFixed(3)}|${axis.count}`,
    vector: [axis.x, axis.y, axis.z] as [number, number, number],
    count: axis.count,
    maxAngleDeg: axis.maxAngleDeg,
    share: axis.share
  }));
