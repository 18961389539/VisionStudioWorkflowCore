/**
 * 节点任务级说明（2026-12-10）：适合做什么、需要什么输入、常与谁搭配、下一步放什么。
 * 仅对已整理过用法的常用节点显示；未知节点不伪造内容。
 */
import { useI18n } from '../i18n/provider';
import { nodeUsage } from '../i18n/labels/nodeUsage';
import type { NodeCatalogItem } from '../domain/types';

type Props = {
  type: string;
  catalog?: NodeCatalogItem[];
};

export default function NodeUsageHints({ type, catalog }: Props) {
  const { lang } = useI18n();
  const usage = nodeUsage(type);
  if (!usage) return null;
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const pick = (value: { zh: string; en: string }) => (lang === 'en' ? value.en : value.zh);
  const labelOf = (itemType: string) => catalog?.find((item) => item.type === itemType)?.displayName ?? itemType;
  return <div className="node-usage">
    <div className="node-usage-row"><strong>{text('适合做什么', 'What it is for')}</strong><span>{pick(usage.purpose)}</span></div>
    <div className="node-usage-row"><strong>{text('需要什么输入', 'What it needs')}</strong><span>{pick(usage.inputs)}</span></div>
    <div className="node-usage-row"><strong>{text('常与谁搭配', 'Often paired with')}</strong><span>{usage.pairs.map(labelOf).join(text('、', ', '))}</span></div>
    <div className="node-usage-row"><strong>{text('做完下一步', 'Next step')}</strong><span>{pick(usage.next)}</span></div>
  </div>;
}
