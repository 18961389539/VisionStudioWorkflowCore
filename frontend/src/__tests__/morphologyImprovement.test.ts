import { describe, expect, it } from 'vitest';
import { fallbackCatalogRaw, makeDefaultParameters } from '../domain/catalog';
import { localizeCatalog } from '../i18n/catalog';
import { isParameterVisible, parameterPresentation, validateParameterValues } from '../domain/validation';
import { morphologyOperationPatch, resolveMorphologyKernel } from '../domain/morphology';
import { buildMorphologyPreview } from '../domain/morphologyPreview';
import { morphologySearchPreset } from '../i18n/labels/morphologyTasks';
import { matchTaskScenes, searchTools } from '../editor/toolboxModel';
import { configurationParameters, hydrateNodeParameters, validateNodeConfiguration } from '../editor/nodeConfigurationState';
import type { NodeCatalogItem } from '../domain/types';

const catalog = localizeCatalog(fallbackCatalogRaw, 'zh');
const morphology = catalog.find((item) => item.type === 'image.morphology') as NodeCatalogItem;

describe('morphology parameter cleanup and mode visibility', () => {
  it('removes unused parameters and exposes clear input-mode options', () => {
    const names = morphology.parameters.map((parameter) => parameter.name);
    for (const removed of ['blockSize', 'c', 'invert', 'maxValue', 'method']) expect(names).not.toContain(removed);
    expect(names).toContain('inputMode');
    expect(names).toContain('maskSemantics');
    const inputMode = morphology.parameters.find((parameter) => parameter.name === 'inputMode')!;
    expect(inputMode.type).toBe('select');
    expect(inputMode.options?.map((option) => [option.value, option.label])).toEqual([
      ['auto', '保留灰度值'],
      ['binary', '严格二值（归一到 0/255）']
    ]);
    expect(inputMode.defaultValue).toBe('auto');
    const maskSemantics = morphology.parameters.find((parameter) => parameter.name === 'maskSemantics')!;
    expect(maskSemantics.type).toBe('select');
  });

  it('shows only parameters used by the selected mode', () => {
    const find = (name: string) => morphology.parameters.find((parameter) => parameter.name === name)!;
    const binary = { operation: 'open' };
    const gray = { operation: 'whiteTopHat' };
    expect(isParameterVisible(find('inputMode'), morphology.parameters, binary)).toBe(true);
    expect(isParameterVisible(find('inputMode'), morphology.parameters, gray)).toBe(false);
    expect(isParameterVisible(find('maskSemantics'), morphology.parameters, binary)).toBe(true);
    expect(isParameterVisible(find('maskSemantics'), morphology.parameters, gray)).toBe(false);
    expect(isParameterVisible(find('iterations'), morphology.parameters, gray)).toBe(false);
    expect(isParameterVisible(find('kernelWidth'), morphology.parameters, binary)).toBe(true);
    expect(isParameterVisible(find('kernelWidth'), morphology.parameters, gray)).toBe(true);
    expect(isParameterVisible(find('kernelSize'), morphology.parameters, binary)).toBe(false);
  });

  it('uses mode-specific kernel defaults through parameter variants', () => {
    const width = morphology.parameters.find((parameter) => parameter.name === 'kernelWidth')!;
    expect(parameterPresentation(width, morphology.parameters, { operation: 'open' }).defaultValue).toBe(3);
    expect(parameterPresentation(width, morphology.parameters, { operation: 'whiteTopHat' }).defaultValue).toBe(15);
  });

  it('flags even gray kernels before running', () => {
    const parameters = { ...makeDefaultParameters(morphology), operation: 'whiteTopHat', kernelWidth: 4, kernelHeight: 5 };
    expect(validateParameterValues(morphology.parameters, parameters)).toEqual([]);
    const issues = validateNodeConfiguration(morphology, parameters);
    expect(issues.some((issue) => issue.message.includes('奇数'))).toBe(true);
  });

  it('migrates legacy square kernels without letting stale 15x15 defaults win', () => {
    const oldBinary = { operation: 'open', kernelSize: 9, kernelWidth: 15, kernelHeight: 15 };
    const configured = configurationParameters(oldBinary, morphology);
    expect(configured.kernelWidth).toBe(9);
    expect(configured.kernelHeight).toBe(9);
    expect(configured.kernelSize).toBeUndefined();
    const hydrated = hydrateNodeParameters(oldBinary, morphology, makeDefaultParameters(morphology));
    expect(hydrated.kernelWidth).toBe(9);
    expect(hydrated.kernelHeight).toBe(9);
    const oldGray = configurationParameters({ operation: 'whiteTopHat' }, morphology);
    expect(oldGray.kernelWidth).toBe(15);
    expect(oldGray.kernelHeight).toBe(15);
    expect(configurationParameters({ operation: 'open', inputMode: 'gray' }, morphology).inputMode).toBe('auto');
  });
});

