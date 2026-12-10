import { useEffect, useMemo, useState } from 'react';
import { responseErrorMessage } from '../services/apiErrors';
import { Alert, Button, Drawer, Empty, Input, InputNumber, Popconfirm, Select, Segmented, Space, Statistic, Table, Tag, Typography, message } from 'antd';
import type { NodeRunReport, RunTraceRecord } from '../domain/types';
import { localizeStatus } from '../i18n';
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
};

const dispositionColor: Record<string, string> = { OK: 'green', NG: 'red', REVIEW: 'orange', ERROR: 'volcano' };
const executionColor: Record<string, string> = {
  Running: 'blue', Completed: 'green', Failed: 'red', Canceled: 'default', Unknown: 'default',
};

const DEFAULT_FILTER: TraceFilterState = { preset: 'today' };
const DEFAULT_PAGE = { current: 1, pageSize: 50 };

export default function TracePanel({ open, onClose, initialRunId, onSelectNode }: Props) {
  // applied 是真正发请求的筛选（离散控件即时生效；文本输入点“查询”或回车生效）。
  const [filter, setFilter] = useState<TraceFilterState>(DEFAULT_FILTER);
  const [appliedFilter, setAppliedFilter] = useState<TraceFilterState>(DEFAULT_FILTER);
  const [page, setPage] = useState(DEFAULT_PAGE);
  const [selectedId, setSelectedId] = useState<string>();
  const [selectedRecord, setSelectedRecord] = useState<RunTraceRecord>();
  const [storageOpen, setStorageOpen] = useState(false);
  const [replayOpen, setReplayOpen] = useState(false);
  const [replayNodeId, setReplayNodeId] = useState<string>();
  const [messageApi, contextHolder] = message.useMessage();
  // 列表默认不携带逐节点报告（见 traceQuery.buildTraceParams），选中后再取详情；
  // 缓存按 runId 保存，翻页来回切换不会重复请求（2026-10-26 性能）。
  const [reportCache, setReportCache] = useState<Record<string, NodeRunReport[]>>({});
  const [reportLoading, setReportLoading] = useState(false);

  const { data, stats, storage, error, warnings, loading, stale, rangeDescription, loadedAt, reload } = useTraceQuery(open, appliedFilter, page);
  const filterError = validateTraceFilter(filter);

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
    void apiJson<RunTraceRecord>(traces.detail(selectedRunId), { signal: controller.signal, errorLabel: '运行详情加载失败' })
      .then((detail) => {
        if (!active) return;
        setReportCache((current) => ({ ...current, [selectedRunId]: detail.nodeReports ?? [] }));
      })
      .catch(() => { /* 详情失败：报告表保持空态，错误由统计/列表区已有提示覆盖 */ })
      .finally(() => { if (active) setReportLoading(false); });
    return () => { active = false; controller.abort(); };
  }, [open, selectedRunId, selectedReportCount, reportCache]);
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
    if (!response.ok) return messageApi.error(await responseErrorMessage(response, '清理失败'));
    const data = await readJsonResponse<{ changed?: number | string }>(response, { errorLabel: '清理失败' });
    messageApi.success(`保留策略清理了 ${data?.changed ?? 0} 条记录 / 个文件`);
    reload();
  };

  const openReplay = (nodeId?: string) => {
    setReplayNodeId(nodeId);
    setReplayOpen(true);
  };

  const disposition = async (value: 'OK' | 'NG' | 'REVIEW') => {
    if (!selected) return;
    const response = await apiFetch(traces.disposition(selected.runId), {
      method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ disposition: value })
    });
    if (!response.ok) return messageApi.error(await responseErrorMessage(response, '更新失败'));
    messageApi.success(`运行记录 ${selected.runId.slice(0, 8)} → ${localizeStatus(value)}`);
    reload();
  };

  return (
    <Drawer open={open} size="min(1180px, 82vw)" mask={false} title="运行追溯" onClose={onClose}>
      {contextHolder}
      <div className="trace-stats-caption">
        <span>结果范围：{rangeDescription ?? '等待查询'}</span>
        <span> · 更新于 {loadedAt ? loadedAt.toLocaleTimeString('zh-CN', { hour12: false }) : '—'}</span>
      </div>
      <div className="trace-stats">
        <Statistic title="运行数" value={stats?.total ?? '—'} />
        <Statistic title="合格" value={stats?.ok ?? '—'} />
        <Statistic title="不合格" value={stats?.ng ?? '—'} />
        <Statistic title="待复核" value={stats?.review ?? '—'} />
        <Statistic title="错误" value={stats?.errors ?? '—'} />
        <Statistic title="平均耗时" value={stats?.averageDurationMs ?? '—'} suffix={stats ? '毫秒' : undefined} precision={1} />
        <Statistic title="已索引记录" value={storage?.traceCount ?? '—'} />
        <Statistic title="预览文件" value={storage?.previewCount ?? '—'} />
        <Statistic title="回放输入" value={storage?.replayInputCount ?? '—'} />
      </div>
      {storage && <Alert
        type="info" showIcon
        title={`SQLite ${(storage.databaseBytes / 1024 / 1024).toFixed(2)} MB · 文件 ${(storage.artifactBytes / 1024 / 1024).toFixed(2)} MB · 架构 v${storage.schema?.currentVersion ?? '?'} · 容量 ${localizeStatus(storage.capacity?.level) ?? '未知'} · 合格预览 1/${storage.retention.okPreviewSampleEvery} · 回放 1/${storage.retention.okReplaySampleEvery}`}
        action={<Space><Button size="small" onClick={() => setStorageOpen(true)}>存储维护</Button><Popconfirm
          title="按保留策略清理追溯数据"
          description="超出保留期的运行记录与关联预览图会被永久删除，审计证据无法恢复。"
          okText="清理" cancelText="取消" okButtonProps={{ danger: true }}
          onConfirm={() => void cleanup()}>
          <Button size="small" danger>清理过期数据</Button>
        </Popconfirm></Space>}
        style={{ marginBottom: 12 }}
      />}

      <Space wrap size={6} style={{ marginBottom: 10 }} role="search" aria-label="运行追溯筛选">
        <Segmented
          options={TRACE_TIME_PRESETS.map((preset) => ({ label: preset.label, value: preset.key }))}
          value={filter.preset}
          onChange={(value) => applyDiscrete({ preset: value as TraceTimePreset })}
          aria-label="时间范围预设"
        />
        {filter.preset === 'custom' && (
          <Space.Compact>
            <Input type="datetime-local" style={{ width: 210 }} aria-label="自定义开始时间"
                   value={toLocalDateTimeInput(filter.customFrom)}
                   onChange={(event) => setFilter((current) => ({ ...current, customFrom: localDateTimeToIso(event.target.value) }))} />
            <Input type="datetime-local" style={{ width: 210 }} aria-label="自定义结束时间"
                   value={toLocalDateTimeInput(filter.customTo)}
                   onChange={(event) => setFilter((current) => ({ ...current, customTo: localDateTimeToIso(event.target.value) }))} />
            <Typography.Text type="secondary">本地时间</Typography.Text>
          </Space.Compact>
        )}
        <Input allowClear placeholder="运行 ID 前缀 / 完整 ID" style={{ width: 230 }} value={filter.runIdPrefix ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, runIdPrefix: event.target.value }))}
               onPressEnter={() => applyFilters(filter)}
               aria-label="按运行 ID 前缀查找（不受时间窗限制）" />
        <Input allowClear placeholder="作业 ID" style={{ width: 120 }} value={filter.jobId ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, jobId: event.target.value }))}
               onPressEnter={() => applyFilters(filter)} aria-label="按作业 ID 筛选" />
        <InputNumber min={1} placeholder="版本" style={{ width: 84 }} value={filter.jobVersion ?? null}
                     onChange={(value) => setFilter((current) => ({ ...current, jobVersion: value ?? null }))}
                     aria-label="按作业版本筛选" />
        <Input allowClear placeholder="工作流关键字" style={{ width: 150 }} value={filter.workflow ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, workflow: event.target.value }))}
               onPressEnter={() => applyFilters(filter)} aria-label="按工作流名称或 ID 关键字筛选" />
        <Select allowClear placeholder="执行状态" style={{ width: 130 }} value={filter.executionStatus || undefined}
                options={EXECUTION_STATUS_OPTIONS.map((status) => ({ value: status, label: localizeStatus(status) }))}
                onChange={(value) => applyDiscrete({ executionStatus: value ?? undefined })}
                aria-label="按执行状态筛选" />
        <Select allowClear placeholder="检测判定" style={{ width: 120 }} value={filter.disposition || undefined}
                options={DISPOSITION_OPTIONS.map((item) => ({ value: item, label: localizeStatus(item) }))}
                onChange={(value) => applyDiscrete({ disposition: value ?? undefined })}
                aria-label="按检测判定筛选" />
        <Input allowClear placeholder="来源" style={{ width: 100 }} value={filter.source ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, source: event.target.value }))}
               onPressEnter={() => applyFilters(filter)} aria-label="按来源筛选" />
        <Input allowClear placeholder="错误码" style={{ width: 120 }} value={filter.errorCode ?? ''}
               onChange={(event) => setFilter((current) => ({ ...current, errorCode: event.target.value }))}
               onPressEnter={() => applyFilters(filter)} aria-label="按错误码筛选" />
        <Button type="primary" disabled={Boolean(filterError)} onClick={() => applyFilters(filter)}>查询</Button>
        <Button onClick={resetFilters}>重置</Button>
      </Space>

      {filterError && <Alert type="warning" showIcon title={filterError} style={{ marginBottom: 12 }} />}
      {error && <Alert type="error" showIcon title={error}
        action={<Button size="small" onClick={reload}>重试</Button>} style={{ marginBottom: 12 }} />}
      {data && stale && <Alert type="warning" showIcon
        title={loading ? '正在查询，暂时显示上次结果' : '查询未成功，当前显示上次结果，请重试'} style={{ marginBottom: 12 }} />}
      {warnings.length > 0 && <Alert type="warning" showIcon title={warnings.join('；')}
        action={<Button size="small" onClick={reload}>重试</Button>} style={{ marginBottom: 12 }} />}

      <div className="trace-grid">
        <Table
          size="small" rowKey="runId" loading={loading}
          virtual scroll={{ x: 'max-content', y: 420 }}
          dataSource={data?.items ?? []}
          pagination={{
            current: page.current, pageSize: page.pageSize, total: data?.total ?? 0,
            showSizeChanger: true, pageSizeOptions: [20, 50, 100, 500],
            showTotal: (total) => `共 ${total.toLocaleString('zh-CN')} 条历史记录`,
            onChange: (current, pageSize) => setPage({ current, pageSize }),
          }}
          onRow={(row) => ({ onClick: () => { setSelectedId(row.runId); setSelectedRecord(row); } })}
          rowClassName={(row) => row.runId === selectedId ? 'trace-selected-row' : ''}
          columns={[
            { title: '时间', dataIndex: 'startedAt', width: 150, render: (v: string) => new Date(v).toLocaleString('zh-CN') },
            { title: '来源', dataIndex: 'source', width: 90, render: (v: string) => localizeStatus(v) },
            { title: '作业', width: 110, render: (_: unknown, row) => row.jobId ? `${row.jobId} V${row.jobVersion}` : '临时运行' },
            {
              title: '执行状态', dataIndex: 'executionStatus', width: 95,
              render: (v: string) => <Tag color={executionColor[v] ?? 'default'}>{localizeStatus(v)}</Tag>,
            },
            { title: '判定', dataIndex: 'disposition', width: 90, render: (v: string) => <Tag color={dispositionColor[v]}>{localizeStatus(v)}</Tag> },
            { title: '错误码', dataIndex: 'errorCode', width: 100, render: (v: string | null) => v ? <Tag color="volcano">{v}</Tag> : '—' },
            { title: '耗时', dataIndex: 'totalDurationMs', width: 80, render: (v: number) => `${v.toFixed(1)} 毫秒` },
            { title: '运行 ID', dataIndex: 'runId', width: 130, render: (v: string) => <Typography.Text code>{v.slice(0, 12)}</Typography.Text> }
          ]}
        />

        <section className="trace-detail">
          {!selected ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="请选择一条运行记录查看判读、预览与诊断" /> : <>
            <div className="trace-detail-heading">
              <div>
                <strong>{selected.workflowName}</strong>
                <div>{selected.jobId ? `${selected.jobId} · V${selected.jobVersion}` : selected.source}</div>
              </div>
              <Space>
                <Button size="small" onClick={() => disposition('OK')}>标记合格</Button>
                <Button size="small" danger onClick={() => disposition('NG')}>标记不合格</Button>
                <Button size="small" onClick={() => disposition('REVIEW')}>标记待复核</Button>
                <Button size="small" type="primary" ghost onClick={() => openReplay()}>回放 / 调试</Button>
              </Space>
            </div>
            {selected.error && <Alert type="error" showIcon title={selected.error} />}
            {selected.hasPreview
              ? <img className="trace-preview" src={traces.preview(selected.runId, `t=${Date.now()}`)} />
              : <div className="trace-no-preview">没有预览图像（未按保留策略采样、已过期清理，或本次执行没有产出预览）</div>}
            <div className="trace-meta">
              <span>工作流：{selected.workflowId}</span>
              <span>哈希：{selected.workflowHash?.slice(0, 16) ?? '临时工作流'}</span>
              <span>节点数：{selected.nodeCount}</span>
              <span>覆盖层：{selected.overlayCount}</span>
              <span>回放输入：{selected.hasReplayInput ? `有 · ${selected.replaySourceNodeId ?? '图像'}` : '无 / 不需要'}</span>
            </div>
            <Table
              size="small" pagination={false} rowKey={(row) => row.nodeId} dataSource={selectedReports}
              virtual scroll={{ x: 'max-content', y: 300 }}
              loading={reportLoading}
              locale={{ emptyText: reportLoading ? '正在加载节点报告…' : '该运行没有节点报告（可能在执行前失败）' }}
              columns={[
                {
                  title: '节点',
                  dataIndex: 'nodeType',
                  width: 170,
                  render: (v: string, row: NodeRunReport) => onSelectNode
                    ? <Space size={4}><span>{v}</span><Button size="small" type="link" style={{ padding: 0 }} title={`在画布中定位节点 ${row.nodeId}`} onClick={() => onSelectNode(row.nodeId)}>定位</Button></Space>
                    : v
                },
                { title: '阶段', dataIndex: 'phase', width: 80, render: (v: string) => v === 'Warmup' ? '预热' : '运行' },
                { title: '耗时（毫秒）', dataIndex: 'durationMs', width: 90, render: (v: number) => v.toFixed(2) },
                { title: '摘要', dataIndex: 'summary', width: 320, render: (v: unknown) => <Typography.Text code>{JSON.stringify(v)}</Typography.Text> }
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
