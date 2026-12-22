import { Button, Card, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
import { useI18n } from '../i18n/provider';
import {
  buildAcceptanceSummary,
  buildCurvePath,
  confusionMatrixRows,
  downloadTextFile,
  formatPercent,
  prCoordinates,
  rocCoordinates,
  type ConfusionMatrixRow,
  type ValidationCurveData,
} from '../domain/validationCurves';

export interface ValidationCurvePanelProps {
  data: ValidationCurveData;
  /** 后端 ExportAcceptanceReport 生成的 Markdown；缺省时用前端摘要。 */
  exportMarkdown?: string;
  /** 导出回调（便于测试/宿主接管下载）；缺省时浏览器下载 .md。 */
  onExport?: (markdown: string) => void;
  title?: string;
}

/**
 * 检测验证中心 · ROC/PR 可视化面板（2026-12）：混淆矩阵 + ROC 曲线(AUC) + PR 曲线 + 一键导出验收报告。
 * 数据来自后端 DetectionValidationAnalyzer（RocCurve/PrCurve/Auc/ExportAcceptanceReport）。纯展示组件。
 */
export function ValidationCurvePanel({ data, exportMarkdown, onExport, title }: ValidationCurvePanelProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const metrics = data.metrics;
  const rocPath = buildCurvePath(rocCoordinates(data.roc));
  const prPath = buildCurvePath(prCoordinates(data.pr));
  const rows = confusionMatrixRows(metrics, lang);

  const columns: TableColumnsType<ConfusionMatrixRow> = [
    { title: text('实际\\预测', 'Actual \\ Predicted'), dataIndex: 'label', width: 110 },
    { title: text('预测 NG', 'Predicted NG'), dataIndex: 'predictedNg', width: 100 },
    { title: text('预测 OK', 'Predicted OK'), dataIndex: 'predictedOk', width: 100 },
  ];

  const exportReport = () => {
    const markdown = exportMarkdown ?? buildAcceptanceSummary(data, undefined, lang);
    if (onExport) onExport(markdown);
    else downloadTextFile('validation-acceptance-report.md', markdown);
  };

  return (
    <Card size="small" title={title ?? text('检测效果验证', 'Detection validation')}>
      <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
        <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap' }}>
          <Statistic title={text('准确率', 'Accuracy')} value={metrics.accuracy * 100} precision={2} suffix="%" />
          <Statistic title={text('漏检率', 'Miss rate')} value={metrics.missRateDefined === false ? 'N/A' : metrics.missRate * 100} precision={metrics.missRateDefined === false ? undefined : 2} suffix={metrics.missRateDefined === false ? '' : '%'} />
          <Statistic title={text('误检率', 'False alarm rate')} value={metrics.falseAlarmRateDefined === false ? 'N/A' : metrics.falseAlarmRate * 100} precision={metrics.falseAlarmRateDefined === false ? undefined : 2} suffix={metrics.falseAlarmRateDefined === false ? '' : '%'} />
          <Statistic title="ROC AUC" value={data.rocAuc == null ? 'N/A' : data.rocAuc} precision={data.rocAuc == null ? undefined : 4} />
          <Statistic title={text('数据无效', 'Invalid data')} value={metrics.invalid ?? 0} />
        </div>

        <Typography.Title level={5}>{text('混淆矩阵', 'Confusion matrix')}</Typography.Title>
        <Table size="small" rowKey="label" pagination={false} columns={columns} dataSource={rows} />

        <div style={{ display: 'flex', gap: 16, flexWrap: 'wrap' }}>
          <div>
            <Typography.Text strong>{text('ROC 曲线', 'ROC curve')}</Typography.Text>
            <svg data-testid="roc-curve" width={240} height={160} style={{ display: 'block', background: 'var(--vs-bg-deep)' }}>
              <line x1={10} y1={150} x2={230} y2={10} stroke="var(--vs-text-5)" strokeDasharray="4 4" />
              <path d={rocPath} fill="none" stroke="var(--vs-status-success)" strokeWidth={2} />
            </svg>
            <Typography.Text type="secondary">AUC = {data.rocAuc == null ? 'N/A' : data.rocAuc.toFixed(4)}</Typography.Text>
          </div>
          <div>
            <Typography.Text strong>{text('PR 曲线', 'PR curve')}</Typography.Text>
            <svg data-testid="pr-curve" width={240} height={160} style={{ display: 'block', background: 'var(--vs-bg-deep)' }}>
              <path d={prPath} fill="none" stroke="var(--vs-accent)" strokeWidth={2} />
            </svg>
          </div>
        </div>

        <Space>
          <Button type="primary" onClick={exportReport}>{text('导出验收报告', 'Export acceptance report')}</Button>
          <Tag color={metrics.missRateDefined === false ? 'orange' : 'green'}>
            {text('漏检率', 'Miss rate')} {formatPercent(metrics.missRate, metrics.missRateDefined !== false)}
          </Tag>
        </Space>
      </Space>
    </Card>
  );
}