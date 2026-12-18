import { describe, expect, it } from 'vitest';
import {
  COORDINATE_CONVENTIONS,
  UNIFIED_COORDINATE_EXAMPLE,
  createImageFrameContract,
  createRobotFrameContract,
  normalizeFrameContract,
  normalizeUnifiedCoordinate,
  parseFrameContract,
  parseUnifiedCoordinate,
  validateFrameContractForSpace
} from '../domain/unifiedCoordinate';

describe('unified coordinate contract', () => {
  it('accepts the published example shape and fills defaults', () => {
    const point = parseUnifiedCoordinate(JSON.stringify(UNIFIED_COORDINATE_EXAMPLE));
    expect(point).toEqual({
      x: 120.5, y: 80.2, z: 0, frame: 'camera_1', unit: 'px',
      timestamp: '2026-12-18T10:00:00.000Z', valid: true,
      uncertainty: { sigmaX: 0.02, sigmaY: 0.02, sigmaZ: 0.05 }
    });
  });

  it('fills legacy coordinates with z=0, valid=true and zero uncertainty', () => {
    expect(normalizeUnifiedCoordinate({ x: 1, y: 2, frame: 'Workpiece', unit: 'mm' })).toEqual({
      x: 1, y: 2, z: 0, frame: 'Workpiece', unit: 'mm',
      timestamp: null, valid: true,
      uncertainty: { sigmaX: 0, sigmaY: 0, sigmaZ: 0 }
    });
  });

  it('rejects non-finite coordinates, non-UTC timestamps and negative sigma', () => {
    expect(() => normalizeUnifiedCoordinate({ x: NaN, y: 2, z: 0, frame: 'F', unit: 'mm' })).toThrow(/finite/);
    expect(() => normalizeUnifiedCoordinate({ x: 1, y: 2, z: 0, frame: 'F', unit: 'mm', timestamp: '2026-12-18T10:00:00+08:00' })).toThrow(/UTC/);
    expect(() => normalizeUnifiedCoordinate({ x: 1, y: 2, z: 0, frame: 'F', unit: 'mm', uncertainty: { sigmaX: -1, sigmaY: 0, sigmaZ: 0 } })).toThrow(/>= 0/);
  });

  it('parses a frame contract with origin, axis directions and handedness', () => {
    const contract = parseFrameContract(JSON.stringify({
      name: 'camera_1', unit: 'px',
      origin: 'top-left pixel center',
      xAxis: '+image right', yAxis: '+image down', zAxis: 'n/a',
      handedness: 'LeftHanded'
    }));
    expect(contract).toMatchObject({ name: 'camera_1', origin: 'top-left pixel center', handedness: 'LeftHanded' });
    expect(() => normalizeFrameContract({ name: 'F', unit: 'mm', origin: '', xAxis: '+X', yAxis: '+Y', zAxis: '+Z' })).toThrow(/origin/);
  });

  it('enforces project coordinate conventions for image, robot and world frames', () => {
    expect(COORDINATE_CONVENTIONS.pixelUnit).toBe('px');
    expect(COORDINATE_CONVENTIONS.mechanicalUnit).toBe('mm');
    expect(COORDINATE_CONVENTIONS.canonicalAngleUnit).toBe('deg');

    const img = createImageFrameContract();
    expect(img).toMatchObject({ unit: 'px', xAxis: '+X right', yAxis: '+Y down', handedness: 'LeftHanded' });
    expect(validateFrameContractForSpace(img, 'Image')).toEqual(img);

    const robot = createRobotFrameContract();
    expect(robot).toMatchObject({ unit: 'mm', handedness: 'RightHanded' });
    expect(validateFrameContractForSpace(robot, 'Robot')).toEqual(robot);

    expect(() => validateFrameContractForSpace({ ...img, handedness: 'RightHanded' }, 'Image')).toThrow(/LeftHanded/);
    expect(() => validateFrameContractForSpace({ ...robot, handedness: 'LeftHanded' }, 'Robot')).toThrow(/RightHanded/);
    expect(() => createRobotFrameContract('RobotBase', 'px')).toThrow(/mechanical/);
  });
});
