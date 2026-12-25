import { describe, expect, it } from 'vitest';
import {
  buildSections,
  cameraCapabilitySummary,
  formatCameraRangeValue,
  isRequiredParameter,
  isVisionRoi,
  presetIsActive,
  sameValue
} from '../components/propertyPanelHelpers';
import {
  PREVIEW_OUTPUT_PORTS,
  previewLogs,
  previewNumber,
  previewText,
  previewValueText,
  runtimeErrorLine
} from '../components/scriptPreviewHelpers';
import type { CameraDescriptor, NodeCatalogItem, ParameterDescriptor, ParameterPreset } from '../domain/types';

describe('propertyPanelHelpers', () => {
  it('compares numbers and stringified values accurately', () => {
    expect(sameValue(10, 10)).toBe(true);
    expect(sameValue(10, '10')).toBe(true);
    expect(sameValue(10, 11)).toBe(false);
  });

  it('detects active parameter presets with defaults fallback', () => {
    const descriptors: ParameterDescriptor[] = [
      { name: 'threshold', label: 'Threshold', type: 'number', defaultValue: 128 },
      { name: 'invert', label: 'Invert', type: 'boolean', defaultValue: false }
    ];
    const preset: ParameterPreset = {
      id: 'default',
      label: 'Default',
      description: '',
      values: { threshold: 128, invert: false }
    };
    expect(presetIsActive(preset, {}, descriptors)).toBe(true);
    expect(presetIsActive(preset, { threshold: 200 }, descriptors)).toBe(false);
  });

  it('formats camera range values and capability summaries', () => {
    const text = (zh: string, en: string) => en || zh;
    expect(formatCameraRangeValue(100)).toBe('100');
    expect(formatCameraRangeValue(12.345)).toBe('12.35');
    expect(formatCameraRangeValue(undefined)).toBe('—');
    expect(cameraCapabilitySummary(undefined, text)).toContain('Exposure not adjustable');
    expect(cameraCapabilitySummary({ exposure: true, minExposureUs: 10, maxExposureUs: 1000, gain: true, minGainDb: 0, maxGainDb: 24 } as unknown as CameraDescriptor['capabilities'], text))
      .toBe('Exposure 10–1000 µs · Gain 0–24 dB');
  });

  it('validates VisionRoi shapes and required parameters', () => {
    expect(isVisionRoi({ type: 'Rectangle', x: 0, y: 0, width: 10, height: 10 })).toBe(true);
    expect(isVisionRoi({ type: 'Other' })).toBe(false);
    expect(isVisionRoi(null)).toBe(false);

    expect(isRequiredParameter({ name: 'a', label: 'A', type: 'text' })).toBe(true);
    expect(isRequiredParameter({ name: 'b', label: 'B', type: 'text', optional: true })).toBe(false);
    expect(isRequiredParameter({ name: 'c', label: 'C', type: 'text', defaultValue: 'x' })).toBe(false);
  });

  it('builds sections grouped when >= 2 groups exist', () => {
    const item = {
      type: 'test.node',
      parameters: [
        { name: 'p1', label: 'P1', type: 'number', group: 'G1', defaultValue: 1 },
        { name: 'p2', label: 'P2', type: 'number', group: 'G2' },
        { name: 'p3', label: 'P3', type: 'number', defaultValue: 3 }
      ]
    } as unknown as NodeCatalogItem;
    const sections = buildSections(item, 'en');
    expect(sections.map((s) => s.title)).toEqual(['G1', 'G2', 'General']);
  });
});

describe('scriptPreviewHelpers', () => {
  it('parses preview scalars, logs, and runtime error lines', () => {
    expect(PREVIEW_OUTPUT_PORTS.has('number')).toBe(true);
    expect(PREVIEW_OUTPUT_PORTS.has('diagnostics')).toBe(false);
    expect(previewNumber(42)).toBe(42);
    expect(previewNumber(NaN)).toBeUndefined();
    expect(previewText('ok')).toBe('ok');
    expect(previewText('')).toBeUndefined();
    expect(previewLogs(['a', 1, 'b'])).toEqual(['a', 'b']);
    expect(previewValueText({ type: 'number', display: '', value: { x: 1 } })).toBe('{"x":1}');
    expect(runtimeErrorLine('ScriptUserException (line 14): boom')).toBe(14);
    expect(runtimeErrorLine('NullReferenceException at line 7')).toBe(7);
  });
});
