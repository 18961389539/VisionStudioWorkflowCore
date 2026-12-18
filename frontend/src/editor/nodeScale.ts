/**
 * Discovery, guides and batch replacement for large workflows.
 * Recommendation tiers cover the main production path only; unmarked nodes stay available.
 * User-facing sentences live in i18n/labels/editorScaleCopy.ts.
 */
import type { Edge, Node } from '@xyflow/react';
import type { NodeCatalogItem, ParameterDescriptor, PortDescriptor } from '../domain/types';
import { catalogNodeData, makeDefaultParameters } from '../domain/catalog';
import { portsCompatible } from '../domain/validation';
import { withSwitchPorts } from '../domain/switchPorts';
import { isMultiOperatorEntry } from './toolboxModel';
import { nodeUsage } from '../i18n/labels/nodeUsage';
import {
  contractDriftAdvisory, emptyPortMark, guideSectionCopy, incompatiblePorts, inputRemapFailure,
  missingOriginalOutput, missingOutputHandle, outputRemapFailure, unknownUpstreamType
} from '../i18n/labels/editorScaleCopy';

export type RecommendationTier = 'P0' | 'P1';
export type HardwareNeed = 'camera' | 'device' | 'robot' | 'calibration' | 'none';

const P0 = new Set([
  'image.acquire', 'image.synthetic', 'image.threshold', 'image.filter', 'image.morphology',
  'feature.edge', 'match.shape', 'measure.blobs', 'measure.caliper',
  'value.range', 'flow.result', 'device.writeTag'
]);
const P1 = new Set([
  'camera.syncCapture', 'frameset.image', 'feature.circle', 'feature.line', 'match.template',
  'measure.caliperWidth', 'geometry.distance', 'measure.contourThickness',
  'flow.if', 'text.validate', 'device.writeVisionResult', 'output.saveImage', 'output.exportResult',
  'region.fillHoles'
]);

export function nodeRecommendation(type: string): RecommendationTier | undefined {
  const key = type.trim();
  if (P0.has(key)) return 'P0';
  if (P1.has(key)) return 'P1';
  return undefined;
}

type ContractView = {
  schemaVersion?: number | string;
  minRuntimeVersion?: string;
  algorithmBackend?: string;
  parameterMigration?: string | null;
  parameterDefaultChanges?: { parameter: string; fromDefault?: string | null; toDefault?: string | null; reason?: string | null }[] | null;
  unitChanges?: { target: string; fromUnit: string; toUnit: string; conversionNote?: string | null }[] | null;
  coordinateSystemChanges?: { scope: string; fromFrame: string; toFrame: string; note?: string | null }[] | null;
  platformVariance?: { hasVariance?: boolean; summary?: string; windowsBehavior?: string | null; linuxBehavior?: string | null } | null;
};

function contractOf(item: NodeCatalogItem): ContractView | undefined {
  return (item as NodeCatalogItem & { contract?: ContractView | null }).contract ?? undefined;
}

export function hasPlatformVariance(item: NodeCatalogItem): boolean {
  return Boolean(contractOf(item)?.platformVariance?.hasVariance);
}

export function hardwareNeeds(item: NodeCatalogItem): HardwareNeed[] {
  const needs = new Set<HardwareNeed>();
  const resources = (item as NodeCatalogItem & { resources?: { kind?: string }[] | null }).resources ?? [];
  for (const resource of resources) {
    const kind = String(resource.kind ?? '').toLowerCase();
    if (kind.includes('camera')) needs.add('camera');
    else if (kind.includes('robot')) needs.add('robot');
    else if (kind.includes('device')) needs.add('device');
  }
  const type = item.type.toLowerCase();
  if (type === 'image.acquire' || type === 'camera.synccapture') needs.add('camera');
  if (type.startsWith('device.')) needs.add('device');
  if (type.startsWith('robot.')) needs.add('robot');
  if (type.startsWith('calibration.') || type.includes('worldplane')) needs.add('calibration');
  if (needs.size === 0) needs.add('none');
  return [...needs];
}

export type NodeScaleFilters = {
  inputType: string;
  outputType: string;
  platform: '' | 'cross' | 'variance';
  hardware: '' | HardwareNeed;
  priority: '' | RecommendationTier;
};

export const emptyNodeScaleFilters: NodeScaleFilters = {
  inputType: '', outputType: '', platform: '', hardware: '', priority: ''
};

