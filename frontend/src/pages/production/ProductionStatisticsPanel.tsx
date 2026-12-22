import { useI18n } from '../../i18n/provider';
import { yieldPercent, type OperatorConsoleSnapshot } from './productionConsole';

function percentage(value: number | null): string {
  return value === null ? '—' : `${value.toFixed(1)}%`;
}

export function ProductionStatisticsPanel({ snapshot }: { snapshot: OperatorConsoleSnapshot }) {
  const { lang, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const { status } = snapshot;
  const yieldValue = yieldPercent(status);
  const cycle = status.lastCycleAt ? status.lastDurationMs : null;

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
      <div className="production-stat" data-tone={snapshot.consecutiveNg > 0 ? 'danger' : undefined}>
        <span>{text('连续不良', 'Consecutive NG')}</span>
        <strong>{snapshot.consecutiveNg}</strong>
        <small>{text('件', 'parts')}</small>
      </div>
    </div>
    <div className="production-stat-foot">
      <span>{text('OK', 'OK')} {status.okCount}</span>
      <span>{text('NG', 'NG')} {status.ngCount}</span>
      <span>{text('异常', 'Errors')} {status.errorCount}</span>
      <span>{text('执行连续失败', 'Consecutive failures')} {status.consecutiveFailures}</span>
    </div>
  </section>;
}