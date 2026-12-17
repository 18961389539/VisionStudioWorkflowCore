/**
 * 已从目录移除、加载时必须改写类型的旧节点。
 *
 * 多数类型只是通用节点的一个参数取值（例如高斯/中值滤波 = image.filter 的 method）；
 * jlvision.dxf 按 operator 拆分为导入/导出两个节点；jlvision.worldPlane 按 operator 拆分为
 * 直接映射/生成映射表/应用映射表/轮廓投影四个节点，其中 applyMap 旧版的三路映射输入
 * （mapRows/mapColumns/mapInfo）在迁移时收拢成一条 mapRef 引用边。加载旧流程时改写类型并补齐参数，
 * 使节点仍能编辑与运行。与后端 NodeTypeMigration 保持一致。
 *
 * 少数规则需要「取值映射」而不是单纯补参数：image.grayscale 的 mode 决定 image.channel 的 channel。
 */
interface NodeTypeMigrationRule {
  type: string;
  parameters?: Readonly<Record<string, unknown>>;
  /** 旧参数 → 新参数的取值映射；映射成功时旧键被删除。 */
  remap?: { from: string; to: string; values: Readonly<Record<string, string>> };
  /** 按旧参数取值选择目标类型；分支参数在迁移后删除，因为新节点不再声明它。 */
  branch?: { parameter: string; targets: Readonly<Record<string, string>>; fallback: string };
}

const nodeTypeMigrations: Readonly<Record<string, NodeTypeMigrationRule>> = {
  'image.blur.gaussian': { type: 'image.filter', parameters: { method: 'gaussian' } },
  'image.blur.median': { type: 'image.filter', parameters: { method: 'median' } },
  'image.bilateral': { type: 'image.filter', parameters: { method: 'bilateral' } },
  'image.tophat': { type: 'image.morphology', parameters: { operation: 'whiteTopHat' } },
  'image.bottomhat': { type: 'image.morphology', parameters: { operation: 'blackBottomHat' } },
  'image.morphgradient': { type: 'image.morphology', parameters: { operation: 'gradient' } },
  'region.fromthreshold': { type: 'region.fromRange', parameters: { mode: 'gray' } },
  'region.fromcolorrange': { type: 'region.fromRange', parameters: { mode: 'color' } },
  'measure.perpendicularity': { type: 'measure.parallelism', parameters: { mode: 'perpendicular' } },
  'image.threshold.adaptive': { type: 'image.threshold', parameters: { mode: 'adaptive' } },
  'image.threshold.otsu': { type: 'image.threshold', parameters: { mode: 'otsu' } },
  'text.match': { type: 'text.validate' },
  'text.regex': { type: 'text.validate', parameters: { mode: 'regex', emptyInputPolicy: 'fail' } },
  'measure.blob': { type: 'measure.blobs', parameters: { mode: 'largest' } },
  'contour.repair': { type: 'contour.merge', parameters: { mode: 'repair' } },
  'contour.mergelinear': { type: 'contour.merge', parameters: { mode: 'linear' } },
  'contour.mergecircular': { type: 'contour.merge', parameters: { mode: 'circular' } },
  'image.grayscale': {
    type: 'image.channel',
    remap: {
      from: 'mode',
      to: 'channel',
      values: { luminance: 'gray', bt601: 'gray', gray: 'gray', average: 'average', mean: 'average', max: 'max' }
    }
  },
  'jlvision.dxf': {
    type: 'jlvision.dxfImport',
    branch: { parameter: 'operator', targets: { write: 'jlvision.dxfExport' }, fallback: 'jlvision.dxfImport' }
  },
  'jlvision.worldplane': {
    type: 'jlvision.worldPlaneDirect',
    branch: {
      parameter: 'operator',
      targets: { map: 'jlvision.worldPlaneMap', applymap: 'jlvision.worldPlaneApply', contour: 'jlvision.worldPlaneContour' },
      fallback: 'jlvision.worldPlaneDirect'
    }
  }
};

/** 该类型是否已从目录移除、需要改写。 */
export function isMigratedNodeType(type: string | undefined): boolean {
  return Boolean(type && nodeTypeMigrations[type.toLowerCase()]);
}