describe('morphology kernel resolution and presets', () => {
  it('adjusts even binary dimensions and rejects even gray dimensions', () => {
    const binary = resolveMorphologyKernel({ operation: 'open', kernelWidth: 4, kernelHeight: 2, shape: 'rect', iterations: 2 });
    expect(binary).toMatchObject({ mode: 'binary', width: 5, height: 3, adjusted: true, valid: true, iterations: 2 });
    const gray = resolveMorphologyKernel({ operation: 'whiteTopHat', kernelWidth: 14, kernelHeight: 15 });
    expect(gray).toMatchObject({ mode: 'gray', valid: false, error: 'evenGrayKernel' });
    const rectangular = resolveMorphologyKernel({ operation: 'open', kernelWidth: 1, kernelHeight: 7 });
    expect(rectangular).toMatchObject({ width: 1, height: 7, adjusted: false, valid: true });
  });

  it('switches kernel defaults on mode change without overwriting custom values', () => {
    expect(morphologyOperationPatch({ operation: 'open', kernelWidth: 3, kernelHeight: 3 }, 'whiteTopHat'))
      .toEqual({ operation: 'whiteTopHat', kernelWidth: 15, kernelHeight: 15 });
    expect(morphologyOperationPatch({ operation: 'open', kernelWidth: 7, kernelHeight: 7 }, 'whiteTopHat'))
      .toEqual({ operation: 'whiteTopHat' });
    expect(morphologyOperationPatch({ operation: 'whiteTopHat', kernelWidth: 15, kernelHeight: 15 }, 'close'))
      .toEqual({ operation: 'close', kernelWidth: 3, kernelHeight: 3 });
  });
});

describe('morphology task entry and preview', () => {
  it('maps task queries to operations and region.fillHoles', () => {
    expect(searchTools(catalog, '去亮点')[0]?.type).toBe('image.morphology');
    expect(searchTools(catalog, '补窄缝')[0]?.type).toBe('image.morphology');
    expect(searchTools(catalog, '提取细小亮缺陷')[0]?.type).toBe('image.morphology');
    expect(searchTools(catalog, '提取细小暗缺陷')[0]?.type).toBe('image.morphology');
    expect(searchTools(catalog, '只填封闭小孔')[0]?.type).toBe('region.fillHoles');
    expect(morphologySearchPreset('去亮点')).toMatchObject({ operation: 'open', kernelWidth: 3, kernelHeight: 3 });
    expect(morphologySearchPreset('补窄缝')).toMatchObject({ operation: 'close' });
    expect(morphologySearchPreset('提取细小亮缺陷')).toMatchObject({ operation: 'whiteTopHat', kernelWidth: 15, kernelHeight: 15 });
    expect(morphologySearchPreset('提取细小暗缺陷')).toMatchObject({ operation: 'blackBottomHat' });
    expect(matchTaskScenes('补窄缝')[0]?.hintZh ?? '').toContain('region.fillHoles');
  });

  it('shows erased thin lines for open and filled gaps for close', () => {
    const opened = buildMorphologyPreview('open', 3, 3, 'rect');
    expect(opened.removedCount).toBeGreaterThan(0);
    expect(opened.addedCount).toBe(0);
    expect(opened.before[5 * opened.width + 10]).toBe(true);
    expect(opened.after[5 * opened.width + 10]).toBe(false);
    expect(opened.after[5 * opened.width + 5]).toBe(true);

    const closed = buildMorphologyPreview('close', 3, 3, 'rect');
    expect(closed.removedCount).toBe(0);
    expect(closed.addedCount).toBeGreaterThan(0);
    expect(closed.before[5 * closed.width + 19]).toBe(false);
    expect(closed.after[5 * closed.width + 19]).toBe(true);

    const brightDefects = buildMorphologyPreview('whiteTopHat', 3, 3, 'rect');
    expect(brightDefects.after[5 * brightDefects.width + 10]).toBe(true);
    expect(brightDefects.after[5 * brightDefects.width + 5]).toBe(false);
  });
});
