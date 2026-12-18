/**
 * Unified coordinate contract shared by the graph, API and plugin worker wire format.
 * Field names match the backend VisionCoordinate / VisionCoordinateUncertainty JSON exactly.
 */

export type CoordinateUncertainty = {
  sigmaX: number;
  sigmaY: number;
  sigmaZ: number;
  confidence?: number | null;
};

export type UnifiedCoordinate = {
  x: number;
  y: number;
  z: number;
  frame: string;
  unit: string;
  timestamp?: string | null;
  valid: boolean;
  uncertainty?: CoordinateUncertainty | null;
};

export type CoordinateHandedness = 'Unspecified' | 'RightHanded' | 'LeftHanded';
export type CoordinateSpaceKind = 'Unspecified' | 'Image' | 'Robot' | 'World';

/**
 * Project-wide coordinate system, unit and angle conventions:
 * - Image coordinates: +X right, +Y down (left-handed 2D pixel grid), unit "px".
 * - Robot coordinates: right-handed coordinate system, mechanical unit "mm".
 * - World coordinates: explicitly defined by the calibration asset (FrameContract).
 * - Angles: unified in degrees ("deg").
 */
export const COORDINATE_CONVENTIONS = {
  pixelUnit: 'px',
  mechanicalUnit: 'mm',
  canonicalAngleUnit: 'deg',
  imageOrigin: 'top-left pixel center',
  imageXAxis: '+X right',
  imageYAxis: '+Y down',
  imageZAxis: 'n/a',
  imageHandedness: 'LeftHanded' as CoordinateHandedness,
  robotHandedness: 'RightHanded' as CoordinateHandedness,
  defaultImageFrame: 'ImagePixel',
  defaultRobotBaseFrame: 'RobotBase',
  defaultRobotToolFrame: 'RobotTool'
} as const;

const MECHANICAL_UNITS = new Set(['mm', 'cm', 'm', 'um', 'in']);

export function isPixelUnit(unit: string | null | undefined): boolean {
  return typeof unit === 'string' && unit.trim().toLowerCase() === 'px';
}

export function isMechanicalUnit(unit: string | null | undefined): boolean {
  return typeof unit === 'string' && MECHANICAL_UNITS.has(unit.trim().toLowerCase());
}

/** Frame-level metadata: origin, axis directions and handedness are defined once per frame name. */
export type FrameContract = {
  name: string;
  unit: string;
  origin: string;
  xAxis: string;
  yAxis: string;
  zAxis: string;
  handedness?: CoordinateHandedness | number | null;
  unitPerPixel?: number | null;
};

export function createImageFrameContract(frameName = COORDINATE_CONVENTIONS.defaultImageFrame): FrameContract {
  return normalizeFrameContract({
    name: frameName,
    unit: COORDINATE_CONVENTIONS.pixelUnit,
    origin: COORDINATE_CONVENTIONS.imageOrigin,
    xAxis: COORDINATE_CONVENTIONS.imageXAxis,
    yAxis: COORDINATE_CONVENTIONS.imageYAxis,
    zAxis: COORDINATE_CONVENTIONS.imageZAxis,
    handedness: COORDINATE_CONVENTIONS.imageHandedness
  });
}

export function createRobotFrameContract(
  frameName: string = COORDINATE_CONVENTIONS.defaultRobotBaseFrame,
  unit: string = COORDINATE_CONVENTIONS.mechanicalUnit
): FrameContract {
  if (!isMechanicalUnit(unit)) {
    throw new Error(`robot frame contract unit must be a mechanical length unit (mm/cm/m/um/in), got '${unit}'`);
  }
  return normalizeFrameContract({
    name: frameName,
    unit,
    origin: 'robot base origin',
    xAxis: '+X right-handed',
    yAxis: '+Y right-handed',
    zAxis: '+Z up (right-handed)',
    handedness: COORDINATE_CONVENTIONS.robotHandedness
  });
}

export function validateFrameContractForSpace(contract: FrameContract, expectedSpace: CoordinateSpaceKind): FrameContract {
  const normalized = normalizeFrameContract(contract);
  if (expectedSpace === 'Image') {
    if (!isPixelUnit(normalized.unit)) {
      throw new Error(`image frame contract must use unit 'px', got '${normalized.unit}'`);
    }
    if (normalized.handedness !== 'LeftHanded') {
      throw new Error(`image frame contract (+X right, +Y down) must declare LeftHanded handedness, got '${normalized.handedness ?? 'Unspecified'}'`);
    }
  } else if (expectedSpace === 'Robot') {
    if (!isMechanicalUnit(normalized.unit)) {
      throw new Error(`robot frame contract must use a mechanical unit (mm/cm/m/um/in), got '${normalized.unit}'`);
    }
    if (normalized.handedness !== 'RightHanded') {
      throw new Error(`robot frame contract must declare RightHanded handedness, got '${normalized.handedness ?? 'Unspecified'}'`);
    }
  } else if (expectedSpace === 'World') {
    if (!isMechanicalUnit(normalized.unit)) {
      throw new Error(`calibrated world frame contract must use a mechanical unit (mm/cm/m/um/in), got '${normalized.unit}'`);
    }
  }
  return normalized;
}

export const UNIFIED_COORDINATE_EXAMPLE: UnifiedCoordinate = {
  x: 120.5,
  y: 80.2,
  z: 0,
  frame: 'camera_1',
  unit: 'px',
  timestamp: '2026-12-18T10:00:00Z',
  valid: true,
  uncertainty: { sigmaX: 0.02, sigmaY: 0.02, sigmaZ: 0.05 }
};

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

