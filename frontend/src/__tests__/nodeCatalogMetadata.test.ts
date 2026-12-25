import { describe, expect, it } from 'vitest';
import catalog from '../generated/catalog.generated.json';
import { NODE_IDS, NODE_METADATA_BY_ID, NODE_METADATA_LIST } from '../generated/nodeCatalogMetadata';
import { NODE_LOCALIZATION_KEYS } from '../generated/nodeI18nKeys';

describe('节点目录单一元数据来源', () => {
  it('前后端节点数量和 ID 完全一致', () => {
    const catalogIds = (catalog as { items: Array<{ type: string }> }).items
      .map((item) => item.type)
      .sort();
    const metaIds = [...NODE_IDS].sort();
    expect(metaIds).toEqual(catalogIds);
    expect(NODE_METADATA_LIST.length).toBe(catalogIds.length);
  });

  it('每个节点都有成熟度、本地化键与预算信息，生产推荐节点具备测试数据集', () => {
    for (const id of NODE_IDS) {
      const meta = NODE_METADATA_BY_ID[id];
      expect(meta).toBeDefined();
      expect(meta.maturity).toBeTruthy();
      expect(meta.localizationKey).toBe(`nodes.${id}`);
      expect(NODE_LOCALIZATION_KEYS[id]?.key).toBe(`nodes.${id}`);
      expect(meta.supportedBackends.length).toBeGreaterThan(0);

      if (meta.maturity === 'ProductionRecommended') {
        expect(meta.testDataset, `${id} 缺少测试数据集`).toBeTruthy();
        expect(meta.runtimeBudgetMs ?? 0, `${id} 缺少正数 runtimeBudgetMs`).toBeGreaterThan(0);
        expect(meta.memoryBudgetMb ?? 0, `${id} 缺少正数 memoryBudgetMb`).toBeGreaterThan(0);
      }
    }
  });
});
