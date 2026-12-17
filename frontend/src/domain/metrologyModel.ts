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

function text(row: Row, ...keys: string[]): string {
  for (const key of keys) {
    const value = row[key];
    if (typeof value === 'string' && value.trim()) return value.trim();
  }
  return '';
}

/** 模型静态检查：引用、重复编号、单位/坐标系混用和循环依赖。数值判定仍由节点执行。 */
export function inspectMetrologyModel(json: string): MetrologyInspection {
  const issues: MetrologyIssue[] = [];
  let root: Row = {};
  try {
    const parsed = JSON.parse(json || '{}') as unknown;
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed))
      issues.push({ code: 'schema-unsupported', message: '计量模型必须是 JSON 对象。' });
    else root = parsed as Row;
  } catch (error) {
    return { features: [], datums: [], items: [], edges: [], issues: [{ code: 'schema-unsupported', message: error instanceof Error ? error.message : 'JSON 无法解析。' }] };
  }

  const features = rows(root.features).map(row => ({
    id: text(row, 'id', 'name'),
    kind: text(row, 'kind', 'type') || 'feature',
    detail: [
      text(row, 'unit'), text(row, 'frameId'), text(row, 'frameFamily'),
      typeof row.x === 'number' && typeof row.y === 'number' ? `${row.x},${row.y}` : ''
    ].filter(Boolean).join(' · ')
  }));
  const datums = rows(root.datums).map(row => ({
    id: text(row, 'id', 'name'),
    kind: `${text(row, 'priority', 'id') || 'A'} ${text(row, 'kind', 'type')}`.trim(),
    detail: text(row, 'featureId')
  }));
  const items = rows(root.items).map(row => ({
    id: text(row, 'name', 'id'),
    kind: text(row, 'kind', 'type') || 'bilateral',
    detail: text(row, 'featureId')
  }));
  const constructions = rows(root.constructions);
  const known = new Set(features.map(feature => feature.id).filter(Boolean));
  const seen = new Set<string>();
  for (const feature of features) {
    if (!feature.id) issues.push({ code: 'missing-feature', message: '特征缺少编号。', subject: '(blank)' });
    else if (seen.has(feature.id)) issues.push({ code: 'duplicate-feature', message: `特征 ${feature.id} 重复。`, subject: feature.id });
    else seen.add(feature.id);
  }
  const modelUnit = text(root, 'unit');
  const modelFrame = text(root, 'frameId');
  const modelFamily = text(root, 'frameFamily');
  for (const row of rows(root.features)) {
    const id = text(row, 'id', 'name');
    const unit = text(row, 'unit');
    const frame = text(row, 'frameId');
    const family = text(row, 'frameFamily');
    if (unit && modelUnit && unit.toLowerCase() !== modelUnit.toLowerCase())
      issues.push({ code: 'unit-mismatch', message: `特征 ${id} 的单位 ${unit} 与模型 ${modelUnit} 不一致。`, subject: id });
    if (frame && modelFrame && frame !== modelFrame)
      issues.push({ code: 'frame-mismatch', message: `特征 ${id} 的坐标系 ${frame} 与模型 ${modelFrame} 不一致。`, subject: id });
    if (family && modelFamily && family.toLowerCase() !== modelFamily.toLowerCase())
      issues.push({ code: 'frame-mismatch', message: `特征 ${id} 的坐标系族 ${family} 与模型 ${modelFamily} 不一致。`, subject: id });
  }

  const edges: MetrologyEdge[] = [];
  for (const row of constructions) {
    const id = text(row, 'id');
    for (const input of [text(row, 'a'), text(row, 'b')].filter(Boolean)) {
      edges.push({ from: input, to: id });
      if (!known.has(input) && !constructions.some(item => text(item, 'id') === input))
        issues.push({ code: 'disconnected-input', message: `构造 ${id} 的输入 ${input} 不存在。`, subject: id });
    }
  }
  for (const datum of datums) {
    if (datum.detail && !known.has(datum.detail) && !constructions.some(item => text(item, 'id') === datum.detail))
      issues.push({ code: 'missing-feature', message: `基准 ${datum.id} 引用了不存在的特征 ${datum.detail}。`, subject: datum.id });
    if (datum.detail) edges.push({ from: datum.detail, to: datum.id });
  }
  for (const item of items) {
    if (item.detail && !known.has(item.detail) && !constructions.some(row => text(row, 'id') === item.detail))
      issues.push({ code: 'missing-feature', message: `计量项 ${item.id} 引用了不存在的特征 ${item.detail}。`, subject: item.id });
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
  if (cycles.size > 0) issues.push({ code: 'cycle-dependency', message: `依赖存在循环：${[...cycles].join(', ')}`, subject: 'graph' });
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
