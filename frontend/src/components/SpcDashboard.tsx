/**
 * SPC 看板（2026-11-23）。
 *
 * 数据源是结果记录表（`spc/datasets` → `spc/series`），后端完成
 * 控制限、Western Electric 规则与过程能力计算；这里只负责选数据、呈现与刷新。
 * 同一个组件既作为编辑器抽屉面板，也作为 `?view=spc` 独立页面（embedded）。
 */
import { useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Drawer, Empty, InputNumber, Select, Space, Spin, Statistic, Table, Tag, Typography } from 'antd';
import type { SpcAnalysis, SpcDatasetSummary } from '../domain/types';
import { apiJson, isAbortError } from '../services/apiClient';
import { spc } from '../services/endpoints';
import { STORAGE_KEYS, readStoredJson, writeStoredJson } from '../services/storage';
import { useI18n } from '../i18n/provider';
import type { MessageKey } from '../i18n';
import SpcChart from './SpcChart';

type Props = { open: boolean; onClose: () => void; embedded?: boolean };

type ChartType = 'auto' | 'individuals' | 'xbarR' | 'xbarS';
type Grouping = 'sequential' | 'record';
type WindowKey = '1d' | '7d' | '30d' | 'all';

type DatasetSpcPref = {
  chartType: ChartType;
  subgroupSize: number;
  grouping: Grouping;
  windowKey: WindowKey;
  lsl: number | null;
  usl: number | null;
};

const WINDOW_HOURS: Record<WindowKey, number | null> = { '1d': 24, '7d': 24 * 7, '30d': 24 * 30, all: null };
const RULE_KEYS: Record<string, MessageKey> = {
  rule1: 'spc.rule.rule1',
  rule2: 'spc.rule.rule2',
  rule3: 'spc.rule.rule3',
  rule4: 'spc.rule.rule4'
};
const RULE_COLORS: Record<string, string> = { rule1: 'red', rule2: 'orange', rule3: 'gold', rule4: 'blue' };

function formatNumber(value: number | null | undefined, digits = 3): string {
  if (typeof value !== 'number' || !Number.isFinite(value)) return '—';
  if (Number.isInteger(value)) return String(value);
  return value.toFixed(digits);
}

function capabilityColor(value: number | null | undefined): string | undefined {
  if (typeof value !== 'number' || !Number.isFinite(value)) return undefined;
  if (value >= 1.33) return 'var(--vs-status-success)';
  if (value >= 1.0) return 'var(--vs-warn)';
  return 'var(--vs-text-danger)';
}

