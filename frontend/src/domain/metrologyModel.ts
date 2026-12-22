import { getInitialLang, type Lang } from '../i18n';

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

export type MetrologyTreeNode = { id: string; kind: string; detail: string };
export type MetrologyEdge = { from: string; to: string };
export type MetrologyIssue = { code: string; message: string; subject?: string };
export type MetrologyInspection = {
  features: MetrologyTreeNode[];
  datums: MetrologyTreeNode[];
  items: MetrologyTreeNode[];
  edges: MetrologyEdge[];
  issues: MetrologyIssue[];
};

type Row = Record<string, unknown>;

function rows(value: unknown): Row[] {
  return Array.isArray(value) ? value.filter((item): item is Row => !!item && typeof item === 'object') : [];
}

function field(row: Row, ...keys: string[]): string {
  for (const key of keys) {
    const value = row[key];
    if (typeof value === 'string' && value.trim()) return value.trim();
  }
  return '';
}

/** 模型静态检查：引用、重复编号、单位/坐标系混用和循环依赖。数值判定仍由节点执行。 */
export function inspectMetrologyModel(json: string, lang: Lang = getInitialLang()): MetrologyInspection {
  const issues: MetrologyIssue[] = [];
  let root: Row = {};
  try {
    const parsed = JSON.parse(json || '{}') as unknown;
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed))
      issues.push({ code: 'schema-unsupported', message: text(lang, '计量模型必须是 JSON 对象。', 'The metrology model must be a JSON object.') });
    else root = parsed as Row;
  } catch (error) {
    return { features: [], datums: [], items: [], edges: [], issues: [{ code: 'schema-unsupported', message: error instanceof Error ? error.message : text(lang, 'JSON 无法解析。', 'JSON could not be parsed.') }] };
  }

  const features = rows(root.features).map(row => ({
    id: field(row, 'id', 'name'),
    kind: field(row, 'kind', 'type') || 'feature',
    detail: [
      field(row, 'unit'), field(row, 'frameId'), field(row, 'frameFamily'),
      typeof row.x === 'number' && typeof row.y === 'number' ? `${row.x},${row.y}` : ''
    ].filter(Boolean).join(' · ')
  }));
  const datums = rows(root.datums).map(row => ({
    id: field(row, 'id', 'name'),
    kind: `${field(row, 'priority', 'id') || 'A'} ${field(row, 'kind', 'type')}`.trim(),
    detail: field(row, 'featureId')
  }));
  const items = rows(root.items).map(row => ({
    id: field(row, 'name', 'id'),
    kind: field(row, 'kind', 'type') || 'bilateral',
    detail: field(row, 'featureId')
  }));
  const constructions = rows(root.constructions);
  const known = new Set(features.map(feature => feature.id).filter(Boolean));
  const seen = new Set<string>();
  for (const feature of features) {
    if (!feature.id) issues.push({ code: 'missing-feature', message: text(lang, '特征缺少编号。', 'Feature is missing an id.'), subject: '(blank)' });
    else if (seen.has(feature.id)) issues.push({ code: 'duplicate-feature', message: text(lang, `特征 ${feature.id} 重复。`, `Duplicate feature ${feature.id}.`), subject: feature.id });
    else seen.add(feature.id);
  }
  const modelUnit = field(root, 'unit');
  const modelFrame = field(root, 'frameId');
  const modelFamily = field(root, 'frameFamily');
  for (const row of rows(root.features)) {
    const id = field(row, 'id', 'name');
    const unit = field(row, 'unit');
    const frame = field(row, 'frameId');
    const family = field(row, 'frameFamily');
    if (unit && modelUnit && unit.toLowerCase() !== modelUnit.toLowerCase())
      issues.push({ code: 'unit-mismatch', message: text(lang, `特征 ${id} 的单位 ${unit} 与模型 ${modelUnit} 不一致。`, `Feature ${id} unit ${unit} does not match model unit ${modelUnit}.`), subject: id });
    if (frame && modelFrame && frame !== modelFrame)
      issues.push({ code: 'frame-mismatch', message: text(lang, `特征 ${id} 的坐标系 ${frame} 与模型 ${modelFrame} 不一致。`, `Feature ${id} frame ${frame} does not match model frame ${modelFrame}.`), subject: id });
    if (family && modelFamily && family.toLowerCase() !== modelFamily.toLowerCase())
      issues.push({ code: 'frame-mismatch', message: text(lang, `特征 ${id} 的坐标系族 ${family} 与模型 ${modelFamily} 不一致。`, `Feature ${id} frame family ${family} does not match model frame family ${modelFamily}.`), subject: id });
  }

  const edges: MetrologyEdge[] = [];
  for (const row of constructions) {
    const id = field(row, 'id');
    for (const input of [field(row, 'a'), field(row, 'b')].filter(Boolean)) {
      edges.push({ from: input, to: id });
      if (!known.has(input) && !constructions.some(item => field(item, 'id') === input))
        issues.push({ code: 'disconnected-input', message: text(lang, `构造 ${id} 的输入 ${input} 不存在。`, `Construction ${id} input ${input} does not exist.`), subject: id });
    }
  }
  for (const datum of datums) {
    if (datum.detail && !known.has(datum.detail) && !constructions.some(item => field(item, 'id') === datum.detail))
      issues.push({ code: 'missing-feature', message: text(lang, `基准 ${datum.id} 引用了不存在的特征 ${datum.detail}。`, `Datum ${datum.id} references missing feature ${datum.detail}.`), subject: datum.id });
    if (datum.detail) edges.push({ from: datum.detail, to: datum.id });
  }
  for (const item of items) {
    if (item.detail && !known.has(item.detail) && !constructions.some(row => field(row, 'id') === item.detail))
      issues.push({ code: 'missing-feature', message: text(lang, `计量项 ${item.id} 引用了不存在的特征 ${item.detail}。`, `Item ${item.id} references missing feature ${item.detail}.`), subject: item.id });
    if (item.detail) edges.push({ from: item.detail, to: item.id });
  }

  const visiting = new Set<string>();
  const visited = new Set<string>();
  const cycles = new Set<string>();
  const visit = (node: string) => {
    if (visited.has(node)) return;
    if (visiting.has(node)) {
      cycles.add(node);
      return;
    }
    visiting.add(node);
    for (const edge of edges) if (edge.to === node) visit(edge.from);
    visiting.delete(node);
    visited.add(node);
  };
  for (const edge of edges) { visit(edge.from); visit(edge.to); }
  if (cycles.size > 0) issues.push({ code: 'cycle-dependency', message: text(lang, `依赖存在循环：${[...cycles].join(', ')}`, `Circular dependency: ${[...cycles].join(', ')}`), subject: 'graph' });
  return { features, datums, items, edges, issues };
}

export type MetrologyResultItem = {
  name?: string;
  status?: string;
  measured?: number;
  nominal?: number;
  deviation?: number;
  sourceFeatures?: string[];
  reason?: string;
};

export function readMetrologyItems(reportJson?: string | null): MetrologyResultItem[] {
  if (!reportJson) return [];
  try {
    const parsed = JSON.parse(reportJson) as { items?: MetrologyResultItem[] };
    return Array.isArray(parsed.items) ? parsed.items : [];
  } catch {
    return [];
  }
}
