/**
 * Catalog and runtime-status localization.
 *
 * The backend catalog is authored in English (node display names, categories, parameter
 * labels, options, descriptions, status words). Chinese labels live in `catalog.zh.ts`,
 * which is loaded on demand — English mode needs no table at all.
 *
 * 词表未加载时（英文模式，或 zh chunk 尚未就绪）所有 localize* 一律回落英文原文。
 */
import type { NodeCatalogItem } from '../domain/types';
import type { Lang } from './lang';

export type CatalogLocaleData = {
  nodeNames: Record<string, string>;
  categories: Record<string, string>;
  parameterGroups: Record<string, string>;
  portNames: Record<string, string>;
  descriptions: Record<string, string>;
  parameterDescriptions: Record<string, string>;
  statusNames: Record<string, string>;
  parameterLabels: Record<string, string>;
  optionLabels: Record<string, Record<string, Record<string, string>>>;
  variantLabels: Record<string, Record<string, Record<string, string>>>;
  /** 按参数名复用的兜底词表（同名参数跨节点复用，未命中精确键时使用）。 */
  sharedParameterLabels?: Record<string, string>;
  sharedParameterDescriptions?: Record<string, string>;
  /** 按 "参数名.选项值" 复用的选项兜底词表。 */
  sharedOptionLabels?: Record<string, string>;
  /** 万能算子下拉里重复项的后缀模板（{0}=标准节点名），如"（推荐 {0}）"。 */
  preferredOptionSuffix: string;
};

let data: CatalogLocaleData | undefined;
const sourceDisplayNames = new Map<string, string>();

/** 记住本地化之前的目录英文名，供中文界面按英文名搜索。已记录的不再覆盖。 */
export function rememberSourceDisplayName(type: string, name: string) {
  if (name && !sourceDisplayNames.has(type)) sourceDisplayNames.set(type, name);
}

export function sourceDisplayName(type: string): string | undefined {
  return sourceDisplayNames.get(type);
}

/** 已安装的中文节点名。英文界面在词表加载后也能按中文名搜索。 */
export function installedNodeName(type: string): string | undefined {
  return data?.nodeNames[type];
}

/** 由 catalog.zh.ts 在模块求值时调用；重复加载（测试 / HMR）以最后一次为准。 */
export function installCatalogData(next: CatalogLocaleData) {
  data = next;
}

export function hasCatalogData(): boolean {
  return data !== undefined;
}

const degreeAngleOutputTypes = new Set([
  'feature.line', 'measure.fitLine', 'measure.fitEllipse', 'measure.rotatedRect',
  'match.shape', 'match.template', 'image.register', 'geometry.angle'
]);
const degreeAngleErrorTypes = new Set(['measure.parallelism', 'measure.perpendicularity']);
const pixelLengthOutputs: Record<string, string[]> = {
  'measure.profileFilter': ['cutoff', 'length', 'usableLength', 'actualSampleStep', 'maxObservedInputGap', 'residualPeak', 'wavinessPeak', 'residualRms'],
  'measure.roughness': ['cutoff', 'evaluationLength', 'actualSampleStep', 'maxObservedInputGap', 'ra', 'rq', 'rz', 'rp', 'rv', 'rmax'],
  'measure.wallThickness': ['centerDistance', 'minThickness', 'maxThickness', 'meanThickness', 'medianThickness', 'p01Thickness', 'p99Thickness', 'stdDev', 'stdThickness', 'thicknessStdDev', 'variation', 'outerRadius', 'innerRadius', 'radialThickness', 'diametralThickness', 'centerOffsetX', 'centerOffsetY', 'rawMinThickness', 'rawMaxThickness', 'rawMeanThickness', 'rawStdThickness', 'innerContourUncertainty', 'outerContourUncertainty', 'samplingUncertainty', 'calibrationUncertainty', 'thicknessUncertainty', 'confidenceInterval95'],
  'measure.lineSpacing': ['distance', 'min', 'max', 'stdDev', 'deviation'],
  'measure.contourThickness': ['minThickness', 'maxThickness', 'meanThickness', 'medianThickness', 'p01Thickness', 'p99Thickness', 'stdDev', 'stdThickness', 'thicknessStdDev', 'variation', 'rawMinThickness', 'rawMaxThickness', 'rawMeanThickness', 'rawStdThickness', 'innerContourUncertainty', 'outerContourUncertainty', 'samplingUncertainty', 'calibrationUncertainty', 'thicknessUncertainty', 'confidenceInterval95'],
  'measure.blobs': ['x', 'y', 'radius'],
  'region.properties': ['perimeter', 'rectWidth', 'rectHeight', 'equivalentDiameter'],
  'contour.properties': ['perimeter', 'equivalentDiameter']
};
const pixelAreaOutputs: Record<string, string[]> = {
  'measure.blobs': ['area'],
  'measure.regionIntensity': ['area'],
  'region.properties': ['area'],
  'contour.properties': ['area']
};
const grayLevelOutputs: Record<string, string[]> = {
  'measure.regionIntensity': ['stdDev', 'min', 'max']
};
const threadOutputLabels: Record<string, Record<Lang, string>> = {
  pitchDiameter: { zh: '估算中径（px）', en: 'Estimated Pitch Diameter (px)' },
  pitchDiameterMethod: { zh: '中径估算方法', en: 'Pitch Diameter Estimation Method' }
};

