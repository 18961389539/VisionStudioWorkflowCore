import { Alert, Button, Card, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
import {
  buildProductionHealth,
  categoryLabel,
  overallLabel,
  renderHealthReport,
  severityColor,
  type HealthIssue,
  type ProductionHealthInput,
} from '../domain/productionHealth';
import { downloadTextFile } from '../domain/validationCurves';

export interface ProductionHealthPanelProps {
  input: ProductionHealthInput;
  onExport?: (markdown: string) => void;
  title?: string;
}

/**
 * 产线健康看板（2026-12）：聚合标定到期巡检、光源衰减、相机采集健康与生产节拍，
 * 给出总体健康等级/评分与问题清单，并支持一键导出健康报告。纯展示组件。
 */
export function ProductionHealthPanel({ input, onExport, title = '产线健康看板' }: ProductionHealthPanelProps) {
  const summary = buildProductionHealth(input);
  const alertType = summary.overall === 'critical' ? 'error' : summary.overall === 'warning' ? 'warning' : 'success';

  const columns: TableColumnsType<HealthIssue> = [
    {
      title: '级别',
      dataIndex: 'severity',
      width: 90,
      render: (severity: HealthIssue['severity']) => <Tag color={severityColor[severity]}>{severity}</Tag>,
    },
    { title: '分类', dataIndex: 'category', width: 90, render: (category: HealthIssue['category']) => categoryLabel[category] },
    { title: '说明', dataIndex: 'message' },
  ];

  const exportReport = () => {
    const markdown = renderHealthReport(summary);
    if (onExport) onExport(markdown);
    else downloadTextFile('production-health-report.md', markdown);
  };

  return (
    <Card size="small" title={title}>
      <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
        <Alert
          type={alertType}
          showIcon
          title={`产线健康：${overallLabel(summary.overall)}`}
          description={`健康评分 ${summary.score}/100，问题 ${summary.issues.length} 项`}
        />

        <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap' }}>
          <Statistic title="健康评分" value={summary.score} suffix="/100" />
          <Statistic title="标定" value={input.calibration.total} suffix="个" />
          <Statistic title="光源" value={input.illumination.length} suffix="路" />
          <Statistic title="相机" value={input.cameras.length} suffix="台" />
          <Statistic title="平均节拍" value={input.cycle.totalAvgMs} precision={1} suffix="ms" />
        </div>

        <div style={{ display: 'flex', gap: 16, flexWrap: 'wrap' }}>
          <Card size="small" title="标定到期" style={{ minWidth: 240 }}>
            <Space orientation="vertical" size={2}>
              <Typography.Text>总数 {input.calibration.total}</Typography.Text>
              <Typography.Text type="danger">已过期 {input.calibration.expired}</Typography.Text>
              <Typography.Text type="warning">临近到期 {input.calibration.expiringSoon}</Typography.Text>
              <Typography.Text>未生效 {input.calibration.notYetValid}</Typography.Text>
            </Space>
          </Card>
          <Card size="small" title="光源衰减" style={{ minWidth: 240 }}>
            {input.illumination.length === 0 ? (
              <Typography.Text type="secondary">无光源数据</Typography.Text>
            ) : (
              input.illumination.map((lamp) => (
                <div key={lamp.lampId}>
                  <Tag color={lamp.risk === 'Critical' ? 'red' : lamp.risk === 'Warning' ? 'orange' : 'green'}>{lamp.risk}</Tag>
                  {lamp.lampId} · {lamp.decayPercent.toFixed(1)}%
                </div>
              ))
            )}
          </Card>
          <Card size="small" title="相机健康" style={{ minWidth: 260 }}>
            {input.cameras.length === 0 ? (
              <Typography.Text type="secondary">无相机数据</Typography.Text>
            ) : (
              input.cameras.map((camera, index) => (
                <div key={`${camera.stationId ?? 'cam'}-${index}`}>
                  <Tag color={camera.connected ? 'green' : 'red'}>{camera.connected ? '在线' : '离线'}</Tag>
                  {camera.stationId ?? '相机'} · {camera.actualFps.toFixed(1)}fps · 丢帧 {camera.droppedFrames} · 超时 {camera.frameTimeouts}
                </div>
              ))
            )}
          </Card>
          <Card size="small" title="生产节拍" style={{ minWidth: 220 }}>
            <Typography.Text>平均 {input.cycle.totalAvgMs.toFixed(1)} ms</Typography.Text>
            <br />
            <Typography.Text type={input.cycle.overTarget ? 'danger' : 'secondary'}>
              目标 {input.cycle.cycleTargetMs ?? '-'} ms {input.cycle.overTarget ? '（超限）' : '（达标）'}
            </Typography.Text>
          </Card>
        </div>

        <Table size="small" rowKey="code" pagination={false} columns={columns} dataSource={summary.issues} />

        <Button type="primary" onClick={exportReport}>导出健康报告</Button>
      </Space>
    </Card>
  );
}