import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Alert, Button, Card, Descriptions, Drawer, Empty, Input, InputNumber, Modal, Select, Space, Spin, Table, Tag, message,
} from 'antd';
import type { TableColumnsType } from 'antd';
import { apiJson } from '../../services/apiClient';
import { ai, metrology, spc } from '../../services/endpoints';
import { useI18n } from '../../i18n/provider';
import type { MessageKey, MessageParams } from '../../i18n';
import {
  acquisitionModeKeys, formatMeasure, gradeColor, gradeKey, isMetrologyStudy, isMetrologyStudySummary,
  parseSamplesCsv, studyTypeKeys, studyTypes,
  type GuardbandRule, type MetrologyAcquisitionMode, type MetrologyEquipmentContext, type MetrologyParseError,
  type MetrologyStudy, type MetrologyStudyRequest, type MetrologyStudySummary, type MetrologyStudyType,
  type UncertaintyBudgetComponentInput,
} from './metrologyConsole';
import MetrologyCharts from './MetrologyCharts';
import AlgorithmGovernancePanel from '../../components/AlgorithmGovernancePanel';
import './metrology.css';

interface StatisticRow {
  key: string;
  label: string;
  value: string;
}

interface MetrologyAiIssue {
  code: string;
  category: string;
  severity: string;
  title: string;
  detail: string;
  metricName?: string | null;
  actualValue?: number | null;
  threshold?: string | null;
  recommendedActions?: string[] | null;
}

interface MetrologyAiExplainResponse {
  explanationId: string;
  studyId: string;
  studyName: string;
  studyType: MetrologyStudyType;
  studyStatus: MetrologyStudy['status'];
  qualityGrade: string;
  verdict: string;
  grrVerdict: string;
  ndcVerdict: string;
  dominantVariationSource: string;
  percentGrr?: number | null;
  percentEv?: number | null;
  percentAv?: number | null;
  distinctCategories?: number | null;
  bias?: number | null;
  slope?: number | null;
  rSquared?: number | null;
  cpk?: number | null;
  executiveSummary: string;
  ruleSummary: string;
  issues: MetrologyAiIssue[];
  recommendedActions: string[];
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  generatedAt: string;
}

function verdictColor(verdict: string): string {
  switch (verdict) {
    case 'Pass': return 'green';
    case 'Conditional': return 'orange';
    case 'Fail':
    case 'Invalid': return 'red';
    default: return 'default';
  }
}

function issueSeverityColor(severity: string): string {
  switch (severity) {
    case 'High': return 'red';
    case 'Medium': return 'orange';
    case 'Low': return 'blue';
    default: return 'default';
  }
}

