import type { CameraDescriptor, NodeCatalogItem, ParameterDescriptor, ParameterPreset, VisionRoi } from '../domain/types';

export type Section = { title?: string; parameters: ParameterDescriptor[] };

export function sameValue(a: unknown, b: unknown) {
  if (typeof a === 'number' && typeof b === 'number') return a === b;
  return String(a) === String(b);
}

export function presetIsActive(preset: ParameterPreset, parameters: Record<string, unknown>, descriptors: ParameterDescriptor[]) {
  return Object.entries(preset.values).every(([name, expected]) => {
    const current = parameters[name] !== undefined
      ? parameters[name]
      : descriptors.find((parameter) => parameter.name === name)?.defaultValue;
    if (typeof expected === 'boolean') return Boolean(current) === expected;
    if (typeof expected === 'number') return Number(current) === expected;
    return String(current ?? '') === String(expected);
  });
}

export function formatCameraRangeValue(value: number | string | null | undefined): string {
  const numeric = Number(value);
  if (!Number.isFinite(numeric)) return '—';
  return Number.isInteger(numeric) ? String(numeric) : String(Number(numeric.toFixed(2)));
}

/** 相机下拉项附带的曝光/增益可设范围：不支持的能力显式标注，避免操作员误填后被设备拒绝。 */
export function cameraCapabilitySummary(capabilities: CameraDescriptor['capabilities'] | undefined, text: (zh: string, en: string) => string): string {
  const exposure = capabilities?.exposure
    ? `${text('曝光', 'Exposure')} ${formatCameraRangeValue(capabilities.minExposureUs)}–${formatCameraRangeValue(capabilities.maxExposureUs)} µs`
    : text('曝光不可设', 'Exposure not adjustable');
  const gain = capabilities?.gain
    ? `${text('增益', 'Gain')} ${formatCameraRangeValue(capabilities.minGainDb)}–${formatCameraRangeValue(capabilities.maxGainDb)} dB`
    : text('增益不可设', 'Gain not adjustable');
  return `${exposure} · ${gain}`;
}

export function isVisionRoi(value: unknown): value is VisionRoi {
  if (!value || typeof value !== 'object') return false;
  const type = (value as { type?: unknown }).type;
  return type === 'Rectangle' || type === 'Circle' || type === 'Polygon' || type === 'Brush';
}

/** 无默认值且未声明可选：必须由用户填写的参数，排在组内最前，且不受"高级折叠"影响。 */
export function isRequiredParameter(parameter: ParameterDescriptor): boolean {
  return parameter.defaultValue === undefined && !parameter.optional && !parameter.internal;
}

/** 只有出现 ≥2 个分组时才分区展示；组名沿用目录（已本地化），未分组参数归入“通用”。 */
export function buildSections(catalogItem: NodeCatalogItem | undefined, lang: string): Section[] {
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const parameters = catalogItem?.parameters ?? [];
  const requiredFirst = (left: ParameterDescriptor, right: ParameterDescriptor) =>
    Number(isRequiredParameter(right)) - Number(isRequiredParameter(left));
  const groups = Array.from(new Set(parameters.map((p) => p.group).filter((group): group is string => Boolean(group))));
  if (groups.length < 2) return [{ parameters: [...parameters].sort(requiredFirst) }];
  const sections: Section[] = groups.map((title) => ({ title, parameters: parameters.filter((p) => p.group === title).sort(requiredFirst) }));
  const ungrouped = parameters.filter((p) => !p.group).sort(requiredFirst);
  if (ungrouped.length > 0) sections.push({ title: text('通用', 'General'), parameters: ungrouped });
  return sections;
}
