/**
 * 变更摘要的界面渲染（2026-12-10）：保存/替换文档前的自然语言说明。
 * 只展示名称与参数键，不展开参数明文或资产内容。
 */
import { useI18n } from '../i18n/provider';
import { hasWorkflowChanges, type WorkflowChangeSummary } from '../domain/workflowChangeSummary';

const MAX_NAMES = 3;

export default function WorkflowChangeSummaryView({ summary }: { summary?: WorkflowChangeSummary }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  if (!summary || !hasWorkflowChanges(summary)) return <div className="workflow-change-summary">
    {text('当前流程与上次保存一致。', 'The workflow matches the last saved version.')}
  </div>;
  const names = (items: { name: string }[]) => {
    const shown = items.slice(0, MAX_NAMES).map((item) => item.name).join(text('、', ', '));
    return items.length > MAX_NAMES ? `${shown} ${text(`等 ${items.length} 个`, `and ${items.length} total`)}` : shown;
  };
  return <div className="workflow-change-summary" aria-label={text('变更摘要', 'Change summary')}>
    <strong>{text('变更摘要', 'Change summary')}</strong>
    {summary.addedNodes.length > 0 && <div>{text(`新增 ${summary.addedNodes.length} 个节点：`, `${summary.addedNodes.length} node(s) added: `)}{names(summary.addedNodes)}</div>}
    {summary.removedNodes.length > 0 && <div>{text(`删除 ${summary.removedNodes.length} 个节点：`, `${summary.removedNodes.length} node(s) removed: `)}{names(summary.removedNodes)}</div>}
    {summary.changedNodes.length > 0 && <div>
      {text(`修改 ${summary.changedNodes.length} 个节点参数：`, `${summary.changedNodes.length} node(s) changed: `)}
      {summary.changedNodes.slice(0, MAX_NAMES).map((node) => `${node.name}（${node.changedKeys.slice(0, 3).join(text('、', ', '))}）`).join(text('；', '; '))}
      {summary.changedNodes.length > MAX_NAMES && ` ${text(`等 ${summary.changedNodes.length} 个`, `and ${summary.changedNodes.length} total`)}`}
    </div>}
    {(summary.addedEdges > 0 || summary.removedEdges > 0) && <div>
      {text(`连线新增 ${summary.addedEdges} 条、移除 ${summary.removedEdges} 条。`, `${summary.addedEdges} edge(s) added, ${summary.removedEdges} removed.`)}
    </div>}
    {summary.dependencies.length > 0 && <div>
      {text('引用的资产/标定：', 'Referenced assets/calibration: ')}{summary.dependencies.join(text('、', ', '))}
    </div>}
  </div>;
}