function statisticsRows(study: MetrologyStudy): StatisticRow[] {
  const stats = study.statistics;
  const rows: StatisticRow[] = [
    { key: 'sampleCount', label: 'SampleCount', value: String(stats.sampleCount) },
    { key: 'mean', label: 'Mean', value: formatMeasure(stats.mean) },
    { key: 'sd', label: 'StandardDeviation', value: formatMeasure(stats.standardDeviation) },
    { key: 'min', label: 'Minimum', value: formatMeasure(stats.minimum) },
    { key: 'max', label: 'Maximum', value: formatMeasure(stats.maximum) },
    { key: 'range', label: 'Range', value: formatMeasure(stats.range) },
    { key: 'bias', label: 'Bias', value: formatMeasure(stats.bias) },
    { key: 'biasPercent', label: 'BiasPercent', value: formatMeasure(stats.biasPercent) },
    { key: 'repeatability', label: 'RepeatabilityStdDev', value: formatMeasure(stats.repeatabilityStdDev) },
    { key: 'expanded', label: 'ExpandedUncertainty', value: formatMeasure(stats.expandedUncertainty) },
    { key: 'coverageFactor', label: 'CoverageFactor', value: formatMeasure(stats.coverageFactor) },
    { key: 'totalError', label: 'TotalError', value: formatMeasure(stats.totalError) },
    { key: 'percentTolerance', label: 'PercentTolerance', value: formatMeasure(stats.percentTolerance) },
    { key: 'grr', label: 'Grr', value: formatMeasure(stats.grr) },
    { key: 'grrStdDev', label: 'GrrStandardDeviation', value: formatMeasure(stats.grrStandardDeviation) },
    { key: 'percentGrr', label: 'PercentGrr', value: formatMeasure(stats.percentGrr) },
    { key: 'reproducibility', label: 'Reproducibility', value: formatMeasure(stats.reproducibility) },
    { key: 'reproducibilityStdDev', label: 'ReproducibilityStdDev', value: formatMeasure(stats.reproducibilityStdDev) },
    { key: 'percentEv', label: 'PercentEv', value: formatMeasure(stats.percentEv) },
    { key: 'percentAv', label: 'PercentAv', value: formatMeasure(stats.percentAv) },
    { key: 'percentPv', label: 'PercentPv', value: formatMeasure(stats.percentPv) },
    { key: 'ndc', label: 'DistinctCategories', value: formatMeasure(stats.distinctCategories) },
    { key: 'resolution', label: 'MeasurementResolution', value: formatMeasure(stats.measurementResolution) },
    { key: 'resolutionVerdict', label: 'ResolutionVerdict', value: stats.resolutionVerdict ?? '—' },
    { key: 'slope', label: 'Slope', value: formatMeasure(stats.slope) },
    { key: 'intercept', label: 'Intercept', value: formatMeasure(stats.intercept) },
    { key: 'rsquared', label: 'RSquared', value: formatMeasure(stats.rSquared) },
    { key: 'slopeStdError', label: 'SlopeStandardError', value: formatMeasure(stats.slopeStandardError) },
    { key: 'slopeCiLow', label: 'SlopeCiLow', value: formatMeasure(stats.slopeCiLow) },
    { key: 'slopeCiHigh', label: 'SlopeCiHigh', value: formatMeasure(stats.slopeCiHigh) },
    { key: 'residualSd', label: 'ResidualStandardDeviation', value: formatMeasure(stats.residualStandardDeviation) },
    { key: 'maxResidual', label: 'MaxAbsResidual', value: formatMeasure(stats.maxAbsResidual) },
    { key: 'meanBias', label: 'MeanBias', value: formatMeasure(stats.meanBias) },
    { key: 'referenceRange', label: 'ReferenceRange', value: formatMeasure(stats.referenceRange) },
    { key: 'distinctReferences', label: 'DistinctReferences', value: formatMeasure(stats.distinctReferences) },
    { key: 'missingReferences', label: 'MissingReferenceSamples', value: formatMeasure(stats.missingReferenceSamples) },
    { key: 'minReplicates', label: 'MinReplicatesPerReference', value: formatMeasure(stats.minReplicatesPerReference) },
    { key: 'outOfControl', label: 'OutOfControlSubgroups', value: formatMeasure(stats.outOfControlSubgroups) },
    { key: 'cg', label: 'Cg', value: formatMeasure(stats.cg) },
    { key: 'cgk', label: 'Cgk', value: formatMeasure(stats.cgk) },
    { key: 'cp', label: 'Cp', value: formatMeasure(stats.cp) },
    { key: 'cpk', label: 'Cpk', value: formatMeasure(stats.cpk) },
    { key: 'cpu', label: 'Cpu', value: formatMeasure(stats.cpu) },
    { key: 'cpl', label: 'Cpl', value: formatMeasure(stats.cpl) },
    { key: 'combinedUncertainty', label: 'CombinedUncertainty (u_c)', value: formatMeasure(stats.combinedUncertainty) },
    { key: 'effectiveDf', label: 'EffectiveDegreesOfFreedom (ν_eff)', value: formatMeasure(stats.effectiveDegreesOfFreedom) },
    { key: 'typeAVariance', label: 'TypeAVariancePercent', value: formatMeasure(stats.typeAVariancePercent) },
    { key: 'typeBVariance', label: 'TypeBVariancePercent', value: formatMeasure(stats.typeBVariancePercent) },
    { key: 'acceptanceLower', label: 'AcceptanceLower (AL)', value: formatMeasure(stats.acceptanceLower) },
    { key: 'acceptanceUpper', label: 'AcceptanceUpper (AU)', value: formatMeasure(stats.acceptanceUpper) },
    { key: 'rejectionLower', label: 'RejectionLower (RL)', value: formatMeasure(stats.rejectionLower) },
    { key: 'rejectionUpper', label: 'RejectionUpper (RU)', value: formatMeasure(stats.rejectionUpper) },
    { key: 'guardbandWidth', label: 'GuardbandWidth (g)', value: formatMeasure(stats.guardbandWidth) },
    { key: 'tur', label: 'TUR', value: formatMeasure(stats.tur) },
    { key: 'guardbandVerdict', label: 'GuardbandVerdict', value: stats.guardbandVerdict ?? '—' },
    { key: 'conformantCount', label: 'ConformantCount', value: stats.conformantCount != null ? String(stats.conformantCount) : '—' },
    { key: 'reviewCount', label: 'ReviewCount', value: stats.reviewCount != null ? String(stats.reviewCount) : '—' },
    { key: 'nonConformantCount', label: 'NonConformantCount', value: stats.nonConformantCount != null ? String(stats.nonConformantCount) : '—' },
    { key: 'orderingBasis', label: 'OrderingBasis', value: stats.orderingBasis ?? '—' },
    { key: 'periodOrder', label: 'PeriodOrder', value: stats.periodOrder?.length ? stats.periodOrder.join(' → ') : '—' },
  ];
  return rows.filter((row) => row.value !== '—');
}

function parseErrorText(error: MetrologyParseError, t: (key: MessageKey, params?: MessageParams) => string): string {
  switch (error.code) {
    case 'empty': return t('metrology.parse.empty');
    case 'invalidNumber': return t('metrology.parse.invalidNumber', { line: error.line ?? 0, raw: error.raw ?? '' });
    case 'invalidReference': return t('metrology.parse.invalidReference', { line: error.line ?? 0 });
    case 'invalidTrial': return t('metrology.parse.invalidTrial', { line: error.line ?? 0 });
    case 'partial': return t('metrology.parse.partial', { parsed: error.line ?? 0, total: Number(error.raw ?? 0) });
  }
}

