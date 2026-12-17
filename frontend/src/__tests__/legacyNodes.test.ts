import { describe, expect, it } from 'vitest';
import { isEdgeRemovedByMigration, isMigratedNodeType, migrateNodeType, migrateWorkflowEdges } from '../domain/legacyNodes';
import { fallbackCatalog } from '../domain/catalog';

/** 已物理合并的旧节点：前端加载期必须把它们改写成规范类型 + 参数。 */
const mergedTypes = [
  'image.blur.gaussian',
  'image.blur.median',
  'image.bilateral',
  'image.topHat',
  'image.bottomHat',
  'image.morphGradient',
  'region.fromThreshold',
  'region.fromColorRange',
  'measure.perpendicularity',
  'image.threshold.adaptive',
  'image.threshold.otsu',
  'text.match',
  'text.regex',
  'measure.blob',
  'image.grayscale',
  'contour.repair',
  'contour.mergeLinear',
  'contour.mergeCircular',
  'jlvision.dxf',
  'jlvision.worldPlane'
];

describe('legacy node migration', () => {
  it('maps every merged legacy type to a node that exists in the catalog', () => {
    for (const type of mergedTypes) {
      const migrated = migrateNodeType(type, {});
      expect(migrated.type, type).not.toBe(type);
      expect(fallbackCatalog.some((item) => item.type === migrated.type), `${type} → ${migrated.type}`).toBe(true);
      expect(isMigratedNodeType(type.toUpperCase())).toBe(true);
    }
  });

  it('fills the merged parameter without overwriting explicit values', () => {
    expect(migrateNodeType('image.blur.median', { kernelSize: 5 }).parameters).toMatchObject({ method: 'median', kernelSize: 5 });
    expect(migrateNodeType('image.blur.median', { method: 'gaussian' }).parameters.method).toBe('gaussian');
    expect(migrateNodeType('measure.blob', {}).parameters.mode).toBe('largest');
    expect(migrateNodeType('text.regex', {}).parameters).toMatchObject({ mode: 'regex', emptyInputPolicy: 'fail' });
    expect(migrateNodeType('contour.repair', {}).parameters.mode).toBe('repair');
    expect(migrateNodeType('contour.mergeLinear', {}).parameters.mode).toBe('linear');
    expect(migrateNodeType('contour.mergeCircular', {}).parameters.mode).toBe('circular');
    expect(migrateNodeType('image.bilateral', {}).parameters.method).toBe('bilateral');
  });

  it('remaps the old grayscale mode onto the channel parameter', () => {
    expect(migrateNodeType('image.grayscale', { mode: 'luminance' }).parameters).toMatchObject({ channel: 'gray' });
    expect(migrateNodeType('image.grayscale', { mode: 'average' }).parameters).toMatchObject({ channel: 'average' });
    expect(migrateNodeType('image.grayscale', { mode: 'max' }).parameters).toMatchObject({ channel: 'max' });
    // 取值映射成功时旧键不再保留，避免残留未知参数。
    expect(migrateNodeType('image.grayscale', { mode: 'max' }).parameters.mode).toBeUndefined();
  });

  it('splits legacy dxf nodes by operator and drops the operator parameter', () => {
    const exportNode = migrateNodeType('jlvision.dxf', { operator: 'write', path: 'out.dxf', overwrite: true });
    expect(exportNode.type).toBe('jlvision.dxfExport');
    expect(exportNode.parameters).toMatchObject({ path: 'out.dxf', overwrite: true });
    expect(exportNode.parameters.operator).toBeUndefined();
    const importNode = migrateNodeType('jlvision.dxf', { path: 'in.dxf', scale: 2 });
    expect(importNode.type).toBe('jlvision.dxfImport');
    expect(importNode.parameters).toMatchObject({ path: 'in.dxf', scale: 2 });
    const readNode = migrateNodeType('jlvision.dxf', { operator: 'read', path: 'in.dxf' });
    expect(readNode.type).toBe('jlvision.dxfImport');
    expect(readNode.parameters.operator).toBeUndefined();
  });

  it('drops edges attached to ports removed by the dxf split', () => {
    const types = new Map([['read', 'jlvision.dxfImport'], ['write', 'jlvision.dxfExport']]);
    expect(isEdgeRemovedByMigration({ sourceNodeId: 'read', sourcePort: 'contours', targetNodeId: 'write', targetPort: 'contours' }, types)).toBe(false);
    expect(isEdgeRemovedByMigration({ sourceNodeId: 'write', sourcePort: 'contours', targetNodeId: 'read', targetPort: 'contours' }, types)).toBe(true);
    expect(isEdgeRemovedByMigration({ sourceNodeId: 'write', sourcePort: 'importSummary', targetNodeId: 'write', targetPort: 'contours' }, types)).toBe(true);
  });

  it('splits legacy worldPlane nodes by operator and drops the operator parameter', () => {
    expect(migrateNodeType('jlvision.worldPlane', { operator: 'image', pixelSize: 0.2 })).toMatchObject({
      type: 'jlvision.worldPlaneDirect', parameters: { pixelSize: 0.2 }
    });
    expect(migrateNodeType('jlvision.worldPlane', {}).type).toBe('jlvision.worldPlaneDirect');
    expect(migrateNodeType('jlvision.worldPlane', { operator: 'map' }).type).toBe('jlvision.worldPlaneMap');
    expect(migrateNodeType('jlvision.worldPlane', { operator: 'applyMap' }).type).toBe('jlvision.worldPlaneApply');
    expect(migrateNodeType('jlvision.worldPlane', { operator: 'contour' }).type).toBe('jlvision.worldPlaneContour');
    expect(migrateNodeType('jlvision.worldPlane', { operator: 'map' }).parameters.operator).toBeUndefined();
  });

  it('collapses the three legacy map edges into one mapRef reference', () => {
    const types = new Map([
      ['map', 'jlvision.worldPlaneMap'], ['apply', 'jlvision.worldPlaneApply'], ['direct', 'jlvision.worldPlaneDirect']
    ]);
    const edges = [
      { id: 'src-map', sourceNodeId: 'src', sourcePort: 'image', targetNodeId: 'map', targetPort: 'image' },
      { id: 'src-apply', sourceNodeId: 'src', sourcePort: 'image', targetNodeId: 'apply', targetPort: 'image' },
      { id: 'rows', sourceNodeId: 'map', sourcePort: 'mapRows', targetNodeId: 'apply', targetPort: 'mapRows' },
      { id: 'cols', sourceNodeId: 'map', sourcePort: 'mapColumns', targetNodeId: 'apply', targetPort: 'mapColumns' },
      { id: 'info', sourceNodeId: 'map', sourcePort: 'mapInfo', targetNodeId: 'apply', targetPort: 'mapInfo' },
      { id: 'removed', sourceNodeId: 'map', sourcePort: 'validMask', targetNodeId: 'apply', targetPort: 'image2' }
    ];
    const migrated = migrateWorkflowEdges(edges, types);
    expect(migrated.map((edge) => edge.id)).toEqual(['src-map', 'src-apply', 'rows']);
    expect(migrated[2]).toMatchObject({ sourceNodeId: 'map', sourcePort: 'mapRef', targetNodeId: 'apply', targetPort: 'mapRef' });
  });

  it('leaves current nodes untouched', () => {
    const migrated = migrateNodeType('image.threshold', { mode: 'otsu' });
    expect(migrated.type).toBe('image.threshold');
    expect(migrated.parameters).toMatchObject({ mode: 'otsu' });
    expect(isMigratedNodeType('image.threshold')).toBe(false);
    expect(isMigratedNodeType(undefined)).toBe(false);
  });
});