const finite = (value: unknown): value is number => typeof value === 'number' && Number.isFinite(value);
const nonNegative = (value: unknown): value is number => finite(value) && value >= 0;

function normalizedTimestamp(value: unknown): string | null {
  if (value === null || value === undefined || value === '') return null;
  if (typeof value !== 'string' || Number.isNaN(Date.parse(value))) {
    throw new Error(`unified coordinate timestamp must be an ISO-8601 string, got ${JSON.stringify(value)}`);
  }
  const date = new Date(value);
  // Backend requires UTC; accept only Z / +00:00 spellings so round-trips stay lossless.
  if (!/[zZ]|[+-]00:00$/.test(value)) {
    throw new Error(`unified coordinate timestamp must be UTC (Z or +00:00), got '${value}'`);
  }
  return date.toISOString();
}

function normalizedUncertainty(value: unknown): CoordinateUncertainty {
  if (value === null || value === undefined) return { sigmaX: 0, sigmaY: 0, sigmaZ: 0 };
  if (!isRecord(value)) throw new Error('unified coordinate uncertainty must be an object');
  if (!nonNegative(value.sigmaX) || !nonNegative(value.sigmaY) || !nonNegative(value.sigmaZ)) {
    throw new Error('unified coordinate uncertainty sigmaX/sigmaY/sigmaZ must be finite and >= 0');
  }
  const confidence = value.confidence;
  if (confidence !== null && confidence !== undefined && (!finite(confidence) || confidence <= 0 || confidence > 1)) {
    throw new Error('unified coordinate uncertainty confidence must be in (0, 1]');
  }
  return {
    sigmaX: value.sigmaX,
    sigmaY: value.sigmaY,
    sigmaZ: value.sigmaZ,
    ...(confidence === null || confidence === undefined ? {} : { confidence })
  };
}

/** Validate and fill defaults; throws with a field name on malformed input. */
export function normalizeUnifiedCoordinate(value: unknown): UnifiedCoordinate {
  if (!isRecord(value)) throw new Error('unified coordinate must be an object');
  // Legacy coordinate payloads had no z; planar points default to z=0.
  const z = value.z === undefined ? 0 : value.z;
  if (!finite(value.x) || !finite(value.y) || !finite(z)) {
    throw new Error('unified coordinate x/y/z must be finite numbers');
  }
  if (typeof value.frame !== 'string' || value.frame.trim() === '') {
    throw new Error('unified coordinate frame must be a non-empty string');
  }
  if (typeof value.unit !== 'string' || value.unit.trim() === '') {
    throw new Error('unified coordinate unit must be a non-empty string');
  }
  if (value.valid !== undefined && typeof value.valid !== 'boolean') {
    throw new Error('unified coordinate valid must be a boolean');
  }
  return {
    x: value.x,
    y: value.y,
    z,
    frame: value.frame.trim(),
    unit: value.unit.trim(),
    timestamp: normalizedTimestamp(value.timestamp),
    valid: value.valid === undefined ? true : value.valid,
    uncertainty: normalizedUncertainty(value.uncertainty)
  };
}

export function parseUnifiedCoordinate(json: string): UnifiedCoordinate {
  let parsed: unknown;
  try {
    parsed = JSON.parse(json);
  } catch (error) {
    throw new Error(`unified coordinate JSON is invalid: ${(error as Error).message}`);
  }
  return normalizeUnifiedCoordinate(parsed);
}

const HANDEDNESS_VALUES: CoordinateHandedness[] = ['Unspecified', 'RightHanded', 'LeftHanded'];

/** Validate a frame definition; axis labels are descriptive strings, handedness is an explicit enum. */
export function normalizeFrameContract(value: unknown): FrameContract {
  if (!isRecord(value)) throw new Error('frame contract must be an object');
  for (const key of ['name', 'unit', 'origin', 'xAxis', 'yAxis', 'zAxis'] as const) {
    const text = value[key];
    if (typeof text !== 'string' || text.trim() === '') {
      throw new Error(`frame contract ${key} must be a non-empty string`);
    }
  }
  const text = (key: 'name' | 'unit' | 'origin' | 'xAxis' | 'yAxis' | 'zAxis') => value[key] as string;
  const handedness = value.handedness;
  if (handedness !== undefined && handedness !== null && !HANDEDNESS_VALUES.includes(handedness as CoordinateHandedness)) {
    throw new Error(`frame contract handedness must be one of ${HANDEDNESS_VALUES.join(', ')}`);
  }
  const unitPerPixel = value.unitPerPixel;
  if (unitPerPixel !== undefined && unitPerPixel !== null && (!finite(unitPerPixel) || unitPerPixel <= 0)) {
    throw new Error('frame contract unitPerPixel must be > 0 when present');
  }
  return {
    name: text('name').trim(),
    unit: text('unit').trim(),
    origin: text('origin').trim(),
    xAxis: text('xAxis').trim(),
    yAxis: text('yAxis').trim(),
    zAxis: text('zAxis').trim(),
    ...(handedness === undefined || handedness === null ? {} : { handedness: handedness as CoordinateHandedness }),
    ...(unitPerPixel === undefined || unitPerPixel === null ? {} : { unitPerPixel })
  };
}

export function parseFrameContract(json: string): FrameContract {
  let parsed: unknown;
  try {
    parsed = JSON.parse(json);
  } catch (error) {
    throw new Error(`frame contract JSON is invalid: ${(error as Error).message}`);
  }
  return normalizeFrameContract(parsed);
}
