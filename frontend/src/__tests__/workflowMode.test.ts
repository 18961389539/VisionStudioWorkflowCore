import { describe, expect, it } from 'vitest';
import {
  ALL_MODES,
  MODE_PROFILES,
  OPERATIONS,
  isDeviceSafeMode,
  isOperationAllowed,
  operationDecision,
  requiresAuthorization,
} from '../domain/workflowMode';

describe('workflowMode matrix', () => {
  it('mirrors the production/debug isolation table', () => {
    expect(operationDecision('Edit', 'PlcWrite')).toBe('Denied');
    expect(operationDecision('Edit', 'RobotAction')).toBe('Denied');
    expect(operationDecision('Edit', 'ExecuteNode')).toBe('Allowed');
    expect(operationDecision('Edit', 'EditConnections')).toBe('Allowed');

    expect(operationDecision('Debug', 'PlcWrite')).toBe('RequiresAuthorization');
    expect(operationDecision('Debug', 'RobotAction')).toBe('RequiresAuthorization');
    expect(operationDecision('Debug', 'EditConnections')).toBe('RequiresAuthorization');

    expect(operationDecision('Production', 'EditConnections')).toBe('Denied');
    expect(operationDecision('Production', 'ExecuteNode')).toBe('Denied');
    expect(operationDecision('Production', 'PlcWrite')).toBe('Allowed');
    expect(operationDecision('Production', 'EditParameters')).toBe('RequiresAuthorization');

    expect(operationDecision('OfflineReplay', 'PlcWrite')).toBe('Denied');
    expect(operationDecision('OfflineReplay', 'RobotAction')).toBe('Denied');
    expect(operationDecision('OfflineReplay', 'ExecuteNode')).toBe('Allowed');
  });

  it('exposes policy fields per mode', () => {
    expect(MODE_PROFILES.Edit.imageCache).toBe('OnDemand');
    expect(MODE_PROFILES.Debug.imageCache).toBe('Full');
    expect(MODE_PROFILES.Production.recipeVersionLock).toBe('Required');
    expect(MODE_PROFILES.Production.imageCache).toBe('ByPolicy');
    expect(MODE_PROFILES.OfflineReplay.recipeVersionLock).toBe('Required');
  });

  it('marks only Edit and OfflineReplay as device-safe', () => {
    expect(isDeviceSafeMode('Edit')).toBe(true);
    expect(isDeviceSafeMode('OfflineReplay')).toBe(true);
    expect(isDeviceSafeMode('Debug')).toBe(false);
    expect(isDeviceSafeMode('Production')).toBe(false);
  });

  it('has a decision for every operation in every mode', () => {
    for (const mode of ALL_MODES) {
      for (const operation of OPERATIONS) {
        expect(['Allowed', 'RequiresAuthorization', 'Denied']).toContain(operationDecision(mode, operation));
      }
    }
    expect(isOperationAllowed('Debug', 'ExecuteNode')).toBe(true);
    expect(requiresAuthorization('Debug', 'PlcWrite')).toBe(true);
  });
});