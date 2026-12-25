import { Button, Space, Table, Tag, Tooltip } from 'antd';
import type { CalibrationWizardSession } from '../domain/types';

type QualityIssue = {
  code: string;
  verdict: string;
  label: string;
  measured: number | null;
  limit: number | null;
  unit: string;
  guidance: string;
};

type ViewWithIssues = { quality: { issues?: QualityIssue[] } };

type ViewsTableProps = {
  text: (zh: string, en: string) => string;
  views: CalibrationWizardSession['views'];
  enabledCount: number;
  onToggleEnabled: (index: number, enabled: boolean) => void;
  onRemoveView: (index: number) => void;
  onBackToCapture: () => void;
  onGoToSolve: () => void;
};

const verdictColor = (v: string) => (v === 'Pass' ? 'green' : v === 'Warn' ? 'gold' : 'red');

export function IntrinsicsViewsTable({
  text, views, enabledCount, onToggleEnabled, onRemoveView, onBackToCapture, onGoToSolve
}: ViewsTableProps) {
  return (
    <Space orientation="vertical" style={{ width: '100%' }}>
      <Table size="small" rowKey="index" pagination={false} dataSource={views} scroll={{ y: 320 }}
        columns={[
          { title: '#', dataIndex: 'index', width: 48 },
          { title: text('标签', 'Label'), dataIndex: 'label', width: 140 },
          {
            title: text('启用', 'Enabled'), width: 70, render: (_: unknown, row) => (
              <Button size="small" type={row.enabled ? 'primary' : 'default'} onClick={() => onToggleEnabled(row.index, !row.enabled)}>
                {row.enabled ? text('开', 'On') : text('关', 'Off')}
              </Button>
            )
          },
          { title: text('质量', 'Quality'), width: 90, render: (_: unknown, row) => <Tag color={verdictColor(row.quality.verdict)}>{row.quality.verdict}</Tag> },
          { title: text('角点', 'Corners'), width: 80, render: (_: unknown, row) => `${row.quality.cornerCount}/${row.quality.expectedCorners}` },
          { title: text('覆盖', 'Coverage'), width: 110, render: (_: unknown, row) => `${(row.quality.coverageX * 100).toFixed(0)}%×${(row.quality.coverageY * 100).toFixed(0)}%` },
          { title: text('清晰度', 'Sharpness'), width: 90, render: (_: unknown, row) => row.quality.blurVariance.toFixed(1) },
          {
            title: text('未通过项', 'Failed checks'), width: 180, render: (_: unknown, row) => {
              const issues = (row as unknown as ViewWithIssues).quality.issues ?? [];
              return issues.length
                ? <Space size={4} wrap>{issues.map((issue, i) => <Tooltip key={`${issue.code}-${i}`} title={`${issue.label}: ${issue.measured ?? '—'} / ${issue.limit ?? '—'} ${issue.unit} · ${issue.guidance}`}>
                    <Tag color={issue.verdict === 'Fail' ? 'error' : 'warning'}>{issue.code}</Tag>
                  </Tooltip>)}</Space>
                : <span>—</span>;
            }
          },
          { title: text('说明', 'Notes'), render: (_: unknown, row) => <span title={row.quality.guidance}>{row.quality.reason}</span> },
          { title: '', width: 64, render: (_: unknown, row) => <Button size="small" danger onClick={() => onRemoveView(row.index)}>{text('删除', 'Delete')}</Button> }
        ]} />
      <Space>
        <Button onClick={onBackToCapture}>{text('继续采集', 'Continue capture')}</Button>
        <Button type="primary" disabled={enabledCount < 3} onClick={onGoToSolve}>{text(`去求解（已启用 ${enabledCount}）`, `Go to solve (${enabledCount} enabled)`)}</Button>
      </Space>
    </Space>
  );
}

type SolveStatsTableProps = {
  text: (zh: string, en: string) => string;
  viewStatsRows: Record<string, unknown>[];
};

export function IntrinsicsSolveStatsTable({ text, viewStatsRows }: SolveStatsTableProps) {
  if (viewStatsRows.length === 0) return null;
  return (
    <Table size="small" pagination={false} rowKey={(r) => String(r.index)} dataSource={viewStatsRows}
      columns={[
        { title: 'view', dataIndex: 'index', width: 60 },
        { title: 'covX', render: (_: unknown, r) => Number(r.coverageX ?? 0).toFixed(2) },
        { title: 'covY', render: (_: unknown, r) => Number(r.coverageY ?? 0).toFixed(2) },
        { title: 'H-RMS', render: (_: unknown, r) => r.homographyRms == null ? '-' : Number(r.homographyRms).toFixed(3) },
        { title: 'Model-RMS', render: (_: unknown, r) => r.poseReprojectionRms == null ? '-' : Number(r.poseReprojectionRms).toFixed(3) },
        { title: text('留出', 'Held-out'), width: 80, render: (_: unknown, r) => r.heldOut ? <Tag color="purple">{text('留出', 'Held-out')}</Tag> : null }
      ]} />
  );
}