export function nodeScaleFiltersActive(filters: NodeScaleFilters): boolean {
  return Boolean(filters.inputType || filters.outputType || filters.platform || filters.hardware || filters.priority);
}

export function matchesNodeScaleFilters(item: NodeCatalogItem, filters: NodeScaleFilters): boolean {
  if (filters.inputType && !item.inputs.some((port) => port.dataType === filters.inputType)) return false;
  if (filters.outputType && !item.outputs.some((port) => port.dataType === filters.outputType)) return false;
  if (filters.platform === 'variance' && !hasPlatformVariance(item)) return false;
  if (filters.platform === 'cross' && hasPlatformVariance(item)) return false;
  if (filters.hardware && !hardwareNeeds(item).includes(filters.hardware)) return false;
  if (filters.priority && nodeRecommendation(item.type) !== filters.priority) return false;
  return true;
}

export function catalogDataTypes(catalog: NodeCatalogItem[], side: 'inputs' | 'outputs'): string[] {
  const types = new Set<string>();
  for (const item of catalog) {
    for (const port of item[side]) {
      if (port.dataType !== 'Control') types.add(port.dataType);
    }
  }
  return [...types].sort((a, b) => a.localeCompare(b));
}

export type ContractMigrationPreview = {
  schemaVersion: number;
  minRuntimeVersion: string;
  algorithmBackend: string;
  parameterMigration?: string;
  defaults: { parameter: string; from?: string; to?: string; reason?: string }[];
  units: { target: string; fromUnit: string; toUnit: string; note?: string }[];
  coordinates: { scope: string; fromFrame: string; toFrame: string; note?: string }[];
  platform?: { summary: string; windows?: string; linux?: string };
  advisories: string[];
};

export function contractMigrationPreview(item: NodeCatalogItem, nodeSchemaVersion?: number | null): ContractMigrationPreview | undefined {
  const contract = contractOf(item);
  if (!contract) return undefined;
  const schemaVersion = Number(contract.schemaVersion ?? 1);
  const advisories: string[] = [];
  if (typeof nodeSchemaVersion === 'number' && Number.isFinite(nodeSchemaVersion) && nodeSchemaVersion < schemaVersion) {
    advisories.push(contractDriftAdvisory(nodeSchemaVersion, schemaVersion));
  }
  if (contract.parameterMigration) advisories.push(contract.parameterMigration);
  const platform = contract.platformVariance?.hasVariance && contract.platformVariance.summary
    ? {
      summary: contract.platformVariance.summary,
      windows: contract.platformVariance.windowsBehavior ?? undefined,
      linux: contract.platformVariance.linuxBehavior ?? undefined
    }
    : undefined;
  return {
    schemaVersion: Number.isFinite(schemaVersion) ? schemaVersion : 1,
    minRuntimeVersion: contract.minRuntimeVersion ?? '0.63.0',
    algorithmBackend: contract.algorithmBackend ?? 'managed',
    parameterMigration: contract.parameterMigration ?? undefined,
    defaults: (contract.parameterDefaultChanges ?? []).map((change) => ({
      parameter: change.parameter,
      from: change.fromDefault ?? undefined,
      to: change.toDefault ?? undefined,
      reason: change.reason ?? undefined
    })),
    units: (contract.unitChanges ?? []).map((change) => ({
      target: change.target,
      fromUnit: change.fromUnit,
      toUnit: change.toUnit,
      note: change.conversionNote ?? undefined
    })),
    coordinates: (contract.coordinateSystemChanges ?? []).map((change) => ({
      scope: change.scope,
      fromFrame: change.fromFrame,
      toFrame: change.toFrame,
      note: change.note ?? undefined
    })),
    platform,
    advisories
  };
}

function presetsOf(item: NodeCatalogItem): { label: string; description: string }[] {
  return (item as NodeCatalogItem & { parameterPresets?: { label: string; description: string }[] | null }).parameterPresets ?? [];
}

function portList(ports: PortDescriptor[], requiredOnly: boolean): string {
  const picked = ports.filter((port) => port.dataType !== 'Control' && (requiredOnly ? Boolean(port.required) : !port.required));
  if (picked.length === 0) return emptyPortMark();
  return picked.map((port) => `${port.label || port.name}（${port.dataType}）`).join('、');
}