export function canonicalParameterGroup(group?: string | null): string {
  if (!group) return 'General';
  if (!data) return group;
  for (const [source, translated] of Object.entries(data.parameterGroups)) {
    if (translated === group) return source;
  }
  return group;
}

/** Localize a backend catalog for the active language. English keeps backend labels unless a port has a unit or measurement qualifier.
 *  `lang` defaults to Chinese so pre-existing single-argument call sites keep compiling. */
export function localizeCatalog(items: NodeCatalogItem[], lang: Lang = 'zh'): NodeCatalogItem[] {
  for (const item of items) rememberSourceDisplayName(item.type, item.displayName);
  if (lang === 'en') return items.map((item) => item.type === 'measure.thread'
    ? { ...item, outputs: item.outputs.map((port) => threadOutputLabels[port.name]
      ? { ...port, label: threadOutputLabels[port.name].en }
      : port) }
    : item);
  if (!data) return items;
  const {
    nodeNames, categories, descriptions, parameterDescriptions, parameterGroups, parameterLabels, optionLabels, variantLabels,
    sharedParameterLabels, sharedParameterDescriptions, sharedOptionLabels
  } = data;
  // 同名参数/同一英文选项文案在大量节点中重复出现（如 nonFinitePolicy、"Auto"、"8-bit"）：
  // 精确语义键 → 参数名级兜底（先共享表，再复用任意节点已译同名参数）→ 参数名+选项值 → 英文文案。
  const labelByParamName = new Map<string, string>();
  for (const [key, value] of Object.entries(parameterLabels)) {
    const name = key.slice(key.lastIndexOf('.') + 1);
    if (!labelByParamName.has(name)) labelByParamName.set(name, value);
  }
  const descByParamName = new Map<string, string>();
  for (const [key, value] of Object.entries(parameterDescriptions)) {
    const name = key.slice(key.lastIndexOf('.') + 1);
    if (!descByParamName.has(name)) descByParamName.set(name, value);
  }
  const optionByParamValue = new Map<string, string>();
  for (const [nodeType, byParameter] of Object.entries(optionLabels)) {
    void nodeType;
    for (const [parameterName, byValue] of Object.entries(byParameter)) {
      for (const [value, translated] of Object.entries(byValue)) {
        const key = `${parameterName}.${value}`;
        if (!optionByParamValue.has(key)) optionByParamValue.set(key, translated);
      }
    }
  }
  const resolveOptionLabel = (type: string, parameterName: string, value: string) =>
    optionLabels[type]?.[parameterName]?.[value]
      ?? sharedOptionLabels?.[`${parameterName}.${value}`]
      ?? optionByParamValue.get(`${parameterName}.${value}`);
  const optionByEnglishLabel = new Map<string, string>();
  for (const item of items) {
    for (const parameter of item.parameters) {
      for (const option of parameter.options ?? []) {
        if (optionByEnglishLabel.has(option.label)) continue;
        const translated = resolveOptionLabel(item.type, parameter.name, option.value);
        if (translated) optionByEnglishLabel.set(option.label, translated);
      }
    }
  }
  return items.map((item) => ({
    ...item,
    displayName: nodeNames[item.type] ?? item.displayName,
    category: categories[item.category] ?? item.category,
    description: descriptions[item.type] ?? item.description,
    inputs: item.inputs.map((port) => ({ ...port, label: item.type === 'output.saveImage' && port.name === 'path' ? '基础保存路径'
      : item.type === 'output.saveImage' && port.name === 'pass' ? '检测合格'
      : item.type === 'output.httpRequest' && port.name === 'body' ? '请求正文'
      : item.type === 'output.httpRequest' && port.name === 'value' ? '请求数据（JSON）'
      : port.name === 'results' && item.type.startsWith('measure.metrology') ? '结果列表' : localizePortName(port.name) })),
    outputs: item.outputs.map((port) => ({ ...port, label: item.type === 'output.saveImage' && port.name === 'path' ? '最终目标路径'
      : item.type === 'output.saveImage' && port.name === 'reason' ? '保存状态'
      : item.type === 'measure.pointLineDistance' && port.name === 'signedDistance' ? '到直线的有向垂距'
      : item.type === 'measure.pointLineDistance' && port.name === 'projectionT' ? '实际投影参数 t'
      : item.type === 'measure.circleSpacing' && port.name === 'contained' ? '包含（含内切）'
      : item.type === 'output.httpRequest' && port.name === 'body' ? '响应正文'
      : port.name === 'angle' && degreeAngleOutputTypes.has(item.type) ? '角度 (°)'
      : port.name === 'angleError' && degreeAngleErrorTypes.has(item.type) ? '角度误差 (°)'
      : item.type === 'measure.caliperArray' && ['widthMean', 'widthMin', 'widthMax', 'widthStd'].includes(port.name) ? `${localizePortName(port.name)} (px)`
      : item.type === 'measure.caliperWidth' && port.name === 'width' ? '宽度 (px)'
      : item.type === 'measure.thread' && threadOutputLabels[port.name] ? threadOutputLabels[port.name].zh
      : item.type === 'calibration.planar' && port.name === 'rmse' ? '均方根误差'
      : item.type === 'calibration.planar' && port.name === 'maxError' ? '最大误差'
      : pixelLengthOutputs[item.type]?.includes(port.name) ? `${localizePortName(port.name)} (px)`
      : pixelAreaOutputs[item.type]?.includes(port.name) ? `${localizePortName(port.name)} (px²)`
      : grayLevelOutputs[item.type]?.includes(port.name) ? `${localizePortName(port.name)} (灰度)`
      : port.name === 'results' && item.type.startsWith('measure.metrology') ? '结果列表' : localizePortName(port.name) })),
    parameters: item.parameters.map((parameter) => ({
      ...parameter,
      label: parameterLabels[`${item.type}.${parameter.name}`]
        ?? sharedParameterLabels?.[parameter.name]
        ?? labelByParamName.get(parameter.name)
        ?? parameter.label,
      ...(parameter.variants ? { variants: Object.fromEntries(Object.entries(parameter.variants).map(([key, variant]) => [key, {
        ...variant, label: variant.label ? variantLabels[item.type]?.[parameter.name]?.[key] ?? variant.label : variant.label,
        suggestions: variant.suggestions?.map(option => ({ ...option, label: option.label }))
      }])) } : {}),
      ...(parameter.group ? { group: parameterGroups[parameter.group] ?? parameter.group } : {}),
      description: parameterDescriptions[`${item.type}.${parameter.name}`]
        ?? sharedParameterDescriptions?.[parameter.name]
        ?? descByParamName.get(parameter.name)
        ?? parameter.description,
      options: parameter.options?.map((option) => ({
        ...option,
        label: withPreferredEntry(
          resolveOptionLabel(item.type, parameter.name, option.value)
            ?? optionByEnglishLabel.get(option.label),
          option.label)
      }))
    }))
  }));
}

