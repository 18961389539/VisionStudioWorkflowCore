import { Button, Space, Tag } from 'antd';
import { useI18n } from '../../i18n/provider';
import {
  countOutcomes,
  outcomeFromDisposition,
  type InspectionOutcome,
  type OperatorConsoleSnapshot,
  type OperatorCycleSnapshot,
} from './productionConsole';

const outcomeColor: Record<InspectionOutcome, string> = {
  Pass: 'green',
  Fail: 'red',
  Uncertain: 'orange',
  Error: 'volcano',
  Unknown: 'default',
};

export function InspectionResultPanel({
  snapshot,
  cycle,
  onReviewDecision,
  reviewBusy,
}: {
  snapshot: OperatorConsoleSnapshot;
  cycle?: OperatorCycleSnapshot | null;
  onReviewDecision?: (runId: string, disposition: 'OK' | 'NG') => void;
  reviewBusy?: boolean;
}) {
  const { lang, localizeStatus } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const counts = countOutcomes(snapshot.recentTraces);
  // 统一周期身份优先：当前判定只认 CurrentCycle，避免与图片/测量来自不同周期。
  const currentRunId = cycle?.runId ?? snapshot.latestTrace?.runId;
  const currentDisposition = cycle?.disposition ?? snapshot.status.lastDisposition ?? snapshot.latestTrace?.disposition;
  const current = outcomeFromDisposition(currentDisposition);
  const outcomeLabel: Record<InspectionOutcome, string> = {
    Pass: text('OK', 'OK'),
    Fail: text('NG', 'NG'),
    Uncertain: text('待复检', 'Review'),
    Error: text('异常', 'Error'),
    Unknown: text('—', '—'),
  };
  const currentText = current === 'Unknown'
    ? (localizeStatus(currentDisposition) ?? '—')
    : outcomeLabel[current];

  const tiles: Array<{ key: InspectionOutcome; label: string; count: number }> = [
    { key: 'Pass', label: text('OK', 'OK'), count: counts.pass },
    { key: 'Fail', label: text('NG', 'NG'), count: counts.fail },
    { key: 'Error', label: text('异常', 'Error'), count: counts.error },
    { key: 'Uncertain', label: text('待复检', 'Review'), count: counts.uncertain },
  ];

  return <section className="production-card production-result-card">
    <header className="production-card-head">
      <h3>{text('检测结果', 'Inspection result')}</h3>
      <span className="production-muted">{text('最近', 'Latest')} {counts.total} {text('件', 'parts')}</span>
    </header>
    <div className="production-current-result">
      <span>{text('当前判定', 'Current judgement')}</span>
      <strong data-outcome={current}>{currentText}</strong>
    </div>
    {(cycle?.productSn || (cycle?.defectTypes && cycle.defectTypes.length > 0)) && (
      <div className="production-cycle-meta" style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 6, marginBottom: 8 }}>
        {cycle.productSn && <Tag className="production-mono">SN: {cycle.productSn}</Tag>}
        {cycle.defectTypes?.map((defect) => (
          <Tag key={defect} color="volcano">{defect}</Tag>
        ))}
      </div>
    )}
    {current === 'Uncertain' && currentRunId && onReviewDecision && (
      <div className="production-review-actions" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 8 }}>
        <span className="production-muted">{text('人工复判', 'Manual review')}</span>
        <Space size="small">
          <Button size="small" type="primary" loading={reviewBusy}
            onClick={() => onReviewDecision(currentRunId, 'OK')}>{text('复判 OK', 'Pass (OK)')}</Button>
          <Button size="small" danger loading={reviewBusy}
            onClick={() => onReviewDecision(currentRunId, 'NG')}>{text('复判 NG', 'Fail (NG)')}</Button>
        </Space>
      </div>
    )}
    <div className="production-outcome-grid">
      {tiles.map((tile) => (
        <div key={tile.key} className="production-outcome-tile" data-outcome={tile.key}>
          <Tag color={outcomeColor[tile.key]}>{tile.label}</Tag>
          <strong>{tile.count}</strong>
        </div>
      ))}
    </div>
  </section>;
}