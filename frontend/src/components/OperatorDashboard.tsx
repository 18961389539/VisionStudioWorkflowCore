import { lazy, Suspense, useCallback, useEffect, useState } from 'react';
import { Alert, Button } from 'antd';
import type { ContractDto, ProductionRuntimeStatus } from '../domain/types';
import { apiFetch, readJsonResponse } from '../services/apiClient';
import { production } from '../services/endpoints';
import type { Lang } from '../i18n';
import { useI18n } from '../i18n/provider';
import { alarmText } from '../domain/alarmText';
import { useCriticalAlarmSound } from '../hooks/useCriticalAlarmSound';
import { productionDemoEnabled } from '../domain/productionDemoData';
import { DispositionBadge } from './DispositionBadge';
const OperatorInspectionPreview = lazy(() => import('./OperatorInspectionPreview'));
const GUIDE_STORAGE_KEY = 'visionstudio.operator.guide.dismissed';

export type Layout = ContractDto<'OperatorLayout'>;
export type Widget = ContractDto<'OperatorWidget'>;
// 与后端 OperatorLayout.Default 保持一致（后端才是默认值的真相源，这里只做读取失败时的兜底）
const defaultLayout: Layout = { title: null, widgets: ['Result', 'Counts', 'Timing', 'Alarms'] };
const demoLayout: Layout = { title: null, widgets: ['Result', 'Counts', 'Timing', 'Alarms', 'Preview'] };
const textOf = (zh: string, en: string): { zh: string; en: string } => ({ zh, en });
export const widgetLabels: Record<Widget, { zh: string; en: string }> = {
  Result: textOf('最近判定', 'Latest result'),
  Counts: textOf('产量与良率', 'Counts and yield'),
  Timing: textOf('检测节拍', 'Cycle time'),
  Alarms: textOf('活动告警', 'Active alarms'),
  Preview: textOf('最近检验留图', 'Latest inspection image')
};
export const widgetLabel = (widget: Widget, lang: Lang) => widgetLabels[widget][lang];

export function isLayout(value: unknown): value is Layout {
  if (typeof value !== 'object' || value === null) return false;
  const layout = value as Partial<Layout>;
  return (layout.title === null || typeof layout.title === 'string')
    && Array.isArray(layout.widgets) && layout.widgets.length > 0
    && layout.widgets.every((widget) => Object.hasOwn(widgetLabels, widget))
    && new Set(layout.widgets).size === layout.widgets.length;
}

export function useOperatorLayout(jobId?: string, lang: Lang = 'zh') {
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [snapshot, setSnapshot] = useState<{ layout: Layout; revision: string }>();
  const [error, setError] = useState<string>();
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (!jobId) return;
    const controller = new AbortController();
    const timeout = window.setTimeout(() => {
      setError(text('操作员布局读取超时', 'Operator layout read timed out'));
      controller.abort();
    }, 5_000);
    setSnapshot(undefined);
    setError(undefined);
    void (async () => {
      try {
        const response = await apiFetch(production.operatorLayout(jobId), { signal: controller.signal });
        const layout: unknown = await readJsonResponse(response, { errorLabel: text('操作员布局读取失败', 'Failed to read operator layout') });
        const revision = response.headers.get('ETag');
        if (!revision || !isLayout(layout)) throw new Error(text('操作员布局响应无效', 'Invalid operator layout response'));
        if (!controller.signal.aborted) setSnapshot({ layout, revision });
      } catch (reason) {
        if (!controller.signal.aborted) setError(reason instanceof Error ? reason.message : text('操作员布局读取失败', 'Failed to read operator layout'));
      } finally { window.clearTimeout(timeout); }
    })();
    return () => { window.clearTimeout(timeout); controller.abort(); };
  }, [jobId, attempt, lang, text]);
  return { snapshot, error, reload: () => setAttempt((value) => value + 1) };
}

type DashboardProps = {
  jobId?: string;
  stationId?: string;
  status?: ProductionRuntimeStatus;
  statusFresh: boolean;
  alarmSummary?: ContractDto<'AlarmSummary'>;
  alarmFresh: boolean;
  onEdit?: () => void;
  /** 车间大屏形态：布局与字号由 `.is-kiosk` 样式接管，组件本身只负责打标。 */
  kiosk?: boolean;
  /** 最后一次成功读取生产状态的时间；过期时用来回答"这些数字是几点钟的"。 */
  lastUpdatedAt?: Date;
};

