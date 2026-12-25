
import type { Lang } from '../i18n/lang';
import type { NodeMaturityMetadata } from './types';

/**
 * 节点成熟度的前端口径（2026-10-29，2026-12 扩展为四级晋级体系）。
 *
 * 后端只在**非 Stable** 时写 `maturity` 字段（Stable 是默认值，不写入 JSON），
 * 所以这里必须把"字段缺失"当成 Stable——不要用 `item.maturity === 'Stable'` 判断。
 * 枚举用 PascalCase 序列化（后端全局 JsonStringEnumConverter），这里统一转小写兼容。
 */
export type MaturityLevel = 'stable' | 'preview' | 'experimental' | 'productionrecommended';

type MaturityInspectable = {
  maturity?: string | null;
  maturityMetadata?: NodeMaturityMetadata | null;
} | null | undefined;

/**
 * 取成熟度等级。参数用 `string` 而不是 `NodeMaturity`：这个函数是**边界**，
 * 要能接住后端枚举大小写变化、旧快照缺字段、插件塞进来的未知值。
 */
export function maturityLevel(item: { maturity?: string | null } | null | undefined): MaturityLevel {
  const raw = String(item?.maturity ?? '').trim().toLowerCase();
  if (raw === 'experimental') return 'experimental';
  if (raw === 'preview') return 'preview';
  if (raw === 'productionrecommended' || raw === 'production_recommended') return 'productionrecommended';
  return 'stable';
}

/** 徽标上的短标签；Stable 不画徽标，因此不返回文本。 */
export function maturityLabel(level: MaturityLevel, lang: Lang): string {
  if (level === 'experimental') return lang === 'en' ? 'Experimental' : '实验';
  if (level === 'preview') return lang === 'en' ? 'Preview' : '预览';
  if (level === 'productionrecommended') return lang === 'en' ? 'Prod Recommended' : '生产推荐';
  return '';
}

/** 悬停说明：讲清"为什么降级、该注意什么 / 推荐使用范围"，而不只是重复标签。 */
export function maturityTitle(level: MaturityLevel, lang: Lang, item?: MaturityInspectable): string {
  const scope = item?.maturityMetadata?.recommendedScope?.trim();
  const scopeSuffix = scope
    ? (lang === 'en' ? ` Recommended scope: ${scope}` : ` 推荐使用范围：${scope}`)
    : '';
  if (level === 'experimental') {
    return (lang === 'en'
      ? 'Experimental: the algorithm path has no behavioural baseline (only contract/error-path tests). Hidden in Toolbox by default and blocked in production unless explicitly enabled by an administrator.'
      : '实验节点：算法路径没有行为基线（只有契约与错误路径测试）。工具箱默认隐藏，生产工程禁止直接使用（除非管理员显式开启）。') + scopeSuffix;
  }
  if (level === 'preview') {
    return (lang === 'en'
      ? 'Preview: usable, but the documentation states a limited scope (approximate algorithm, subset of features, or not for compliance reports).'
      : '预览节点：可用，但文档写明了适用范围（近似算法、只支持部分工况，或不能用于合规判定）。') + scopeSuffix;
  }
  if (level === 'productionrecommended') {
    return (lang === 'en'
      ? 'Production Recommended: verified by standardized datasets, performance/memory baselines and cross-platform regression tests.'
      : '生产推荐：已通过标准化数据集、性能/内存基线与跨平台回归验证，推荐用于产线。') + scopeSuffix;
  }
  return (lang === 'en'
    ? 'Stable: behavioural tests cover the algorithm and the documentation states no scope limit.'
    : '稳定节点：有覆盖算法的行为测试，文档没有适用范围保留。') + scopeSuffix;
}
