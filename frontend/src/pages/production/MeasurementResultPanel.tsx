import { useState } from 'react';
import { Descriptions, Empty, Switch, Table, Tag } from 'antd';
import type { TableColumnsType } from 'antd';
import { useI18n } from '../../i18n/provider';
import { extractMeasurements, type MeasurementRow, type OperatorCycleSnapshot, type OperatorTrace } from './productionConsole';

function formatNumber(value: number | null): string {
  if (value === null) return '—';
  const abs = Math.abs(value);
  return abs > 0 && abs < 0.001 ? value.toExponential(2) : value.toFixed(3);
}

function formatPercent(value: number | null): string {
  return value === null ? '—' : `${(value * 100).toFixed(1)}%`;
}

/** 旧追溯记录没有 qualityGrade 时按 passed/found 回退；新记录直接使用统一质量等级。 */
function effectiveGrade(row: MeasurementRow): string {
  if (row.qualityGrade) return row.qualityGrade;
  if (row.found === false) return 'Skipped';
  if (row.passed === false) return 'Fail';
  if (row.passed === true) return 'Pass';
  return 'Uncertain';
}

const gradeColors: Record<string, string> = {
  Pass: 'green', Fail: 'red', Uncertain: 'orange', Invalid: 'purple', Error: 'volcano', Skipped: 'default',
};

const trustColors: Record<string, string> = {
  OK: 'green', NG: 'red', Review: 'orange', Error: 'volcano',
};

/** 旧追溯记录没有 decision 时按 qualityGrade 回退；新记录直接使用统一可信判定。 */
function effectiveDecision(row: MeasurementRow): string | null {
  if (row.decision) return row.decision;
  if (!row.qualityGrade) return null;
  switch (row.qualityGrade) {
    case 'Pass': return 'OK';
    case 'Fail': return 'NG';
    case 'Invalid':
    case 'Error': return 'Error';
    default: return 'Review';
  }
}

function trustDecisionText(decision: string | null, lang: 'zh' | 'en'): string {
  const labels: Record<string, [string, string]> = {
    OK: text('可信合格', 'OK'),
    NG: text('可信超差', 'NG'),
    Review: text('需人工复核', 'Review'),
    Error: text('算法/设备异常', 'Error'),
  };
  if (!decision) return '—';
  const entry = labels[decision] ?? [decision, decision];
  return lang === 'en' ? entry[1] : entry[0];
}

function boolText(value: boolean | null, lang: 'zh' | 'en'): string {
  if (value === null) return '—';
  const yes = text('是', 'Yes');
  const no = text('否', 'No');
  const entry = value ? yes : no;
  return lang === 'en' ? entry[1] : entry[0];
}

function uncertaintyKindText(kind: string | null, lang: 'zh' | 'en'): string {
  if (!kind) return '—';
  const labels: Record<string, [string, string]> = {
    Validated: text('经计量验证', 'Validated (MSA/calibration)'),
    AlgorithmEstimate: text('算法估计（未验证）', 'Algorithm estimate (not validated)'),
    NotAvailable: text('无', 'Not available'),
  };
  const entry = labels[kind] ?? [kind, kind];
  return lang === 'en' ? entry[1] : entry[0];
}

const text = (zh: string, en: string): [string, string] => [zh, en];

/** 测量质量语义（是否可信），与生产判定（放行/超差/复检）分开显示，避免同词重复造成误读。 */
function qualityText(grade: string, lang: 'zh' | 'en'): string {
  const labels: Record<string, [string, string]> = {
    Pass: text('良好', 'Good'),
    Fail: text('不合格', 'Poor'),
    Uncertain: text('需复检', 'Review'),
    Invalid: text('无效', 'Invalid'),
    Error: text('异常', 'Error'),
    Skipped: text('未检出', 'Not found'),
  };
  const entry = labels[grade] ?? [grade, grade];
  return lang === 'en' ? entry[1] : entry[0];
}

function decisionText(grade: string, lang: 'zh' | 'en'): string {
  const labels: Record<string, [string, string]> = {
    Pass: text('合格', 'Pass'),
    Fail: text('超差', 'Out'),
    Uncertain: text('复检', 'Review'),
    Invalid: text('无效', 'Invalid'),
    Error: text('异常', 'Error'),
    Skipped: text('未检出', 'Not found'),
  };
  const entry = labels[grade] ?? [grade, grade];
  return lang === 'en' ? entry[1] : entry[0];
}