export default function MetrologyPage() {
  const { lang, dateLocale, t } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();
  const [studies, setStudies] = useState<MetrologyStudySummary[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string>();
  const [createOpen, setCreateOpen] = useState(false);
  const [governanceOpen, setGovernanceOpen] = useState(false);
  const [detail, setDetail] = useState<MetrologyStudy | null>(null);
  const [detailLoading, setDetailLoading] = useState(false);

  const load = useCallback(async () => {
    setLoading(true);
    setError(undefined);
    try {
      const list = await apiJson(metrology.studies, {
        errorLabel: t('metrology.error.list'),
        parse: (raw) => {
          if (!Array.isArray(raw)) throw new Error('Invalid metrology study list: expected an array');
          return raw.filter(isMetrologyStudySummary);
        },
      });
      setStudies(list);
    } catch (reason) {
      setError(reason instanceof Error ? reason.message : t('metrology.error.list'));
    } finally {
      setLoading(false);
    }
  }, [t]);

  useEffect(() => { void load(); }, [load]);

  const openDetail = useCallback(async (id: string) => {
    setDetailLoading(true);
    try {
      const study = await apiJson(metrology.study(id), {
        errorLabel: t('metrology.error.detail'),
        parse: (raw) => {
          if (!isMetrologyStudy(raw)) throw new Error('Invalid metrology study response');
          return raw;
        },
      });
      setDetail(study);
    } catch (reason) {
      messageApi.error(reason instanceof Error ? reason.message : t('metrology.error.detail'));
    } finally {
      setDetailLoading(false);
    }
  }, [messageApi, t]);

  const columns: TableColumnsType<MetrologyStudySummary> = [
    { title: text('试验名称', 'Study'), dataIndex: 'name', ellipsis: true },
    {
      title: text('类型', 'Type'), width: 130,
      render: (_: unknown, row) => t(studyTypeKeys[row.studyType].label),
    },
    {
      title: text('采集方式', 'Acquisition'), width: 150,
      render: (_: unknown, row) => <Tag color={row.acquisitionMode === 'LiveReacquire' ? 'blue' : 'default'}>
        {t(acquisitionModeKeys[row.acquisitionMode].label)}
      </Tag>,
    },
    { title: text('样本数', 'Samples'), dataIndex: 'sampleCount', width: 86, align: 'right' },
    {
      title: '%GRR', width: 84, align: 'right',
      render: (_: unknown, row) => formatMeasure(row.percentGrr),
    },
    {
      title: '%Tolerance', width: 100, align: 'right',
      render: (_: unknown, row) => formatMeasure(row.percentTolerance),
    },
    {
      title: text('测量质量', 'Quality'), width: 110,
      render: (_: unknown, row) => <Tag color={gradeColor(row.qualityGrade)}>
        {gradeKey(row.qualityGrade) ? t(gradeKey(row.qualityGrade)!) : row.qualityGrade}
      </Tag>,
    },
    {
      title: text('原因代码', 'ReasonCode'), width: 180, ellipsis: true,
      render: (_: unknown, row) => <code>{row.reasonCode}</code>,
    },
    {
      title: text('创建时间', 'Created'), width: 166,
      render: (_: unknown, row) => new Date(row.createdAt).toLocaleString(dateLocale),
    },
    {
      title: text('操作', 'Actions'), width: 210,
      render: (_: unknown, row) => <Space size={4} wrap>
        <Button size="small" onClick={() => void openDetail(row.id)}>{text('详情', 'Detail')}</Button>
        <Button size="small" href={metrology.exportXlsx(row.id)} target="_blank">{text('Excel', 'Excel')}</Button>
        <Button size="small" href={metrology.reportHtml(row.id)} target="_blank">{text('打印/PDF', 'Print/PDF')}</Button>
      </Space>,
    },
  ];

  return <div className="metrology-page">
    {contextHolder}
    <header className="metrology-header">
      <div>
        <h1>{text('计量中心', 'Metrology center')}</h1>
        <p>{text('一键测量能力验证：重复测量、多工件/多人员 GR&R、标准件偏倚、线性、稳定性与重新装夹。报告从原始样本重算。',
          'One-click measurement system validation: repeatability, GR&R, bias, linearity, stability and loading repeatability. Reports are recomputed from raw samples.')}</p>
      </div>
      <Space>
        <Button onClick={() => void load()} loading={loading}>{text('刷新', 'Refresh')}</Button>
        <Button onClick={() => setGovernanceOpen(true)}>{text('算法治理', 'Governance')}</Button>
        <Button type="primary" onClick={() => setCreateOpen(true)}>{text('新建能力验证', 'New study')}</Button>
        <Button href="?view=production">{text('返回生产', 'Back to production')}</Button>
      </Space>
    </header>

    {error && <Alert type="error" showIcon title={text('计量数据不可用', 'Metrology data unavailable')}
      description={error} action={<Button size="small" onClick={() => void load()}>{text('重试', 'Retry')}</Button>} />}

    <section className="metrology-card">
      <div className="metrology-card-head">
        <h2>{text('能力验证记录', 'Validation studies')}</h2>
        <span>{studies.length} {text('次', 'studies')}</span>
      </div>
      {loading && studies.length === 0
        ? <div className="metrology-loading"><Spin /><span>{text('正在读取计量记录…', 'Loading metrology studies…')}</span></div>
        : studies.length === 0
          ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
            description={text('还没有能力验证记录。点击“新建能力验证”开始。', 'No validation studies yet. Create one to start.')} />
          : <Table<MetrologyStudySummary> size="small" rowKey="id" pagination={{ pageSize: 20 }}
            columns={columns} dataSource={studies} scroll={{ x: 1180 }} />}
    </section>

    <CreateStudyModal open={createOpen} onClose={() => setCreateOpen(false)} onCreated={(study) => {
      setCreateOpen(false);
      void load();
      setDetail(study);
      void messageApi.success(text('计量试验已创建并完成统计。', 'Study created and evaluated.'));
    }} />

    <Drawer open={detail !== null} onClose={() => setDetail(null)} width="min(1040px, 100vw)"
      title={detail ? `${detail.name} · ${detail.id}` : text('计量详情', 'Study detail')} destroyOnHidden>
      {detailLoading && <div className="metrology-loading"><Spin /></div>}
      {detail && <StudyDetail study={detail} />}
    </Drawer>

    <AlgorithmGovernancePanel open={governanceOpen} onClose={() => setGovernanceOpen(false)} />
  </div>;
}

function CreateStudyModal({ open, onClose, onCreated }: {
  open: boolean;
  onClose: () => void;
  onCreated: (study: MetrologyStudy) => void;
}) {
  const { lang, t } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const samplePlaceholder = text('10.001\\n10.003\\n10.000\\n\\n或：value,captureId,imageHash,appraiser,part,trial,load,reference\\n10.001,cap-001,hash-001,A,P1,1,load-1,10.000', '10.001\\n10.003\\n10.000\\n\\nor: value,captureId,imageHash,appraiser,part,trial,load,reference\\n10.001,cap-001,hash-001,A,P1,1,load-1,10.000');
  const [messageApi, contextHolder] = message.useMessage();
  const [name, setName] = useState('');
  const [studyType, setStudyType] = useState<MetrologyStudyType>('Repeatability');
  const [acquisitionMode, setAcquisitionMode] = useState<MetrologyAcquisitionMode>('LiveReacquire');
  const [samplesText, setSamplesText] = useState('');
  const [referenceValue, setReferenceValue] = useState<number | null>(null);
  const [tolerance, setTolerance] = useState<number | null>(null);
  const [lowerLimit, setLowerLimit] = useState<number | null>(null);
  const [upperLimit, setUpperLimit] = useState<number | null>(null);
  const [accuracyRequirement, setAccuracyRequirement] = useState<number | null>(null);
  const [gaugeStudySigma, setGaugeStudySigma] = useState<number>(6);
  const [guardbandRule, setGuardbandRule] = useState<GuardbandRule>('Iso14253_1');
  const [guardbandMultiplier, setGuardbandMultiplier] = useState<number | null>(1.0);
  const [expandedUncertainty, setExpandedUncertainty] = useState<number | null>(null);
  const [uncertaintyJson, setUncertaintyJson] = useState('');
  const [datasetList, setDatasetList] = useState<string[]>([]);
  const [selectedDataset, setSelectedDataset] = useState<string>();
  const [importing, setImporting] = useState(false);
  const [unit, setUnit] = useState('');
  // 不预置 calibrationStatus=Valid：未核对标定资产时必须显示“未提供”，
  // 否则报告会伪造一个现场并未验证的标定状态。
  const [equipment, setEquipment] = useState<MetrologyEquipmentContext>({});
  const [busy, setBusy] = useState(false);

  const parsed = useMemo(() => parseSamplesCsv(samplesText), [samplesText]);
  const updateEquipment = (patch: MetrologyEquipmentContext) => setEquipment((current) => ({ ...current, ...patch }));

  useEffect(() => {
    if (!open) return;
    void apiJson<{ dataset: string }[]>(`${spc.datasets}?limit=50`, {
      errorLabel: text('读取测量数据集列表失败', 'Failed to load measurement datasets'),
      parse: (raw) => Array.isArray(raw) ? raw.filter((item): item is { dataset: string } => typeof item?.dataset === 'string') : [],
    }).then((items) => setDatasetList(items.map((item) => item.dataset))).catch(() => setDatasetList([]));
  }, [open, text]);

  const importFromDataset = async () => {
    if (!selectedDataset) return;
    setImporting(true);
    try {
      const result = await apiJson<{ samples: { value: number; captureId?: string | null; load?: string | null }[] }>(
        metrology.datasetSamples(selectedDataset, 1000),
        {
          errorLabel: text('导入数据集样本失败', 'Failed to import dataset samples'),
          parse: (raw) => raw as { samples: { value: number; captureId?: string | null; load?: string | null }[] },
        },
      );
      if (!result.samples?.length) {
        messageApi.warning(text('该数据集中没有可用数值样本。', 'No numeric samples found in dataset.'));
        return;
      }
      const lines = ['value,captureId,load', ...result.samples.map((s) => `${s.value},${s.captureId ?? ''},${s.load ?? ''}`)];
      setSamplesText(lines.join('\n'));
      messageApi.success(text(`已导入 ${result.samples.length} 条测量样本。`, `Imported ${result.samples.length} samples.`));
    } catch (reason) {
      messageApi.error(reason instanceof Error ? reason.message : text('导入失败', 'Import failed'));
    } finally {
      setImporting(false);
    }
  };

  const submit = async () => {
    if (!name.trim()) { messageApi.warning(text('请输入试验名称。', 'Study name is required.')); return; }
    if (studyType !== 'UncertaintyBudget' && parsed.samples.length < 2) {
      messageApi.warning(text('至少需要 2 个有效样本。', 'At least 2 valid samples are required.'));
      return;
    }
    let uncertaintyComponents: UncertaintyBudgetComponentInput[] | undefined;
    if (uncertaintyJson.trim()) {
      try {
        const raw = JSON.parse(uncertaintyJson);
        if (!Array.isArray(raw)) throw new Error('Expected JSON array');
        uncertaintyComponents = raw as UncertaintyBudgetComponentInput[];
      } catch {
        messageApi.warning(text('不确定度分量 JSON 格式无效。', 'Invalid uncertainty components JSON.'));
        return;
      }
    }
    const request: MetrologyStudyRequest = {
      name: name.trim(), studyType, acquisitionMode, samples: parsed.samples,
      referenceValue, tolerance, lowerLimit, upperLimit, accuracyRequirement,
      gaugeStudySigma: studyType === 'GaugeCapability' ? gaugeStudySigma : undefined,
      guardbandRule: studyType === 'Guardband' ? guardbandRule : undefined,
      guardbandMultiplier: studyType === 'Guardband' ? guardbandMultiplier : undefined,
      expandedUncertainty: studyType === 'Guardband' ? expandedUncertainty : undefined,
      uncertaintyComponents,
      unit: unit.trim() || undefined,
      equipment: {
        ...equipment,
        stationId: equipment.stationId || undefined,
        cameraId: equipment.cameraId || undefined,
        cameraModel: equipment.cameraModel || undefined,
        lensModel: equipment.lensModel || undefined,
        calibrationId: equipment.calibrationId || undefined,
        jobId: equipment.jobId || undefined,
        algorithmBackend: equipment.algorithmBackend || undefined,
        algorithmVersion: equipment.algorithmVersion || undefined,
      },
    };
    setBusy(true);
    try {
      const created = await apiJson(metrology.studies, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(request),
        errorLabel: t('metrology.error.create'),
        parse: (raw) => {
          if (!isMetrologyStudy(raw)) throw new Error('Invalid metrology study response');
          return raw;
        },
      });
      onCreated(created);
      setSamplesText('');
      setName('');
      setUnit('');
    } catch (reason) {
      messageApi.error(reason instanceof Error ? reason.message : t('metrology.error.create'));
    } finally {
      setBusy(false);
    }
  };

  return <Modal open={open} onCancel={onClose} footer={null} width="min(980px, calc(100vw - 24px))"
    title={text('新建测量能力验证', 'New measurement system study')}>
    {contextHolder}
    <div className="metrology-form-grid">
      <label>{text('试验名称', 'Study name')}
        <Input value={name} onChange={(event) => setName(event.target.value)}
          placeholder={text('例如：孔径 20.000 mm 标准件重复测量', 'e.g. 20.000 mm pin gauge repeatability')} />
      </label>
      <label>{text('试验类型', 'Study type')}
        <Select<MetrologyStudyType> value={studyType} onChange={setStudyType}
          options={studyTypes.map((type) => ({
            value: type, label: `${t(studyTypeKeys[type].label)} · ${type}`,
          }))} />
        <small>{t(studyTypeKeys[studyType].hint)}</small>
      </label>
      <label>{text('采集方式', 'Acquisition mode')}
        <Select<MetrologyAcquisitionMode> value={acquisitionMode} onChange={setAcquisitionMode}
          options={(Object.keys(acquisitionModeKeys) as MetrologyAcquisitionMode[]).map((mode) => ({
            value: mode, label: `${t(acquisitionModeKeys[mode].label)} · ${mode}`,
          }))} />
        <small>{t(acquisitionModeKeys[acquisitionMode].hint)}</small>
      </label>
      <label>{text('测量单位 / Unit', 'Measurement unit')}
        <Input value={unit} onChange={(event) => setUnit(event.target.value)} maxLength={24}
          placeholder={text('例如 mm；未填写时报告标注未指定', 'e.g. mm; reported as unspecified when empty')} />
      </label>
      <label>{text('标准值 / Reference', 'Reference')}
        <InputNumber value={referenceValue} onChange={setReferenceValue} style={{ width: '100%' }}
          placeholder="20.000" step={0.001} />
      </label>
      <label>{text('客户公差 / Tolerance', 'Tolerance')}
        <InputNumber value={tolerance} onChange={setTolerance} style={{ width: '100%' }}
          placeholder={text('未提供则不判定公差占用', 'Optional')} step={0.001} />
      </label>
      <label>{text('客户精度要求 / AccuracyRequirement', 'Accuracy requirement')}
        <InputNumber value={accuracyRequirement} onChange={setAccuracyRequirement} style={{ width: '100%' }}
          placeholder={text('未提供则不承诺精度', 'Not assessed when empty')} step={0.001} />
      </label>
      {(studyType === 'ProcessCapability' || studyType === 'Guardband' || studyType === 'GaugeCapability') && <>
        <label>{text('规格下限 / LSL', 'Lower limit (LSL)')}
          <InputNumber value={lowerLimit} onChange={setLowerLimit} style={{ width: '100%' }}
            placeholder="9.980" step={0.001} />
        </label>
        <label>{text('规格上限 / USL', 'Upper limit (USL)')}
          <InputNumber value={upperLimit} onChange={setUpperLimit} style={{ width: '100%' }}
            placeholder="10.020" step={0.001} />
        </label>
      </>}
      {studyType === 'GaugeCapability' && (
        <label>{text('研究跨度 / Sigma Span', 'Study sigma span')}
          <Select<number> value={gaugeStudySigma} onChange={setGaugeStudySigma}
            options={[{ value: 6, label: '6σ (AIAG / Minitab)' }, { value: 4, label: '4σ (VDA / Bosch)' }]} />
        </label>
      )}
      {studyType === 'Guardband' && <>
        <label>{text('保护带规范 / Guardband Rule', 'Guardband rule')}
          <Select<GuardbandRule> value={guardbandRule} onChange={setGuardbandRule}
            options={[
              { value: 'Iso14253_1', label: 'ISO 14253-1 (g = U)' },
              { value: 'AsmeB89_7_3_1', label: 'ASME B89.7.3.1' },
              { value: 'IlacG8', label: 'ILAC-G8' },
              { value: 'SimpleAcceptance', label: 'Simple Acceptance (g = 0)' },
              { value: 'CustomMultiplier', label: 'Custom Multiplier' },
            ]} />
        </label>
        <label>{text('保护带倍率 / Multiplier', 'Guardband multiplier')}
          <InputNumber value={guardbandMultiplier} onChange={setGuardbandMultiplier} style={{ width: '100%' }}
            min={0} step={0.1} />
        </label>
        <label>{text('扩展不确定度 U（留空则按 2s 估算）', 'Expanded uncertainty U (optional)')}
          <InputNumber value={expandedUncertainty} onChange={setExpandedUncertainty} style={{ width: '100%' }}
            min={0} step={0.0001} />
        </label>
      </>}
    </div>

    {(studyType === 'UncertaintyBudget' || studyType === 'Guardband') && (
      <label className="metrology-samples-input">
        {text('不确定度分量 JSON（可选，Type A 可由样本自动生成）', 'Uncertainty components JSON (optional)')}
        <Input.TextArea value={uncertaintyJson} onChange={(event) => setUncertaintyJson(event.target.value)} rows={4}
          placeholder={text('[{"name":"分辨力","category":"TypeB","distribution":"Rectangular","halfWidthOrStdDev":0.0005}]', '[{"name":"Resolution","category":"TypeB","distribution":"Rectangular","halfWidthOrStdDev":0.0005}]')} />
      </label>
    )}

    {datasetList.length > 0 && (
      <div className="metrology-sample-status" style={{ marginBottom: 8 }}>
        <Space>
          <span>{text('从测量数据集导入：', 'Import from dataset:')}</span>
          <Select value={selectedDataset} onChange={setSelectedDataset} style={{ minWidth: 220 }}
            placeholder={text('选择卡尺/测量数据集', 'Select dataset')}
            options={datasetList.map((d) => ({ value: d, label: d }))} />
          <Button size="small" loading={importing} disabled={!selectedDataset} onClick={() => void importFromDataset()}>
            {text('导入样本', 'Import samples')}
          </Button>
        </Space>
      </div>
    )}

    <label className="metrology-samples-input">{text('样本数据（每行一个实测值，或带表头 CSV）', 'Samples (one value per line, or CSV with header)')}
      <Input.TextArea value={samplesText} onChange={(event) => setSamplesText(event.target.value)} rows={8}
        placeholder={samplePlaceholder} />
    </label>
    <div className="metrology-sample-status">
      <span>{text('已解析', 'Parsed')} <strong>{parsed.samples.length}</strong> {text('个样本', 'samples')}</span>
      <span>{text('采集方式', 'Mode')}：<Tag color={acquisitionMode === 'LiveReacquire' ? 'blue' : 'default'}>{acquisitionMode}</Tag></span>
    </div>
    {parsed.errors.length > 0 && <Alert type="warning" showIcon
      title={text('样本输入有问题', 'Sample input has issues')}
      description={<ul className="metrology-error-list">{parsed.errors.slice(0, 6).map((item) => <li key={`${item.code}-${item.line ?? 0}`}>{parseErrorText(item, t)}</li>)}</ul>} />}

    <h3>{text('设备与配方上下文（写入报告）', 'Equipment and recipe context (written into the report)')}</h3>
    <div className="metrology-form-grid">
      <label>StationId<Input value={equipment.stationId ?? ''} onChange={(event) => updateEquipment({ stationId: event.target.value })} /></label>
      <label>CameraId<Input value={equipment.cameraId ?? ''} onChange={(event) => updateEquipment({ cameraId: event.target.value })} /></label>
      <label>{text('相机型号', 'Camera model')}<Input value={equipment.cameraModel ?? ''} onChange={(event) => updateEquipment({ cameraModel: event.target.value })} placeholder="Basler acA2440-75um" /></label>
      <label>{text('镜头型号', 'Lens model')}<Input value={equipment.lensModel ?? ''} onChange={(event) => updateEquipment({ lensModel: event.target.value })} placeholder="f=16mm" /></label>
      <label>CalibrationId<Input value={equipment.calibrationId ?? ''} onChange={(event) => updateEquipment({ calibrationId: event.target.value })} /></label>
      <label>{text('标定版本', 'Calibration version')}<InputNumber value={equipment.calibrationVersion ?? null} onChange={(value) => updateEquipment({ calibrationVersion: value })} style={{ width: '100%' }} /></label>
      <label>{text('标定状态', 'Calibration status')}
        <Select value={equipment.calibrationStatus ?? undefined} allowClear
          placeholder={text('未核对（报告显示未提供）', 'Not verified (reported as not provided)')}
          onChange={(value) => updateEquipment({ calibrationStatus: value })}
          options={['Valid', 'Unbound', 'Invalid', 'Expired', 'NotRequired'].map((value) => ({ value, label: value }))} />
      </label>
      <label>JobId<Input value={equipment.jobId ?? ''} onChange={(event) => updateEquipment({ jobId: event.target.value })} /></label>
      <label>{text('配方版本', 'Recipe version')}<InputNumber value={equipment.recipeVersion ?? null} onChange={(value) => updateEquipment({ recipeVersion: value })} style={{ width: '100%' }} /></label>
      <label>AlgorithmBackend<Input value={equipment.algorithmBackend ?? ''} onChange={(event) => updateEquipment({ algorithmBackend: event.target.value })} placeholder="managed / opencv / jlvision" /></label>
      <label>AlgorithmVersion<Input value={equipment.algorithmVersion ?? ''} onChange={(event) => updateEquipment({ algorithmVersion: event.target.value })} /></label>
    </div>

    <div className="metrology-modal-actions">
      <Button onClick={onClose}>{text('取消', 'Cancel')}</Button>
      <Button type="primary" loading={busy} onClick={() => void submit()}>{text('创建并计算', 'Create and evaluate')}</Button>
    </div>
  </Modal>;
}