export type NodeGuideSection = { key: string; titleZh: string; titleEn: string; bodyZh: string; bodyEn: string };

export type NodeGuide = {
  priority?: RecommendationTier;
  hardware: HardwareNeed[];
  sections: NodeGuideSection[];
  migration?: ContractMigrationPreview;
};

export function buildNodeGuide(item: NodeCatalogItem, nodeSchemaVersion?: number | null): NodeGuide {
  const editable = item.parameters.filter((parameter) => !parameter.internal);
  const shown = editable.slice(0, 6);
  const dataOutputs = item.outputs.filter((port) => port.dataType !== 'Control');
  const migration = contractMigrationPreview(item, nodeSchemaVersion);
  return {
    priority: nodeRecommendation(item.type),
    hardware: hardwareNeeds(item),
    migration,
    sections: guideSectionCopy({
      category: item.category,
      displayName: item.displayName,
      description: (item.description ?? '').trim(),
      requiredPorts: portList(item.inputs, true),
      optionalPorts: portList(item.inputs, false),
      parameters: shown.map((parameter) => ({
        label: parameter.label,
        detail: parameter.description || parameter.name,
        unit: parameter.unit
      })),
      hiddenParameterCount: Math.max(0, editable.length - shown.length),
      outputs: dataOutputs.map((port) => `${port.label || port.name}: ${port.dataType}`),
      usage: nodeUsage(item.type),
      multiOperator: isMultiOperatorEntry(item.type),
      parallel: Boolean(item.capabilities?.supportsParallel),
      deterministic: item.capabilities?.deterministic,
      executionMode: item.capabilities?.executionMode,
      platform: migration?.platform,
      presets: presetsOf(item)
    })
  };
}

function parameterCarry(from: ParameterDescriptor | undefined, to: ParameterDescriptor, value: unknown): boolean {
  if (from && from.type !== to.type) return false;
  if (to.type === 'number') {
    if (typeof value !== 'number' || Number.isNaN(value)) return false;
    if (to.min != null && value < to.min) return false;
    if (to.max != null && value > to.max) return false;
    return true;
  }
  if (to.type === 'boolean') return typeof value === 'boolean';
  if (to.type === 'select') return typeof value === 'string' && (!to.options?.length || to.options.some((option) => option.value === value));
  return typeof value === 'string';
}

export type NodeReplacePlan = {
  nodeId: string;
  label: string;
  fromType: string;
  toType: string;
  keptParameters: string[];
  droppedParameters: string[];
  droppedEdges: string[];
};

function portsOf(node: Node | undefined, side: 'inputs' | 'outputs'): PortDescriptor[] {
  return ((node?.data?.[side] ?? []) as PortDescriptor[]);
}

function remapOutput(handle: string | null | undefined, fromPorts: PortDescriptor[], toPorts: PortDescriptor[]): { handle?: string; reason?: string } {
  if (!handle) return { reason: missingOutputHandle() };
  const from = fromPorts.find((port) => port.name === handle);
  if (!from) return { reason: missingOriginalOutput(handle) };
  const same = toPorts.find((port) => port.name === handle && port.dataType === from.dataType);
  if (same) return { handle: same.name };
  const candidates = toPorts.filter((port) => port.dataType === from.dataType);
  if (candidates.length === 1) return { handle: candidates[0].name };
  return { reason: outputRemapFailure(from.dataType, handle, candidates.length === 0) };
}

function remapInput(sourceType: string | undefined, preferred: string | null | undefined, toPorts: PortDescriptor[], used?: Set<string>): { handle?: string; reason?: string } {
  if (!sourceType) return { reason: unknownUpstreamType() };
  const free = toPorts.filter((port) => !used || port.dataType === 'Control' || !used.has(port.name));
  const same = preferred ? free.find((port) => port.name === preferred && portsCompatible(sourceType, port.dataType)) : undefined;
  if (same) return { handle: same.name };
  const candidates = free.filter((port) => portsCompatible(sourceType, port.dataType) && (port.dataType === 'Control') === (sourceType === 'Control'));
  if (candidates.length === 1) return { handle: candidates[0].name };
  return { reason: inputRemapFailure(sourceType, candidates.length === 0) };
}