export default function SpcDashboard({ open, onClose, embedded = false }: Props) {
  const { lang, t, dateLocale } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const initialQuery = typeof window !== 'undefined' ? new URLSearchParams(window.location.search) : undefined;
  const initialDatasetParam = embedded ? initialQuery?.get('dataset') ?? undefined : undefined;
  const initialWindowParam = embedded ? initialQuery?.get('window') : null;
  const initialChartParam = embedded ? initialQuery?.get('chartType') : null;

  const [prefsMap, setPrefsMap] = useState<Record<string, DatasetSpcPref>>(() =>
    readStoredJson<Record<string, DatasetSpcPref>>(
      STORAGE_KEYS.spcPreferences,
      (v) => (v && typeof v === 'object' && !Array.isArray(v) ? v as Record<string, DatasetSpcPref> : undefined),
      {}
    )
  );
  const [datasets, setDatasets] = useState<SpcDatasetSummary[]>([]);
  const [datasetsLoading, setDatasetsLoading] = useState(false);
  const [datasetsError, setDatasetsError] = useState<string>();
  const [dataset, setDataset] = useState<string | undefined>(initialDatasetParam);
  const [chartType, setChartType] = useState<ChartType>(
    initialChartParam && ['auto', 'individuals', 'xbarR', 'xbarS'].includes(initialChartParam) ? initialChartParam as ChartType : 'auto'
  );
  const [subgroupSize, setSubgroupSize] = useState(5);
  const [grouping, setGrouping] = useState<Grouping>('sequential');
  const [windowKey, setWindowKey] = useState<WindowKey>(
    initialWindowParam && ['1d', '7d', '30d', 'all'].includes(initialWindowParam) ? initialWindowParam as WindowKey : '7d'
  );
  const [lsl, setLsl] = useState<number | null>(null);
  const [usl, setUsl] = useState<number | null>(null);
  const [appliedSpecs, setAppliedSpecs] = useState<{ lsl: number | null; usl: number | null }>({ lsl: null, usl: null });
  const [autoRefreshMs, setAutoRefreshMs] = useState<number>(0);
  const [ruleFilter, setRuleFilter] = useState<string>('all');
  const [analysis, setAnalysis] = useState<SpcAnalysis>();
  const [analysisLoading, setAnalysisLoading] = useState(false);
  const [analysisError, setAnalysisError] = useState<string>();
  const [lastUpdatedAt, setLastUpdatedAt] = useState<Date>();
  const [refreshNonce, setRefreshNonce] = useState(0);
  const loadedPrefDatasetRef = useRef<string | undefined>(undefined);

  const specRangeInvalid = lsl !== null && usl !== null && lsl >= usl;

  useEffect(() => {
    const timer = window.setTimeout(() => {
      setAppliedSpecs({ lsl, usl });
    }, 350);
    return () => window.clearTimeout(timer);
  }, [lsl, usl]);

  useEffect(() => {
    if (!open || !dataset || loadedPrefDatasetRef.current === dataset) return;
    loadedPrefDatasetRef.current = dataset;
    const saved = prefsMap[dataset];
    if (!saved) return;
    setChartType(saved.chartType ?? 'auto');
    setSubgroupSize(typeof saved.subgroupSize === 'number' ? saved.subgroupSize : 5);
    setGrouping(saved.grouping ?? 'sequential');
    setWindowKey(saved.windowKey ?? '7d');
    setLsl(saved.lsl ?? null);
    setUsl(saved.usl ?? null);
    setAppliedSpecs({ lsl: saved.lsl ?? null, usl: saved.usl ?? null });
  }, [open, dataset, prefsMap]);

  useEffect(() => {
    if (!dataset) return;
    setPrefsMap((prev) => {
      const next: Record<string, DatasetSpcPref> = {
        ...prev,
        [dataset]: { chartType, subgroupSize, grouping, windowKey, lsl, usl },
      };
      writeStoredJson(STORAGE_KEYS.spcPreferences, next);
      return next;
    });
  }, [dataset, chartType, subgroupSize, grouping, windowKey, lsl, usl]);

  useEffect(() => {
    if (!embedded || !open || typeof window === 'undefined') return;
    const params = new URLSearchParams(window.location.search);
    if (dataset) params.set('dataset', dataset);
    params.set('window', windowKey);
    params.set('chartType', chartType);
    const nextUrl = `${window.location.pathname}?${params.toString()}${window.location.hash}`;
    if (`${window.location.pathname}${window.location.search}${window.location.hash}` !== nextUrl) {
      window.history.replaceState(null, '', nextUrl);
    }
  }, [embedded, open, dataset, windowKey, chartType]);

  useEffect(() => {
    if (!open || autoRefreshMs <= 0) return;
    const timer = window.setInterval(() => setRefreshNonce((value) => value + 1), autoRefreshMs);
    return () => window.clearInterval(timer);
  }, [open, autoRefreshMs]);

  useEffect(() => {
    if (!open) return;
    const controller = new AbortController();
    setDatasetsLoading(true);
    setDatasetsError(undefined);
    apiJson<SpcDatasetSummary[]>(spc.datasets, { signal: controller.signal, errorLabel: t('spc.error.datasets') })
      .then((list) => {
        if (controller.signal.aborted) return;
        setDatasets(list);
        setDataset((current) => current && list.some((item) => item.dataset === current) ? current : list[0]?.dataset);
      })
      .catch((error: unknown) => {
        if (!isAbortError(error)) setDatasetsError(error instanceof Error ? error.message : t('spc.error.datasets'));
      })
      .finally(() => { if (!controller.signal.aborted) setDatasetsLoading(false); });
    return () => controller.abort();
  }, [open, refreshNonce, t]);

  useEffect(() => {
    if (!open || !dataset) { setAnalysis(undefined); setAnalysisError(undefined); return; }
    if (appliedSpecs.lsl !== null && appliedSpecs.usl !== null && appliedSpecs.lsl >= appliedSpecs.usl) {
      return;
    }
    const controller = new AbortController();
    const query = new URLSearchParams({ dataset, grouping, subgroupSize: String(subgroupSize), limit: '5000' });
    if (chartType !== 'auto') query.set('chartType', chartType);
    const hours = WINDOW_HOURS[windowKey];
    if (hours !== null) query.set('from', new Date(Date.now() - hours * 3_600_000).toISOString());
    if (appliedSpecs.lsl !== null) query.set('lsl', String(appliedSpecs.lsl));
    if (appliedSpecs.usl !== null) query.set('usl', String(appliedSpecs.usl));
    setAnalysisLoading(true);
    setAnalysisError(undefined);
    apiJson<SpcAnalysis>(spc.series(query.toString()), { signal: controller.signal, errorLabel: t('spc.error.analysis') })
      .then((result) => {
        if (!controller.signal.aborted) {
          setAnalysis(result);
          setLastUpdatedAt(new Date());
        }
      })
      .catch((error: unknown) => {
        if (!isAbortError(error)) setAnalysisError(error instanceof Error ? error.message : t('spc.error.analysis'));
      })
      .finally(() => { if (!controller.signal.aborted) setAnalysisLoading(false); });
    return () => controller.abort();
  }, [open, dataset, chartType, subgroupSize, grouping, windowKey, appliedSpecs, refreshNonce, t]);

  const changeChartType = (value: ChartType) => {
    setChartType(value);
    if (value === 'individuals') setSubgroupSize(1);
    else if ((value === 'xbarR' || value === 'xbarS') && subgroupSize < 2) setSubgroupSize(5);
  };

  const violations = useMemo(() => {
    if (!analysis) return [];
    const charts = analysis.secondaryChart ? [analysis.primaryChart, analysis.secondaryChart] : [analysis.primaryChart];
    return charts.flatMap((chart) => chart.violations.map((violation) => ({
      key: `${chart.kind}-${violation.rule}-${violation.startIndex}-${violation.endIndex}`,
      chart: chart.label,
      rule: violation.rule,
      startIndex: violation.startIndex,
      endIndex: violation.endIndex,
      description: violation.description
    })));
  }, [analysis]);
  const filteredViolations = useMemo(
    () => (ruleFilter === 'all' ? violations : violations.filter((v) => v.rule === ruleFilter)),
    [violations, ruleFilter]
  );

  const exportCsv = () => {
    if (!analysis) return;
    const escape = (val: string) => (/[",\n\r]/.test(val) ? `"${val.replace(/"/g, '""')}"` : val);
    const lines = [
      ['dataset', 'chartType', 'samplesUsed', 'subgroupCount', 'mean', 'withinSigma', 'cp', 'cpk'].join(','),
      [
        analysis.dataset,
        analysis.chartType,
        analysis.samplesUsed,
        analysis.subgroupCount,
        formatNumber(analysis.mean),
        formatNumber(analysis.capability?.withinSigma),
        formatNumber(analysis.capability?.cp),
        formatNumber(analysis.capability?.cpk),
      ].map((cell) => escape(String(cell))).join(','),
      '',
      ['pointIndex', 'timestamp', 'value', 'beyondLimits'].join(','),
      ...analysis.primaryChart.points.map((pt) => [pt.index + 1, pt.timestamp ?? '', pt.value, pt.beyondLimits ? 'true' : 'false'].map((c) => escape(String(c))).join(',')),
    ];
    const blob = new Blob([`\uFEFF${lines.join('\r\n')}`], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `spc-${analysis.dataset}-${new Date().toISOString().slice(0, 10)}.csv`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  };

  const navigateView = (viewName: string) => {
    const nextUrl = `${window.location.pathname}?view=${encodeURIComponent(viewName)}`;
    window.history.pushState(null, '', nextUrl);
    window.dispatchEvent(new PopStateEvent('popstate'));
  };

  const datasetOptions = datasets.map((item) => ({
    value: item.dataset,
    label: `${item.dataset} · ${t('spc.dataset.records', { count: item.recordCount })}`
  }));

  const refresh = () => setRefreshNonce((value) => value + 1);

  const controls = <div className="spc-controls">
    <label className="spc-control">
      <span>{t('spc.dataset')}</span>
      <Select showSearch style={{ width: 230 }} value={dataset} options={datasetOptions} loading={datasetsLoading}
        placeholder={t('spc.dataset')} onChange={setDataset}
        filterOption={(input, option) => String(option?.value ?? '').toLowerCase().includes(input.toLowerCase())} />
    </label>
    <label className="spc-control">
      <span>{t('spc.chartType')}</span>
      <Select<ChartType> style={{ width: 190 }} value={chartType} onChange={changeChartType} options={[
        { value: 'auto', label: t('spc.chartType.auto') },
        { value: 'individuals', label: t('spc.chartType.individuals') },
        { value: 'xbarR', label: t('spc.chartType.xbarR') },
        { value: 'xbarS', label: t('spc.chartType.xbarS') }
      ]} />
    </label>
    <label className="spc-control">
      <span>{t('spc.subgroupSize')}</span>
      <InputNumber style={{ width: 110 }} min={1} max={25} precision={0} value={subgroupSize}
        disabled={chartType === 'individuals'} onChange={(value) => setSubgroupSize(typeof value === 'number' ? value : 1)} />
    </label>
    <label className="spc-control">
      <span>{t('spc.grouping')}</span>
      <Select<Grouping> style={{ width: 190 }} value={grouping} onChange={setGrouping} options={[
        { value: 'sequential', label: t('spc.grouping.sequential') },
        { value: 'record', label: t('spc.grouping.record') }
      ]} />
    </label>
    <label className="spc-control">
      <span>{t('spc.window')}</span>
      <Select<WindowKey> style={{ width: 130 }} value={windowKey} onChange={setWindowKey} options={[
        { value: '1d', label: t('spc.window.1d') },
        { value: '7d', label: t('spc.window.7d') },
        { value: '30d', label: t('spc.window.30d') },
        { value: 'all', label: t('spc.window.all') }
      ]} />
    </label>
    <label className="spc-control">
      <span>{t('spc.lsl')}</span>
      <InputNumber style={{ width: 140 }} value={lsl} status={specRangeInvalid ? 'error' : undefined} placeholder="LSL" onChange={(value) => setLsl(typeof value === 'number' ? value : null)} />
    </label>
    <label className="spc-control">
      <span>{t('spc.usl')}</span>
      <InputNumber style={{ width: 140 }} value={usl} status={specRangeInvalid ? 'error' : undefined} placeholder="USL" onChange={(value) => setUsl(typeof value === 'number' ? value : null)} />
    </label>
    <label className="spc-control">
      <span>{text('自动刷新', 'Auto refresh')}</span>
      <Select<number> style={{ width: 110 }} value={autoRefreshMs} onChange={setAutoRefreshMs} options={[
        { value: 0, label: text('关闭', 'Off') },
        { value: 30_000, label: '30 s' },
        { value: 60_000, label: '1 min' },
        { value: 300_000, label: '5 min' },
      ]} />
    </label>
    <Button onClick={refresh} loading={datasetsLoading || analysisLoading}>{t('spc.refresh')}</Button>
    <Button disabled={!analysis} onClick={exportCsv}>{text('导出 CSV', 'Export CSV')}</Button>
    {lastUpdatedAt && <Typography.Text type="secondary" style={{ alignSelf: 'center', fontSize: 12 }}>
      {text(`更新于 ${lastUpdatedAt.toLocaleTimeString(dateLocale)}`, `Updated ${lastUpdatedAt.toLocaleTimeString(dateLocale)}`)}
    </Typography.Text>}
  </div>;

  const notes = analysis?.warnings.length
    ? <Alert type="warning" showIcon title={t('spc.warnings')}
        description={<ul className="spc-warning-list">{analysis.warnings.map((warning) => <li key={warning}>{warning}</li>)}</ul>} />
    : null;

  const result = analysis && <>
    <div className="spc-stat-grid">
      <Statistic title={t('spc.stat.samples')} value={analysis.samplesUsed} />
      <Statistic title={t('spc.stat.subgroups')} value={analysis.subgroupCount} />
      <Statistic title={t('spc.stat.mean')} value={formatNumber(analysis.mean)} />
      <Statistic title={t('spc.stat.sigmaWithin')} value={formatNumber(analysis.capability?.withinSigma)} />
      <Statistic title={t('spc.stat.cp')} value={formatNumber(analysis.capability?.cp)} styles={{ content: { color: capabilityColor(analysis.capability?.cp) } }} />
      <Statistic title={t('spc.stat.cpk')} value={formatNumber(analysis.capability?.cpk)} styles={{ content: { color: capabilityColor(analysis.capability?.cpk) } }} />
      <Statistic title={t('spc.stat.violations')} value={violations.length} />
    </div>
    {analysis.truncated && <Alert type="info" showIcon title={t('spc.truncated')} />}
    <div className="spc-chart-grid">
      <section className="spc-chart-card">
        <Typography.Title level={5} style={{ margin: 0 }}>{t('spc.chart.primary')} · {analysis.primaryChart.label}</Typography.Title>
        <SpcChart chart={analysis.primaryChart} label={analysis.primaryChart.label} locale={dateLocale} emptyText={t('spc.empty')}
          specLimits={{ lsl: analysis.lowerSpecificationLimit, usl: analysis.upperSpecificationLimit }} />
        <div className="spc-legend">
          <span><i className="spc-legend-swatch swatch-center" />{t('spc.legend.center')}</span>
          <span><i className="spc-legend-swatch swatch-limit" />UCL / LCL</span>
          {(analysis.lowerSpecificationLimit !== null || analysis.upperSpecificationLimit !== null) &&
            <span><i className="spc-legend-swatch swatch-spec" />{t('spc.legend.spec')}</span>}
          <span><i className="spc-legend-swatch swatch-violation" />{t('spc.legend.violation')}</span>
          <span><i className="spc-legend-swatch swatch-beyond" />{t('spc.legend.outOfLimits')}</span>
        </div>
        {analysis.primaryChart.points.length > 0 && analysis.primaryChart.upperControlLimit === null &&
          <Typography.Text type="secondary">{t('spc.chart.noLimits')}</Typography.Text>}
      </section>
      {analysis.secondaryChart && <section className="spc-chart-card">
        <Typography.Title level={5} style={{ margin: 0 }}>{t('spc.chart.secondary')} · {analysis.secondaryChart.label}</Typography.Title>
        <SpcChart chart={analysis.secondaryChart} label={analysis.secondaryChart.label} locale={dateLocale} emptyText={t('spc.empty')} />
        <div className="spc-legend">
          <span><i className="spc-legend-swatch swatch-center" />{t('spc.legend.center')}</span>
          <span><i className="spc-legend-swatch swatch-limit" />UCL / LCL</span>
          <span><i className="spc-legend-swatch swatch-violation" />{t('spc.legend.violation')}</span>
        </div>
      </section>}
    </div>
    <div>
      <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', justifyContent: 'space-between', gap: 8, margin: '4px 0 8px' }}>
        <Typography.Title level={5} style={{ margin: 0 }}>{t('spc.violations.title')}</Typography.Title>
        {violations.length > 0 && (
          <Select size="small" style={{ width: 180 }} value={ruleFilter} onChange={setRuleFilter} options={[
            { value: 'all', label: text(`全部规则 (${violations.length})`, `All rules (${violations.length})`) },
            ...Object.keys(RULE_KEYS).map((key) => ({ value: key, label: t(RULE_KEYS[key]) })),
          ]} />
        )}
      </div>
      {violations.length === 0
        ? <Typography.Text type="secondary">{t('spc.violations.none')}</Typography.Text>
        : <Table size="small" rowKey="key" dataSource={filteredViolations} pagination={{ pageSize: 10, hideOnSinglePage: true }} columns={[
            { title: t('spc.violations.chart'), dataIndex: 'chart', width: 170 },
            { title: t('spc.violations.rule'), dataIndex: 'rule', width: 230, render: (rule: string) =>
              <Tag color={RULE_COLORS[rule] ?? 'default'}>{RULE_KEYS[rule] ? t(RULE_KEYS[rule]) : rule}</Tag> },
            { title: t('spc.violations.range'), width: 120, render: (_: unknown, row: { startIndex: number; endIndex: number }) =>
              `#${row.startIndex + 1} – #${row.endIndex + 1}` },
            { title: t('spc.violations.description'), dataIndex: 'description' }
          ]} />}
    </div>
    {(analysis.capability || analysis.lowerSpecificationLimit !== null || analysis.upperSpecificationLimit !== null) &&
      <Typography.Text type="secondary">{t('spc.capability.note')}</Typography.Text>}
    <Typography.Text type="secondary">
      {t('spc.quality', {
        read: analysis.recordsRead, used: analysis.recordsUsed, ignored: analysis.recordsIgnored,
        dropped: analysis.samplesDropped, nonFinite: analysis.nonFiniteSamples
      })}
    </Typography.Text>
  </>;

  const body = <Space orientation="vertical" size={12} style={{ width: '100%' }}>
    {datasetsError && <Alert type="error" showIcon title={t('spc.error.datasets')} description={datasetsError}
      action={<Button size="small" onClick={refresh}>{t('spc.refresh')}</Button>} />}
    {datasetOptions.length === 0 && !datasetsLoading && !datasetsError && <Empty description={t('spc.dataset.empty')} />}
    {datasetOptions.length > 0 && controls}
    {specRangeInvalid && <Alert type="warning" showIcon title={text('规格下限 (LSL) 必须小于规格上限 (USL)', 'Lower spec limit (LSL) must be less than upper spec limit (USL)')} />}
    {analysisError && <Alert type="error" showIcon title={t('spc.error.analysis')} description={analysisError} />}
    {analysisError && analysis && <Alert type="warning" showIcon title={text('当前图表为上次成功查询结果，尚未反映最新筛选条件。', 'Showing the last successful query; latest filter changes failed to load.')} />}
    {analysisLoading && !analysis && <div className="spc-loading"><Spin size="small" /> {t('spc.loading')}</div>}
    {notes}
    {analysis && (analysis.primaryChart.points.length === 0 ? <Empty description={t('spc.empty')} /> : result)}
    {!analysis && !analysisLoading && !analysisError && datasetOptions.length > 0 && <Empty description={t('spc.empty')} />}
  </Space>;

  if (embedded) return <section className="spc-page">
    <div className="spc-page-header">
      <div>
        <Typography.Title level={4} style={{ margin: 0 }}>{t('spc.title')}</Typography.Title>
        <div className="spc-page-subtitle">{t('spc.subtitle')}</div>
      </div>
      <Space>
        <Button onClick={() => navigateView('production')}>{text('生产运行界面', 'Production console')}</Button>
        <Button onClick={() => navigateView('metrology')}>{text('计量中心', 'Metrology')}</Button>
      </Space>
    </div>
    {body}
  </section>;

  return <Drawer open={open} onClose={onClose} width="min(1280px, 96vw)" title={t('spc.title')} destroyOnHidden>
    <div className="spc-page-subtitle" style={{ marginBottom: 12 }}>{t('spc.subtitle')}</div>
    {body}
  </Drawer>;
}