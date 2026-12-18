import { describe, expect, it } from 'vitest';
import catalog from '../generated/catalog.generated.json';
import openapiRaw from '../generated/openapi.json?raw';
import type { NodeCatalogItem } from '../domain/types';
import { upgrade } from '../services/endpoints';

const items = catalog.items as unknown as NodeCatalogItem[];

describe('node contract versioning & upgrade compatibility', () => {
  it('populates contract version metadata for every built-in node in catalog snapshot', () => {
    expect(items.length).toBeGreaterThanOrEqual(250);
    for (const item of items) {
      expect(item.contract, item.type).toBeTruthy();
      expect(item.contract!.nodeType).toBe(item.type);
      expect(item.contract!.schemaVersion).toBeGreaterThanOrEqual(1);
      expect(item.contract!.inputPortVersion).toBeGreaterThanOrEqual(1);
      expect(item.contract!.outputPortVersion).toBeGreaterThanOrEqual(1);
      expect(item.contract!.minRuntimeVersion).toMatch(/^\d+\.\d+\.\d+/);
      expect(item.contract!.algorithmBackend.length).toBeGreaterThan(0);
    }
  });

  it('matches the expected contract specification for measure.caliper', () => {
    const caliper = items.find((x) => x.type === 'measure.caliper');
    expect(caliper?.contract).toMatchObject({
      nodeType: 'measure.caliper',
      schemaVersion: 3,
      inputPortVersion: 1,
      outputPortVersion: 2,
      minRuntimeVersion: '0.63.0',
      algorithmBackend: 'opencv',
      parameterMigration: 'measure.caliper.v2-to-v3'
    });
    expect(caliper?.contract?.platformVariance?.hasVariance).toBe(true);
  });

  it('exposes upgrade compatibility DTOs and routes in OpenAPI spec', () => {
    const spec = JSON.parse(openapiRaw) as {
      paths: Record<string, unknown>;
      components: { schemas: Record<string, unknown> };
    };
    expect(spec.paths['/api/catalog/contracts']).toBeDefined();
    expect(spec.paths['/api/upgrade/preflight']).toBeDefined();
    expect(spec.paths['/api/upgrade/reports']).toBeDefined();
    expect(spec.paths['/api/workflows/migrate-contracts']).toBeDefined();
    expect(spec.components.schemas.NodeContractMetadata).toBeDefined();
    expect(spec.components.schemas.UpgradePreflightBundle).toBeDefined();
    expect(spec.components.schemas.ContractMigrationExecutionResult).toBeDefined();
    expect(upgrade.preflight).toBe('/api/upgrade/preflight');
  });
});
