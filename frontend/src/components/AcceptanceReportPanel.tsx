import { useCallback, useEffect, useState } from 'react';
import {
  Alert, Button, Card, Col, Descriptions, Divider, Input, InputNumber, Modal, Row, Select,
  Space, Statistic, Table, Tag, Typography, message
} from 'antd';
import { apiJson } from '../services/apiClient';
import { acceptanceReports as accApi, jobs as jobsApi, validation as valApi } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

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
  qualityRates: { totalValidated: number; falsePositiveCount: number; falsePositiveRate: number; falseNegativeCount: number; falseNegativeRate: number; detectionAccuracy: number };
  repeatability: { qualityGrade: string; accuracyClaim: string; unit: string; standardDeviation?: number | null };
  takt: { sampleCount: number; p50Ms: number; p95Ms: number; p99Ms: number; targetTaktMs: number; meetsTakt: boolean };
  stability: { totalRuns: number; successRuns: number; faultedRuns: number; uptimePercent: number; longestSuccessStreak: number; droppedFrames: number };
  failureSamples: { runId: string; disposition: string; failingNode?: string | null; reason: string }[];
  signOff: { conclusion: string; summary: string; conditions: string[]; customerRepresentative: string; supplierRepresentative: string; acceptanceDate: string };
};

type Props = {
  open?: boolean;
  onClose?: () => void;
  embedded?: boolean;
};

export default function AcceptanceReportPanel({ open = true, onClose, embedded = false }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();

  const [projectName, setProjectName] = useState(text('锂电池顶盖焊缝缺陷检测', 'Battery Lid Weld Defect Inspection'));
  const [customerName, setCustomerName] = useState(text('客户制造中心', 'Customer Manufacturing Center'));
  const [equipmentCode, setEquipmentCode] = useState('VS-AOI-001');
  const [stationId, setStationId] = useState('Station-1');
  const [targetTaktMs, setTargetTaktMs] = useState(500);
  const [jobId, setJobId] = useState<string>();
  const [datasetId, setDatasetId] = useState<string>();
  const [validationRunId, setValidationRunId] = useState<string>();
  const [customerRep, setCustomerRep] = useState('');
  const [supplierRep, setSupplierRep] = useState('');

  const [jobs, setJobs] = useState<{ id: string; name: string }[]>([]);
  const [datasets, setDatasets] = useState<{ id: string; name: string }[]>([]);
  const [runs, setRuns] = useState<{ runId: string; status: string }[]>([]);
  const [report, setReport] = useState<AcceptanceReport | null>(null);
  const [busy, setBusy] = useState(false);

  const loadRefs = useCallback(async () => {
    try {
      const [jobList, dsList, existing] = await Promise.all([
        apiJson<{ id: string; name: string }[]>(jobsApi.list),
        apiJson<{ id: string; name: string }[]>(valApi.datasets),
        apiJson<AcceptanceReport[]>(accApi.list),
      ]);
      setJobs(jobList);
      setDatasets(dsList);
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
    if (!open || !datasetId) return;
    apiJson<{ runId: string; status: string }[]>(valApi.datasetRuns(datasetId))
      .then((list) => {
        const completed = list.filter(r => r.status === 'Completed');
        setRuns(completed);
        setValidationRunId(completed[0]?.runId);
      })
      .catch(() => setRuns([]));
  }, [open, datasetId]);

  const generateReport = async () => {
    setBusy(true);
    try {
      const generated = await apiJson<AcceptanceReport>(accApi.generate, {
        method: 'POST',
        body: JSON.stringify({
          projectName,
          customerName,
          equipmentCode,
          stationId,
          jobId: jobId || null,
          datasetId: datasetId || null,
          validationRunId: validationRunId || null,
          targetTaktMs,
          customerRepresentative: customerRep || '________________',
          supplierRepresentative: supplierRep || '________________',
        }),
      });
      setReport(generated);
      void messageApi.success(text(`已生成验收报告 ${generated.project.reportId}`, `Generated acceptance report ${generated.project.reportId}`));
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('生成报告失败', 'Failed to generate report'));
    } finally {
      setBusy(false);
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
              <div>
                <Typography.Text type="secondary">{text('关联验证数据集', 'Validation Dataset')}</Typography.Text>
                <Select allowClear style={{ width: '100%' }} value={datasetId} options={datasets.map(d => ({ value: d.id, label: d.name }))} onChange={setDatasetId} />
              </div>
              <div>
                <Typography.Text type="secondary">{text('数据集验证运行', 'Validation Run')}</Typography.Text>
                <Select allowClear style={{ width: '100%' }} value={validationRunId} options={runs.map(r => ({ value: r.runId, label: r.runId }))} onChange={setValidationRunId} />
              </div>
              <div>
                <Typography.Text type="secondary">{text('目标节拍 (ms)', 'Target Takt (ms)')}</Typography.Text>
                <InputNumber style={{ width: '100%' }} min={20} max={10000} value={targetTaktMs} onChange={v => setTargetTaktMs(v ?? 500)} />
              </div>
              <Row gutter={8}>
                <Col span={12}><Input placeholder={text('客户代表', 'Customer Rep')} value={customerRep} onChange={e => setCustomerRep(e.target.value)} /></Col>
                <Col span={12}><Input placeholder={text('交付代表', 'Supplier Rep')} value={supplierRep} onChange={e => setSupplierRep(e.target.value)} /></Col>
              </Row>
              <Button type="primary" block loading={busy} onClick={() => void generateReport()} data-testid="generate-acceptance-btn">
                {text('生成客户验收报告', 'Generate Acceptance Report')}
              </Button>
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
                <Col span={6}><Statistic title={text('误检率', 'FP Rate')} value={report.qualityRates.falsePositiveRate * 100} precision={2} suffix="%" /></Col>
                <Col span={6}><Statistic title={text('漏检率', 'FN Rate')} value={report.qualityRates.falseNegativeRate * 100} precision={2} suffix="%" /></Col>
                <Col span={6}><Statistic title={text('P95 节拍', 'P95 Takt')} value={report.takt.p95Ms} precision={1} suffix="ms" /></Col>
                <Col span={6}><Statistic title={text('运行稳定率', 'Uptime')} value={report.stability.uptimePercent} precision={2} suffix="%" /></Col>
              </Row>
              <Descriptions size="small" column={2} bordered style={{ marginBottom: 12 }}>
                <Descriptions.Item label={text('项目 / 设备', 'Project / Equip')}>{report.project.projectName} ({report.project.equipmentCode})</Descriptions.Item>
                <Descriptions.Item label={text('软件 / 配方', 'SW / Recipe')}>{report.versions.softwareVersion} / v{report.versions.recipeVersion ?? '-'}</Descriptions.Item>
                <Descriptions.Item label={text('P50 / P95 / P99 节拍', 'Takt P50/P95/P99')}>{`${report.takt.p50Ms} / ${report.takt.p95Ms} / ${report.takt.p99Ms} ms`}</Descriptions.Item>
                <Descriptions.Item label={text('重复测量精度', 'Repeatability')}>{`${report.repeatability.qualityGrade} (${report.repeatability.accuracyClaim})`}</Descriptions.Item>
              </Descriptions>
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
            </Card>
          ) : (
            <Card size="small">
              <Typography.Text type="secondary">
                {text('填写项目与设备信息后点击「生成客户验收报告」，即可一键汇总生成 PDF 与 Excel 交付件。', 'Fill in project and equipment details, then click Generate Acceptance Report to create PDF and Excel deliverables.')}
              </Typography.Text>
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