export function MeasurementResultPanel({
  trace,
  cycle,
  selectedNodeId,
  onSelectNode,
}: {
  trace?: OperatorTrace | null;
  cycle?: OperatorCycleSnapshot | null;
  selectedNodeId?: string | null;
  onSelectNode?: (nodeId: string | null) => void;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [showDetails, setShowDetails] = useState(false);
  const pendingForCycle = cycle?.imagePending === true
    || (cycle != null && (!trace || trace.runId !== cycle.runId));
  const rows = pendingForCycle ? [] : extractMeasurements(trace?.nodeReports ?? []);
  const isOutOfTolerance = (row: MeasurementRow): boolean => {
    if (row.passed === false) return true;
    if (row.passed === true || row.value === null) return false;
    return (row.lower !== null && row.value < row.lower) || (row.upper !== null && row.value > row.upper);
  };
  const coreColumns: TableColumnsType<MeasurementRow> = [
    { title: text('测量项', 'Item'), dataIndex: 'label', ellipsis: true, width: 140, fixed: 'left' },
    {
      title: text('实测值', 'Measured'), width: 96, align: 'right',
      render: (_: unknown, row: MeasurementRow) => formatNumber(row.value),
    },
    {
      title: text('下限', 'Lower'), width: 86, align: 'right',
      render: (_: unknown, row: MeasurementRow) => formatNumber(row.lower),
    },
    {
      title: text('上限', 'Upper'), width: 86, align: 'right',
      render: (_: unknown, row: MeasurementRow) => formatNumber(row.upper),
    },
    {
      title: text('偏差', 'Deviation'), width: 86, align: 'right',
      render: (_: unknown, row: MeasurementRow) => <span
        style={{ color: isOutOfTolerance(row) ? 'var(--vs-text-danger)' : undefined }}>
        {formatNumber(row.deviation)}
      </span>,
    },
    { title: text('单位', 'Unit'), dataIndex: 'unit', width: 64 },
  ];
  const detailColumns: TableColumnsType<MeasurementRow> = [
    {
      title: text('拟合残差', 'Residual'), width: 94, align: 'right',
      render: (_: unknown, row: MeasurementRow) => formatNumber(row.residualRms),
    },
    {
      title: text('有效边缘点', 'Valid edges'), width: 106, align: 'right',
      render: (_: unknown, row: MeasurementRow) => row.inlierCount === null
        ? '—'
        : `${row.inlierCount}${row.sampleCount === null ? '' : `/${row.sampleCount}`}`,
    },
    {
      title: text('覆盖率', 'Coverage'), width: 84, align: 'right',
      render: (_: unknown, row: MeasurementRow) => formatPercent(row.coverageRatio),
    },
    {
      title: text('测量质量', 'Quality'), width: 96,
      render: (_: unknown, row: MeasurementRow) => row.qualityGrade
        ? <Tag color={gradeColors[row.qualityGrade] ?? 'default'}>{qualityText(row.qualityGrade, lang)}</Tag>
        : <span className="production-muted">—</span>,
    },
    {
      title: text('原因代码', 'reasonCode'), width: 132, ellipsis: true,
      render: (_: unknown, row: MeasurementRow) => row.reasonCode
        ? <code>{row.reasonCode}</code>
        : <span className="production-muted">—</span>,
    },
  ];
  const tailColumns: TableColumnsType<MeasurementRow> = [
    {
      title: text('可信判定', 'Trust decision'), width: 108, fixed: 'right',
      render: (_: unknown, row: MeasurementRow) => {
        const decision = effectiveDecision(row);
        return decision
          ? <Tag color={trustColors[decision] ?? 'default'}>{trustDecisionText(decision, lang)}</Tag>
          : <span className="production-muted">—</span>;
      },
    },
    {
      title: text('判定', 'Result'), width: 88, fixed: 'right',
      render: (_: unknown, row: MeasurementRow) => {
        const grade = effectiveGrade(row);
        return <Tag color={gradeColors[grade] ?? 'default'}>{decisionText(grade, lang)}</Tag>;
      },
    },
  ];
  const columns = showDetails
    ? [...coreColumns, ...detailColumns, ...tailColumns]
    : [...coreColumns, ...tailColumns];

  return <section className="production-card production-measurement-card">
    <header className="production-card-head">
      <h3>{text('测量数据', 'Measurements')}</h3>
      <div className="production-card-head-tools">
        <span className="production-muted">{rows.length} {text('项', 'items')}</span>
        <label className="production-muted" style={{ display: 'inline-flex', alignItems: 'center', gap: 6, cursor: 'pointer' }}>
          <span>{text('详细列', 'Details')}</span>
          <Switch size="small" checked={showDetails} onChange={setShowDetails}
            aria-label={text('详细列', 'Details')} />
        </label>
      </div>
    </header>
    {rows.length === 0
      ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
        description={pendingForCycle
          ? text('当前周期测量结果加载中…', 'Loading measurements for the current cycle…')
          : text('本次运行没有测量节点输出。', 'No measurement node output in this run.')} />
      : <Table<MeasurementRow> size="small" rowKey={(row) => `${row.nodeId}-${row.nodeType}`}
        pagination={false} scroll={{ x: showDetails ? 1240 : 'max-content', y: 220 }} columns={columns} dataSource={rows}
        rowClassName={(row) => (selectedNodeId && row.nodeId === selectedNodeId ? 'production-measurement-row-selected' : '')}
        onRow={onSelectNode ? (row) => ({
          onClick: () => onSelectNode(selectedNodeId === row.nodeId ? null : row.nodeId),
          style: { cursor: 'pointer' },
        }) : undefined}
        expandable={{
          rowExpandable: () => true,
          expandedRowRender: (row) => <MeasurementDetail row={row} />,
        }} />}
  </section>;
}

/** 需求 3.2 的质量明细：尺寸在公差内但质量不足时，操作员必须能在这里看到原因。 */
function MeasurementDetail({ row }: { row: MeasurementRow }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const grade = effectiveGrade(row);
  return <Descriptions size="small" bordered column={2} className="production-measurement-detail" items={[
    { key: 'nominal', label: text('标准值', 'Nominal'), children: formatNumber(row.nominal) },
    { key: 'upper', label: text('上限', 'Upper'), children: formatNumber(row.upper) },
    { key: 'lower', label: text('下限', 'Lower'), children: formatNumber(row.lower) },
    { key: 'measured', label: text('实测值', 'Measured'), children: `${formatNumber(row.value)} ${row.unit}` },
    { key: 'deviation', label: text('偏差', 'Deviation'), children: formatNumber(row.deviation) },
    { key: 'residual', label: text('拟合残差', 'Residual RMS'), children: formatNumber(row.residualRms) },
    { key: 'edges', label: text('有效边缘点', 'Valid edge points'), children: row.inlierCount === null ? '—' : `${row.inlierCount} / ${row.sampleCount ?? '—'}` },
    { key: 'coverage', label: text('圆弧覆盖率', 'Coverage ratio'), children: formatPercent(row.coverageRatio) },
    { key: 'calibration', label: text('标定状态', 'Calibration'), children: row.calibrationStatus ?? '—' },
    { key: 'quality', label: text('测量质量', 'Quality grade'), children: row.qualityGrade
      ? <Tag color={gradeColors[row.qualityGrade] ?? 'default'}>{qualityText(row.qualityGrade, lang)}</Tag>
      : '—' },
    { key: 'decision', label: text('判定', 'Decision'), children: <Tag color={gradeColors[grade] ?? 'default'}>{decisionText(grade, lang)}</Tag> },
    { key: 'reason', label: text('原因代码', 'reasonCode'), children: <code>{row.reasonCode ?? '—'}</code> },
    { key: 'trustDecision', label: text('可信判定', 'Trust decision'), children: effectiveDecision(row)
      ? <Tag color={trustColors[effectiveDecision(row)!] ?? 'default'}>{trustDecisionText(effectiveDecision(row), lang)}</Tag>
      : '—' },
    { key: 'reliable', label: text('结果可信', 'Reliable'), children: boolText(row.isReliable, lang) },
    { key: 'conditions', label: text('测量条件满足', 'Conditions met'), children: boolText(row.conditionsMet, lang) },
    { key: 'manualReview', label: text('需人工复核', 'Manual review needed'), children: boolText(row.requiresManualReview, lang) },
    { key: 'failureReason', label: text('失败原因', 'Failure reason'), children: <code>{row.failureReason ?? '—'}</code> },
    { key: 'qualityScore', label: text('算法质量评分', 'Algorithm quality score'), children: formatNumber(row.qualityScore) },
    { key: 'fitResidual', label: text('拟合残差', 'Fit residual'), children: formatNumber(row.fitResidual) },
    { key: 'inlierRatio', label: text('有效点比例', 'Inlier ratio'), children: formatPercent(row.inlierRatio) },
    { key: 'edgeStrength', label: text('边缘强度', 'Edge strength'), children: formatNumber(row.edgeStrength) },
    { key: 'geometryCoverage', label: text('几何覆盖率', 'Coverage'), children: formatPercent(row.coverage) },
    { key: 'calibrationId', label: text('标定编号', 'Calibration ID'), children: row.calibrationId ?? '—' },
    { key: 'calibrationVersion', label: text('标定版本', 'Calibration version'), children: row.calibrationVersion ?? '—' },
    { key: 'uncertainty', label: text('不确定度', 'Uncertainty'), children: formatNumber(row.uncertainty) },
    { key: 'uncertaintyKind', label: text('不确定度类型', 'Uncertainty kind'), children: uncertaintyKindText(row.uncertaintyKind, lang) },
    { key: 'trustNote', label: text('口径说明', 'Trust note'), span: 2,
      children: text('质量评分、拟合残差、有效点比例、边缘强度与几何覆盖率只反映算法拟合质量，不等于经过验证的设备测量精度；只有“经计量验证”的不确定度才可作为计量不确定度使用。', 'Quality score, fit residual, inlier ratio, edge strength and coverage describe algorithm fit quality only, not validated equipment accuracy; only uncertainty marked validated may be used as metrology uncertainty.') },
  ]} />;
}