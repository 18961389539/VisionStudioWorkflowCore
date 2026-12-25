import { useCallback, useEffect, useState } from 'react';
import {
  Alert, Button, Card, Checkbox, Col, Descriptions, Divider, Input, InputNumber, Modal, Row, Select,
  Space, Statistic, Table, Tag, Typography, message
} from 'antd';
import { apiJson } from '../services/apiClient';
import { acceptanceReports as accApi, ai, jobs as jobsApi, metrology as metrologyApi, validation as valApi } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type ConfusionMatrix = {
  expectedOkTotal?: number;
  expectedNgTotal?: number;
  unlabeledTotal?: number;
  labeledTotal?: number;
  judgedTotal?: number;
  trueOk?: number;
  trueNg?: number;
  falseOk?: number;
  falseNg?: number;
  review?: number;
  error?: number;
  unknown?: number;
  skipped?: number;
  cancelled?: number;
  expectedNgReview?: number;
  expectedNgError?: number;
  expectedNgUnknown?: number;
  expectedNgSkipped?: number;
  expectedNgCancelled?: number;
  automaticCoverage?: number | null;
  judgedAccuracy?: number | null;
  falsePositiveRate?: number | null;
  falseNegativeRate?: number | null;
};

type AcceptanceReport = {
  project: {
    reportId: string;
    projectName: string;
    customerName: string;
    equipmentCode: string;
    stationId: string;
    lineName: string;
    preparedBy: string;
    generatedAt: string;
  };
  hardware: {
    cameras: { id: string; name: string; driver: string; exposureUs: number; gainDb: number }[];
    lights: { id: string; name: string; channelCount: number; channelSummary: string }[];
    optics: { focusActuatorId?: string | null; focusPositionMm?: number | null; polarizerMode?: string | null; polarizerAngleDeg?: number | null };
  };
  versions: { softwareVersion: string; jobId?: string | null; recipeVersion?: number | null; workflowId?: string | null };
  qualityRates: {
    totalValidated: number;
    falsePositiveCount: number;
    falsePositiveRate: number | null;
    falseNegativeCount: number;
    falseNegativeRate: number | null;
    detectionAccuracy: number | null;
    confusionMatrix?: ConfusionMatrix | null;
  };
  repeatability: {
    studyId?: string | null;
    studyName?: string | null;
    qualityGrade: string;
    accuracyClaim: string;
    unit: string;
    mean?: number | null;
    standardDeviation?: number | null;
    cpk?: number | null;
    status?: string | null;
    reasonCode?: string | null;
    required?: boolean;
    matched?: boolean;
    valid?: boolean;
    issue?: string | null;
  };
  takt: { sampleCount: number; p50Ms: number; p95Ms: number; p99Ms: number; targetTaktMs: number; meetsTakt: boolean };
  stability: { totalRuns: number; successRuns: number; faultedRuns: number; uptimePercent: number | null; longestSuccessStreak: number; droppedFrames: number };
  failureSamples: { runId: string; disposition: string; failingNode?: string | null; reason: string }[];
  signOff: { conclusion: string; summary: string; conditions: string[]; customerRepresentative: string; supplierRepresentative: string; acceptanceDate: string };
  evidence?: {
    stationId: string;
    traceSource?: string | null;
    traceCount: number;
    jobId?: string | null;
    recipeVersion?: number | null;
    workflowHash?: string | null;
    dependencyManifestHash?: string | null;
    datasetId?: string | null;
    validationRunId?: string | null;
    from?: string | null;
    to?: string | null;
    metrologyStudyId?: string | null;
    metrologyRequired: boolean;
    metrologyMatched: boolean;
    issues: string[];
    blockers: string[];
  } | null;
  nodeInventory?: { nodeId: string; name: string; type: string; parameterCount: number }[];
  parameterInventory?: { target: string; valueSummary: string; source: string }[];
  testSamples?: { sampleId: string; source: string; actualDisposition: string; durationMs: number; note?: string | null }[];
  measurementResults?: { metricName: string; unit: string; nominal?: number | null; mean?: number | null; stdDev?: number | null; cpk?: number | null; grade: string }[];
  exceptionRecords?: { source: string; code: string; severity: string; message: string; occurredAt: string; status: string }[];
};

type Props = {
  open?: boolean;
  onClose?: () => void;
  embedded?: boolean;
};

