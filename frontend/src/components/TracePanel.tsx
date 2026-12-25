import { useCallback, useEffect, useMemo, useState } from 'react';
import { responseErrorMessage } from '../services/apiErrors';
import { Alert, Button, Checkbox, Drawer, Empty, Input, InputNumber, Popconfirm, Select, Segmented, Space, Statistic, Table, Tag, Typography, message } from 'antd';
import type { NodeRunReport, RunIntegrityReport, RunTraceRecord, TraceArchiveDescriptor } from '../domain/types';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import {
  DISPOSITION_OPTIONS, EXECUTION_STATUS_OPTIONS, TRACE_TIME_PRESETS,
  localDateTimeToIso, toLocalDateTimeInput, validateTraceFilter, type TraceFilterState, type TraceTimePreset,
} from '../domain/traceQuery';
import { useTraceQuery } from '../hooks/useTraceQuery';
import StoragePanel from './StoragePanel';
import ReplayDebuggerPanel from './ReplayDebuggerPanel';
import RunObservabilityPanel from './RunObservabilityPanel';
import TraceAnalysisPanel from './TraceAnalysisPanel';
import InvestigationPanel from './InvestigationPanel';
import { apiFetch, apiJson, readJsonResponse } from '../services/apiClient';
import { apiUrl, traces } from '../services/endpoints';

type Props = {
  open: boolean;
  onClose: () => void;
  /**
   * 从运行结果/错误横幅跳转过来时预置的运行 ID（2026-10-25）。
   * 打开即筛到这一次运行并选中它，省掉"记住 runId 再去筛选框粘贴"。
   */
  initialRunId?: string;
  /** 点击节点报告定位回画布（非阻塞 Drawer 打开时画布保持可见） */
  onSelectNode?: (nodeId: string) => void;
  onOpenFailureAnalysis?: () => void;
  onOpenValidation?: () => void;
};

const dispositionColor: Record<string, string> = { OK: 'green', NG: 'red', REVIEW: 'orange', ERROR: 'volcano' };
const executionColor: Record<string, string> = {
  Running: 'blue', Completed: 'green', Failed: 'red', Canceled: 'default', Unknown: 'default',
};

const DEFAULT_FILTER: TraceFilterState = { preset: 'today' };
const DEFAULT_PAGE = { current: 1, pageSize: 50 };