export function OperatorDashboard({ jobId, stationId, status, statusFresh, alarmSummary, alarmFresh, onEdit, kiosk = false, lastUpdatedAt }: DashboardProps) {
  const { lang, dateLocale, localizeStatus } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const copy = alarmText(lang);
  const { snapshot, error, reload } = useOperatorLayout(jobId, lang);
  // 只在告警统计新鲜时跟踪严重告警数量：过期数据不补响，也不因重新连上而误响。
  const alarmSound = useCriticalAlarmSound(alarmFresh ? alarmSummary?.criticalCount : undefined);
  const simulation = productionDemoEnabled && !jobId;
  const layout = snapshot?.layout ?? (simulation ? demoLayout : defaultLayout);
  // status 是最后一次成功读取的值（失败不会清空它）。过期时保留数字并明示"这是几点钟的数据"，
  // 而不是把它们抹成 —：车间里一条破折号会被读成"今天零产量"，比显示旧值危险得多。
  const live = status;
  const stale = Boolean(status) && !statusFresh;
  const counts = (live?.okCount ?? 0) + (live?.ngCount ?? 0);
  const lastDisposition = localizeStatus(live?.lastDisposition);
  const previousSession = live && !live.productionLocked && live.cycleCount > 0;
  // 告警卡：数量之外还要回答"是哪一条、多严重"。统计未更新时不给严重级颜色，
  // 否则上一轮的红色边框会继续冒充"当前有严重告警"。
  const alarmActive = alarmFresh ? alarmSummary?.activeCount ?? 0 : undefined;
  const alarmCritical = alarmFresh ? alarmSummary?.criticalCount ?? 0 : 0;
  const alarmPending = alarmFresh ? alarmSummary?.pendingCount ?? 0 : 0;
  const alarmSeverity = alarmActive === undefined ? undefined
    : alarmCritical > 0 ? 'critical' : alarmActive > 0 ? 'warning' : undefined;
  const title = layout.title ?? (simulation
    ? text('操作员工作台 · 仿真', 'Operator workstation · demo')
    : text('操作员工作台', 'Operator workstation'));
  const guideOpenInit = (() => {
    try { return window.localStorage.getItem(GUIDE_STORAGE_KEY) !== '1'; } catch { return true; }
  })();
  const [guideOpen, setGuideOpen] = useState(guideOpenInit);
  const dismissGuide = () => {
    setGuideOpen(false);
    try { window.localStorage.setItem(GUIDE_STORAGE_KEY, '1'); } catch { /* 忽略存储失败 */ }
  };
  return <section className="operator-dashboard" data-testid="operator-dashboard" aria-label={title} data-kiosk={kiosk || undefined}
    data-stale={stale || undefined}>
    <div className="workstation-heading">
      <h2 data-testid="operator-dashboard-title">{title}</h2>
      {onEdit && <Button data-testid="operator-configure-layout-btn" onClick={onEdit}>{text('配置操作员界面', 'Configure operator screen')}</Button>}
    </div>
    {guideOpen && <div className="operator-guide" role="note" aria-label={text('操作员首日引导', 'Operator first-day guide')}>
      <div className="operator-guide-head">
        <strong>{text('首次使用：三步看懂工作台', 'First time: three steps')}</strong>
        <Button size="small" type="text" onClick={dismissGuide}>{text('不再提示', "Don't show again")}</Button>
      </div>
      <ol>
        <li>{text('正常状态：判定合格、没有活动告警，产量和节拍在更新。', 'Normal: disposition passes, no active alarms, counts and cycle time update.')}</li>
        <li>{text('异常状态：告警卡出现「待确认/严重」；确认告警不等于故障已恢复。', 'Abnormal: Pending/Critical appears; acknowledging is not recovery.')}</li>
        <li>{text('需要帮助时呼叫工程师；下班前在交接条记录未确认告警和遗留事项。', 'Call an engineer when needed; record unacknowledged alarms and handover notes.')}</li>
      </ol>
    </div>}
    {stale && <Alert data-testid="operator-dashboard-stale-alert" type="error" showIcon
      title={<span style={kiosk ? { fontSize: 'clamp(16px, 2vmin, 34px)' } : undefined}>{text('数据已过期', 'Data is stale')}</span>}
      description={<span style={kiosk ? { fontSize: 'clamp(14px, 1.7vmin, 28px)' } : undefined}>
        {text(
          `数字为 ${lastUpdatedAt ? lastUpdatedAt.toLocaleTimeString(dateLocale) : '未知时间'} 的最后一次读取值，不是实时值`,
          `Values are the last reading at ${lastUpdatedAt ? lastUpdatedAt.toLocaleTimeString(dateLocale) : 'an unknown time'}, not live data.`
        )}
      </span>} />}
    {/* kiosk 是车间大屏：布局读取失败时静默回落默认布局，不把技术性错误挂到操作员面前。 */}
    {error && !kiosk && <Alert type="warning" showIcon title={text('当前使用默认布局', 'Using the default layout')} description={error}
      action={<Button size="small" onClick={reload}>{text('重新加载', 'Reload')}</Button>} />}
    {previousSession && <div className="station-secondary">{text('判定、产量和节拍来自上次生产会话。', 'Result, counts, and cycle time are from the previous production session.')}</div>}
    {/* 过期时整体降饱和：数字仍是"最后一次读数"，不是当前值 */}
    <div className="operator-widgets" style={stale ? { opacity: .6 } : undefined}>
      {layout.widgets.map((widget) => <section className={widget === 'Preview' ? 'operator-widget operator-preview-widget' : 'operator-widget'} key={widget}
        data-widget={widget} data-severity={widget === 'Alarms' ? alarmSeverity : undefined} aria-label={widgetLabel(widget, lang)}>
        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', gap: 8 }}>
          <h3>{widgetLabel(widget, lang)}</h3>
          {widget === 'Alarms' && <Button size="small" type="text" aria-pressed={alarmSound.enabled}
            title={copy.soundHint} onClick={alarmSound.toggle}
            style={{ flex: 'none', paddingInline: 4, fontSize: 12, color: 'var(--vs-text-3)' }}>
            {alarmSound.enabled ? copy.soundOn : copy.soundOff}
          </Button>}
        </div>
        {widget === 'Result' && (
          <div style={{ display: 'grid', gap: 6 }}>
            <strong data-result={live?.lastDisposition}>{lastDisposition ?? '—'}</strong>
            <div><DispositionBadge disposition={live?.lastDisposition} /></div>
          </div>
        )}
        {widget === 'Counts' && <>
          <strong>{live ? live.cycleCount.toLocaleString(dateLocale) : '—'} <small>{text('周期', 'cycles')}</small></strong>
          <span>{text('合格', 'Pass')} {live?.okCount ?? '—'}　{text('不合格', 'Fail')} {live?.ngCount ?? '—'}</span>
          <span title={text('合格数 ÷（合格数 + 不合格数）', 'Pass count ÷ (pass + fail)')}>{text('判定良率', 'Yield')} {live && counts > 0 ? new Intl.NumberFormat(dateLocale, { style: 'percent', maximumFractionDigits: 1 }).format(live.okCount / counts) : '—'}</span>
        </>}
        {widget === 'Timing' && <>
          <strong>{live?.lastCycleAt ? live.lastDurationMs.toFixed(1) : '—'} <small>{text('毫秒', 'ms')}</small></strong>
          <span>{live?.lastCycleAt ? new Date(live.lastCycleAt).toLocaleTimeString(dateLocale) : text('暂无已完成周期', 'No completed cycle yet')}</span>
        </>}
        {widget === 'Preview' && <Suspense fallback={<span role="status">{text('正在加载检验留图…', 'Loading inspection image…')}</span>}>
          <OperatorInspectionPreview status={live} simulation={simulation} stationId={stationId} />
        </Suspense>}
        {widget === 'Alarms' && <>
          <strong>
            <span aria-hidden="true">
              {alarmSeverity === 'critical' ? '⚠ [P1] ' : alarmSeverity === 'warning' ? '! [P3] ' : '✓ '}
            </span>
            {alarmActive ?? '—'} <small>{text('条活动告警', 'active alarms')}</small>
          </strong>
          {alarmActive !== undefined && (
            <span style={{ fontSize: 12, fontWeight: 600 }}>
              {alarmActive === 0
                ? text('级别：正常', 'Level: Normal')
                : alarmCritical > 0
                  ? text('级别：严重 (P1)', 'Level: Critical (P1)')
                  : text('级别：警告 (P3)', 'Level: Warning (P3)')}
            </span>
          )}
          <span>{alarmActive === undefined ? text('告警统计未确认', 'Alarm counts unconfirmed')
            : alarmActive === 0 ? text('无活动告警', 'No active alarms')
              : `${text('待确认', 'Pending')} ${alarmPending}${alarmCritical > 0 ? ` · ${text('严重', 'critical')} ${alarmCritical}` : ''}`}</span>
          {/* 车间里“3 条活动告警”没有意义：要知道是哪一条才谈得上处置 */}
          {alarmSummary?.latestActiveMessage && <span className="operator-alarm-latest" title={alarmSummary.latestActiveMessage}>
            {alarmSummary.latestActiveMessage}
          </span>}
        </>}
      </section>)}
    </div>
  </section>;
}