export type AcceptanceSummaryAiResponse = {
  evaluationId: string;
  reportId: string;
  reportType: string;
  projectName: string;
  customerName: string;
  equipmentCode: string;
  conclusion: string;
  passRatePercent?: number | null;
  totalValidatedSamples: number;
  detectionAccuracy?: number | null;
  falsePositiveRate?: number | null;
  falseNegativeRate?: number | null;
  meetsTakt: boolean;
  taktP95Ms: number;
  targetTaktMs: number;
  uptimePercent?: number | null;
  blockers: string[];
  remainingRisks: string[];
  customerSummary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

export type BenchmarkPluginFinding = {
  pluginId: string;
  runId: string;
  pluginVersion: string;
  status: string;
  regressionStatus?: string | null;
  bestP95Ms?: number | null;
  bestThroughputPerSecond?: number | null;
  observedWorkingSetBytes?: number | null;
  maxFailureRate: number;
  hasLatencyRegression: boolean;
  hasMemoryRegression: boolean;
  hasHighFailureRate: boolean;
  issues: string[];
  recommendations: string[];
};

export type BenchmarkExplainAiResponse = {
  evaluationId: string;
  pluginId?: string | null;
  evaluatedRunCount: number;
  degradedPluginCount: number;
  highFailurePluginCount: number;
  findings: BenchmarkPluginFinding[];
  optimizationSuggestions: string[];
  summary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

function toLocalInputValue(date: Date): string {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

function formatRate(value: number | null | undefined, noSamplesLabel: string): string {
  return value == null ? noSamplesLabel : `${(value * 100).toFixed(2)}%`;
}

export default function AcceptanceReportPanel({ open = true, onClose, embedded = false }: Props) {
  const { lang, t } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();

  const [reportType, setReportType] = useState<'FAT' | 'SAT'>('FAT');
  const [projectName, setProjectName] = useState(text('锂电池顶盖焊缝缺陷检测', 'Battery Lid Weld Defect Inspection'));
  const [customerName, setCustomerName] = useState(text('客户制造中心', 'Customer Manufacturing Center'));
  const [equipmentCode, setEquipmentCode] = useState('VS-AOI-001');
  const [stationId, setStationId] = useState('Station-1');
  const [targetTaktMs, setTargetTaktMs] = useState(500);
  const [jobId, setJobId] = useState<string>();
  const [datasetId, setDatasetId] = useState<string>();
  const [validationRunId, setValidationRunId] = useState<string>();
  const [recipeVersion, setRecipeVersion] = useState<number>();
  const [from, setFrom] = useState(() => toLocalInputValue(new Date(Date.now() - 24 * 60 * 60 * 1000)));
  const [to, setTo] = useState(() => toLocalInputValue(new Date()));
  const [metrologyStudyId, setMetrologyStudyId] = useState<string>();
  const [requireMetrologyStudy, setRequireMetrologyStudy] = useState(false);
  const [customerRep, setCustomerRep] = useState('');
  const [supplierRep, setSupplierRep] = useState('');

  const [jobs, setJobs] = useState<{ id: string; name: string }[]>([]);
  const [datasets, setDatasets] = useState<{ id: string; name: string }[]>([]);
  const [runs, setRuns] = useState<{ runId: string; status: string }[]>([]);
  const [recipeVersions, setRecipeVersions] = useState<{ version: number; published?: boolean }[]>([]);
  const [metrologyStudies, setMetrologyStudies] = useState<{ id: string; name: string; status?: string; qualityGrade?: string }[]>([]);
  const [report, setReport] = useState<AcceptanceReport | null>(null);
  const [busy, setBusy] = useState(false);
  const [aiSummaryLoading, setAiSummaryLoading] = useState(false);
  const [aiSummaryError, setAiSummaryError] = useState<string>();
  const [aiSummary, setAiSummary] = useState<AcceptanceSummaryAiResponse | null>(null);
  const [benchmarkLoading, setBenchmarkLoading] = useState(false);
  const [benchmarkError, setBenchmarkError] = useState<string>();
  const [benchmarkExplain, setBenchmarkExplain] = useState<BenchmarkExplainAiResponse | null>(null);

  const loadRefs = useCallback(async () => {
    try {
      const [jobList, dsList, existing, studies] = await Promise.all([
        apiJson<{ id: string; name: string }[]>(jobsApi.list),
        apiJson<{ id: string; name: string }[]>(valApi.datasets),
        apiJson<AcceptanceReport[]>(accApi.list),
        apiJson<{ id: string; name: string; status?: string; qualityGrade?: string }[]>(metrologyApi.studies).catch(() => []),
      ]);
      setJobs(jobList);
      setDatasets(dsList);
      setMetrologyStudies(Array.isArray(studies) ? studies : []);
      if (existing.length > 0 && !report) setReport(existing[0]);
      if (!jobId && jobList.length > 0) setJobId(jobList[0].id);
      if (!datasetId && dsList.length > 0) setDatasetId(dsList[0].id);
    } catch {
      // Ignore transient load error
    }
  }, [jobId, datasetId, report]);

  useEffect(() => {
    if (open) void loadRefs();
  }, [open, loadRefs]);

  useEffect(() => {
    if (!open || !jobId) {
      setRecipeVersions([]);
      setRecipeVersion(undefined);
      return;
    }
    apiJson<{ publishedVersion?: number | null; latestVersion?: number | null; versions?: { version: number; published?: boolean }[] }>(
      jobsApi.byId(jobId)
    )
      .then((job) => {
        const versions = job.versions ?? [];
        setRecipeVersions(versions);
        setRecipeVersion(job.publishedVersion ?? job.latestVersion ?? versions[0]?.version);
      })
      .catch(() => {
        setRecipeVersions([]);
        setRecipeVersion(undefined);
      });
  }, [open, jobId]);

  useEffect(() => {
    if (!open || !datasetId) return;
    apiJson<{ runId: string; status: string }[]>(valApi.datasetRuns(datasetId))
      .then((list) => {
        const completed = list.filter(r => r.status === 'Completed');
        setRuns(completed);
        setValidationRunId(completed[0]?.runId);
      })
      .catch(() => setRuns([]));
  }, [open, datasetId]);

  const buildGeneratePayload = () => ({
    reportType,
    projectName,
    customerName,
    equipmentCode,
    stationId,
    jobId: jobId || null,
    recipeVersion: recipeVersion ?? null,
    from: from ? new Date(from).toISOString() : null,
    to: to ? new Date(to).toISOString() : null,
    datasetId: datasetId || null,
    validationRunId: validationRunId || null,
    metrologyStudyId: metrologyStudyId || null,
    requireMetrologyStudy,
    targetTaktMs,
    customerRepresentative: customerRep || '________________',
    supplierRepresentative: supplierRep || '________________',
  });

  const generateReport = async () => {
    setBusy(true);
    try {
      const generated = await apiJson<AcceptanceReport>(accApi.generate, {
        method: 'POST',
        body: JSON.stringify(buildGeneratePayload()),
      });
      setReport(generated);
      void messageApi.success(text(`已生成验收报告 ${generated.project.reportId}`, `Generated acceptance report ${generated.project.reportId}`));
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('生成报告失败', 'Failed to generate report'));
    } finally {
      setBusy(false);
    }
  };

  const summarizeAcceptanceWithAi = async () => {
    setAiSummaryLoading(true);
    setAiSummaryError(undefined);
    try {
      const result = await apiJson<AcceptanceSummaryAiResponse>(ai.acceptanceSummarize, {
        method: 'POST',
        body: JSON.stringify(
          report?.project.reportId
            ? { reportId: report.project.reportId, useAiNarrative: true }
            : { generateRequest: buildGeneratePayload(), useAiNarrative: true }
        ),
        errorLabel: text('AI 验收总结失败', 'AI acceptance summary failed'),
      });
      setAiSummary(result);
    } catch (err) {
      setAiSummaryError(err instanceof Error ? err.message : text('AI 验收总结失败', 'AI acceptance summary failed'));
    } finally {
      setAiSummaryLoading(false);
    }
  };

  const explainBenchmarksWithAi = async () => {
    setBenchmarkLoading(true);
    setBenchmarkError(undefined);
    try {
      const result = await apiJson<BenchmarkExplainAiResponse>(ai.pluginBenchmarkExplain, {
        method: 'POST',
        body: JSON.stringify({ maxRuns: 20, useAiNarrative: true }),
        errorLabel: text('AI 插件基准解读失败', 'AI plugin benchmark explanation failed'),
      });
      setBenchmarkExplain(result);
    } catch (err) {
      setBenchmarkError(err instanceof Error ? err.message : text('AI 插件基准解读失败', 'AI plugin benchmark explanation failed'));
    } finally {
      setBenchmarkLoading(false);
    }
  };

  const conclusionColor: Record<string, string> = { PASS: 'green', CONDITIONAL_PASS: 'gold', FAIL: 'red' };

  const content = (
    <div data-testid="acceptance-report-panel" style={{ padding: embedded ? 16 : 0 }}>
      {contextHolder}
      <Row gutter={12}>
        <Col xs={24} lg={8}>
          <Card size="small" title={text('验收报告参数配置', 'Acceptance Report Configuration')}>
            <Space orientation="vertical" style={{ width: '100%' }} size={8}>
              <div>
                <Typography.Text type="secondary">{text('验收类型 (FAT / SAT)', 'Acceptance Type (FAT / SAT)')}</Typography.Text>
                <Select
                  style={{ width: '100%' }}
                  value={reportType}
                  onChange={(v) => setReportType(v)}
                  options={[
                    { value: 'FAT', label: text('FAT（出厂验收报告）', 'FAT (Factory Acceptance Test)') },
                    { value: 'SAT', label: text('SAT（现场验收报告）', 'SAT (Site Acceptance Test)') },
                  ]}
                />
              </div>
              <div>
                <Typography.Text type="secondary">{text('项目名称', 'Project Name')}</Typography.Text>
                <Input value={projectName} onChange={e => setProjectName(e.target.value)} />
              </div>
              <div>
                <Typography.Text type="secondary">{text('客户名称', 'Customer Name')}</Typography.Text>
                <Input value={customerName} onChange={e => setCustomerName(e.target.value)} />
              </div>
              <Row gutter={8}>
                <Col span={12}>
                  <Typography.Text type="secondary">{text('设备编号', 'Equipment Code')}</Typography.Text>
                  <Input value={equipmentCode} onChange={e => setEquipmentCode(e.target.value)} />
                </Col>
                <Col span={12}>
                  <Typography.Text type="secondary">{text('工位', 'Station')}</Typography.Text>
                  <Input value={stationId} onChange={e => setStationId(e.target.value)} />
                </Col>
              </Row>
              <div>
                <Typography.Text type="secondary">{text('关联配方 / 工单', 'Job / Recipe')}</Typography.Text>
                <Select allowClear style={{ width: '100%' }} value={jobId} options={jobs.map(j => ({ value: j.id, label: j.name }))} onChange={setJobId} />
              </div>
              <Row gutter={8}>
                <Col span={12}>
                  <Typography.Text type="secondary">{text('配方版本', 'Recipe Version')}</Typography.Text>
                  <Select
                    allowClear
                    style={{ width: '100%' }}
                    value={recipeVersion}
                    options={recipeVersions.map(v => ({
                      value: v.version,
                      label: `v${v.version}${v.published ? text(' (已发布)', ' (Published)') : ''}`,
                    }))}
                    onChange={setRecipeVersion}
                  />
                </Col>
                <Col span={12}>
                  <Typography.Text type="secondary">{text('目标节拍 (ms)', 'Target Takt (ms)')}</Typography.Text>
                  <InputNumber style={{ width: '100%' }} min={20} max={10000} value={targetTaktMs} onChange={v => setTargetTaktMs(v ?? 500)} />
                </Col>
              </Row>
              <Row gutter={8}>
                <Col span={12}>
                  <Typography.Text type="secondary">{text('时间窗起', 'Window From')}</Typography.Text>
                  <Input type="datetime-local" value={from} onChange={e => setFrom(e.target.value)} />
                </Col>
                <Col span={12}>
                  <Typography.Text type="secondary">{text('时间窗止', 'Window To')}</Typography.Text>
                  <Input type="datetime-local" value={to} onChange={e => setTo(e.target.value)} />
                </Col>
              </Row>
              <div>
                <Typography.Text type="secondary">{text('关联验证数据集', 'Validation Dataset')}</Typography.Text>
                <Select allowClear style={{ width: '100%' }} value={datasetId} options={datasets.map(d => ({ value: d.id, label: d.name }))} onChange={setDatasetId} />
              </div>
              <div>
                <Typography.Text type="secondary">{text('数据集验证运行', 'Validation Run')}</Typography.Text>
                <Select allowClear style={{ width: '100%' }} value={validationRunId} options={runs.map(r => ({ value: r.runId, label: r.runId }))} onChange={setValidationRunId} />
              </div>
              <div>
                <Typography.Text type="secondary">{text('关联计量研究 (MSA)', 'Metrology Study (MSA)')}</Typography.Text>
                <Select
                  allowClear
                  style={{ width: '100%' }}
                  value={metrologyStudyId}
                  options={metrologyStudies.map(s => ({
                    value: s.id,
                    label: `${s.name}${s.status ? ` · ${s.status}` : ''}${s.qualityGrade ? ` · ${s.qualityGrade}` : ''}`,
                  }))}
                  onChange={setMetrologyStudyId}
                />
              </div>
              <div>
                <Checkbox checked={requireMetrologyStudy} onChange={e => setRequireMetrologyStudy(e.target.checked)}>
                  {text('要求有效的 MSA/重复性研究', 'Require a valid MSA/repeatability study')}
                </Checkbox>
              </div>
              <Row gutter={8}>
                <Col span={12}><Input placeholder={text('客户代表', 'Customer Rep')} value={customerRep} onChange={e => setCustomerRep(e.target.value)} /></Col>
                <Col span={12}><Input placeholder={text('交付代表', 'Supplier Rep')} value={supplierRep} onChange={e => setSupplierRep(e.target.value)} /></Col>
              </Row>
              <Button type="primary" block loading={busy} onClick={() => void generateReport()} data-testid="generate-acceptance-btn">
                {text('生成客户验收报告', 'Generate Acceptance Report')}
              </Button>
              <Row gutter={8}>
                <Col span={12}>
                  <Button block loading={aiSummaryLoading} onClick={() => void summarizeAcceptanceWithAi()} data-testid="ai-acceptance-summarize-btn">
                    {text('AI 验收总结', 'AI Acceptance Summary')}
                  </Button>
                </Col>
                <Col span={12}>
                  <Button block loading={benchmarkLoading} onClick={() => void explainBenchmarksWithAi()} data-testid="ai-benchmark-explain-btn">
                    {text('AI 插件基准解读', 'AI Benchmark Insights')}
                  </Button>
                </Col>
              </Row>
            </Space>
          </Card>
        </Col>

        <Col xs={24} lg={16}>
          {report ? (
            <Card
              size="small"
              title={`${text('验收报告预览', 'Acceptance Report Preview')} — ${report.project.reportId}`}
              extra={
                <Space>
                  <Button size="small" href={accApi.exportExcel(report.project.reportId)} target="_blank" data-testid="export-excel-btn">
                    {text('导出 Excel (.xlsx)', 'Export Excel')}
                  </Button>
                  <Button size="small" type="primary" href={accApi.exportPdf(report.project.reportId)} target="_blank" data-testid="export-pdf-btn">
                    {text('导出 PDF', 'Export PDF')}
                  </Button>
                  <Button size="small" href={accApi.previewHtml(report.project.reportId)} target="_blank">
                    {text('打印预览', 'HTML Preview')}
                  </Button>
                </Space>
              }
            >
              <Alert
                type={report.signOff.conclusion === 'PASS' ? 'success' : report.signOff.conclusion === 'FAIL' ? 'error' : 'warning'}
                showIcon
                style={{ marginBottom: 12 }}
                title={<Space><span>{text('验收结论', 'Conclusion')}:</span><Tag color={conclusionColor[report.signOff.conclusion]}>{report.signOff.conclusion}</Tag><span>{report.signOff.summary}</span></Space>}
              />
              <Row gutter={12} style={{ marginBottom: 12 }}>
                <Col span={6}><Statistic title={text('误检率', 'FP Rate')} value={formatRate(report.qualityRates.falsePositiveRate, t('acceptance.noSamples'))} /></Col>
                <Col span={6}><Statistic title={text('漏放率', 'FN Rate')} value={formatRate(report.qualityRates.falseNegativeRate, t('acceptance.noSamples'))} /></Col>
                <Col span={6}><Statistic title={text('P95 节拍', 'P95 Takt')} value={report.takt.p95Ms} precision={1} suffix="ms" /></Col>
                <Col span={6}>
                  <Statistic
                    title={text('运行稳定率', 'Uptime')}
                    value={report.stability.uptimePercent == null ? t('acceptance.noSamples') : report.stability.uptimePercent}
                    precision={report.stability.uptimePercent == null ? undefined : 2}
                    suffix={report.stability.uptimePercent == null ? undefined : '%'}
                  />
                </Col>
              </Row>
              <Descriptions size="small" column={2} bordered style={{ marginBottom: 12 }}>
                <Descriptions.Item label={text('项目 / 设备', 'Project / Equip')}>{report.project.projectName} ({report.project.equipmentCode})</Descriptions.Item>
                <Descriptions.Item label={text('工位 / 时间窗', 'Station / Window')}>
                  {report.evidence?.stationId ?? report.project.stationId}
                  {report.evidence?.from ? ` · ${new Date(report.evidence.from).toLocaleString()}` : ''}
                  {report.evidence?.to ? ` ~ ${new Date(report.evidence.to).toLocaleString()}` : ''}
                </Descriptions.Item>
                <Descriptions.Item label={text('软件 / 配方', 'SW / Recipe')}>{report.versions.softwareVersion} / v{report.versions.recipeVersion ?? '-'}</Descriptions.Item>
                <Descriptions.Item label={text('P50 / P95 / P99 节拍', 'Takt P50/P95/P99')}>{`${report.takt.p50Ms} / ${report.takt.p95Ms} / ${report.takt.p99Ms} ms`}</Descriptions.Item>
                <Descriptions.Item label={text('已判定准确率', 'Judged Accuracy')}>{formatRate(report.qualityRates.confusionMatrix?.judgedAccuracy ?? report.qualityRates.detectionAccuracy, t('acceptance.noSamples'))}</Descriptions.Item>
                <Descriptions.Item label={text('自动判定覆盖率', 'Automatic Coverage')}>{formatRate(report.qualityRates.confusionMatrix?.automaticCoverage, t('acceptance.noSamples'))}</Descriptions.Item>
                <Descriptions.Item label={text('重复测量精度', 'Repeatability')}>
                  {`${report.repeatability.qualityGrade} (${report.repeatability.accuracyClaim})${report.repeatability.studyName ? ` · ${report.repeatability.studyName}` : ''}`}
                </Descriptions.Item>
                <Descriptions.Item label={text('证据哈希', 'Evidence Hashes')}>
                  {`WF: ${report.evidence?.workflowHash ?? '-'} / DEP: ${report.evidence?.dependencyManifestHash ?? '-'}`}
                </Descriptions.Item>
              </Descriptions>
              {report.qualityRates.confusionMatrix && (
                <Descriptions size="small" column={3} bordered style={{ marginBottom: 12 }}>
                  <Descriptions.Item label={text('真 OK / 真 NG 总数', 'Expected OK / NG')}>
                    {`${report.qualityRates.confusionMatrix.expectedOkTotal} / ${report.qualityRates.confusionMatrix.expectedNgTotal}`}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('判对 OK / NG', 'True OK / NG')}>
                    {`${report.qualityRates.confusionMatrix.trueOk} / ${report.qualityRates.confusionMatrix.trueNg}`}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('误判 OK / NG', 'False OK / NG')}>
                    {`${report.qualityRates.confusionMatrix.falseOk} / ${report.qualityRates.confusionMatrix.falseNg}`}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('待复核 / 异常 / 未知', 'Review / Error / Unknown')}>
                    {`${report.qualityRates.confusionMatrix.review ?? 0} / ${report.qualityRates.confusionMatrix.error ?? 0} / ${report.qualityRates.confusionMatrix.unknown ?? 0}`}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('真 NG 待复核 / 异常 / 未知', 'NG Review / Error / Unknown')}>
                    {`${report.qualityRates.confusionMatrix.expectedNgReview ?? 0} / ${report.qualityRates.confusionMatrix.expectedNgError ?? 0} / ${report.qualityRates.confusionMatrix.expectedNgUnknown ?? 0}`}
                  </Descriptions.Item>
                  <Descriptions.Item label={text('未标注', 'Unlabeled')}>
                    {report.qualityRates.confusionMatrix.unlabeledTotal ?? 0}
                  </Descriptions.Item>
                </Descriptions>
              )}
              {report.evidence && (report.evidence.blockers.length > 0 || report.evidence.issues.length > 0) && (
                <Alert
                  type={report.evidence.blockers.length > 0 ? 'error' : 'warning'}
                  style={{ marginBottom: 12 }}
                  title={text('证据校验', 'Evidence Validation')}
                  description={
                    <div>
                      {report.evidence.blockers.map((item, index) => <div key={`b-${index}`}>· {item}</div>)}
                      {report.evidence.issues.map((item, index) => <div key={`i-${index}`}>· {item}</div>)}
                    </div>
                  }
                />
              )}
              {report.repeatability.issue && (
                <Alert type="warning" style={{ marginBottom: 12 }} showIcon title={report.repeatability.issue} />
              )}
              <Divider style={{ margin: '8px 0' }} />
              <Table
                size="small"
                rowKey="runId"
                pagination={{ pageSize: 5 }}
                dataSource={report.failureSamples}
                columns={[
                  { title: 'RunId', dataIndex: 'runId', ellipsis: true },
                  { title: text('判定', 'Disposition'), dataIndex: 'disposition', width: 90 },
                  { title: text('首错节点', 'Failing Node'), dataIndex: 'failingNode', width: 130 },
                  { title: text('原因', 'Reason'), dataIndex: 'reason', ellipsis: true },
                ]}
              />
              {(report.nodeInventory?.length ?? 0) > 0 && (
                <>
                  <Divider style={{ margin: '10px 0' }}>{text('节点清单', 'Node Inventory')}</Divider>
                  <Table
                    size="small"
                    rowKey="nodeId"
                    pagination={{ pageSize: 5 }}
                    dataSource={report.nodeInventory}
                    columns={[
                      { title: text('节点 ID', 'Node ID'), dataIndex: 'nodeId', width: 140 },
                      { title: text('名称', 'Name'), dataIndex: 'name' },
                      { title: text('类型', 'Type'), dataIndex: 'type' },
                      { title: text('参数数', 'Params'), dataIndex: 'parameterCount', width: 80 }
                    ]}
                  />
                </>
              )}
              {(report.parameterInventory?.length ?? 0) > 0 && (
                <>
                  <Divider style={{ margin: '10px 0' }}>{text('参数清单', 'Parameter Inventory')}</Divider>
                  <Table
                    size="small"
                    rowKey={(r) => `${r.source}-${r.target}`}
                    pagination={{ pageSize: 5 }}
                    dataSource={report.parameterInventory}
                    columns={[
                      { title: text('参数目标', 'Target'), dataIndex: 'target' },
                      { title: text('值', 'Value'), dataIndex: 'valueSummary', ellipsis: true },
                      { title: text('来源', 'Source'), dataIndex: 'source', width: 110 }
                    ]}
                  />
                </>
              )}
              {(report.exceptionRecords?.length ?? 0) > 0 && (
                <>
                  <Divider style={{ margin: '10px 0' }}>{text('异常与告警记录', 'Exceptions & Alarms')}</Divider>
                  <Table
                    size="small"
                    rowKey={(r) => `${r.occurredAt}-${r.code}`}
                    pagination={{ pageSize: 5 }}
                    dataSource={report.exceptionRecords}
                    columns={[
                      { title: text('代码', 'Code'), dataIndex: 'code', width: 120 },
                      { title: text('级别', 'Severity'), dataIndex: 'severity', width: 90 },
                      { title: text('消息', 'Message'), dataIndex: 'message', ellipsis: true },
                      { title: text('状态', 'Status'), dataIndex: 'status', width: 95 }
                    ]}
                  />
                </>
              )}
            </Card>
          ) : (
            <Card size="small">
              <Typography.Text type="secondary">
                {text('填写项目与设备信息后点击「生成客户验收报告」，即可一键汇总生成 PDF 与 Excel 交付件。', 'Fill in project and equipment details, then click Generate Acceptance Report to create PDF and Excel deliverables.')}
              </Typography.Text>
            </Card>
          )}
          {aiSummaryError && (
            <Alert type="error" showIcon style={{ marginTop: 12 }} title={aiSummaryError} />
          )}
          {aiSummary && (
            <Card
              size="small"
              style={{ marginTop: 12 }}
              data-testid="ai-acceptance-summary-result"
              title={
                <Space wrap>
                  <Typography.Text strong>{text('AI 验收总结', 'AI Acceptance Summary')}</Typography.Text>
                  <Tag color={conclusionColor[aiSummary.conclusion] ?? 'default'}>{aiSummary.conclusion}</Tag>
                  <Tag color="blue">{text('只读解读', 'Read-only')}</Tag>
                </Space>
              }
            >
              <Typography.Paragraph style={{ marginBottom: 8 }}>{aiSummary.customerSummary}</Typography.Paragraph>
              <Row gutter={12} style={{ marginBottom: 8 }}>
                <Col span={8}>
                  <Statistic
                    title={text('通过率评估', 'Pass Rate')}
                    value={aiSummary.passRatePercent == null ? t('acceptance.noSamples') : aiSummary.passRatePercent}
                    precision={aiSummary.passRatePercent == null ? undefined : 2}
                    suffix={aiSummary.passRatePercent == null ? undefined : '%'}
                  />
                </Col>
                <Col span={8}>
                  <Statistic
                    title={text('已验证样本', 'Validated Samples')}
                    value={aiSummary.totalValidatedSamples}
                  />
                </Col>
                <Col span={8}>
                  <Statistic
                    title={text('节拍 P95 / 目标', 'Takt P95 / Target')}
                    value={`${aiSummary.taktP95Ms} / ${aiSummary.targetTaktMs} ms`}
                    valueStyle={{ fontSize: 16 }}
                  />
                </Col>
              </Row>
              {aiSummary.blockers.length > 0 && (
                <Alert
                  type="error"
                  showIcon
                  style={{ marginBottom: 8 }}
                  title={text('验收阻断项', 'Acceptance Blockers')}
                  description={
                    <ul style={{ margin: '4px 0 0 18px', padding: 0 }}>
                      {aiSummary.blockers.map((item, index) => (
                        <li key={`blocker-${index}`}>{item}</li>
                      ))}
                    </ul>
                  }
                />
              )}
              <div style={{ marginBottom: 8 }}>
                <Typography.Text strong>{text('遗留风险项', 'Remaining Risks')}</Typography.Text>
                {aiSummary.remainingRisks.length === 0 ? (
                  <div>
                    <Typography.Text type="secondary">{text('无遗留风险项。', 'No remaining risks.')}</Typography.Text>
                  </div>
                ) : (
                  <ul style={{ margin: '4px 0 0 18px', padding: 0 }}>
                    {aiSummary.remainingRisks.map((risk, index) => (
                      <li key={`risk-${index}`}>{risk}</li>
                    ))}
                  </ul>
                )}
              </div>
              {aiSummary.narrative && aiSummary.narrative !== aiSummary.customerSummary && (
                <Typography.Paragraph type="secondary" style={{ marginBottom: 0, whiteSpace: 'pre-line' }}>
                  {aiSummary.narrative}
                </Typography.Paragraph>
              )}
            </Card>
          )}
          {benchmarkError && (
            <Alert type="error" showIcon style={{ marginTop: 12 }} title={benchmarkError} />
          )}
          {benchmarkExplain && (
            <Card
              size="small"
              style={{ marginTop: 12 }}
              data-testid="ai-benchmark-explain-result"
              title={
                <Space wrap>
                  <Typography.Text strong>{text('AI 插件基准解读', 'AI Plugin Benchmark Insights')}</Typography.Text>
                  <Tag color={benchmarkExplain.degradedPluginCount > 0 || benchmarkExplain.highFailurePluginCount > 0 ? 'orange' : 'green'}>
                    {benchmarkExplain.degradedPluginCount > 0 || benchmarkExplain.highFailurePluginCount > 0
                      ? text('存在关注项', 'Attention needed')
                      : text('基准正常', 'Healthy')}
                  </Tag>
                  <Tag color="blue">{text('只读分析', 'Read-only')}</Tag>
                </Space>
              }
            >
              <Typography.Paragraph style={{ marginBottom: 8 }}>{benchmarkExplain.summary}</Typography.Paragraph>
              <Space wrap style={{ marginBottom: 8 }}>
                <Tag>{text(`基准运行数 ${benchmarkExplain.evaluatedRunCount}`, `Runs ${benchmarkExplain.evaluatedRunCount}`)}</Tag>
                <Tag color={benchmarkExplain.degradedPluginCount > 0 ? 'orange' : 'default'}>
                  {text(`退化插件 ${benchmarkExplain.degradedPluginCount}`, `Degraded ${benchmarkExplain.degradedPluginCount}`)}
                </Tag>
                <Tag color={benchmarkExplain.highFailurePluginCount > 0 ? 'red' : 'default'}>
                  {text(`高失败插件 ${benchmarkExplain.highFailurePluginCount}`, `High failure ${benchmarkExplain.highFailurePluginCount}`)}
                </Tag>
              </Space>
              {benchmarkExplain.findings.length > 0 && (
                <Space direction="vertical" size={6} style={{ width: '100%', marginBottom: 8 }}>
                  {benchmarkExplain.findings.map((finding) => (
                    <Card key={`${finding.pluginId}-${finding.runId}`} size="small">
                      <Space wrap style={{ marginBottom: 4 }}>
                        <Typography.Text strong>{finding.pluginId}</Typography.Text>
                        <Tag>v{finding.pluginVersion}</Tag>
                        <Tag>{finding.status}</Tag>
                        {finding.hasLatencyRegression && <Tag color="orange">{text('耗时退化', 'Latency regression')}</Tag>}
                        {finding.hasMemoryRegression && <Tag color="orange">{text('内存退化', 'Memory regression')}</Tag>}
                        {finding.hasHighFailureRate && <Tag color="red">{text('失败率偏高', 'High failure')}</Tag>}
                        {finding.bestP95Ms != null && <Tag>{`P95 ${finding.bestP95Ms} ms`}</Tag>}
                      </Space>
                      {finding.issues.map((issue, idx) => (
                        <div key={`issue-${idx}`}><Typography.Text type="secondary">· {issue}</Typography.Text></div>
                      ))}
                      {finding.recommendations.map((rec, idx) => (
                        <div key={`rec-${idx}`}><Typography.Text>· {rec}</Typography.Text></div>
                      ))}
                    </Card>
                  ))}
                </Space>
              )}
              {benchmarkExplain.optimizationSuggestions.length > 0 && (
                <div>
                  <Typography.Text strong>{text('优化建议', 'Optimization Suggestions')}</Typography.Text>
                  <ul style={{ margin: '4px 0 0 18px', padding: 0 }}>
                    {benchmarkExplain.optimizationSuggestions.map((item, idx) => (
                      <li key={`opt-${idx}`}>{item}</li>
                    ))}
                  </ul>
                </div>
              )}
            </Card>
          )}
        </Col>
      </Row>
    </div>
  );

  if (embedded) return content;

  return (
    <Modal
      open={open}
      onCancel={onClose}
      footer={null}
      width={1180}
      title={text('客户验收报告生成器', 'Customer Acceptance Report Generator')}
      destroyOnHidden
    >
      {content}
    </Modal>
  );
}
