import { Descriptions, Empty, Table, Tag } from 'antd';
import type { TableColumnsType } from 'antd';
import { useI18n } from '../../i18n/provider';
import { extractMeasurements, type MeasurementRow, type OperatorTrace } from './productionConsole';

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

export function MeasurementResultPanel({ trace }: { trace?: OperatorTrace | null }) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const rows = extractMeasurements(trace?.nodeReports ?? []);
  const columns: TableColumnsType<MeasurementRow> = [
    { title: text('测量项', 'Item'), dataIndex: 'label', ellipsis: true, width: 140 },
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
        style={{ color: row.deviation !== null && Math.abs(row.deviation) > (row.upper !== null && row.lower !== null
          ? Math.max(Math.abs(row.upper - row.lower) / 2, 1e-6) : Number.POSITIVE_INFINITY) ? 'var(--vs-text-danger)' : undefined }}>
        {formatNumber(row.deviation)}
      </span>,
    },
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
    { title: text('单位', 'Unit'), dataIndex: 'unit', width: 72 },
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
    {
      title: text('判定', 'Result'), width: 96,
      render: (_: unknown, row: MeasurementRow) => {
        const grade = effectiveGrade(row);
        return <Tag color={gradeColors[grade] ?? 'default'}>{decisionText(grade, lang)}</Tag>;
      },
    },
  ];

  return <section className="production-card production-measurement-card">
    <header className="production-card-head">
      <h3>{text('测量数据', 'Measurements')}</h3>
      <span className="production-muted">{rows.length} {text('项', 'items')}</span>
    </header>
    {rows.length === 0
      ? <Empty image={Empty.PRESENTED_IMAGE_SIMPLE}
        description={text('本次运行没有测量节点输出。', 'No measurement node output in this run.')} />
      : <Table<MeasurementRow> size="small" rowKey={(row) => `${row.nodeId}-${row.nodeType}`}
        pagination={false} scroll={{ x: 1110, y: 220 }} columns={columns} dataSource={rows}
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
    { key: 'uncertainty', label: text('不确定度', 'Uncertainty'), children: formatNumber(row.uncertainty) },
  ]} />;
}