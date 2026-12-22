import { useCallback, useEffect, useMemo, useState } from 'react';
import {
  Alert, Button, Descriptions, Drawer, Empty, Input, InputNumber, Modal, Select, Space, Spin, Table, Tag, message,
} from 'antd';
import type { TableColumnsType } from 'antd';
import { apiJson } from '../../services/apiClient';
import { metrology } from '../../services/endpoints';
import { useI18n } from '../../i18n/provider';
import type { MessageKey, MessageParams } from '../../i18n';
import {
  acquisitionModeKeys, formatMeasure, gradeColor, gradeKey, isMetrologyStudy, isMetrologyStudySummary,
  parseSamplesCsv, studyTypeKeys, studyTypes,
  type MetrologyAcquisitionMode, type MetrologyEquipmentContext, type MetrologyParseError,
  type MetrologyStudy, type MetrologyStudyRequest, type MetrologyStudySummary, type MetrologyStudyType,
} from './metrologyConsole';
import MetrologyCharts from './MetrologyCharts';
import './metrology.css';

interface StatisticRow {
  key: string;
  label: string;
  value: string;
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
  </div>;
}

function CreateStudyModal({ open, onClose, onCreated }: {
  open: boolean;
  onClose: () => void;
  onCreated: (study: MetrologyStudy) => void;
}) {
  const { lang, t } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const samplePlaceholder = text('10.001\\n10.003\\n10.000\\n\\n或：value,captureId,imageHash,appraiser,part,trial,load,reference\\n10.001,cap-001,hash-001,A,P1,1,load-1,10.000', '10.001\\n10.003\\n10.000\\n\\nor: value,captureId,imageHash,appraiser,part,trial,load,reference\\n10.001,cap-001,hash-001,A,P1,1,load-1,10.000');
  const [messageApi, contextHolder] = message.useMessage();
  const [name, setName] = useState('');
  const [studyType, setStudyType] = useState<MetrologyStudyType>('Repeatability');
  const [acquisitionMode, setAcquisitionMode] = useState<MetrologyAcquisitionMode>('LiveReacquire');
  const [samplesText, setSamplesText] = useState('');
  const [referenceValue, setReferenceValue] = useState<number | null>(null);
  const [tolerance, setTolerance] = useState<number | null>(null);
  const [accuracyRequirement, setAccuracyRequirement] = useState<number | null>(null);
  const [unit, setUnit] = useState('');
  // 不预置 calibrationStatus=Valid：未核对标定资产时必须显示“未提供”，
  // 否则报告会伪造一个现场并未验证的标定状态。
  const [equipment, setEquipment] = useState<MetrologyEquipmentContext>({});
  const [busy, setBusy] = useState(false);

  const parsed = useMemo(() => parseSamplesCsv(samplesText), [samplesText]);
  const updateEquipment = (patch: MetrologyEquipmentContext) => setEquipment((current) => ({ ...current, ...patch }));

  const submit = async () => {
    if (!name.trim()) { messageApi.warning(text('请输入试验名称。', 'Study name is required.')); return; }
    if (parsed.samples.length < 2) { messageApi.warning(text('至少需要 2 个有效样本。', 'At least 2 valid samples are required.')); return; }
    const request: MetrologyStudyRequest = {
      name: name.trim(), studyType, acquisitionMode, samples: parsed.samples,
      referenceValue, tolerance, accuracyRequirement,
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
    </div>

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