export function planNodeReplacement(nodes: Node[], edges: Edge[], nodeIds: string[], target: NodeCatalogItem): { nodes: Node[]; edges: Edge[]; plans: NodeReplacePlan[] } {
  const selected = new Set(nodeIds);
  const defaults = makeDefaultParameters(target);
  const before = new Map(nodes.map((node) => [node.id, { inputs: portsOf(node, 'inputs'), outputs: portsOf(node, 'outputs') }]));
  const plans: NodeReplacePlan[] = [];
  const nextNodes = nodes.map((node) => {
    if (!selected.has(node.id)) return node;
    const fromType = String(node.data.typeKey ?? '');
    const parameters = { ...((node.data.parameters ?? {}) as Record<string, unknown>) };
    const fromParameters = ((node.data.parameterDescriptors ?? []) as ParameterDescriptor[]);
    const kept: string[] = [];
    const dropped: string[] = [];
    const nextParameters: Record<string, unknown> = { ...defaults };
    for (const [key, value] of Object.entries(parameters)) {
      const from = fromParameters.find((parameter) => parameter.name === key);
      const to = target.parameters.find((parameter) => parameter.name === key);
      if (to && parameterCarry(from, to, value)) {
        nextParameters[key] = value;
        kept.push(key);
      } else dropped.push(key);
    }
    const catalogItem = withSwitchPorts(target, nextParameters);
    const previousLabel = String(node.data.label ?? node.id);
    const previousCatalogName = String(node.data.catalogDisplayName ?? '');
    const label = previousCatalogName && previousLabel === previousCatalogName ? target.displayName : previousLabel;
    plans.push({ nodeId: node.id, label, fromType, toType: target.type, keptParameters: kept, droppedParameters: dropped, droppedEdges: [] });
    return {
      ...node,
      data: {
        ...node.data,
        typeKey: target.type,
        label,
        catalogDisplayName: target.displayName,
        parameters: nextParameters,
        ...catalogNodeData(catalogItem)
      }
    };
  });
  const byId = new Map(nextNodes.map((node) => [node.id, node]));
  const usedInputs = new Map<string, Set<string>>();
  const nextEdges: Edge[] = [];
  for (const edge of edges) {
    const sourceReplaced = selected.has(edge.source);
    const targetReplaced = selected.has(edge.target);
    if (!sourceReplaced && !targetReplaced) {
      nextEdges.push(edge);
      continue;
    }
    const sourceBefore = before.get(edge.source);
    const targetInputs = before.get(edge.target)?.inputs ?? [];
    let sourceHandle = edge.sourceHandle ?? undefined;
    let targetHandle = edge.targetHandle ?? undefined;
    let reason: string | undefined;
    if (sourceReplaced) {
      const mapped = remapOutput(sourceHandle, sourceBefore?.outputs ?? [], portsOf(byId.get(edge.source), 'outputs'));
      if (mapped.reason) reason = mapped.reason;
      else sourceHandle = mapped.handle;
    }
    const sourcePorts = sourceReplaced ? portsOf(byId.get(edge.source), 'outputs') : (sourceBefore?.outputs ?? []);
    const sourceType = sourcePorts.find((port) => port.name === sourceHandle)?.dataType;
    if (!reason && targetReplaced) {
      const used = usedInputs.get(edge.target) ?? new Set<string>();
      const mapped = remapInput(sourceType, edge.targetHandle, portsOf(byId.get(edge.target), 'inputs'), sourceType === 'Control' ? undefined : used);
      if (mapped.reason) reason = mapped.reason;
      else {
        targetHandle = mapped.handle;
        if (sourceType !== 'Control' && targetHandle) {
          used.add(targetHandle);
          usedInputs.set(edge.target, used);
        }
      }
    } else if (!reason && sourceReplaced && sourceType) {
      const landed = targetInputs.find((port) => port.name === targetHandle);
      if (landed && !portsCompatible(sourceType, landed.dataType)) reason = incompatiblePorts(sourceType, landed.dataType);
    }
    if (reason) {
      const owner = plans.find((plan) => plan.nodeId === (targetReplaced ? edge.target : edge.source));
      owner?.droppedEdges.push(`${edge.sourceHandle ?? '?'} → ${edge.targetHandle ?? '?'}（${reason}）`);
      continue;
    }
    nextEdges.push({ ...edge, sourceHandle, targetHandle });
  }
  return { nodes: nextNodes, edges: nextEdges, plans };
}