/** 改写单个节点：补齐参数但保留旧文档里已有的同名值。不是旧类型时原样返回。 */
export function migrateNodeType(
  type: string,
  parameters?: Record<string, unknown>
): { type: string; parameters: Record<string, unknown> } {
  const rule = nodeTypeMigrations[type.toLowerCase()];
  if (!rule) return { type, parameters: parameters ?? {} };
  const merged: Record<string, unknown> = { ...parameters };

  if (rule.remap) {
    const raw = merged[rule.remap.from];
    if (typeof raw === 'string') {
      const mapped = rule.remap.values[raw.trim().toLowerCase()];
      if (mapped) {
        delete merged[rule.remap.from];
        merged[rule.remap.to] = merged[rule.remap.to] ?? mapped;
      }
    }
  }

  let targetType = rule.type;
  if (rule.branch) {
    const raw = merged[rule.branch.parameter];
    const key = typeof raw === 'string' ? raw.trim().toLowerCase() : '';
    targetType = rule.branch.targets[key] ?? rule.branch.fallback;
    delete merged[rule.branch.parameter];
  }

  for (const [key, value] of Object.entries(rule.parameters ?? {})) {
    if (merged[key] === undefined) merged[key] = value;
  }
  return { type: targetType, parameters: merged };
}

const removedPlaneInputs: Readonly<Record<string, ReadonlySet<string>>> = {
  'jlvision.worldplanedirect': new Set(['contours', 'maprows', 'mapcolumns', 'mapinfo']),
  'jlvision.worldplanemap': new Set(['contours', 'maprows', 'mapcolumns', 'mapinfo']),
  'jlvision.worldplaneapply': new Set(['contours', 'worldpose', 'maprows', 'mapcolumns', 'mapinfo']),
  'jlvision.worldplanecontour': new Set(['image', 'maprows', 'mapcolumns', 'mapinfo'])
};

const removedPlaneOutputs: Readonly<Record<string, ReadonlySet<string>>> = {
  'jlvision.worldplanedirect': new Set(['maprows', 'mapcolumns', 'mapinfo', 'contours']),
  'jlvision.worldplanemap': new Set(['image', 'validmask', 'validpixelcount', 'invalidpixelcount', 'contours']),
  'jlvision.worldplaneapply': new Set(['maprows', 'mapcolumns', 'contours']),
  'jlvision.worldplanecontour': new Set(['image', 'maprows', 'mapcolumns', 'mapinfo', 'validmask', 'validpixelcount', 'invalidpixelcount'])
};

const legacyPlaneMapPorts = new Set(['maprows', 'mapcolumns', 'mapinfo']);

/** 迁移后端口收缩的旧连线：旧 dxf 与 worldPlane 拆分后不再存在的端口。 */
export function isEdgeRemovedByMigration(
  edge: { sourceNodeId: string; sourcePort: string; targetNodeId: string; targetPort: string },
  nodeTypes: ReadonlyMap<string, string>
): boolean {
  const sourceType = nodeTypes.get(edge.sourceNodeId)?.toLowerCase() ?? '';
  const targetType = nodeTypes.get(edge.targetNodeId)?.toLowerCase() ?? '';
  return (targetType === 'jlvision.dxfimport' && edge.targetPort.toLowerCase() === 'contours')
    || (sourceType === 'jlvision.dxfexport' && edge.sourcePort.toLowerCase() === 'importsummary')
    || Boolean(removedPlaneInputs[targetType]?.has(edge.targetPort.toLowerCase()))
    || Boolean(removedPlaneOutputs[sourceType]?.has(edge.sourcePort.toLowerCase()));
}

/**
 * 迁移整份连线：剪掉已移除端口的旧边，并把旧 worldPlane applyMap 的三路映射输入收拢为一条
 * mapRef 引用边（源为迁移后的生成映射表节点，输出端口 mapRef）。与后端 NodeTypeMigration 一致。
 */
export function migrateWorkflowEdges<T extends {
  id: string; sourceNodeId: string; sourcePort: string; targetNodeId: string; targetPort: string;
}>(edges: readonly T[], nodeTypes: ReadonlyMap<string, string>): T[] {
  const kept: T[] = [];
  const collapsed = new Set<string>();
  for (const edge of edges) {
    if (!isEdgeRemovedByMigration(edge, nodeTypes)) { kept.push(edge); continue; }
    const targetType = nodeTypes.get(edge.targetNodeId)?.toLowerCase();
    const sourceType = nodeTypes.get(edge.sourceNodeId)?.toLowerCase();
    if (targetType === 'jlvision.worldplaneapply' && legacyPlaneMapPorts.has(edge.targetPort.toLowerCase())
      && sourceType === 'jlvision.worldplanemap' && !collapsed.has(edge.targetNodeId)) {
      collapsed.add(edge.targetNodeId);
      kept.push({ ...edge, sourcePort: 'mapRef', targetPort: 'mapRef' });
    }
  }
  return kept;
}
