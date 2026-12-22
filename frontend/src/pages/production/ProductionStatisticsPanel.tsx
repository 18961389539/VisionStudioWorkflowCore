import { Tag } from 'antd';
import { useI18n } from '../../i18n/provider';
import { yieldPercent, type OperatorConsoleSnapshot } from './productionConsole';

function percentage(value: number | null): string {
  return value === null ? '—' : `${value.toFixed(1)}%`;
}

function formatTime(value: string | null | undefined, locale: string): string {
  if (!value) return '—';
  const date = new Date(value);
  return Number.isFinite(date.getTime()) ? date.toLocaleTimeString(locale) : '—';
}

export function ProductionStatisticsPanel({ snapshot }: { snapshot: OperatorConsoleSnapshot }) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const { status } = snapshot;
  const yieldValue = yieldPercent(status);
  const cycle = status.lastCycleAt ? status.lastDurationMs : null;
  const consecutiveNg = snapshot.consecutiveNg;
  const maxConsecutiveNg = snapshot.maxConsecutiveNg ?? status.maxConsecutiveNgCount ?? consecutiveNg;
  const consecutiveError = snapshot.consecutiveError ?? status.consecutiveErrorCount ?? 0;
  const warning = snapshot.consecutiveNgWarning ?? status.consecutiveNgWarning ?? false;
  const stopRequested = snapshot.consecutiveNgStopRequested ?? status.consecutiveNgStopRequested ?? false;
  const stopReason = snapshot.consecutiveNgStopReason ?? status.consecutiveNgStopReason ?? null;
  const defects = snapshot.consecutiveDefects ?? [];
  const lastRecovery = snapshot.lastNgRecovery ?? null;
  const lastNgAt = snapshot.lastNgAt ?? status.lastNgAt ?? null;
  const lastOkAt = snapshot.lastOkAt ?? status.lastOkAt ?? null;

  return <section className="production-card production-statistics-card">
    <header className="production-card-head">
      <h3>{text('生产统计', 'Production statistics')}</h3>
      <span className="production-muted">
        {status.lastCycleAt
          ? `${text('最近周期', 'Last cycle')} ${new Date(status.lastCycleAt).toLocaleTimeString(dateLocale)}`
          : text('等待首个周期', 'Waiting for first cycle')}
      </span>
    </header>
    <div className="production-stat-grid">
      <div className="production-stat">
        <span>{text('总数', 'Total')}</span>
        <strong>{status.cycleCount.toLocaleString(dateLocale)}</strong>
        <small>{text('周期', 'cycles')}</small>
      </div>
      <div className="production-stat" data-tone={yieldValue !== null && yieldValue < 95 ? 'warning' : undefined}>
        <span>{text('良率', 'Yield')}</span>
        <strong>{percentage(yieldValue)}</strong>
        <small>{text('OK ÷（OK+NG）', 'OK ÷ (OK+NG)')}</small>
      </div>
      <div className="production-stat">
        <span>{text('节拍', 'Cycle time')}</span>
        <strong>{cycle === null ? '—' : cycle.toFixed(1)}</strong>
        <small>{text('毫秒', 'ms')}</small>
      </div>
      <div className="production-stat" data-tone={consecutiveNg > 0 ? 'danger' : undefined}>
        <span>{text('连续不良', 'Consecutive NG')}</span>
        <strong data-testid="consecutive-ng-count">{consecutiveNg}</strong>
        <small>{text('件', 'parts')}</small>
      </div>
    </div>
    {(warning || stopRequested || maxConsecutiveNg > 0 || consecutiveError > 0) && <div className="production-stat-alerts">
      {warning && <Tag color="orange">{text('连续 NG 预警', 'Consecutive NG warning')}</Tag>}
      {stopRequested && <Tag color="red">{text('连续 NG 停机请求', 'Consecutive NG stop requested')}</Tag>}
      {maxConsecutiveNg > 0 && <span className="production-muted">
        {text('最大连续 NG', 'Max consecutive NG')} {maxConsecutiveNg}
      </span>}
      {consecutiveError > 0 && <span className="production-muted">
        {text('连续异常', 'Consecutive errors')} {consecutiveError}
      </span>}
      {stopReason && stopRequested && <span className="production-muted">{stopReason}</span>}
    </div>}
    {defects.length > 0 && <div className="production-stat-foot">
      <span>{text('连续同类型缺陷', 'Consecutive defect types')}</span>
      {defects.slice(0, 4).map((defect) => <span key={defect.defectType}>
        {defect.defectType} × {defect.count}
      </span>)}
    </div>}
    {lastRecovery && <div className="production-stat-foot">
      <span>{text('连续 NG 已恢复', 'Consecutive NG recovered')} {lastRecovery.previousConsecutiveNg}
        {text(' 件', ' parts')} · {formatTime(lastRecovery.recoveredAt, dateLocale)}</span>
    </div>}
    <div className="production-stat-foot">
      <span>{text('OK', 'OK')} {status.okCount}</span>
      <span>{text('NG', 'NG')} {status.ngCount}</span>
      <span>{text('待复核', 'Review')} {status.reviewCount ?? 0}</span>
      <span>{text('异常', 'Errors')} {status.errorCount}</span>
      <span>{text('执行连续失败', 'Consecutive failures')} {status.consecutiveFailures}</span>
      <span>{text('最近 NG', 'Last NG')} {formatTime(lastNgAt, dateLocale)}</span>
      <span>{text('最近 OK', 'Last OK')} {formatTime(lastOkAt, dateLocale)}</span>
    </div>
  </section>;
}