function StudyDetail({ study }: { study: MetrologyStudy }) {
  const { lang, dateLocale, t } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [aiExplain, setAiExplain] = useState<MetrologyAiExplainResponse | null>(null);
  const [aiLoading, setAiLoading] = useState(false);
  const [aiError, setAiError] = useState<string>();

  useEffect(() => {
    setAiExplain(null);
    setAiError(undefined);
    setAiLoading(false);
  }, [study.id]);

  const runAiExplain = async () => {
    setAiLoading(true);
    setAiError(undefined);
    try {
      const result = await apiJson<MetrologyAiExplainResponse>(ai.metrologyExplain(study.id), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ useAiNarrative: true }),
        errorLabel: text('AI 结论摘要生成失败', 'Failed to generate AI metrology explanation'),
      });
      setAiExplain(result);
    } catch (reason) {
      setAiError(reason instanceof Error ? reason.message : text('AI 结论摘要生成失败', 'Failed to generate AI metrology explanation'));
    } finally {
      setAiLoading(false);
    }
  };

  const accuracyNotice = text('精度指标必须由客户公差、设备条件与测量方案共同约定，不能对所有设备统一承诺 0.01 mm。', 'Accuracy must be agreed per customer tolerance, equipment condition and measurement plan; no blanket 0.01 mm claim.');
  const statisticColumns: TableColumnsType<StatisticRow> = [
    { title: text('指标', 'Metric'), dataIndex: 'label', width: 230 },
    { title: text('数值', 'Value'), dataIndex: 'value', align: 'right', render: (value: string) => <code>{value}</code> },
  ];
  return <div className="metrology-detail">
    <div className="metrology-detail-head">
      <Tag color={gradeColor(study.qualityGrade)}>
        {gradeKey(study.qualityGrade) ? t(gradeKey(study.qualityGrade)!) : study.qualityGrade}
      </Tag>
      <Tag color={study.status === 'Completed' ? 'blue' : 'purple'}>{study.status}</Tag>
      <Tag>{study.studyType}</Tag>
      <Tag color={study.acquisitionMode === 'LiveReacquire' ? 'blue' : 'default'}>{study.acquisitionMode}</Tag>
      <code>{study.reasonCode}</code>
      <span className="metrology-muted">{new Date(study.createdAt).toLocaleString(dateLocale)}</span>
    </div>

    <Alert type={study.accuracyClaim === 'Assessed' ? 'success' : 'warning'} showIcon
      title={study.accuracyClaim === 'Assessed'
        ? text('精度声明：已按客户约定评估', 'Accuracy claim: assessed against customer requirement')
        : text('精度声明：未评估（不承诺绝对精度）', 'Accuracy claim: not assessed (no absolute accuracy claim)')}
      description={accuracyNotice} />

    <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginTop: 16, marginBottom: 8, gap: 8, flexWrap: 'wrap' }}>
      <h3 style={{ margin: 0 }}>{text('AI 结论摘要与超差定位（只读分析）', 'AI conclusion summary & out-of-spec localization (read-only)')}</h3>
      <Button type="primary" ghost loading={aiLoading} onClick={() => void runAiExplain()}>
        {text('AI 结论摘要与超差定位', 'AI conclusion summary & out-of-spec localization')}
      </Button>
    </div>

    {aiError && (
      <Alert
        type="error"
        showIcon
        style={{ marginBottom: 12 }}
        title={text('AI 结论摘要生成失败', 'Failed to generate AI metrology explanation')}
        description={aiError}
      />
    )}

    {aiExplain && (
      <Card size="small" style={{ marginBottom: 12 }}>
        <Descriptions size="small" bordered column={2} items={[
          { key: 'verdict', label: text('综合结论 (verdict)', 'Verdict'), children: <Tag color={verdictColor(aiExplain.verdict)}>{aiExplain.verdict}</Tag> },
          { key: 'grrVerdict', label: text('%GRR 判定 (grrVerdict)', 'GRR verdict'), children: <Tag color={verdictColor(aiExplain.grrVerdict)}>{aiExplain.grrVerdict}</Tag> },
          { key: 'ndcVerdict', label: text('ndc 判定 (ndcVerdict)', 'ndc verdict'), children: <Tag color={verdictColor(aiExplain.ndcVerdict)}>{aiExplain.ndcVerdict}</Tag> },
          { key: 'dominant', label: text('主导变异源 (dominantVariationSource)', 'Dominant variation source'), children: <code>{aiExplain.dominantVariationSource}</code> },
          {
            key: 'engine',
            label: text('分析引擎 / 追踪', 'Engine / trace'),
            span: 2,
            children: (
              <Space size={6} wrap>
                <Tag color={aiExplain.aiUsed ? 'purple' : 'default'}>
                  {aiExplain.aiUsed ? `${aiExplain.providerId} / ${aiExplain.modelVersion}` : text('规则引擎回退', 'Rule engine fallback')}
                </Tag>
                <code>{aiExplain.auditTraceId}</code>
              </Space>
            ),
          },
        ]} />

        <Alert
          type={aiExplain.verdict === 'Pass' ? 'success' : aiExplain.verdict === 'Conditional' ? 'warning' : 'error'}
          showIcon
          style={{ marginTop: 10 }}
          title={text('执行摘要', 'Executive summary')}
          description={aiExplain.executiveSummary}
        />

        {aiExplain.ruleSummary && aiExplain.ruleSummary !== aiExplain.executiveSummary && (
          <p className="metrology-muted" style={{ marginTop: 8, marginBottom: 0 }}>
            {text('规则基线：', 'Rule baseline: ')}{aiExplain.ruleSummary}
          </p>
        )}

        <h4 style={{ margin: '12px 0 6px', fontSize: 12 }}>{text('超差定位', 'Out-of-spec localization')}</h4>
        {aiExplain.issues.length === 0 ? (
          <p className="metrology-muted" style={{ margin: 0 }}>{text('未检测到超差项。', 'No out-of-spec issues detected.')}</p>
        ) : (
          <Space direction="vertical" size={8} style={{ width: '100%' }}>
            {aiExplain.issues.map((issue) => (
              <div key={issue.code} style={{ padding: '8px 10px', border: '1px solid var(--vs-border, #e5e7eb)', borderRadius: 6 }}>
                <Space size={6} wrap style={{ marginBottom: 4 }}>
                  <Tag color={issueSeverityColor(issue.severity)}>{issue.severity}</Tag>
                  <Tag>{issue.category}</Tag>
                  <code>{issue.code}</code>
                  <strong>{issue.title}</strong>
                </Space>
                <div style={{ fontSize: 12 }}>{issue.detail}</div>
                {(issue.metricName || issue.actualValue != null || issue.threshold) && (
                  <div className="metrology-muted" style={{ marginTop: 4 }}>
                    {issue.metricName && <span>{text('指标', 'Metric')}: <code>{issue.metricName}</code>{' '}</span>}
                    {issue.actualValue != null && <span>{text('实际值', 'Actual')}: <code>{formatMeasure(issue.actualValue)}</code>{' '}</span>}
                    {issue.threshold && <span>{text('阈值', 'Threshold')}: <code>{issue.threshold}</code></span>}
                  </div>
                )}
              </div>
            ))}
          </Space>
        )}

        {aiExplain.recommendedActions.length > 0 && (
          <>
            <h4 style={{ margin: '12px 0 6px', fontSize: 12 }}>{text('改善建议（只读）', 'Recommended actions (read-only)')}</h4>
            <ul className="metrology-error-list" style={{ fontSize: 12 }}>
              {aiExplain.recommendedActions.map((action) => <li key={action}>{action}</li>)}
            </ul>
          </>
        )}
      </Card>
    )}

    <h3>{text('采集证据', 'Acquisition evidence')}</h3>
    <Descriptions size="small" bordered column={3} items={[
      { key: 'status', label: 'EvidenceStatus', children: study.evidence.status },
      { key: 'captures', label: 'DistinctCaptureIds', children: `${study.evidence.distinctCaptureIds} / ${study.sampleCount}` },
      { key: 'hashes', label: 'DistinctImageHashes', children: String(study.evidence.distinctImageHashes) },
      { key: 'unit', label: 'Unit', children: study.statistics.unit ?? text('未指定', 'Unspecified') },
      { key: 'message', label: text('说明', 'Message'), span: 3, children: study.evidence.message },
    ]} />

    <h3>{text('统计结果', 'Statistics')}</h3>
    <Table<StatisticRow> size="small" rowKey="key" pagination={false} columns={statisticColumns}
      dataSource={statisticsRows(study)} />
    {study.statistics.detail && <p className="metrology-muted">{study.statistics.detail}</p>}

    {study.statistics.charts && study.statistics.charts.length > 0 && <>
      <h3>{text('可视化分析', 'Visual analysis')}</h3>
      <MetrologyCharts charts={study.statistics.charts} />
    </>}

    <h3>{text('设备与配方上下文', 'Equipment and recipe context')}</h3>
    <Descriptions size="small" bordered column={3} items={[
      { key: 'station', label: 'StationId', children: study.equipment.stationId ?? text('未提供', 'Not provided') },
      { key: 'camera', label: 'CameraId', children: study.equipment.cameraId ?? text('未提供', 'Not provided') },
      { key: 'cameraModel', label: 'CameraModel', children: study.equipment.cameraModel ?? text('未提供', 'Not provided') },
      { key: 'lens', label: 'LensModel', children: study.equipment.lensModel ?? text('未提供', 'Not provided') },
      { key: 'calibration', label: 'CalibrationId', children: study.equipment.calibrationId ?? text('未提供', 'Not provided') },
      { key: 'calibrationVersion', label: 'CalibrationVersion', children: study.equipment.calibrationVersion ?? text('未提供', 'Not provided') },
      { key: 'calibrationStatus', label: 'CalibrationStatus', children: study.equipment.calibrationStatus ?? text('未提供', 'Not provided') },
      { key: 'job', label: 'JobId', children: study.equipment.jobId ?? text('未提供', 'Not provided') },
      { key: 'recipe', label: 'RecipeVersion', children: study.equipment.recipeVersion ?? text('未提供', 'Not provided') },
      { key: 'workflow', label: 'WorkflowHash', children: study.equipment.workflowHash ?? text('未提供', 'Not provided') },
      { key: 'backend', label: 'AlgorithmBackend', children: study.equipment.algorithmBackend ?? text('未提供', 'Not provided') },
      { key: 'algorithm', label: 'AlgorithmVersion', children: study.equipment.algorithmVersion ?? text('未提供', 'Not provided') },
      { key: 'software', label: 'SoftwareVersion', children: study.equipment.softwareVersion ?? text('未提供', 'Not provided') },
    ]} />

    <h3>{text('样本明细', 'Samples')}</h3>
    <Table<MetrologyStudy['samples'][number]> size="small" rowKey="index" pagination={{ pageSize: 20, hideOnSinglePage: true }}
      scroll={{ x: 760 }}
      columns={[
        { title: 'Index', dataIndex: 'index', width: 70, align: 'right' },
        { title: 'Value', dataIndex: 'value', width: 110, align: 'right', render: (value: number) => formatMeasure(value) },
        { title: 'Reference', dataIndex: 'reference', width: 100, align: 'right', render: (value: number | null | undefined) => formatMeasure(value) },
        { title: 'Appraiser', dataIndex: 'appraiser', width: 100 },
        { title: 'Part', dataIndex: 'part', width: 90 },
        { title: 'Trial', dataIndex: 'trial', width: 70, align: 'right' },
        { title: 'Load', dataIndex: 'load', width: 90 },
        { title: 'CaptureId', dataIndex: 'captureId', ellipsis: true },
        { title: 'ImageHash', dataIndex: 'imageHash', ellipsis: true },
      ]}
      dataSource={study.samples} />

    <Space wrap className="metrology-detail-actions">
      <Button type="primary" href={metrology.exportXlsx(study.id)} target="_blank">{text('导出 Excel', 'Export Excel')}</Button>
      <Button href={metrology.reportHtml(study.id)} target="_blank">{text('打开打印报告（另存为 PDF）', 'Open print report (save as PDF)')}</Button>
      <Button href={metrology.reportMarkdown(study.id)} target="_blank">Markdown</Button>
    </Space>
  </div>;
}