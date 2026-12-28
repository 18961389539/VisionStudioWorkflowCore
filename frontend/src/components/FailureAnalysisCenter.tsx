import { lazy, Suspense, useCallback, useEffect, useMemo, useState } from 'react';
import {
  Alert, Button, Card, Col, Descriptions, Input, Modal, Row, Select, Space, Table, Tag, Typography, message
} from 'antd';
import { apiJson } from '../services/apiClient';
import { failureAnalysis as faApi, traces as tracesApi, validation as validationApi } from '../services/endpoints';
import type { ValidationRunSummary } from '../domain/types';
import { useI18n } from '../i18n/provider';

const ReplayDebuggerPanel = lazy(() => import('./ReplayDebuggerPanel'));

type FailureAnalysisRecommendation = {
  suspectNodeId: string;
  suspectNodeName: string;
  parameterName: string;
  currentValue: number;
  suggestedValue: number;
  unit: string;
  historicalFalsePositives: number;
  projectedFalsePositives?: number | null;
  introducedFalseNegatives?: number | null;
  validationSampleCount?: number | null;
  independentValidationRequired: boolean;
  independentValidationPassed: boolean;
  validationRunId?: string | null;
  candidateRecipeEligible: boolean;
};

type AutoFailureDiagnosisSummary = {
  abnormalNodeId: string;
  abnormalNodeName: string;
  abnormalNodeType: string;
  primarySuspectCause: string;
  historicalOkValidCalipersText?: string | null;
  currentValidCalipersText?: string | null;
  historicalOkContrast?: number | null;
  currentContrast?: number | null;
  currentMinContrast?: number | null;
  historicalOkRunId?: string | null;
  adviceText: string;
  quickActions: { actionId: string; label: string; description: string }[];
};

type FailureAnalysisReport = {
  analysisId: string;
  runId: string;
  direction: string;
  firstFailingNode?: { nodeId: string; nodeType: string; nodeName: string; executionSequence: number; reason: string } | null;
  suspectParameter?: { nodeId: string; parameterName: string; currentValue: number; suggestedValue: number; unit: string; explanation: string } | null;
  thresholdProximity: { isNearThreshold: boolean; summary: string };
  alignmentShift: { hasShift: boolean; summary: string };
  brightnessAnomaly: { hasAnomaly: boolean; summary: string };
  newNormalAppearance: { likelyNewNormalAppearance: boolean; recentSimilarOverrides: number; summary: string };
  missesRisk: { riskLevel: string; estimatedIntroducedMisses: number; summary: string };
  recommendation?: FailureAnalysisRecommendation | null;
  analyzedAt: string;
  autoDiagnosis?: AutoFailureDiagnosisSummary | null;
};

type FailureAnalysisRecord = {
  report: FailureAnalysisReport;
  jobId?: string | null;
  jobVersion?: number | null;
  datasetId?: string | null;
  status: string;
  promotedJobVersion?: number | null;
  createdAt: string;
};

type Props = {
  open?: boolean;
  onClose?: () => void;
  embedded?: boolean;
};

