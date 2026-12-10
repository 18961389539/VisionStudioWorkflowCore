/**
 * 发布准备度（2026-12-10）：把发布前已知证据收成一张清单。
 *
 * 只汇总本对话框已经拿到的证据，不复制服务端门禁：
 * 阻断（不能发布）、警告（需确认）、已通过、状态未知、不适用分开显示；
 * "发布成功"不等于"工位已核验"，最后一项始终由工位向导负责。
 */
import { Tag } from 'antd';
import { useI18n } from '../i18n/provider';

type Props = {
  validationAccepted: boolean;
  accuracy?: number;
  blockedReason?: string;
  maturityCount: number;
  /** 读取/并发核对失败：状态不明，不能显示为可发布。 */
  unknown: boolean;
};

export default function PublicationReadiness({ validationAccepted, accuracy, blockedReason, maturityCount, unknown }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const percent = typeof accuracy === 'number' ? text(`准确率 ${(accuracy * 100).toFixed(2)}%`, `Accuracy ${(accuracy * 100).toFixed(2)}%`) : '';
  return <div className="publication-readiness" aria-label={text('发布准备度', 'Publication readiness')}>
    <strong>{text('发布准备度', 'Publication readiness')}</strong>
    <div className="publication-readiness-row">
      <Tag color={validationAccepted ? 'green' : 'red'}>{validationAccepted ? text('已通过', 'Ready') : text('阻断', 'Blocking')}</Tag>
      <span>{text('数据集验证', 'Dataset validation')}</span>
      <span className="publication-readiness-detail">{validationAccepted
        ? (percent || text('已关联通过的验证', 'Linked validation passed'))
        : text('未通过，不能发布或回滚', 'Not accepted; cannot publish or roll back')}</span>
    </div>
    <div className="publication-readiness-row">
      <Tag color={maturityCount > 0 ? 'gold' : 'green'}>{maturityCount > 0 ? text('警告', 'Warning') : text('已通过', 'Ready')}</Tag>
      <span>{text('节点成熟度', 'Node maturity')}</span>
      <span className="publication-readiness-detail">{maturityCount > 0
        ? text(`${maturityCount} 个节点未达到 Stable，需要显式确认`, `${maturityCount} node(s) below Stable; explicit acknowledgement required`)
        : text('全部 Stable', 'All Stable')}</span>
    </div>
    <div className="publication-readiness-row">
      <Tag color={blockedReason ? 'red' : 'green'}>{blockedReason ? text('阻断', 'Blocking') : text('已通过', 'Ready')}</Tag>
      <span>{text('目标版本', 'Target version')}</span>
      <span className="publication-readiness-detail">{blockedReason
        ? text('当前不可发布，见上方阻断说明', 'Not publishable; see the blocking reason above')
        : text('版本有效，可以发布', 'Valid target; ready to publish')}</span>
    </div>
    <div className="publication-readiness-row">
      <Tag color={unknown ? 'default' : 'green'}>{unknown ? text('状态未知', 'Unknown') : text('已通过', 'Ready')}</Tag>
      <span>{text('状态核对', 'State check')}</span>
      <span className="publication-readiness-detail">{unknown
        ? text('读取或并发核对失败，请先重新核对', 'Read or concurrency check failed; review again')
        : text('已核对生效版本与版本差异', 'Effective version and diff checked')}</span>
    </div>
    <div className="publication-readiness-row">
      <Tag color="blue">{text('不适用', 'N/A')}</Tag>
      <span>{text('工位核验', 'Station verification')}</span>
      <span className="publication-readiness-detail">{text('发布成功后仍需在目标工位单独核验实际版本', 'After publishing, verify the actual version on the target station')}</span>
    </div>
  </div>;
}
