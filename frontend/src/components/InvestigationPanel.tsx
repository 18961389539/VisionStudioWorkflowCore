import { useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Input, Select, Space, Spin, Statistic, Table, Tag, Typography, message } from 'antd';
import type { InvestigationCaseDetail, InvestigationTrendDashboard, InvestigationVerificationEvidence, ValidationDatasetSummary, ValidationRunRecord } from '../domain/types';
import { apiJson, apiJsonResult } from '../services/apiClient';
import { apiUrl, investigations, validation } from '../services/endpoints';
import DataErrorAlert from './DataErrorAlert';
import { useI18n } from '../i18n/provider';

type Props = { runId?: string; onReplay?: (nodeId?: string) => void };

const statusColor: Record<string, string> = { Open: 'red', Investigating: 'orange', Resolved: 'blue', Verified: 'green', Closed: 'default' };
const severityColor: Record<string, string> = { Low: 'default', Medium: 'blue', High: 'orange', Critical: 'red' };
const gateColor: Record<string, string> = { Passed: 'green', Failed: 'red', Inconclusive: 'gold' };

export default function InvestigationPanel({ runId, onReplay }: Props) {
  const [detail, setDetail] = useState<InvestigationCaseDetail>();
  const [trends, setTrends] = useState<InvestigationTrendDashboard>();
  const [loading, setLoading] = useState(false);
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState<string>();
  const [note, setNote] = useState('');
  const [rootCause, setRootCause] = useState('');
  const [datasets, setDatasets] = useState<ValidationDatasetSummary[]>([]);
  const [datasetId, setDatasetId] = useState<string>();
  const [datasetError, setDatasetError] = useState<string>();
  const [validationRuns, setValidationRuns] = useState<ValidationRunRecord[]>([]);
  const [validationRunsError, setValidationRunsError] = useState<string>();
  const [baselineRunId, setBaselineRunId] = useState<string>();
  const [candidateRunId, setCandidateRunId] = useState<string>();
  const [gateNote, setGateNote] = useState('');
  const [messageApi, contextHolder] = message.useMessage();
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);

  const load = async () => {
    if (!runId) return;
    setLoading(true); setError(undefined);
    try {
      const [caseResult, trendResult] = await Promise.all([
        apiJsonResult<InvestigationCaseDetail>(investigations.forTrace(runId), { errorLabel: 'Investigation lookup failed' }),
        apiJsonResult<InvestigationTrendDashboard>(apiUrl('investigations/trends?days=30&top=8'), { errorLabel: 'Investigation trends failed' })
      ]);
      if (caseResult.ok) {
        const payload = caseResult.data;
        setDetail(payload); setRootCause(payload.case.rootCause ?? '');
      } else if (caseResult.status === 404) setDetail(undefined);
      else {
        throw new Error(caseResult.message);
      }
      if (trendResult.ok) setTrends(trendResult.data);
    } catch (err) { setError(err instanceof Error ? err.message : String(err)); }
    finally { setLoading(false); }
  };

  const loadDatasets = async () => {
    try {
      const result = await apiJsonResult<ValidationDatasetSummary[]>(validation.datasets, { errorLabel: text('读取验证数据集失败', 'Failed to read the validation datasets') });
      if (!result.ok) {
        // 失败不能落成“没有数据集”：保留上一次已知列表，同时给出可重试的原因。
        setDatasetError(result.message);
        return;
      }
      setDatasets(result.data);
      setDatasetError(undefined);
    } catch (error) {
      setDatasetError(error instanceof Error ? text(`读取验证数据集失败：${error.message}`, `Failed to read the validation datasets: ${error.message}`) : text('读取验证数据集失败：网络请求未完成', 'Failed to read the validation datasets: network request not completed'));
    }
  };

  const loadValidationRuns = async (selectedDatasetId: string) => {
    try {
      const result = await apiJsonResult<ValidationRunRecord[]>(validation.datasetRuns(selectedDatasetId), { errorLabel: text('读取验证运行失败', 'Failed to read the validation runs') });
      if (!result.ok) {
        setValidationRuns([]);
        setValidationRunsError(result.message);
        return;
      }
      const runs = result.data.filter(x => x.status === 'Completed' && x.summary);
      setValidationRuns(runs);
      setValidationRunsError(undefined);
      setBaselineRunId(runs[1]?.runId ?? runs[0]?.runId);
      setCandidateRunId(runs[0]?.runId);
    } catch (error) {
      setValidationRuns([]);
      setValidationRunsError(error instanceof Error ? text(`读取验证运行失败：${error.message}`, `Failed to read the validation runs: ${error.message}`) : text('读取验证运行失败：网络请求未完成', 'Failed to read the validation runs: network request not completed'));
    }
  };

  const actionsRef = useRef({ load, loadDatasets, loadValidationRuns });
  actionsRef.current = { load, loadDatasets, loadValidationRuns };
  useEffect(() => { if (runId) void actionsRef.current.load(); else setDetail(undefined); }, [runId]);
  useEffect(() => { if (detail?.case.status === 'Resolved') void actionsRef.current.loadDatasets(); }, [detail?.case.id, detail?.case.status]);
  useEffect(() => {
    if (datasetId) void actionsRef.current.loadValidationRuns(datasetId);
    else { setValidationRuns([]); setValidationRunsError(undefined); }
  }, [datasetId]);

  const track = async () => {
    if (!runId) return;
    setSaving(true);
    try {
      const payload = await apiJson<InvestigationCaseDetail>(investigations.fromTrace(runId), { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}', errorLabel: 'Unable to create investigation' });
      setDetail(payload); setRootCause(payload.case.rootCause ?? '');
      messageApi.success(payload.case.reopenCount > 0 ? 'Existing investigation reopened with new evidence' : 'Investigation case is tracking this signature');
      await load();
    } catch (err) { messageApi.error(err instanceof Error ? err.message : String(err)); }
    finally { setSaving(false); }
  };

  const update = async (patch: Record<string, unknown>) => {
    if (!detail) return;
    setSaving(true);
    try {
      const payload = await apiJson<InvestigationCaseDetail>(investigations.byId(detail.case.id), { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(patch), errorLabel: 'Case update failed' });
      setDetail(payload); setRootCause(payload.case.rootCause ?? ''); setNote('');
      messageApi.success(`Case → ${payload.case.status}`);
      const trendResult = await apiJsonResult<InvestigationTrendDashboard>(apiUrl('investigations/trends?days=30&top=8'), { errorLabel: 'Investigation trends failed' });
      if (trendResult.ok) setTrends(trendResult.data);
    } catch (err) { messageApi.error(err instanceof Error ? err.message : String(err)); }
    finally { setSaving(false); }
  };

  const evaluateGate = async () => {
    if (!detail || !datasetId || !baselineRunId || !candidateRunId) return;
    setSaving(true);
    try {
      const payload = await apiJson<InvestigationVerificationEvidence & { detail?: string; error?: string }>(investigations.verificationEvidence(detail.case.id), {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ datasetId, baselineValidationRunId: baselineRunId, candidateValidationRunId: candidateRunId, note: gateNote || null }),
        errorLabel: 'Verification gate evaluation failed'
      });
      if (payload.gateStatus === 'Passed') messageApi.success(`Verification gate → ${payload.gateStatus}`);
      else messageApi.warning(`Verification gate → ${payload.gateStatus}`);
      setGateNote('');
      await load();
    } catch (err) { messageApi.error(err instanceof Error ? err.message : String(err)); }
    finally { setSaving(false); }
  };

  const latestVerification = detail?.verificationEvidence?.[0];
  const freshPassed = useMemo(() => {
    if (!detail?.case.resolvedAt || !latestVerification || latestVerification.gateStatus !== 'Passed') return false;
    return new Date(latestVerification.createdAt).getTime() >= new Date(detail.case.resolvedAt).getTime();
  }, [detail?.case.resolvedAt, latestVerification]);

  const nextAction = useMemo(() => {
    if (!detail) return undefined;
    const status = detail.case.status;
    if (status === 'Open') return { label: 'Start investigation', status: 'Investigating' };
    if (status === 'Investigating') return { label: 'Resolve', status: 'Resolved', noteField: 'resolutionNote' };
    if (status === 'Resolved') return { label: 'Verify fix', status: 'Verified', noteField: 'verificationNote' };
    if (status === 'Verified') return { label: 'Close case', status: 'Closed' };
    if (status === 'Closed') return { label: 'Reopen', status: 'Open' };
    return undefined;
  }, [detail]);

  if (!runId) return null;
  if (loading) return <div className="investigation-loading"><Spin size="small" /> {text('正在加载调查证据…', 'Loading investigation evidence…')}</div>;

  return <section className="investigation-panel">
    {contextHolder}
    <div className="investigation-heading">
      <div><Typography.Text strong>{text('问题调查与回归验证门禁', 'Issue investigation and regression verification gate')}</Typography.Text><div>{text('运行追踪 → 特征签名 → 问题案例 → 修复 → 数据集 A/B 回归 → 验证通过', 'Run trace → feature signature → issue case → fix → dataset A/B regression → verification passed')}</div></div>
      {!detail && <Button type="primary" ghost loading={saving} onClick={() => void track()}>{text('跟踪此特征', 'Track this signature')}</Button>}
    </div>
    {error && <Alert type="error" showIcon title={text('调查信息不可用', 'Investigation information unavailable')} description={error} />}

    {detail ? <div className="investigation-case-card">
      <div className="investigation-case-title">
        <Space wrap>
          <Tag color={statusColor[detail.case.status] ?? 'default'}>{detail.case.status}</Tag>
          <Tag color={severityColor[detail.case.severity] ?? 'default'}>{detail.case.severity}</Tag>
          <Typography.Text strong>{detail.case.title}</Typography.Text>
          <Typography.Text code>{detail.case.signatureId}</Typography.Text>
        </Space>
        <Space>
          {onReplay && <Button size="small" onClick={() => onReplay(detail.case.primaryNodeId ?? undefined)}>{text('回放证据', 'Replay evidence')}</Button>}
          <Button size="small" onClick={() => void track()} loading={saving}>{text('关联当前运行追踪', 'Link current run trace')}</Button>
        </Space>
      </div>
      <div className="investigation-stats">
        <Statistic title={text('发生次数', 'Occurrences')} value={detail.case.occurrenceCount} />
        <Statistic title={text('关联证据数', 'Linked evidence')} value={detail.evidenceRuns.length} />
        <Statistic title={text('回归门禁数', 'Regression gates')} value={detail.verificationEvidence?.length ?? 0} />
        <Statistic title={text('重新打开次数', 'Reopen count')} value={detail.case.reopenCount} />
        <Statistic title={text('最近发生', 'Last seen')} value={new Date(detail.case.lastSeenAt).toLocaleDateString('zh-CN')} />
      </div>
      <Typography.Text type="secondary">{detail.case.fingerprint}</Typography.Text>
      <div className="investigation-notes">
        <div><Typography.Text strong>{text('根因', 'Root cause')}</Typography.Text><Input.TextArea rows={2} value={rootCause} onChange={(e) => setRootCause(e.target.value)} placeholder={text('填写已确认的原因，而非表面现象', 'Enter the confirmed cause, not the surface symptom')} /></div>
        <div><Typography.Text strong>{nextAction?.status === 'Verified' ? text('验证结论', 'Verification conclusion') : text('处理 / 流转说明', 'Action / transition note')}</Typography.Text><Input.TextArea rows={2} value={note} onChange={(e) => setNote(e.target.value)} placeholder={text('说明变更内容，或回归证据所证明的结论', 'Describe the change, or the conclusion proven by the regression evidence')} /></div>
      </div>
      <Space wrap style={{ marginTop: 8 }}>
        <Button size="small" loading={saving} onClick={() => void update({ rootCause })}>{text('保存根因', 'Save root cause')}</Button>
        {nextAction && <Button size="small" type="primary" loading={saving}
          disabled={nextAction.status === 'Verified' && !freshPassed}
          title={nextAction.status === 'Verified' && !freshPassed ? text('请先在最近一次处理完成后运行新的数据集回归验证，并确保通过。', 'First run a new dataset regression verification after the latest action is completed, and make sure it passes.') : undefined}
          onClick={() => {
            const patch: Record<string, unknown> = { status: nextAction.status, rootCause };
            if (nextAction.noteField) patch[nextAction.noteField] = note;
            void update(patch);
          }}>{nextAction.label}</Button>}
        {detail.case.status === 'Resolved' && <Button size="small" onClick={() => void update({ status: 'Investigating' })}>{text('返回调查', 'Back to investigating')}</Button>}
      </Space>
      {detail.case.resolutionNote && <Alert type="info" showIcon title={text('处理记录', 'Action record')} description={detail.case.resolutionNote} style={{ marginTop: 8 }} />}
      {detail.case.verificationNote && <Alert type="success" showIcon title={text('验证记录', 'Verification record')} description={detail.case.verificationNote} style={{ marginTop: 8 }} />}

      {detail.case.status === 'Resolved' && <div style={{ marginTop: 12, padding: 12, border: '1px solid var(--vs-border-panel)', borderRadius: 6 }}>
        <Typography.Text strong>{text('数据集回归验证门禁', 'Dataset regression verification gate')}</Typography.Text>
        <div><Typography.Text type="secondary">{text('基线运行必须复现此特征；候选运行必须消除该特征，且不能引入质量回归。', 'The baseline run must reproduce this signature; the candidate run must eliminate it without introducing a quality regression.')}</Typography.Text></div>
        <DataErrorAlert scope={text('验证数据集', 'Validation datasets')} error={datasetError} onRetry={() => void loadDatasets()} />
        <DataErrorAlert scope={text('验证运行', 'Validation runs')} error={validationRunsError} onRetry={() => datasetId ? void loadValidationRuns(datasetId) : undefined} />
        <Space wrap style={{ marginTop: 8 }}>
          <Select style={{ width: 240 }} placeholder={text('选择数据集', 'Select a dataset')} value={datasetId} onChange={(v) => { setDatasetId(v); setBaselineRunId(undefined); setCandidateRunId(undefined); }} options={datasets.map(x => ({ value: x.id, label: `${x.name} (${x.itemCount})` }))} />
          <Select style={{ width: 260 }} placeholder={text('选择基线验证运行', 'Select the baseline validation run')} value={baselineRunId} onChange={setBaselineRunId} options={validationRuns.map(x => ({ value: x.runId, label: `${x.runId.slice(0, 14)} · ${typeof x.summary?.accuracy === 'number' ? `${(x.summary.accuracy * 100).toFixed(1)}%` : '-'}` }))} />
          <Select style={{ width: 260 }} placeholder={text('选择候选验证运行', 'Select the candidate validation run')} value={candidateRunId} onChange={setCandidateRunId} options={validationRuns.map(x => ({ value: x.runId, label: `${x.runId.slice(0, 14)} · ${typeof x.summary?.accuracy === 'number' ? `${(x.summary.accuracy * 100).toFixed(1)}%` : '-'}` }))} />
        </Space>
        <Input value={gateNote} onChange={(e) => setGateNote(e.target.value)} placeholder={text('可选：补充证据说明或依赖变更', 'Optional: extra evidence notes or dependency changes')} style={{ marginTop: 8 }} />
        <Button type="primary" ghost loading={saving} disabled={!datasetId || !baselineRunId || !candidateRunId || baselineRunId === candidateRunId} onClick={() => void evaluateGate()} style={{ marginTop: 8 }}>{text('评估验证门禁', 'Evaluate verification gate')}</Button>
        {!freshPassed && <Alert type="warning" showIcon style={{ marginTop: 8 }} title={text('此问题处理完成后，需要有一条新的通过记录才能标记为已验证。', 'After this issue is resolved, a new passing record is required before it can be marked as verified.')} />}
      </div>}

      {latestVerification && <Alert
        style={{ marginTop: 10 }} showIcon type={latestVerification.gateStatus === 'Passed' ? 'success' : latestVerification.gateStatus === 'Failed' ? 'error' : 'warning'}
        title={<Space><span>{text('最近一次回归门禁', 'Latest regression gate')}</span><Tag color={gateColor[latestVerification.gateStatus] ?? 'default'}>{({ Passed: text('通过', 'Passed'), Failed: text('失败', 'Failed'), Inconclusive: text('结论不明', 'Inconclusive') }[latestVerification.gateStatus] ?? latestVerification.gateStatus)}</Tag><Typography.Text code>{latestVerification.datasetName}</Typography.Text></Space>}
        description={<div>
          <div>{text(`特征命中数：基线 ${latestVerification.baselineSignatureHits} → 候选 ${latestVerification.candidateSignatureHits}；候选可检查结果 ${latestVerification.candidateInspectableResults}。`, `Signature hits: baseline ${latestVerification.baselineSignatureHits} → candidate ${latestVerification.candidateSignatureHits}; candidate inspectable results ${latestVerification.candidateInspectableResults}.`)}</div>
          <div>{text(`误判为 OK：${latestVerification.baselineSummary.falseOk} → ${latestVerification.candidateSummary.falseOk}；误判为 NG：${latestVerification.baselineSummary.falseNg} → ${latestVerification.candidateSummary.falseNg}；错误：${latestVerification.baselineSummary.errors} → ${latestVerification.candidateSummary.errors}。`, `False OK: ${latestVerification.baselineSummary.falseOk} → ${latestVerification.candidateSummary.falseOk}; false NG: ${latestVerification.baselineSummary.falseNg} → ${latestVerification.candidateSummary.falseNg}; errors: ${latestVerification.baselineSummary.errors} → ${latestVerification.candidateSummary.errors}.`)}</div>
          {latestVerification.reasons.map((x, i) => <div key={`reason-${i}`}>{text(`阻止原因：${x}`, `Blocking reason: ${x}`)}</div>)}
          {latestVerification.warnings.map((x, i) => <div key={`warning-${i}`}>{text(`提示：${x}`, `Note: ${x}`)}</div>)}
        </div>} />}

      {detail.verificationEvidence?.length > 0 && <Table size="small" pagination={false} rowKey="id" dataSource={detail.verificationEvidence.slice(0, 8)} style={{ marginTop: 8 }} columns={[
        { title: text('门禁状态', 'Gate status'), dataIndex: 'gateStatus', width: 110, render: (v: string) => <Tag color={gateColor[v] ?? 'default'}>{({ Passed: text('通过', 'Passed'), Failed: text('失败', 'Failed'), Inconclusive: text('结论不明', 'Inconclusive') }[v] ?? v)}</Tag> },
        { title: text('数据集', 'Dataset'), dataIndex: 'datasetName' },
        { title: text('特征命中', 'Signature hits'), width: 110, render: (_: unknown, row: InvestigationVerificationEvidence) => `${row.baselineSignatureHits} → ${row.candidateSignatureHits}` },
        { title: text('误判为 OK', 'False OK'), width: 100, render: (_: unknown, row: InvestigationVerificationEvidence) => `${row.baselineSummary.falseOk} → ${row.candidateSummary.falseOk}` },
        { title: text('误判为 NG', 'False NG'), width: 100, render: (_: unknown, row: InvestigationVerificationEvidence) => `${row.baselineSummary.falseNg} → ${row.candidateSummary.falseNg}` },
        { title: text('创建时间', 'Created at'), dataIndex: 'createdAt', width: 170, render: (v: string) => new Date(v).toLocaleString('zh-CN') }
      ]} />}

      <Table size="small" pagination={false} rowKey="runId" dataSource={detail.evidenceRuns.slice(0, 12)} style={{ marginTop: 8 }} columns={[
        { title: text('证据运行', 'Evidence runs'), dataIndex: 'runId', render: (v: string) => <Typography.Text code>{v.slice(0, 12)}</Typography.Text> },
        { title: text('运行时间', 'Started at'), dataIndex: 'startedAt', width: 170, render: (v: string) => new Date(v).toLocaleString('zh-CN') },
        { title: text('判定结果', 'Disposition'), dataIndex: 'disposition', width: 100, render: (v: string) => <Tag>{v === 'OK' ? text('合格', 'Pass') : v === 'NG' ? text('不合格', 'Fail') : v}</Tag> },
        { title: text('运行耗时（毫秒）', 'Run duration (ms)'), dataIndex: 'totalDurationMs', width: 110, render: (v: number) => v.toFixed(1) },
        { title: text('节点耗时（毫秒）', 'Node duration (ms)'), dataIndex: 'nodeDurationMs', width: 110, render: (v?: number | null) => v == null ? '—' : v.toFixed(2) }
      ]} />
    </div> : <Alert type="info" showIcon title={text('此特征尚未登记为工程问题', 'This signature is not yet registered as an engineering issue')} description={text('当故障需要明确负责人、调查、处理和验证时，可创建问题案例，避免信息只留在运行追踪中。', 'When a fault needs a clear owner, investigation, action and verification, create an issue case so the information does not stay only in the run trace.')} />}

    {trends && <div className="signature-trends">
      <div className="investigation-stats">
        <Statistic title="Tracked cases" value={trends.trackedCases} />
        <Statistic title="Active" value={trends.activeCases} />
        <Statistic title="Verified / closed" value={trends.verifiedOrClosedCases} />
        <Statistic title="30d linked evidence" value={trends.evidenceOccurrences} />
      </div>
      <Table size="small" pagination={false} rowKey="caseId" dataSource={trends.topSignatures} columns={[
        { title: 'Top signature · 30d', dataIndex: 'title' },
        { title: 'Node', dataIndex: 'primaryNodeType', width: 150, render: (v?: string | null) => v ?? 'workflow' },
        { title: 'Category', dataIndex: 'category', width: 160, render: (v: string) => <Tag>{v}</Tag> },
        { title: 'Status', dataIndex: 'status', width: 110, render: (v: string) => <Tag color={statusColor[v] ?? 'default'}>{v}</Tag> },
        { title: 'Occurrences', dataIndex: 'occurrences', width: 100 },
        { title: 'Last seen', dataIndex: 'lastSeenAt', width: 120, render: (v: string) => v && v !== '0001-01-01T00:00:00+00:00' ? new Date(v).toLocaleDateString() : '—' }
      ]} />
      {trends.timeline.length > 0 && <div className="signature-trend-strip" title="Tracked signature evidence by day">
        {trends.timeline.slice(-30).map((x) => <span key={x.day} style={{ height: `${Math.max(6, Math.min(42, x.total * 6))}px` }} title={`${x.day}: ${x.total}`} />)}
      </div>}
    </div>}
  </section>;
}