export default function TracePanel({ open, onClose, initialRunId, onSelectNode, onOpenFailureAnalysis, onOpenValidation }: Props) {
  const { lang, dateLocale } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  // applied 是真正发请求的筛选（离散控件即时生效；文本输入点“查询”或回车生效）。
  const [filter, setFilter] = useState<TraceFilterState>(DEFAULT_FILTER);
  const [appliedFilter, setAppliedFilter] = useState<TraceFilterState>(DEFAULT_FILTER);
  const [page, setPage] = useState(DEFAULT_PAGE);
  const [selectedId, setSelectedId] = useState<string>();
  const [selectedRecord, setSelectedRecord] = useState<RunTraceRecord>();
  const [storageOpen, setStorageOpen] = useState(false);
  const [replayOpen, setReplayOpen] = useState(false);
  const [replayNodeId, setReplayNodeId] = useState<string>();
  const [previewVersion, setPreviewVersion] = useState(0);
  const [onlyReplayable, setOnlyReplayable] = useState(false);
  const [redactExport, setRedactExport] = useState(false);
  const [exportBusy, setExportBusy] = useState<string>();
  const [runIntegrity, setRunIntegrity] = useState<Record<string, RunIntegrityReport>>({});
  const [messageApi, contextHolder] = message.useMessage();
  // 列表默认不携带逐节点报告（见 traceQuery.buildTraceParams），选中后再取详情；
  // 缓存按 runId 保存，翻页来回切换不会重复请求（2026-10-26 性能）。
  const [reportCache, setReportCache] = useState<Record<string, NodeRunReport[]>>({});
  const [reportLoading, setReportLoading] = useState(false);
  const [reportError, setReportError] = useState<string>();
  const [reportReloadTick, setReportReloadTick] = useState(0);

  const { data, stats, storage, error, warnings, loading, stale, rangeDescription, loadedAt, reload } = useTraceQuery(open, appliedFilter, page);
  const filterError = validateTraceFilter(filter);
  const presetLabel = (key: TraceTimePreset) => key === 'hour'
    ? text('最近一小时', 'Last hour')
    : key === 'today' ? text('今天', 'Today')
      : key === 'yesterday' ? text('昨天', 'Yesterday')
        : key === 'week' ? text('最近 7 天', 'Last 7 days')
          : text('自定义', 'Custom');

  // 选中记录缓存：翻页/刷新后明细不消失（分析不被分页打断）；
  // 新页里出现同一条记录时用新数据覆盖缓存。
  const selected = useMemo(
    () => data?.items.find((x) => x.runId === selectedId) ?? selectedRecord,
    [data, selectedId, selectedRecord],
  );

  // 跳转进来的运行 ID：筛到最近 7 天 + 该 ID 前缀，并直接选中（数据到达后由下方 effect 覆盖为完整记录）。
  useEffect(() => {
    if (!open || !initialRunId) return;
    const next: TraceFilterState = { preset: 'week', runIdPrefix: initialRunId };
    setFilter(next);
    setAppliedFilter(next);
    setPage(DEFAULT_PAGE);
    setSelectedId(initialRunId);
    setSelectedRecord(undefined);
  }, [open, initialRunId]);

  useEffect(() => {
    if (!data || !selectedId) return;
    const fresh = data.items.find((x) => x.runId === selectedId);
    if (fresh) setSelectedRecord(fresh);
  }, [data, selectedId]);

  const selectedRunId = selected?.runId;
  const selectedReportCount = selected?.nodeReports.length ?? 0;
  useEffect(() => {
    if (!open || !selectedRunId || selectedReportCount > 0) return;
    if (reportCache[selectedRunId]) return;
    let active = true;
    const controller = new AbortController();
    setReportLoading(true);
    setReportError(undefined);
    void apiJson<RunTraceRecord>(traces.detail(selectedRunId), {
      signal: controller.signal,
      errorLabel: text('运行详情加载失败', 'Failed to load run details'),
    })
      .then((detail) => {
        if (!active) return;
        setReportCache((current) => ({ ...current, [selectedRunId]: detail.nodeReports ?? [] }));
      })
      .catch((reason: unknown) => {
        if (!active || controller.signal.aborted) return;
        setReportError(reason instanceof Error ? reason.message : text('运行详情加载失败', 'Failed to load run details'));
      })
      .finally(() => { if (active) setReportLoading(false); });
    return () => { active = false; controller.abort(); };
  }, [open, selectedRunId, selectedReportCount, reportCache, reportReloadTick, text]);
  const selectedReports = selected
    ? (selected.nodeReports.length > 0 ? selected.nodeReports : reportCache[selected.runId] ?? [])
    : [];

  useEffect(() => {
    if (!data || selectedId) return;
    if (data.items.length) {
      setSelectedId(data.items[0].runId);
      setSelectedRecord(data.items[0]);
    }
  }, [data, selectedId]);

  const applyFilters = (next: TraceFilterState, nextPage = DEFAULT_PAGE) => {
    const validationError = validateTraceFilter(next);
    if (validationError) {
      void messageApi.error(validationError);
      return;
    }
    setFilter(next);
    setAppliedFilter(next);
    setPage(nextPage);
    reload();
  };

  const applyDiscrete = (patch: Partial<TraceFilterState>) => {
    const next = { ...filter, ...patch };
    applyFilters(next);
  };

  const resetFilters = () => applyFilters(DEFAULT_FILTER);

  const cleanup = async () => {
    const response = await apiFetch(apiUrl('storage/cleanup'), { method: 'POST' });
    if (!response.ok) return messageApi.error(await responseErrorMessage(response, text('清理失败', 'Cleanup failed')));
    const data = await readJsonResponse<{ changed?: number | string }>(response, { errorLabel: text('清理失败', 'Cleanup failed') });
    messageApi.success(text(`保留策略清理了 ${data?.changed ?? 0} 条记录 / 个文件`, `Retention policy removed ${data?.changed ?? 0} record(s) / file(s)`));
    reload();
  };

  const openReplay = (nodeId?: string) => {
    setReplayNodeId(nodeId);
    setReplayOpen(true);
  };

  const disposition = async (value: 'OK' | 'NG' | 'REVIEW') => {
    if (!selected) return;
    const prevDisposition = selected.disposition;
    const response = await apiFetch(traces.disposition(selected.runId), {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ disposition: value })
    });
    if (!response.ok) return messageApi.error(await responseErrorMessage(response, text('更新失败', 'Update failed')));
    setPreviewVersion((v) => v + 1);
    if (prevDisposition === 'NG' && value === 'OK' && onOpenFailureAnalysis) {
      messageApi.success(<span>
        {text(`运行记录 ${selected.runId.slice(0, 8)} → ${localizeStatus(value, lang)} · 已触发根因分析 `, `Run ${selected.runId.slice(0, 8)} → ${localizeStatus(value, lang)} · Root-cause analysis triggered `)}
        <Button size="small" type="link" style={{ padding: 0 }} onClick={() => { onClose(); onOpenFailureAnalysis(); }}>
          {text('前往失败分析中心', 'Open Failure Analysis')}
        </Button>
      </span>);
    } else {
      messageApi.success(text(`运行记录 ${selected.runId.slice(0, 8)} → ${localizeStatus(value, lang)}`, `Run ${selected.runId.slice(0, 8)} → ${localizeStatus(value, lang)}`));
    }
    reload();
  };

  const visibleItems = useMemo(() => {
    const items = data?.items ?? [];
    return onlyReplayable ? items.filter((item) => item.hasReplayInput || item.hasReplayFrameSet) : items;
  }, [data?.items, onlyReplayable]);

  const exportCsv = () => {
    if (!visibleItems.length) return;
    const escape = (val: string) => (/[",\n\r]/.test(val) ? `"${val.replace(/"/g, '""')}"` : val);
    const header = ['runId', 'startedAt', 'source', 'jobId', 'jobVersion', 'executionStatus', 'disposition', 'errorCode', 'totalDurationMs'];
    const lines = [
      header.join(','),
      ...visibleItems.map((row) => [
        row.runId,
        row.startedAt,
        row.source,
        row.jobId ?? '',
        row.jobVersion ?? '',
        row.executionStatus,
        row.disposition,
        row.errorCode ?? '',
        row.totalDurationMs.toFixed(2),
      ].map((cell) => escape(String(cell))).join(',')),
    ];
    const blob = new Blob([`\uFEFF${lines.join('\r\n')}`], { type: 'text/csv;charset=utf-8;' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `traces-${new Date().toISOString().slice(0, 10)}.csv`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  };

  const triggerDownloadUrl = (url: string, fileName: string) => {
    const link = document.createElement('a');
    link.href = url;
    link.download = fileName;
    document.body.appendChild(link);
    link.click();
    link.remove();
  };

  const exportArchive = async (exportMode: 'Range' | 'NgOnly') => {
    setExportBusy(exportMode);
    try {
      const desc = await apiJson<TraceArchiveDescriptor>(traces.exportBatch, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          includeArtifacts: true,
          redact: redactExport,
          exportMode,
          filter: {
            jobId: appliedFilter.jobId || null,
            disposition: exportMode === 'NgOnly' ? 'NG' : (appliedFilter.disposition || null),
            executionStatus: appliedFilter.executionStatus || null,
            source: appliedFilter.source || null,
            runIdPrefix: appliedFilter.runIdPrefix || null,
            workflowKeyword: appliedFilter.workflow || null,
            errorCode: appliedFilter.errorCode || null,
          },
        }),
        errorLabel: text('归档导出失败', 'Archive export failed'),
      });
      triggerDownloadUrl(traces.archiveDownload(desc.archiveId), `${desc.archiveId}.vsarchive`);
      void messageApi.success(text(`已导出 ${desc.traceCount} 条记录（${desc.archiveId}）`, `Exported ${desc.traceCount} trace(s) (${desc.archiveId})`));
    } catch (e) {
      void messageApi.error(e instanceof Error ? e.message : text('导出失败', 'Export failed'));
    } finally {
      setExportBusy(undefined);
    }
  };

  const exportSingleRun = async (runId: string) => {
    setExportBusy(`single:${runId}`);
    try {
      const desc = await apiJson<TraceArchiveDescriptor>(traces.exportSingleRun(runId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ includeArtifacts: true, redact: redactExport }),
        errorLabel: text('单次运行导出失败', 'Single run export failed'),
      });
      triggerDownloadUrl(traces.archiveDownload(desc.archiveId), `${desc.archiveId}.vsarchive`);
      void messageApi.success(text(`已导出单次运行包 ${desc.archiveId}`, `Exported single run archive ${desc.archiveId}`));
    } catch (e) {
      void messageApi.error(e instanceof Error ? e.message : text('单次运行导出失败', 'Single run export failed'));
    } finally {
      setExportBusy(undefined);
    }
  };

  const exportDebugPackage = async (runId: string) => {
    setExportBusy(`debug:${runId}`);
    try {
      const response = await apiFetch(traces.debugPackage(runId), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ redact: redactExport, includeOverlays: true }),
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('算法调试包导出失败', 'Debug package export failed')));
      const blob = await response.blob();
      const url = URL.createObjectURL(blob);
      triggerDownloadUrl(url, `VisionStudio-AlgoDebug-${runId}${redactExport ? '-redacted' : ''}.zip`);
      URL.revokeObjectURL(url);
      void messageApi.success(text('算法调试包已导出', 'Algorithm debug package exported'));
    } catch (e) {
      void messageApi.error(e instanceof Error ? e.message : text('算法调试包导出失败', 'Debug package export failed'));
    } finally {
      setExportBusy(undefined);
    }
  };

  const verifyRunIntegrity = async (runId: string) => {
    setExportBusy(`integrity:${runId}`);
    try {
      const report = await apiJson<RunIntegrityReport>(traces.runIntegrity(runId), {
        errorLabel: text('完整性校验失败', 'Integrity verification failed'),
      });
      setRunIntegrity((prev) => ({ ...prev, [runId]: report }));
      if (report.isValid) {
        void messageApi.success(text('记录与图像关联完整性校验通过', 'Record & image integrity verified'));
      } else {
        void messageApi.warning(text(`完整性校验发现 ${report.issues.length} 个问题`, `Integrity check found ${report.issues.length} issue(s)`));
      }
    } catch (e) {
      void messageApi.error(e instanceof Error ? e.message : text('完整性校验失败', 'Integrity verification failed'));
    } finally {
      setExportBusy(undefined);
    }
  };

  return (
    <Drawer open={open} size="min(1180px, 82vw)" mask={false} title={text('运行追溯', 'Run trace')} onClose={onClose}>
      {contextHolder}
      <div className="trace-stats-caption">
        <span>{text('结果范围：', 'Range: ')}{rangeDescription ?? text('等待查询', 'Waiting for query')}</span>
        <span>{text(' · 更新于 ', ' · updated at ')}{loadedAt ? loadedAt.toLocaleTimeString(dateLocale, { hour12: false }) : '—'}</span>
      </div>
      <div className="trace-stats">
        <Statistic title={text('运行数', 'Runs')} value={stats?.total ?? '—'} />
        <Statistic title={text('合格', 'Pass')} value={stats?.ok ?? '—'} />
        <Statistic title={text('不合格', 'Fail')} value={stats?.ng ?? '—'} />
        <Statistic title={text('待复核', 'Review')} value={stats?.review ?? '—'} />
        <Statistic title={text('错误', 'Errors')} value={stats?.errors ?? '—'} />
        <Statistic title={text('平均耗时', 'Avg duration')} value={stats?.averageDurationMs ?? '—'} suffix={stats ? text('毫秒', 'ms') : undefined} precision={1} />
        <Statistic title={text('已索引记录', 'Indexed records')} value={storage?.traceCount ?? '—'} />
        <Statistic title={text('预览文件', 'Preview files')} value={storage?.previewCount ?? '—'} />
        <Statistic title={text('回放输入', 'Replay inputs')} value={storage?.replayInputCount ?? '—'} />
      </div>
      {storage && <Alert
        type="info" showIcon
        title={text(`SQLite ${(storage.databaseBytes / 1024 / 1024).toFixed(2)} MB · 文件 ${(storage.artifactBytes / 1024 / 1024).toFixed(2)} MB · 架构 v${storage.schema?.currentVersion ?? '?'} · 容量 ${localizeStatus(storage.capacity?.level, lang) ?? '未知'} · 合格预览 1/${storage.retention.okPreviewSampleEvery} · 回放 1/${storage.retention.okReplaySampleEvery}`, `SQLite ${(storage.databaseBytes / 1024 / 1024).toFixed(2)} MB · files ${(storage.artifactBytes / 1024 / 1024).toFixed(2)} MB · schema v${storage.schema?.currentVersion ?? '?'} · capacity ${localizeStatus(storage.capacity?.level, lang) ?? 'unknown'} · pass preview 1/${storage.retention.okPreviewSampleEvery} · replay 1/${storage.retention.okReplaySampleEvery}`)}
        action={<Space><Button size="small" onClick={() => setStorageOpen(true)}>{text('存储维护', 'Storage maintenance')}</Button><Popconfirm
          title={text('按保留策略清理追溯数据', 'Clean trace data per retention policy')}
          description={text('超出保留期的运行记录与关联预览图会被永久删除，审计证据无法恢复。', 'Runs beyond the retention window and their preview images are deleted permanently; audit evidence cannot be recovered.')}
          okText={text('清理', 'Clean up')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }}
          onConfirm={() => void cleanup()}>
          <Button size="small" danger>{text('清理过期数据', 'Clean expired data')}</Button>
        </Popconfirm></Space>}
        style={{ marginBottom: 12 }}
      />}

      <Space wrap size={6} style={{ marginBottom: 10 }} role="search" aria-label={text('运行追溯筛选', 'Run trace filters')}>
        <Segmented
          options={TRACE_TIME_PRESETS.map((preset) => ({ label: presetLabel(preset.key), value: preset.key }))}
          value={filter.preset}
          onChange={(value) => applyDiscrete({ preset: value as TraceTimePreset })}
          aria-label={text('时间范围预设', 'Time range presets')}
        />
        {filter.preset === 'custom' && (
          <Space.Compact>
            <Input type="datetime-local" style={{ width: 210 }} aria-label={text('自定义开始时间', 'Custom start time')}
                   value={toLocalDateTimeInput(filter.customFrom)}
                   onChange={(event) => setFilter((current) => ({ ...current, customFrom: localDateTimeToIso(event.target.value) }))} />
            <Input type="datetime-local" style={{ width: 210 }} aria-label={text('自定义结束时间', 'Custom end time')}
                   value={toLocalDateTimeInput(filter.customTo)}
                   onChange={(event) => setFilter((current) => ({ ...current, customTo: localDateTimeToIso(event.target.value) }))} />
            <Typography.Text type="secondary">{text('本地时间', 'Local time')}</Typography.Text>
          </Space.Compact>
        )}
        <Input allowClear placeholder={text('运行 ID 前缀 / 完整 ID', 'Run ID prefix / full ID')} style={{ width: 230 }} value={filter.runIdPrefix ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, runIdPrefix: event.target.value }))}
               onPressEnter={() => applyFilters(filter)}
               aria-label={text('按运行 ID 前缀查找（不受时间窗限制）', 'Find by run ID prefix (ignores the time window)')} />
        <Input allowClear placeholder={text('作业 ID', 'Job ID')} style={{ width: 120 }} value={filter.jobId ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, jobId: event.target.value }))}
               onPressEnter={() => applyFilters(filter)} aria-label={text('按作业 ID 筛选', 'Filter by job ID')} />
        <InputNumber min={1} placeholder={text('版本', 'Version')} style={{ width: 84 }} value={filter.jobVersion ?? null}
                     onChange={(value) => setFilter((current) => ({ ...current, jobVersion: value ?? null }))}
                     aria-label={text('按作业版本筛选', 'Filter by job version')} />
        <Input allowClear placeholder={text('工作流关键字', 'Workflow keyword')} style={{ width: 150 }} value={filter.workflow ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, workflow: event.target.value }))}
               onPressEnter={() => applyFilters(filter)} aria-label={text('按工作流名称或 ID 关键字筛选', 'Filter by workflow name or ID keyword')} />
        <Select allowClear placeholder={text('执行状态', 'Execution status')} style={{ width: 130 }} value={filter.executionStatus || undefined}
                options={EXECUTION_STATUS_OPTIONS.map((status) => ({ value: status, label: localizeStatus(status, lang) }))}
                onChange={(value) => applyDiscrete({ executionStatus: value ?? undefined })}
                aria-label={text('按执行状态筛选', 'Filter by execution status')} />
        <Select allowClear placeholder={text('检测判定', 'Disposition')} style={{ width: 120 }} value={filter.disposition || undefined}
                options={DISPOSITION_OPTIONS.map((item) => ({ value: item, label: localizeStatus(item, lang) }))}
                onChange={(value) => applyDiscrete({ disposition: value ?? undefined })}
                aria-label={text('按检测判定筛选', 'Filter by disposition')} />
        <Input allowClear placeholder={text('来源', 'Source')} style={{ width: 100 }} value={filter.source ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, source: event.target.value }))}
               onPressEnter={() => applyFilters(filter)} aria-label={text('按来源筛选', 'Filter by source')} />
        <Input allowClear placeholder={text('错误码', 'Error code')} style={{ width: 120 }} value={filter.errorCode ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, errorCode: event.target.value }))}
               onPressEnter={() => applyFilters(filter)} aria-label={text('按错误码筛选', 'Filter by error code')} />
        <Button type="primary" disabled={Boolean(filterError)} onClick={() => applyFilters(filter)}>{text('查询', 'Search')}</Button>
        <Button onClick={resetFilters}>{text('重置', 'Reset')}</Button>
        <Button size="small" onClick={() => applyDiscrete({ disposition: filter.disposition === 'NG' ? undefined : 'NG' })} type={filter.disposition === 'NG' ? 'primary' : 'default'}>{text('仅看 NG', 'NG only')}</Button>
        <Checkbox checked={onlyReplayable} onChange={(e) => setOnlyReplayable(e.target.checked)}>{text('仅看可回放', 'Replayable only')}</Checkbox>
        <Checkbox checked={redactExport} onChange={(e) => setRedactExport(e.target.checked)}>{text('脱敏导出', 'Redact export')}</Checkbox>
        <Button size="small" disabled={!visibleItems.length} onClick={exportCsv}>{text('导出 CSV', 'Export CSV')}</Button>
        <Button size="small" loading={exportBusy === 'Range'} onClick={() => void exportArchive('Range')}>{text('时间范围导出', 'Range export')}</Button>
        <Button size="small" loading={exportBusy === 'NgOnly'} onClick={() => void exportArchive('NgOnly')}>{text('NG 数据导出', 'NG export')}</Button>
        {onOpenFailureAnalysis && <Button size="small" onClick={() => { onClose(); onOpenFailureAnalysis(); }}>{text('失败分析中心', 'Failure analysis')}</Button>}
        {onOpenValidation && <Button size="small" onClick={() => { onClose(); onOpenValidation(); }}>{text('数据集验证', 'Dataset validation')}</Button>}
      </Space>

      {filterError && <Alert type="warning" showIcon style={{ marginBottom: 12 }}
        title={filterError === '开始时间不能晚于结束时间' ? text('开始时间不能晚于结束时间', 'Start time cannot be later than end time') : text('请输入有效的自定义时间', 'Enter a valid custom time range')} />}
      {error && <Alert type="error" showIcon title={error}
        action={<Button size="small" onClick={reload}>{text('重试', 'Retry')}</Button>} style={{ marginBottom: 12 }} />}
      {data && stale && <Alert type="warning" showIcon
        title={loading ? text('正在查询，暂时显示上次结果', 'Query in progress; showing the previous results') : text('查询未成功，当前显示上次结果，请重试', 'Query failed; showing the previous results, please retry')} style={{ marginBottom: 12 }} />}
      {warnings.length > 0 && <Alert type="warning" showIcon title={warnings.join(text('；', '; '))}
        action={<Button size="small" onClick={reload}>{text('重试', 'Retry')}</Button>} style={{ marginBottom: 12 }} />}

      <div className="trace-grid">
        <Table
          size="small" rowKey="runId" loading={loading}
          virtual scroll={{ x: 'max-content', y: 420 }}
          dataSource={visibleItems}
          pagination={{
            current: page.current, pageSize: page.pageSize, total: data?.total ?? 0,
            showSizeChanger: true, pageSizeOptions: [20, 50, 100, 500],
            showTotal: (total) => text(`共 ${total.toLocaleString(dateLocale)} 条历史记录`, `${total.toLocaleString(dateLocale)} runs in history`),
            onChange: (current, pageSize) => setPage({ current, pageSize }),
          }}
          onRow={(row) => ({ onClick: () => { setSelectedId(row.runId); setSelectedRecord(row); } })}
          rowClassName={(row) => row.runId === selectedId ? 'trace-selected-row' : ''}
          columns={[
            { title: text('时间', 'Time'), dataIndex: 'startedAt', width: 150, render: (v: string) => new Date(v).toLocaleString(dateLocale) },
            { title: text('来源', 'Source'), dataIndex: 'source', width: 90, render: (v: string) => localizeStatus(v, lang) },
            { title: text('作业', 'Job'), width: 110, render: (_: unknown, row) => row.jobId ? `${row.jobId} V${row.jobVersion}` : text('临时运行', 'Ad-hoc run') },
            {
              title: text('执行状态', 'Status'), dataIndex: 'executionStatus', width: 95,
              render: (v: string) => <Tag color={executionColor[v] ?? 'default'}>{localizeStatus(v, lang)}</Tag>,
            },
            { title: text('判定', 'Disposition'), dataIndex: 'disposition', width: 90, render: (v: string) => <Tag color={dispositionColor[v]}>{localizeStatus(v, lang)}</Tag> },
            { title: text('错误码', 'Error code'), dataIndex: 'errorCode', width: 100, render: (v: string | null) => v ? <Tag color="volcano">{v}</Tag> : '—' },
            { title: text('耗时', 'Duration'), dataIndex: 'totalDurationMs', width: 80, render: (v: number) => text(`${v.toFixed(1)} 毫秒`, `${v.toFixed(1)} ms`) },
            { title: text('运行 ID', 'Run ID'), dataIndex: 'runId', width: 130, render: (v: string) => <Typography.Text code>{v.slice(0, 12)}</Typography.Text> }
          ]}
        />

        <section className="trace-detail">
          {!selected ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('请选择一条运行记录查看判读、预览与诊断', 'Select a run to inspect its disposition, preview and diagnostics')} /> : <>
            <div className="trace-detail-heading">
              <div>
                <strong>{selected.workflowName}</strong>
                <div>
                  {selected.jobId ? `${selected.jobId} · V${selected.jobVersion}` : selected.source}
                  {selected.storageTier && <> · <Tag>{selected.storageTier}</Tag></>}
                  {runIntegrity[selected.runId] && (
                    <Tag color={runIntegrity[selected.runId].isValid ? 'green' : 'red'}>
                      {runIntegrity[selected.runId].isValid ? text('完整性通过', 'Integrity OK') : text('完整性异常', 'Integrity Failed')}
                    </Tag>
                  )}
                </div>
              </div>
              <Space wrap>
                <Button size="small" onClick={() => disposition('OK')}>{text('标记合格', 'Mark pass')}</Button>
                <Button size="small" danger onClick={() => disposition('NG')}>{text('标记不合格', 'Mark fail')}</Button>
                <Button size="small" onClick={() => disposition('REVIEW')}>{text('标记待复核', 'Mark review')}</Button>
                <Button size="small" type="primary" ghost onClick={() => openReplay()}>{text('回放 / 调试', 'Replay / debug')}</Button>
                <Button size="small" loading={exportBusy === `single:${selected.runId}`} onClick={() => void exportSingleRun(selected.runId)}>{text('单次导出', 'Export run')}</Button>
                <Button size="small" loading={exportBusy === `debug:${selected.runId}`} onClick={() => void exportDebugPackage(selected.runId)}>{text('算法调试包', 'Algo debug pkg')}</Button>
                <Button size="small" loading={exportBusy === `integrity:${selected.runId}`} onClick={() => void verifyRunIntegrity(selected.runId)}>{text('校验完整性', 'Verify integrity')}</Button>
              </Space>
            </div>
            {selected.error && <Alert type="error" showIcon title={selected.error} />}
            {selected.hasPreview
              ? <img className="trace-preview" src={traces.preview(selected.runId, `v=${loadedAt?.getTime() ?? 0}-${previewVersion}`)} alt={selected.workflowName} />
              : <div className="trace-no-preview">{text('没有预览图像（未按保留策略采样、已过期清理，或本次执行没有产出预览）', 'No preview image (not sampled by the retention policy, already cleaned up, or not produced by this run)')}</div>}
            <div className="trace-meta">
              <span>{text('工作流：', 'Workflow: ')}{selected.workflowId}</span>
              <span>{text('哈希：', 'Hash: ')}{selected.workflowHash?.slice(0, 16) ?? text('临时工作流', 'Ad-hoc workflow')}</span>
              <span>{text('节点数：', 'Nodes: ')}{selected.nodeCount}</span>
              <span>{text('覆盖层：', 'Overlays: ')}{selected.overlayCount}</span>
              <span>{text('回放输入：', 'Replay input: ')}{selected.hasReplayInput ? text(`有 · ${selected.replaySourceNodeId ?? '图像'}`, `Yes · ${selected.replaySourceNodeId ?? 'image'}`) : text('无 / 不需要', 'No / not needed')}</span>
            </div>
            {reportError && <Alert type="warning" showIcon title={reportError} style={{ marginBottom: 8 }}
              action={<Button size="small" onClick={() => setReportReloadTick((v) => v + 1)}>{text('重试', 'Retry')}</Button>} />}
            <Table
              size="small" pagination={false} rowKey={(row) => row.nodeId} dataSource={selectedReports}
              virtual scroll={{ x: 'max-content', y: 300 }}
              loading={reportLoading}
              locale={{ emptyText: reportLoading ? text('正在加载节点报告…', 'Loading node reports…') : text('该运行没有节点报告（可能在执行前失败）', 'No node reports for this run (it may have failed before execution)') }}
              columns={[
                {
                  title: text('节点', 'Node'),
                  dataIndex: 'nodeType',
                  width: 170,
                  render: (v: string, row: NodeRunReport) => <Space size={4}>
                    <span>{v}</span>
                    {onSelectNode && <Button size="small" type="link" style={{ padding: 0 }} title={text(`在画布中定位节点 ${row.nodeId}`, `Locate node ${row.nodeId} on the canvas`)} onClick={() => onSelectNode(row.nodeId)}>{text('定位', 'Locate')}</Button>}
                    <Button size="small" type="link" style={{ padding: 0 }} title={text(`从节点 ${row.nodeId} 开始回放调试`, `Replay from node ${row.nodeId}`)} onClick={() => openReplay(row.nodeId)}>{text('回放', 'Replay')}</Button>
                  </Space>
                },
                {
                  title: text('结果', 'Result'),
                  dataIndex: 'success',
                  width: 72,
                  render: (v: boolean) => <Tag color={v ? 'green' : 'red'}>{v ? text('成功', 'OK') : text('失败', 'Fail')}</Tag>,
                },
                { title: text('阶段', 'Phase'), dataIndex: 'phase', width: 80, render: (v: string) => v === 'Warmup' ? text('预热', 'Warmup') : text('运行', 'Run') },
                { title: text('耗时（毫秒）', 'Duration (ms)'), dataIndex: 'durationMs', width: 90, render: (v: number) => v.toFixed(2) },
                { title: text('摘要', 'Summary'), dataIndex: 'summary', width: 320, render: (v: unknown, row: NodeRunReport) => row.error ? <Typography.Text type="danger">{row.error}</Typography.Text> : <Typography.Text code>{JSON.stringify(v)}</Typography.Text> }
              ]}
            />
            <TraceAnalysisPanel runId={selected.runId} onReplay={openReplay} />
            <InvestigationPanel runId={selected.runId} onReplay={openReplay} />
            <RunObservabilityPanel runId={selected.runId} />
          </>}
        </section>
      </div>
      <StoragePanel open={storageOpen} onClose={() => setStorageOpen(false)} />
      <ReplayDebuggerPanel open={replayOpen} runId={selected?.runId} initialNodeId={replayNodeId} onClose={() => setReplayOpen(false)} />
    </Drawer>
  );
}