/**
 * 万能算子下拉里重复项的 "— prefer X" 后缀本地化：中文覆盖标签追加词表 preferredOptionSuffix，
 * 无覆盖时保留英文原样（后端 Label 已带 prefer）。对照表只在后端 JlVisionPreferredEntries 一处，
 * 前端不维护第二份算子清单。
 */
const preferredSuffixPattern = /— prefer ([a-z][a-zA-Z0-9.]*)$/;
function withPreferredEntry(translated: string | undefined, backendLabel: string): string {
  const label = translated ?? backendLabel;
  const match = backendLabel.match(preferredSuffixPattern);
  if (!match || label.includes(match[1])) return label;
  return translated && data ? `${label}${data.preferredOptionSuffix.replace('{0}', match[1])}` : label;
}

export function localizePortName(name: string, lang: Lang = 'zh'): string {
  if (lang === 'en' || !data) return name;
  const portNames = data.portNames;
  if (portNames[name]) return portNames[name];
  const numbered = /^(case|point)(\d+)$/.exec(name);
  if (numbered) return `${numbered[1] === 'case' ? '分支' : '点'} ${numbered[2]}`;
  return name;
}

export function portDisplayName(name: string, label?: string, lang: Lang = 'zh'): string {
  if (lang === 'en') return label && label !== name ? label : name;
  if (label && label !== name && /[\u3400-\u9fff]/.test(label)) return label;
  const localized = localizePortName(name, lang);
  if (localized !== name) return localized;
  return label && label !== name ? label : name;
}

/** Localize a backend status word (role, health, lifecycle, diff kind, ...). English is a pass-through.
 *  `lang` defaults to Chinese so pre-existing single-argument call sites keep compiling. */
export const localizeStatus = (value: string | null | undefined, lang: Lang = 'zh') => {
  if (!value || lang === 'en' || !data) return value;
  return data.statusNames[value] ?? value;
};

export const localizeNodeType = (type: string, lang: Lang = 'zh') =>
  lang === 'zh' && data ? data.nodeNames[type] ?? type : type;
