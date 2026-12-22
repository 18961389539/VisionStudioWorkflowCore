import { describe, expect, it } from 'vitest';
import type { Edge, Node } from '@xyflow/react';
import type { NodeCatalogItem } from '../domain/types';
import { validateWorkflow } from '../domain/validation';
import { rememberSourceDisplayName } from '../i18n/catalog';
import { searchTools } from '../editor/toolboxModel';
import { GraphHistory } from '../editor/history';
import {
  buildNodeGuide, hardwareNeeds, matchesNodeScaleFilters, nodeRecommendation, planNodeReplacement, emptyNodeScaleFilters
} from '../editor/nodeScale';

function item(partial: Partial<NodeCatalogItem> & Pick<NodeCatalogItem, 'type' | 'displayName'>): NodeCatalogItem {
  return { category: '测试', inputs: [], outputs: [], parameters: [], ...partial };
}

describe('node scale discovery', () => {
  it('marks the main production path and filters by priority, hardware and port type', () => {
    expect(nodeRecommendation('image.threshold')).toBe('P0');
    expect(nodeRecommendation('measure.caliperWidth')).toBe('P1');
    expect(nodeRecommendation('image.clahe')).toBeUndefined();
    const camera = item({
      type: 'image.acquire', displayName: '采集',
      outputs: [{ name: 'image', dataType: 'Image' }]
    });
    const threshold = item({
      type: 'image.threshold', displayName: '阈值',
      inputs: [{ name: 'image', dataType: 'Image', required: true }],
      outputs: [{ name: 'image', dataType: 'Image' }]
    });
    expect(hardwareNeeds(camera)).toContain('camera');
    expect(hardwareNeeds(threshold)).toEqual(['none']);
    expect(matchesNodeScaleFilters(threshold, { ...emptyNodeScaleFilters, inputType: 'Image', priority: 'P0', hardware: 'none' })).toBe(true);
    expect(matchesNodeScaleFilters(camera, { ...emptyNodeScaleFilters, hardware: 'camera' })).toBe(true);
    expect(matchesNodeScaleFilters(threshold, { ...emptyNodeScaleFilters, hardware: 'camera' })).toBe(false);
  });

  it('keeps the eight-section guide and previews contract migration', () => {
    const guide = buildNodeGuide(item({
      type: 'image.threshold',
      displayName: '阈值',
      description: '按灰度分割。',
      inputs: [{ name: 'image', dataType: 'Image', required: true }],
      outputs: [{ name: 'image', dataType: 'Image' }],
      parameters: [{ name: 'threshold', label: '阈值', type: 'number', description: '灰度阈值', min: 0, max: 255 }],
      contract: {
        nodeType: 'image.threshold', schemaVersion: 2, inputPortVersion: 1, outputPortVersion: 1,
        minRuntimeVersion: '0.63.0', algorithmBackend: 'managed',
        parameterDefaultChanges: [{ parameter: 'threshold', fromDefault: '128', toDefault: '100', reason: '更接近现场默认' }]
      }
    }), 1);
    expect(guide.sections.map((section) => section.key)).toEqual([
      'scenario', 'inputs', 'parameters', 'outputs', 'failure', 'performance', 'platform', 'example'
    ]);
    expect(guide.migration?.advisories[0]).toContain('v1');
    expect(guide.migration?.defaults[0]?.to).toBe('100');
  });

  it('searches the English catalog name after the display name is localized', () => {
    rememberSourceDisplayName('image.threshold', 'Threshold');
    const found = searchTools([item({ type: 'image.threshold', displayName: '图像阈值分割' })], 'threshold');
    expect(found[0]?.type).toBe('image.threshold');
  });

  it('keeps compatible parameters and drops an edge whose type cannot be reattached', () => {
    const source = item({
      type: 'image.synthetic', displayName: '测试图',
      outputs: [{ name: 'image', dataType: 'Image' }]
    });
    const from = item({
      type: 'image.threshold', displayName: '阈值',
      inputs: [{ name: 'image', dataType: 'Image', required: true }],
      outputs: [{ name: 'mask', dataType: 'Image' }],
      parameters: [{ name: 'threshold', label: '阈值', type: 'number', min: 0, max: 255, defaultValue: 128 }]
    });
    const target = item({
      type: 'image.filter', displayName: '滤波',
      inputs: [{ name: 'image', dataType: 'Image', required: true }],
      outputs: [{ name: 'image', dataType: 'Image' }],
      parameters: [
        { name: 'threshold', label: '阈值', type: 'number', min: 0, max: 255, defaultValue: 1 },
        { name: 'kernel', label: '核', type: 'number', min: 1, max: 31, defaultValue: 3 }
      ]
    });
    const numberPort = item({
      type: 'value.constant', displayName: '常数',
      inputs: [{ name: 'value', dataType: 'Double' }]
    });
    const nodes: Node[] = [
      { id: 'src', position: { x: 0, y: 0 }, data: { typeKey: source.type, label: source.displayName, outputs: source.outputs, inputs: [] } },
      { id: 'mid', position: { x: 0, y: 0 }, data: { typeKey: from.type, label: '自定义名', catalogDisplayName: from.displayName, parameters: { threshold: 40 }, parameterDescriptors: from.parameters, inputs: from.inputs, outputs: from.outputs } },
      { id: 'num', position: { x: 0, y: 0 }, data: { typeKey: numberPort.type, label: numberPort.displayName, inputs: numberPort.inputs, outputs: [] } }
    ];
    const edges: Edge[] = [
      { id: 'e1', source: 'src', target: 'mid', sourceHandle: 'image', targetHandle: 'image' },
      { id: 'e2', source: 'mid', target: 'num', sourceHandle: 'mask', targetHandle: 'value' }
    ];
    const replaced = planNodeReplacement(nodes, edges, ['mid'], target);
    const mid = replaced.nodes.find((node) => node.id === 'mid');
    expect(mid?.data.typeKey).toBe('image.filter');
    expect(mid?.data.label).toBe('自定义名');
    expect((mid?.data.parameters as { threshold: number } | undefined)?.threshold).toBe(40);
    expect(replaced.edges.map((edge) => edge.id)).toEqual(['e1']);
    expect(replaced.plans[0]?.droppedEdges[0]).toContain('类型不兼容');
  });

  it('warns when a canvas node contract is older than the catalog', () => {
    const catalog = [item({
      type: 'image.threshold', displayName: '阈值',
      contract: { nodeType: 'image.threshold', schemaVersion: 3, inputPortVersion: 1, outputPortVersion: 1, minRuntimeVersion: '0.63.0', algorithmBackend: 'managed' }
    })];
    const nodes = [{
      id: 'n1', position: { x: 0, y: 0 },
      data: { typeKey: 'image.threshold', label: '阈值', parameters: {}, schemaVersion: 1, inputs: [], outputs: [] }
    }] as Node[];
    const issues = validateWorkflow(nodes, catalog, []);
    expect(issues.some((issue) => issue.id === 'contract-n1' && issue.severity === 'warning')).toBe(true);
  });

  it('exposes undo and redo labels without dropping the stacks', () => {
    const history = new GraphHistory();
    const snapshot = { nodes: [], edges: [], selectedId: '' };
    history.push('添加节点', snapshot);
    history.push('连线', snapshot);
    expect(history.undoEntries()).toEqual(['添加节点', '连线']);
    history.undo(snapshot);
    expect(history.redoEntries()).toEqual(['连线']);
  });
});
