import { Alert, Button, Card, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { TableColumnsType } from 'antd';
import { useI18n } from '../i18n/provider';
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
export function ProductionHealthPanel({ input, onExport, title }: ProductionHealthPanelProps) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const summary = buildProductionHealth(input, lang);
  const alertType = summary.overall === 'critical' ? 'error' : summary.overall === 'warning' ? 'warning' : 'success';

  const columns: TableColumnsType<HealthIssue> = [
    {
      title: text('级别', 'Severity'),
      dataIndex: 'severity',
      width: 90,
      render: (severity: HealthIssue['severity']) => <Tag color={severityColor[severity]}>{severity}</Tag>,
    },
    { title: text('分类', 'Category'), dataIndex: 'category', width: 90, render: (category: HealthIssue['category']) => categoryLabel[category] },
    { title: text('说明', 'Description'), dataIndex: 'message' },
  ];

  const exportReport = () => {
    const markdown = renderHealthReport(summary, new Date(), lang);
    if (onExport) onExport(markdown);
    else downloadTextFile('production-health-report.md', markdown);
  };

  return (
    <Card size="small" title={title ?? text('产线健康看板', 'Production health')}>
      <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
        <Alert
          type={alertType}
          showIcon
          title={`${text('产线健康：', 'Production health: ')}${overallLabel(summary.overall, lang)}`}
          description={text(`健康评分 ${summary.score}/100，问题 ${summary.issues.length} 项`,
            `Health score ${summary.score}/100, ${summary.issues.length} issue(s)`)}
        />

        <div style={{ display: 'flex', gap: 24, flexWrap: 'wrap' }}>
          <Statistic title={text('健康评分', 'Health score')} value={summary.score} suffix="/100" />
          <Statistic title={text('标定', 'Calibration')} value={input.calibration.total} suffix={text('个', '')} />
          <Statistic title={text('光源', 'Illumination')} value={input.illumination.length} suffix={text('路', '')} />
          <Statistic title={text('相机', 'Cameras')} value={input.cameras.length} suffix={text('台', '')} />
          <Statistic title={text('平均节拍', 'Average cycle')} value={input.cycle.totalAvgMs} precision={1} suffix="ms" />
        </div>

        <div style={{ display: 'flex', gap: 16, flexWrap: 'wrap' }}>
          <Card size="small" title={text('标定到期', 'Calibration expiry')} style={{ minWidth: 240 }}>
            <Space orientation="vertical" size={2}>
              <Typography.Text>{text('总数', 'Total')} {input.calibration.total}</Typography.Text>
              <Typography.Text type="danger">{text('已过期', 'Expired')} {input.calibration.expired}</Typography.Text>
              <Typography.Text type="warning">{text('临近到期', 'Expiring soon')} {input.calibration.expiringSoon}</Typography.Text>
              <Typography.Text>{text('未生效', 'Not yet valid')} {input.calibration.notYetValid}</Typography.Text>
            </Space>
          </Card>
          <Card size="small" title={text('光源衰减', 'Illumination decay')} style={{ minWidth: 240 }}>
            {input.illumination.length === 0 ? (
              <Typography.Text type="secondary">{text('无光源数据', 'No illumination data')}</Typography.Text>
            ) : (
              input.illumination.map((lamp) => (
                <div key={lamp.lampId}>
                  <Tag color={lamp.risk === 'Critical' ? 'red' : lamp.risk === 'Warning' ? 'orange' : 'green'}>{lamp.risk}</Tag>
                  {lamp.lampId} · {lamp.decayPercent.toFixed(1)}%
                </div>
              ))
            )}
          </Card>
          <Card size="small" title={text('相机健康', 'Camera health')} style={{ minWidth: 260 }}>
            {input.cameras.length === 0 ? (
              <Typography.Text type="secondary">{text('无相机数据', 'No camera data')}</Typography.Text>
            ) : (
              input.cameras.map((camera, index) => (
                <div key={`${camera.stationId ?? 'cam'}-${index}`}>
                  <Tag color={camera.connected ? 'green' : 'red'}>{camera.connected ? text('在线', 'Online') : text('离线', 'Offline')}</Tag>
                  {camera.stationId ?? text('相机', 'Camera')} · {camera.actualFps.toFixed(1)}fps · {text('丢帧', 'Dropped')} {camera.droppedFrames} · {text('超时', 'Timeouts')} {camera.frameTimeouts}
                </div>
              ))
            )}
          </Card>
          <Card size="small" title={text('生产节拍', 'Cycle time')} style={{ minWidth: 220 }}>
            <Typography.Text>{text('平均', 'Avg')} {input.cycle.totalAvgMs.toFixed(1)} ms</Typography.Text>
            <br />
            <Typography.Text type={input.cycle.overTarget ? 'danger' : 'secondary'}>
              {text('目标', 'Target')} {input.cycle.cycleTargetMs ?? '-'} ms {input.cycle.overTarget ? text('（超限）', ' (over)') : text('（达标）', ' (within)')}
            </Typography.Text>
          </Card>
        </div>

        <Table size="small" rowKey="code" pagination={false} columns={columns} dataSource={summary.issues} />

        <Button type="primary" onClick={exportReport}>{text('导出健康报告', 'Export health report')}</Button>
      </Space>
    </Card>
  );
}
