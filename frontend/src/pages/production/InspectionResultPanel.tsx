import { Tag } from 'antd';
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

export function InspectionResultPanel({ snapshot, cycle }: { snapshot: OperatorConsoleSnapshot; cycle?: OperatorCycleSnapshot | null }) {
  const { lang, localizeStatus } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const counts = countOutcomes(snapshot.recentTraces);
  // 统一周期身份优先：当前判定只认 CurrentCycle，避免与图片/测量来自不同周期。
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