export default function FailureAnalysisCenter({ open = true, onClose, embedded = false }: Props) {
  const { lang, dateLocale } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [messageApi, contextHolder] = message.useMessage();

  const [records, setRecords] = useState<FailureAnalysisRecord[]>([]);
  const [selectedId, setSelectedId] = useState<string>();
  const [datasets, setDatasets] = useState<{ id: string; name: string }[]>([]);
  const [datasetId, setDatasetId] = useState<string>();
  const [runs, setRuns] = useState<{ runId: string; status: string; summary?: ValidationRunSummary | null }[]>([]);
  const [candidateRunId, setCandidateRunId] = useState<string>();
  const [busy, setBusy] = useState(false);
  const [loading, setLoading] = useState(false);
  const [loadError, setLoadError] = useState<string>();
  const [searchQuery, setSearchQuery] = useState('');
  const [directionFilter, setDirectionFilter] = useState<string>('ALL');
  const [replayOpen, setReplayOpen] = useState(false);
  const [previewBroken, setPreviewBroken] = useState(false);
  const [ngRunIdInput, setNgRunIdInput] = useState('');
  const [compareOkOpen, setCompareOkOpen] = useState(false);

  const load = useCallback(async () => {
    setLoading(true);
    setLoadError(undefined);
    try {
      const [list, ds] = await Promise.all([
        apiJson<FailureAnalysisRecord[]>(faApi.list()),
        apiJson<{ id: string; name: string }[]>(validationApi.datasets),
      ]);
      setRecords(list);
      setDatasets(ds);
      setSelectedId((prev) => prev ?? list[0]?.report.analysisId);
      setDatasetId((prev) => prev ?? ds[0]?.id);
    } catch (err) {
      setLoadError(err instanceof Error ? err.message : text('加载失败分析记录失败', 'Failed to load failure analysis records'));
    } finally {
      setLoading(false);
    }
  }, [text]);

  useEffect(() => {
    if (open) void load();
  }, [open, load]);

  useEffect(() => {
    if (!open || !datasetId) return;
    apiJson<{ runId: string; status: string; summary?: ValidationRunSummary | null }[]>(validationApi.datasetRuns(datasetId))
      .then((list) => {
        const completed = list.filter(r => r.status === 'Completed');
        setRuns(completed);
        setCandidateRunId(completed[0]?.runId);
      })
      .catch(() => setRuns([]));
  }, [open, datasetId]);

  const filteredRecords = useMemo(() => {
    const q = searchQuery.trim().toLowerCase();
    return records.filter((item) => {
      if (directionFilter !== 'ALL' && item.report.direction !== directionFilter) return false;
      if (!q) return true;
      return item.report.runId.toLowerCase().includes(q)
        || item.report.analysisId.toLowerCase().includes(q)
        || (item.report.firstFailingNode?.nodeName ?? '').toLowerCase().includes(q);
    });
  }, [records, searchQuery, directionFilter]);

  const selected = filteredRecords.find(r => r.report.analysisId === selectedId) ?? filteredRecords[0] ?? records.find(r => r.report.analysisId === selectedId) ?? records[0];
  const selectedRunId = selected?.report.runId;
  useEffect(() => {
    setPreviewBroken(false);
  }, [selectedRunId]);
  const rec = selected?.report.recommendation;

  const verifyOnDataset = async () => {
    if (!selected || !datasetId || !candidateRunId) {
      void messageApi.warning(text('请选择独立验证集与已完成验证运行', 'Select an independent dataset and completed validation run'));
      return;
    }
    setBusy(true);
    try {
      const updated = await apiJson<FailureAnalysisRecord>(faApi.verifyDataset(selected.report.analysisId), {
        method: 'POST',
        body: JSON.stringify({ datasetId, candidateValidationRunId: candidateRunId }),
      });
      setRecords(prev => prev.map(item => item.report.analysisId === updated.report.analysisId ? updated : item));
      if (updated.report.recommendation?.independentValidationPassed) {
        void messageApi.success(text('独立验证集验证通过（新增漏检为 0），已允许进入候选配方', 'Independent validation passed (0 introduced misses); eligible for candidate recipe'));
      } else {
        void messageApi.error(text('独立验证集检测到新增漏检，禁止进入候选配方', 'Independent validation detected introduced misses; promotion blocked'));
      }
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('验证失败', 'Verification failed'));
    } finally {
      setBusy(false);
    }
  };

  const promoteCandidate = async () => {
    if (!selected || !selected.jobId) {
      void messageApi.warning(text('该分析记录缺少关联工单 ID', 'Missing associated Job ID'));
      return;
    }
    setBusy(true);
    try {
      const updated = await apiJson<FailureAnalysisRecord>(faApi.promoteCandidate(selected.report.analysisId), {
        method: 'POST',
        body: JSON.stringify({ jobId: selected.jobId }),
      });
      setRecords(prev => prev.map(item => item.report.analysisId === updated.report.analysisId ? updated : item));
      void messageApi.success(text(`已生成候选配方版本 v${updated.promotedJobVersion}`, `Created candidate recipe v${updated.promotedJobVersion}`));
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('生成候选配方失败', 'Promotion failed'));
    } finally {
      setBusy(false);
    }
  };

  const analyzeNgRun = async () => {
    const target = ngRunIdInput.trim();
    if (!target) {
      void messageApi.warning(text('请输入 NG 运行记录 ID (RunId)', 'Please enter an NG RunId'));
      return;
    }
    setBusy(true);
    try {
      const created = await apiJson<FailureAnalysisRecord>(faApi.analyzeNg(target), { method: 'POST' });
      setRecords(prev => [created, ...prev.filter(r => r.report.analysisId !== created.report.analysisId)]);
      setSelectedId(created.report.analysisId);
      void messageApi.success(text('已完成 NG 失败自动定位分析', 'Completed AI failure localization analysis'));
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('AI 分析本次失败出错', 'Failed to analyze NG run'));
    } finally {
      setBusy(false);
    }
  };

  const summaryRows = rec ? [
    { item: text('误检节点', 'Suspect Node'), value: rec.suspectNodeName },
    { item: text(`当前 ${rec.parameterName}`, `Current ${rec.parameterName}`), value: `${rec.currentValue} ${rec.unit}`.trim() },
    { item: text(`建议 ${rec.parameterName}`, `Suggested ${rec.parameterName}`), value: `${rec.suggestedValue} ${rec.unit}`.trim() },
    { item: text('历史误检', 'Historical FP'), value: `${rec.historicalFalsePositives} ${text('件', 'cases')}` },
    { item: text('调整后误检', 'Projected FP'), value: rec.projectedFalsePositives != null ? `${rec.projectedFalsePositives} ${text('件', 'cases')}` : text('待独立验证集验证', 'Pending validation') },
    { item: text('新增漏检', 'Introduced FN'), value: rec.introducedFalseNegatives != null ? `${rec.introducedFalseNegatives} ${text('件', 'cases')}` : text('待独立验证集验证', 'Pending validation') },
    { item: text('验证样本', 'Validation Samples'), value: rec.validationSampleCount != null ? `${rec.validationSampleCount.toLocaleString()} ${text('张', 'images')}` : '-' },
  ] : [];

  const content = (
    <div data-testid="failure-analysis-center" style={{ padding: embedded ? 16 : 0 }}>
      {contextHolder}
      <Alert
        type="info"
        showIcon
        style={{ marginBottom: 12 }}
        title={text('打开任意 NG 运行记录点击「AI 分析本次失败」，或在追溯面板将 NG 改判为 OK 时，系统自动追溯首错节点、历史正常基线并给出 5 项快捷排查与验证操作。',
          'Click "AI Analyze Failure" on an NG run or override a trace from NG to OK to locate the first failing node, compare against historical OK baselines, and run the 5 quick actions.')}
        action={
          <Space size={6}>
            <Input
              size="small"
              style={{ width: 200 }}
              value={ngRunIdInput}
              onChange={(e) => setNgRunIdInput(e.target.value)}
              placeholder={text('输入 NG RunId', 'Enter NG RunId')}
            />
            <Button size="small" type="primary" loading={busy} onClick={() => void analyzeNgRun()}>
              {text('AI 分析本次失败', 'AI Analyze Failure')}
            </Button>
          </Space>
        }
      />
      {loadError && (
        <Alert
          type="error"
          showIcon
          style={{ marginBottom: 12 }}
          title={text('失败分析记录加载失败', 'Failed to load failure analysis records')}
          description={loadError}
          action={<Button size="small" onClick={() => void load()}>{text('重试', 'Retry')}</Button>}
        />
      )}

      <Row gutter={12}>
        <Col xs={24} lg={9}>
          <Card
            size="small"
            title={text('误检 / 漏检自动分析记录', 'Failure Analysis Cases')}
            extra={<Button size="small" loading={loading} onClick={() => void load()}>{text('刷新', 'Refresh')}</Button>}
          >
            <Space style={{ width: '100%', marginBottom: 8 }} wrap>
              <Input
                size="small"
                allowClear
                style={{ width: 170 }}
                value={searchQuery}
                onChange={(e) => setSearchQuery(e.target.value)}
                placeholder={text('搜索 Run / 节点', 'Search Run / node')}
              />
              <Select
                size="small"
                style={{ width: 120 }}
                value={directionFilter}
                onChange={setDirectionFilter}
                options={[
                  { value: 'ALL', label: text('全部方向', 'All directions') },
                  { value: 'NG_TO_OK', label: 'NG_TO_OK' },
                  { value: 'OK_TO_NG', label: 'OK_TO_NG' },
                ]}
              />
            </Space>
            <Table<FailureAnalysisRecord>
              size="small"
              loading={loading}
              rowKey={(r) => r.report.analysisId}
              dataSource={filteredRecords}
              pagination={{ pageSize: 8 }}
              onRow={(record) => ({
                onClick: () => setSelectedId(record.report.analysisId),
                style: { cursor: 'pointer', background: record.report.analysisId === selected?.report.analysisId ? 'var(--vs-bg-track)' : undefined },
              })}
              columns={[
                { title: 'Run', dataIndex: ['report', 'runId'], ellipsis: true, width: 100 },
                { title: text('方向', 'Direction'), dataIndex: ['report', 'direction'], width: 95, render: (d: string) => <Tag color={d === 'NG_TO_OK' ? 'orange' : 'red'}>{d}</Tag> },
                {
                  title: text('状态', 'Status'),
                  dataIndex: 'status',
                  ellipsis: true,
                  render: (s: string, row: FailureAnalysisRecord) => (
                    <Space size={4}>
                      <span>{s}</span>
                      {row.promotedJobVersion != null && <Tag color="green">{`v${row.promotedJobVersion}`}</Tag>}
                    </Space>
                  ),
                },
              ]}
            />
          </Card>
        </Col>

        <Col xs={24} lg={15}>
          {selected ? (
            <Space orientation="vertical" style={{ width: '100%' }} size={12}>
              {selected.report.autoDiagnosis && (
                <Card
                  size="small"
                  title={text('自动故障定位报告（检测失败分析）', 'Auto Failure Localization Report')}
                  extra={<Tag color="red">{selected.report.autoDiagnosis.abnormalNodeName}</Tag>}
                >
                  <Descriptions size="small" column={2} bordered style={{ marginBottom: 10 }}>
                    <Descriptions.Item label={text('异常节点', 'Abnormal Node')}>
                      {`${selected.report.autoDiagnosis.abnormalNodeName} (${selected.report.autoDiagnosis.abnormalNodeType})`}
                    </Descriptions.Item>
                    <Descriptions.Item label={text('主要疑因', 'Primary Suspect')}>
                      {selected.report.autoDiagnosis.primarySuspectCause}
                    </Descriptions.Item>
                    {selected.report.autoDiagnosis.historicalOkValidCalipersText && (
                      <Descriptions.Item label={text('历史正常有效卡尺', 'Historical OK Calipers')}>
                        {selected.report.autoDiagnosis.historicalOkValidCalipersText}
                      </Descriptions.Item>
                    )}
                    {selected.report.autoDiagnosis.currentValidCalipersText && (
                      <Descriptions.Item label={text('本次有效卡尺', 'Current Valid Calipers')}>
                        {selected.report.autoDiagnosis.currentValidCalipersText}
                      </Descriptions.Item>
                    )}
                    {selected.report.autoDiagnosis.historicalOkContrast != null && (
                      <Descriptions.Item label={text('历史平均边缘对比度', 'Historical Contrast')}>
                        {selected.report.autoDiagnosis.historicalOkContrast}
                      </Descriptions.Item>
                    )}
                    {selected.report.autoDiagnosis.currentContrast != null && (
                      <Descriptions.Item label={text('本次平均边缘对比度', 'Current Contrast')}>
                        {selected.report.autoDiagnosis.currentContrast}
                      </Descriptions.Item>
                    )}
                    {selected.report.autoDiagnosis.currentMinContrast != null && (
                      <Descriptions.Item label={text('当前最小对比度阈值', 'Current MinContrast')} span={2}>
                        {selected.report.autoDiagnosis.currentMinContrast}
                      </Descriptions.Item>
                    )}
                    <Descriptions.Item label={text('排查与调参建议', 'Advice')} span={2}>
                      {selected.report.autoDiagnosis.adviceText}
                    </Descriptions.Item>
                  </Descriptions>
                  <Space wrap>
                    <Button size="small" onClick={() => setReplayOpen(true)}>
                      {text('查看异常区域', 'View Anomaly Region')}
                    </Button>
                    <Button
                      size="small"
                      disabled={!selected.report.autoDiagnosis.historicalOkRunId}
                      onClick={() => setCompareOkOpen(true)}
                    >
                      {text('对比历史 OK 图片', 'Compare Historical OK')}
                    </Button>
                    <Button
                      size="small"
                      disabled={!selected.report.suspectParameter}
                      onClick={() => {
                        const sp = selected.report.suspectParameter;
                        if (sp) void messageApi.info(text(
                          `候选参数：${sp.parameterName} (${sp.currentValue} → ${sp.suggestedValue}${sp.unit})`,
                          `Candidate parameter: ${sp.parameterName} (${sp.currentValue} → ${sp.suggestedValue}${sp.unit})`
                        ));
                      }}
                    >
                      {text('生成候选参数', 'Generate Candidate Params')}
                    </Button>
                    <Button size="small" loading={busy} onClick={() => void verifyOnDataset()}>
                      {text('批量回放验证', 'Batch Replay Verify')}
                    </Button>
                    <Button
                      size="small"
                      type="primary"
                      disabled={!selected.report.recommendation?.candidateRecipeEligible}
                      loading={busy}
                      onClick={() => void promoteCandidate()}
                    >
                      {text('保存已验证案例', 'Save Verified Case')}
                    </Button>
                  </Space>
                </Card>
              )}
              <Card
                size="small"
                title={text('7 项自动根因诊断', '7-Point Automated Diagnostics')}
                extra={<Space size={8}>
                  <Typography.Text type="secondary">{new Date(selected.report.analyzedAt).toLocaleString(dateLocale)}</Typography.Text>
                  <Button size="small" type="primary" ghost onClick={() => setReplayOpen(true)}>
                    {text('回放调试', 'Replay & debug')}
                  </Button>
                </Space>}
              >
                {!previewBroken && (
                  <div style={{ marginBottom: 10 }}>
                    <img
                      src={tracesApi.preview(selected.report.runId)}
                      alt={selected.report.runId}
                      onError={() => setPreviewBroken(true)}
                      style={{ maxWidth: '100%', maxHeight: 180, objectFit: 'contain', borderRadius: 6, border: '1px solid var(--vs-border-frame)' }}
                    />
                  </div>
                )}
                <Descriptions size="small" column={1} bordered>
                  <Descriptions.Item label={text('1. 首错节点', '1. First Failing Node')}>
                    {selected.report.firstFailingNode
                      ? `${selected.report.firstFailingNode.nodeName} (${selected.report.firstFailingNode.nodeType}) — ${selected.report.firstFailingNode.reason}`
                      : '-'}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('2. 导致判定失败的参数', '2. Causing Parameter')}>
                    {selected.report.suspectParameter?.explanation ?? '-'}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('3. 缺陷面积/特征接近阈值', '3. Threshold Proximity')}>
                    <Tag color={selected.report.thresholdProximity.isNearThreshold ? 'gold' : 'default'}>
                      {selected.report.thresholdProximity.isNearThreshold ? text('接近阈值', 'Near Threshold') : text('非边界', 'Non-Boundary')}
                    </Tag>
                    {selected.report.thresholdProximity.summary}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('4. 定位结果偏移', '4. Alignment Shift')}>
                    <Tag color={selected.report.alignmentShift.hasShift ? 'red' : 'green'}>
                      {selected.report.alignmentShift.hasShift ? text('存在偏移', 'Shifted') : text('正常', 'Normal')}
                    </Tag>
                    {selected.report.alignmentShift.summary}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('5. 图像亮度异常', '5. Brightness Anomaly')}>
                    <Tag color={selected.report.brightnessAnomaly.hasAnomaly ? 'red' : 'green'}>
                      {selected.report.brightnessAnomaly.hasAnomaly ? text('亮度异常', 'Anomaly') : text('正常', 'Normal')}
                    </Tag>
                    {selected.report.brightnessAnomaly.summary}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('6. 新正常外观判断', '6. New Normal Appearance')}>
                    <Tag color={selected.report.newNormalAppearance.likelyNewNormalAppearance ? 'blue' : 'default'}>
                      {selected.report.newNormalAppearance.likelyNewNormalAppearance ? text('疑似新正常外观', 'Likely New Normal') : text('未确认', 'Unlikely')}
                    </Tag>
                    {selected.report.newNormalAppearance.summary}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('7. 新增漏检风险', '7. Introduced Misses Risk')}>
                    <Tag color={selected.report.missesRisk.riskLevel === 'Low' ? 'green' : 'orange'}>
                      {selected.report.missesRisk.riskLevel}
                    </Tag>
                    {selected.report.missesRisk.summary}
                  </Descriptions.Item>
                </Descriptions>
              </Card>

              <Card
                size="small"
                title={text('调参建议与独立验证集门禁', 'Tuning Recommendation & Independent Validation Gate')}
                extra={rec && (
                  <Tag color={rec.candidateRecipeEligible ? 'green' : 'gold'}>
                    {rec.candidateRecipeEligible
                      ? text('验证通过：可进入候选配方', 'Verified: Candidate Eligible')
                      : text('待独立验证集验证', 'Pending Independent Validation')}
                  </Tag>
                )}
              >
                {rec ? (
                  <>
                    <Table
                      size="small"
                      pagination={false}
                      rowKey="item"
                      dataSource={summaryRows}
                      columns={[
                        { title: text('分析项', 'Analysis Item'), dataIndex: 'item', width: 180 },
                        { title: text('结果', 'Result'), dataIndex: 'value' },
                      ]}
                      style={{ marginBottom: 12 }}
                    />
                    <Space wrap>
                      <Select
                        style={{ width: 220 }}
                        placeholder={text('选择独立验证集', 'Select independent dataset')}
                        value={datasetId}
                        options={datasets.map(d => ({ value: d.id, label: d.name }))}
                        onChange={setDatasetId}
                      />
                      <Select
                        style={{ width: 280 }}
                        placeholder={text('选择验证运行', 'Select validation run')}
                        value={candidateRunId}
                        options={runs.map(r => ({
                          value: r.runId,
                          label: r.summary
                            ? `${r.runId.slice(0, 10)} · ${typeof r.summary.accuracy === 'number' ? `${(r.summary.accuracy * 100).toFixed(1)}%` : '-'} · FP ${r.summary.falseOk} · FN ${r.summary.falseNg}`
                            : r.runId,
                        }))}
                        onChange={setCandidateRunId}
                      />
                      <Button
                        type="primary"
                        loading={busy}
                        onClick={() => void verifyOnDataset()}
                        data-testid="verify-dataset-btn"
                      >
                        {text('独立验证集验证', 'Verify on Independent Dataset')}
                      </Button>
                      <Button
                        disabled={!rec.candidateRecipeEligible}
                        loading={busy}
                        onClick={() => void promoteCandidate()}
                        data-testid="promote-candidate-btn"
                      >
                        {text('进入候选配方', 'Promote to Candidate Recipe')}
                      </Button>
                    </Space>
                  </>
                ) : (
                  <Typography.Text type="secondary">
                    {text('本次记录未生成可自动调节的数值参数建议。', 'No tunable numeric parameter suggestion generated for this case.')}
                  </Typography.Text>
                )}
              </Card>
            </Space>
          ) : (
            <Card size="small">
              <Typography.Text type="secondary">
                {text('暂无误检/漏检自动分析记录。在追溯面板将 NG 改判为 OK 后将自动出现在此处。', 'No failure analysis records yet. Override a trace from NG to OK to trigger automatic analysis.')}
              </Typography.Text>
            </Card>
          )}
        </Col>
      </Row>
      {compareOkOpen && selected?.report.autoDiagnosis?.historicalOkRunId && (
        <Modal
          open={compareOkOpen}
          width={860}
          title={text('NG 异常图像 vs 历史 OK 图像对比', 'NG Anomaly vs Historical OK Comparison')}
          footer={null}
          onCancel={() => setCompareOkOpen(false)}
        >
          <Row gutter={12}>
            <Col span={12}>
              <Card size="small" title={text(`当前 NG (${selected.report.runId})`, `Current NG (${selected.report.runId})`)}>
                <img
                  src={tracesApi.preview(selected.report.runId)}
                  alt={selected.report.runId}
                  style={{ width: '100%', maxHeight: 320, objectFit: 'contain' }}
                />
              </Card>
            </Col>
            <Col span={12}>
              <Card size="small" title={text(`历史 OK (${selected.report.autoDiagnosis.historicalOkRunId})`, `Historical OK (${selected.report.autoDiagnosis.historicalOkRunId})`)}>
                <img
                  src={tracesApi.preview(selected.report.autoDiagnosis.historicalOkRunId)}
                  alt={selected.report.autoDiagnosis.historicalOkRunId}
                  style={{ width: '100%', maxHeight: 320, objectFit: 'contain' }}
                />
              </Card>
            </Col>
          </Row>
        </Modal>
      )}
      {replayOpen && selected && (
        <Suspense fallback={null}>
          <ReplayDebuggerPanel
            open={replayOpen}
            runId={selected.report.runId}
            initialNodeId={selected.report.firstFailingNode?.nodeId}
            onClose={() => setReplayOpen(false)}
          />
        </Suspense>
      )}
    </div>
  );

  if (embedded) return content;

  return (
    <Modal
      open={open}
      onCancel={onClose}
      footer={null}
      width={1180}
      title={text('检测失败分析中心', 'Detection Failure Analysis Center')}
      destroyOnHidden
    >
      {content}
    </Modal>
  );
}
