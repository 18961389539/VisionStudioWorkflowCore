import { Button, Card, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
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
export function ValidationCurvePanel({ data, exportMarkdown, onExport, title = '检测效果验证' }: ValidationCurvePanelProps) {
  const metrics = data.metrics;
  const rocPath = buildCurvePath(rocCoordinates(data.roc));
  const prPath = buildCurvePath(prCoordinates(data.pr));
  const rows = confusionMatrixRows(metrics);

  const columns: TableColumnsType<ConfusionMatrixRow> = [
    { title: '实际\\预测', dataIndex: 'label', width: 110 },
    { title: '预测 NG', dataIndex: 'predictedNg', width: 100 },
    { title: '预测 OK', dataIndex: 'predictedOk', width: 100 },
  ];

  const exportReport = () => {
    const markdown = exportMarkdown ?? buildAcceptanceSummary(data);
    if (onExport) onExport(markdown);
    else downloadTextFile('validation-acceptance-report.md', markdown);
  };

  return (
    <Card size="small" title={title}>
      <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
        <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap' }}>
          <Statistic title="准确率" value={metrics.accuracy * 100} precision={2} suffix="%" />
          <Statistic title="漏检率" value={metrics.missRateDefined === false ? 'N/A' : metrics.missRate * 100} precision={metrics.missRateDefined === false ? undefined : 2} suffix={metrics.missRateDefined === false ? '' : '%'} />
          <Statistic title="误检率" value={metrics.falseAlarmRateDefined === false ? 'N/A' : metrics.falseAlarmRate * 100} precision={metrics.falseAlarmRateDefined === false ? undefined : 2} suffix={metrics.falseAlarmRateDefined === false ? '' : '%'} />
          <Statistic title="ROC AUC" value={data.rocAuc == null ? 'N/A' : data.rocAuc} precision={data.rocAuc == null ? undefined : 4} />
          <Statistic title="数据无效" value={metrics.invalid ?? 0} />
        </div>

        <Typography.Title level={5}>混淆矩阵</Typography.Title>
        <Table size="small" rowKey="label" pagination={false} columns={columns} dataSource={rows} />

        <div style={{ display: 'flex', gap: 16, flexWrap: 'wrap' }}>
          <div>
            <Typography.Text strong>ROC 曲线</Typography.Text>
            <svg data-testid="roc-curve" width={240} height={160} style={{ display: 'block', background: '#111' }}>
              <line x1={10} y1={150} x2={230} y2={10} stroke="#555" strokeDasharray="4 4" />
              <path d={rocPath} fill="none" stroke="#73d13d" strokeWidth={2} />
            </svg>
            <Typography.Text type="secondary">AUC = {data.rocAuc == null ? 'N/A' : data.rocAuc.toFixed(4)}</Typography.Text>
          </div>
          <div>
            <Typography.Text strong>PR 曲线</Typography.Text>
            <svg data-testid="pr-curve" width={240} height={160} style={{ display: 'block', background: '#111' }}>
              <path d={prPath} fill="none" stroke="#4096ff" strokeWidth={2} />
            </svg>
          </div>
        </div>

        <Space>
          <Button type="primary" onClick={exportReport}>导出验收报告</Button>
          <Tag color={metrics.missRateDefined === false ? 'orange' : 'green'}>
            漏检率 {formatPercent(metrics.missRate, metrics.missRateDefined !== false)}
          </Tag>
        </Space>
      </Space>
    </Card>
  );
}