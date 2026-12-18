import { describe, expect, it } from 'vitest';
import '../i18n/catalog.zh';
import catalog from '../generated/catalog.generated.json';
import { localizeCatalog } from '../i18n/catalog';
import { isMultiOperatorEntry, searchTools } from '../editor/toolboxModel';
import type { NodeCatalogItem } from '../domain/types';

const source = catalog.items as unknown as NodeCatalogItem[];

describe('preferred standard entries on multi-operator nodes', () => {
  it('appends the preferred entry to localized option labels', () => {
    const imageOp = localizeCatalog(source, 'zh').find(item => item.type === 'jlvision.imageOp')!;
    const options = imageOp.parameters.find(parameter => parameter.name === 'operator')!.options!;
    expect(options.find(option => option.value === 'gauss')!.label).toContain('（推荐 image.filter）');
    // 没有标准对应的算子不加后缀，避免"处处有推荐"的噪音。
    expect(options.find(option => option.value === 'abs')!.label).not.toContain('推荐');
  });

  it('localizes regionOp duplicate operators the same way', () => {
    const regionOp = localizeCatalog(source, 'zh').find(item => item.type === 'jlvision.regionOp')!;
    const options = regionOp.parameters.find(parameter => parameter.name === 'operator')!.options!;
    expect(options.find(option => option.value === 'complement')!.label).toContain('（推荐 region.boolean）');
  });

  it('keeps the English prefer suffix when no translation exists', () => {
    const imageOp = localizeCatalog(source, 'en').find(item => item.type === 'jlvision.imageOp')!;
    const options = imageOp.parameters.find(parameter => parameter.name === 'operator')!.options!;
    expect(options.find(option => option.value === 'gauss')!.label).toContain('prefer image.filter');
  });

  it('marks multi-operator entries and demotes them in search', () => {
    expect(isMultiOperatorEntry('jlvision.imageOp')).toBe(true);
    expect(isMultiOperatorEntry('jlvision.regionOp')).toBe(true);
    expect(isMultiOperatorEntry('jlvision.worldPlaneDirect')).toBe(false);
    expect(isMultiOperatorEntry('image.filter')).toBe(false);

    // 同等命中（type 含关键词）时，标准节点排在万能节点之前。
    const results = searchTools(localizeCatalog(source, 'zh'), 'image');
    const filterIndex = results.findIndex(item => item.type === 'image.filter');
    const opIndex = results.findIndex(item => item.type === 'jlvision.imageOp');
    expect(filterIndex).toBeGreaterThanOrEqual(0);
    expect(opIndex).toBeGreaterThanOrEqual(0);
    expect(filterIndex).toBeLessThan(opIndex);
  });
});
