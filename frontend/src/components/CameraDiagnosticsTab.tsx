import type { FormInstance } from 'antd';
import { Alert, Button, Form, Input, InputNumber, Select, Space, Statistic, Switch, Table, Tag, Typography } from 'antd';
import type { CameraAdapterDescriptor, CameraDescriptor, CameraSynchronizationCommissioningTest, CameraSynchronizationPtpDiagnostics, CameraSynchronizationRunRecord, GigENetworkDiagnostics } from '../domain/types';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { formatBytes, type SyncGroupFormValues } from './cameraPanelShared';

export type CameraDiagnosticsTabProps = {
  busy?: string;
  selected?: CameraDescriptor;
  adapters: CameraAdapterDescriptor[];
  cameras: CameraDescriptor[];
  selectedSyncId?: string;
  syncForm: FormInstance;
  saveSyncGroup: (values: SyncGroupFormValues) => void | Promise<void>;
  syncPtpDiagnostics?: CameraSynchronizationPtpDiagnostics;
  refreshSyncPtpDiagnostics: (quiet?: boolean) => void | Promise<void>;
  gigeDiagnostics?: GigENetworkDiagnostics;
  refreshGigEDiagnostics: (quiet?: boolean) => void | Promise<void>;
  startGigENetworkTest: () => void;
  syncTestIterations: number;
  setSyncTestIterations: (value: number) => void;
  syncTests: CameraSynchronizationCommissioningTest[];
  syncTestScheduled: boolean;
  setSyncTestScheduled: (value: boolean) => void;
  startSyncTest: () => void;
  refreshSyncTests: (quiet?: boolean) => void | Promise<void>;
  cancelSyncTest: (testId: string) => void | Promise<void>;
  openSyncTestHtml: (testId: string) => void | Promise<void>;
  exportSyncTestHtml: (testId: string) => void | Promise<void>;
  exportSyncTestReport: (testId: string) => void | Promise<void>;
  exportGigENetworkReport: (testId: string) => void | Promise<void>;
  syncRuns: CameraSynchronizationRunRecord[];
  refreshSyncRuns: (quiet?: boolean) => void | Promise<void>;
  refreshSyncStatistics: (quiet?: boolean) => void | Promise<void>;
};

/** 「诊断」标签页：底层采集计数器、厂商传输遥测、PTP 计时、GigE 网络与自动调试测试。 */
export default function CameraDiagnosticsTab(props: CameraDiagnosticsTabProps) {
  const {
    busy, selected, adapters, cameras, selectedSyncId, syncForm, saveSyncGroup,
    syncPtpDiagnostics, refreshSyncPtpDiagnostics, gigeDiagnostics, refreshGigEDiagnostics,
    startGigENetworkTest, syncTestIterations, setSyncTestIterations, syncTests, syncTestScheduled,
    setSyncTestScheduled, startSyncTest, refreshSyncTests, cancelSyncTest, openSyncTestHtml,
    exportSyncTestHtml, exportSyncTestReport, exportGigENetworkReport, syncRuns, refreshSyncRuns,
    refreshSyncStatistics,
  } = props;
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return (
    <>
{/* 底层采集计数器与厂商传输遥测：属于高级诊断，从主区域收起 */}
{selected && <>
  <div className="camera-stats-grid">
    <Statistic title={text('已发布帧数', 'Frames published')} value={selected.acquisition.framesPublished} />
    <Statistic title={text('环形缓冲区覆盖数', 'Ring buffer overwrites')} value={selected.acquisition.ringOverwrites} />
    <Statistic title={text('驱动丢帧数', 'Driver dropped frames')} value={selected.acquisition.driverDroppedFrames} />
    <Statistic title={text('帧超时次数', 'Frame timeouts')} value={selected.acquisition.frameTimeouts} />
    <Statistic title={text('采集错误数', 'Acquisition errors')} value={selected.acquisition.acquisitionErrors} />
    <Statistic title={text('重连次数', 'Reconnects')} value={selected.acquisition.reconnectCount} />
  </div>
  {selected.acquisition.transport && <>
    <Typography.Title level={5}>{text('厂商传输遥测', 'Vendor transport telemetry')}</Typography.Title>
    <Space wrap style={{ marginBottom: 8 }}>
      <Tag color={selected.acquisition.transport.native ? 'green' : 'default'}>{selected.acquisition.transport.native ? text('SDK 原生计数器', 'Native SDK counters') : text('不可用', 'Unavailable')}</Tag>
      <Tag>{selected.acquisition.transport.source}</Tag>
      {selected.acquisition.transport.throughputMbps != null && <Tag color="blue">{selected.acquisition.transport.throughputMbps.toFixed(1)} Mbit/s</Tag>}
      {selected.acquisition.transport.receivedBytes != null && <Tag>{formatBytes(selected.acquisition.transport.receivedBytes)}</Tag>}
      {selected.acquisition.transport.receivedFrames != null && <Tag>{text('接收帧数', 'Frames received')} {selected.acquisition.transport.receivedFrames}</Tag>}
      {selected.acquisition.transport.lostFrames != null && <Tag color={selected.acquisition.transport.lostFrames > 0 ? 'red' : 'green'}>{text('丢失帧数', 'Frames lost')} {selected.acquisition.transport.lostFrames}</Tag>}
      {selected.acquisition.transport.failedFrames != null && <Tag color={selected.acquisition.transport.failedFrames > 0 ? 'red' : 'green'}>{text('失败帧数', 'Frames failed')} {selected.acquisition.transport.failedFrames}</Tag>}
      {selected.acquisition.transport.bufferUnderruns != null && <Tag color={selected.acquisition.transport.bufferUnderruns > 0 ? 'red' : 'green'}>{text('缓冲区欠载', 'Buffer underruns')} {selected.acquisition.transport.bufferUnderruns}</Tag>}
      {selected.acquisition.transport.lostPackets != null && <Tag color={selected.acquisition.transport.lostPackets > 0 ? 'orange' : 'green'}>{text('丢包数', 'Packets lost')} {selected.acquisition.transport.lostPackets}</Tag>}
      {selected.acquisition.transport.failedPackets != null && <Tag color={selected.acquisition.transport.failedPackets > 0 ? 'orange' : 'green'}>{text('失败包数', 'Packets failed')} {selected.acquisition.transport.failedPackets}</Tag>}
      {selected.acquisition.transport.resendRequests != null && <Tag>{text('重发请求数', 'Resend requests')} {selected.acquisition.transport.resendRequests}</Tag>}
      {selected.acquisition.transport.resentPackets != null && <Tag>{text('已重发包数', 'Packets resent')} {selected.acquisition.transport.resentPackets}</Tag>}
      {selected.acquisition.transport.resynchronizations != null && <Tag color={selected.acquisition.transport.resynchronizations > 0 ? 'red' : 'green'}>{text('重新同步次数', 'Resynchronizations')} {selected.acquisition.transport.resynchronizations}</Tag>}
    </Space>
  </>}
</>}
<Space wrap style={{ marginTop: 10, marginBottom: 6 }}><Typography.Text strong>{text('PTP 计时诊断', 'PTP timing diagnostics')}</Typography.Text><Button size="small" onClick={() => refreshSyncPtpDiagnostics()} disabled={!selectedSyncId}>{text('刷新 PTP', 'Refresh PTP')}</Button></Space>
{syncPtpDiagnostics && <>
  <div className="camera-settings-grid">
    <Statistic title={text('PTP 证据运行数', 'PTP evidence runs')} value={syncPtpDiagnostics.runsWithPtpEvidence} />
    <Statistic title={text('PTP 未就绪次数', 'PTP not-ready runs')} value={syncPtpDiagnostics.ptpNotReadyRuns} />
    <Statistic title={text('主时钟不一致次数', 'Inconsistent master clock runs')} value={syncPtpDiagnostics.inconsistentMasterClockRuns} />
    <Statistic title={text('偏移绝对值 P95', 'P95 absolute offset')} value={syncPtpDiagnostics.p95MaxAbsOffsetNs ?? 0} precision={0} suffix="ns" />
    <Statistic title={text('最大偏移绝对值', 'Max absolute offset')} value={syncPtpDiagnostics.maxAbsOffsetNs ?? 0} suffix="ns" />
    <Statistic title={text('偏移与同步偏差相关系数', 'Offset vs. sync skew correlation')} value={syncPtpDiagnostics.offsetSkewPearsonCorrelation ?? 0} precision={3} />
  </div>
  <Table size="small" rowKey="cameraId" dataSource={syncPtpDiagnostics.cameras} pagination={false} columns={[
    { title: text('相机', 'Camera'), dataIndex: 'cameraId' },
    { title: text('PTP 就绪率', 'PTP ready rate'), render: (_: unknown, row: CameraSynchronizationPtpDiagnostics['cameras'][number]) => `${row.readySamples}/${row.samples} (${(row.readyRate * 100).toFixed(1)}%)` },
    { title: text('偏移绝对值 P95', 'P95 absolute offset'), render: (_: unknown, row: CameraSynchronizationPtpDiagnostics['cameras'][number]) => row.p95AbsOffsetNs == null ? '—' : `${row.p95AbsOffsetNs.toFixed(0)} ns` },
    { title: text('最大偏移绝对值', 'Max absolute offset'), render: (_: unknown, row: CameraSynchronizationPtpDiagnostics['cameras'][number]) => row.maxAbsOffsetNs == null ? '—' : `${row.maxAbsOffsetNs} ns` },
    { title: text('主时钟变更次数', 'Master clock changes'), dataIndex: 'masterClockChanges' }
  ]} />
</>}

<Space wrap style={{ marginTop: 12, marginBottom: 6 }}><Typography.Text strong>{text('GigE 网络调试', 'GigE network diagnostics')}</Typography.Text><Button size="small" onClick={() => refreshGigEDiagnostics()} disabled={!selectedSyncId}>{text('刷新网络诊断', 'Refresh network diagnostics')}</Button><Button type="primary" size="small" onClick={startGigENetworkTest} disabled={!selectedSyncId || syncTests.some((x) => x.status === 'Queued' || x.status === 'Running')} loading={busy === 'gige-test-start'}>{text('运行', 'Run')} {syncTestIterations} {text('轮 GigE 测试', 'GigE test iterations')}</Button></Space>
{gigeDiagnostics && <>
  <Alert showIcon type={gigeDiagnostics.assessment.status === 'Pass' ? 'success' : gigeDiagnostics.assessment.status === 'Fail' ? 'error' : 'info'} title={text(`GigE 网络：${gigeDiagnostics.assessment.status === 'InsufficientData' ? '数据不足' : localizeStatus(gigeDiagnostics.assessment.status)}`, `GigE network: ${gigeDiagnostics.assessment.status === 'InsufficientData' ? 'Insufficient data' : localizeStatus(gigeDiagnostics.assessment.status)}`)} description={gigeDiagnostics.assessment.reasons.join(' ')} style={{ marginBottom: 8 }} />
  <div className="camera-settings-grid">
    <Statistic title={text('证据运行数', 'Evidence runs')} value={gigeDiagnostics.assessment.evidenceRuns} suffix={`/ ${gigeDiagnostics.assessment.minimumEvidenceRuns}`} />
    <Statistic title={text('网卡峰值负载', 'Peak NIC load')} value={(gigeDiagnostics.assessment.peakNicUtilization ?? 0) * 100} precision={1} suffix="%" />
    <Statistic title={text('帧异常率', 'Frame issue rate')} value={(gigeDiagnostics.assessment.aggregateFrameIssueRate ?? 0) * 100} precision={3} suffix="%" />
    <Statistic title={text('数据包异常率', 'Packet issue rate')} value={(gigeDiagnostics.assessment.aggregatePacketIssueRate ?? 0) * 100} precision={3} suffix="%" />
    <Statistic title={text('重发请求率', 'Resend request rate')} value={(gigeDiagnostics.assessment.aggregateResendRequestRate ?? 0) * 100} precision={3} suffix="%" />
  </div>
  <Table size="small" rowKey="cameraId" dataSource={gigeDiagnostics.cameras} pagination={false} columns={[
    { title: text('相机', 'Camera'), dataIndex: 'cameraId' },
    { title: text('IP / 网卡', 'IP / NIC'), render: (_: unknown, row: GigENetworkDiagnostics['cameras'][number]) => `${row.cameraIpAddress ?? '—'} / ${row.nicName ?? text('未映射', 'Not mapped')}` },
    { title: text('链路速率', 'Link speed'), render: (_: unknown, row: GigENetworkDiagnostics['cameras'][number]) => row.nicSpeedMbps == null ? '—' : `${row.nicSpeedMbps.toFixed(0)} Mbit/s` },
    { title: text('数据包大小', 'Packet size'), render: (_: unknown, row: GigENetworkDiagnostics['cameras'][number]) => row.packetSizeBytes == null ? '—' : text(`${row.packetSizeBytes} 字节`, `${row.packetSizeBytes} bytes`) },
    { title: text('包间延迟', 'Inter-packet delay'), render: (_: unknown, row: GigENetworkDiagnostics['cameras'][number]) => row.interPacketDelayTicks == null ? '—' : text(`${row.interPacketDelayTicks} 个时钟周期`, `${row.interPacketDelayTicks} clock ticks`) },
    { title: text('吞吐量', 'Throughput'), render: (_: unknown, row: GigENetworkDiagnostics['cameras'][number]) => row.currentThroughputMbps == null ? '—' : `${row.currentThroughputMbps.toFixed(1)} Mbit/s` },
    { title: text('遥测来源', 'Telemetry source'), render: (_: unknown, row: GigENetworkDiagnostics['cameras'][number]) => <Tag color={row.nativeTransportTelemetry ? 'green' : 'gold'}>{row.nativeTransportTelemetry ? text('原生', 'Native') : text('回退', 'Fallback')}</Tag> }
  ]} />
  {gigeDiagnostics.nicLoads.length > 0 && <Table size="small" rowKey="nicId" dataSource={gigeDiagnostics.nicLoads} pagination={false} columns={[
    { title: text('网卡', 'NIC'), dataIndex: 'nicName' },
    { title: text('相机', 'Camera'), render: (_: unknown, row: GigENetworkDiagnostics['nicLoads'][number]) => row.cameraIds.join(', ') },
    { title: text('链路速率 / MTU', 'Link speed / MTU'), render: (_: unknown, row: GigENetworkDiagnostics['nicLoads'][number]) => `${row.speedMbps.toFixed(0)} Mbit/s / MTU ${row.mtuBytes ?? '—'}` },
    { title: text('相机负载', 'Camera load'), render: (_: unknown, row: GigENetworkDiagnostics['nicLoads'][number]) => text(`${row.currentCameraThroughputMbps.toFixed(1)} Mbit/s（${(row.currentUtilization * 100).toFixed(1)}%）`, `${row.currentCameraThroughputMbps.toFixed(1)} Mbit/s (${(row.currentUtilization * 100).toFixed(1)}%)`) },
    { title: text('状态', 'Status'), render: (_: unknown, row: GigENetworkDiagnostics['nicLoads'][number]) => <Tag color={row.level === 'Critical' ? 'red' : row.level === 'Warning' ? 'gold' : 'green'}>{localizeStatus(row.level)}</Tag> }
  ]} />}
  <Alert type="info" showIcon title={text('网络调优建议', 'Network tuning recommendations')} description={gigeDiagnostics.assessment.recommendations.join(' ')} style={{ marginTop: 8 }} />
</>}

<Space wrap style={{ marginTop: 12, marginBottom: 6 }}><Typography.Text strong>{text('自动调试测试', 'Automatic commissioning tests')}</Typography.Text></Space>
<Space wrap style={{ marginBottom: 8 }}>
  <Select value={syncTestIterations} onChange={setSyncTestIterations} style={{ width: 130 }} options={[20, 100, 500].map((value) => ({ value, label: text(`${value} 个周期`, `${value} cycles`) }))} />
  <Switch checked={syncTestScheduled} onChange={setSyncTestScheduled} checkedChildren={text('定时', 'Scheduled')} unCheckedChildren={text('立即', 'Immediate')} />
  <Button type="primary" onClick={startSyncTest} disabled={!selectedSyncId || syncTests.some((x) => x.status === 'Queued' || x.status === 'Running')} loading={busy === 'sync-test-start'}>{text('开始测试', 'Start test')}</Button>
  <Button size="small" onClick={() => refreshSyncTests()} disabled={!selectedSyncId}>{text('刷新', 'Refresh')}</Button>
</Space>
<Table<CameraSynchronizationCommissioningTest> size="small" rowKey="testId" dataSource={syncTests} pagination={{ pageSize: 4, size: 'small' }} columns={[
  { title: text('开始时间', 'Start time'), dataIndex: 'startedAt', width: 165, render: (value: string) => new Date(value).toLocaleString('zh-CN') },
  { title: text('模式', 'Mode'), width: 90, render: (_: unknown, row) => row.scheduled ? text('定时', 'Scheduled') : text('立即', 'Immediate') },
  { title: text('进度', 'Progress'), width: 130, render: (_: unknown, row) => `${row.completedIterations} / ${row.requestedIterations}` },
  { title: text('状态', 'Status'), width: 110, render: (_: unknown, row) => <Tag color={row.status === 'Completed' ? (row.report?.statistics.commissioning.passed ? 'green' : 'red') : row.status === 'Running' ? 'processing' : row.status === 'Failed' ? 'red' : row.status === 'Interrupted' ? 'orange' : 'default'}>{localizeStatus(row.status)}</Tag> },
  { title: text('结果', 'Result'), render: (_: unknown, row) => row.report ? text(`${localizeStatus(row.report.statistics.commissioning.status)} · P99 ${row.report.statistics.p99SkewUs?.toFixed(1) ?? '—'} µs · 完成率 ${(row.report.statistics.completionRate * 100).toFixed(1)}%`, `${localizeStatus(row.report.statistics.commissioning.status)} · P99 ${row.report.statistics.p99SkewUs?.toFixed(1) ?? '—'} µs · completion ${(row.report.statistics.completionRate * 100).toFixed(1)}%`) : (row.error ?? '—') },
  { title: text('操作', 'Actions'), width: 210, render: (_: unknown, row) => <Space size={4}>{(row.status === 'Running' || row.status === 'Queued') && <Button size="small" danger onClick={() => cancelSyncTest(row.testId)}>{text('取消', 'Cancel')}</Button>}{row.report && <><Button size="small" onClick={() => openSyncTestHtml(row.testId)}>{text('查看', 'View')}</Button><Button size="small" onClick={() => exportSyncTestHtml(row.testId)}>HTML</Button><Button size="small" onClick={() => exportSyncTestReport(row.testId)}>JSON</Button><Button size="small" onClick={() => exportGigENetworkReport(row.testId)}>GigE</Button></>}</Space> }
]} />

<Space wrap style={{ marginTop: 10, marginBottom: 6 }}><Typography.Text strong>{text('最近同步运行记录', 'Recent sync runs')}</Typography.Text><Button size="small" onClick={() => { refreshSyncRuns(); refreshSyncStatistics(true); refreshSyncPtpDiagnostics(true); refreshGigEDiagnostics(true); }} disabled={!selectedSyncId}>{text('刷新历史', 'Refresh history')}</Button></Space>
<Table<CameraSynchronizationRunRecord> size="small" rowKey="runId" dataSource={syncRuns} pagination={{ pageSize: 5, size: 'small' }} columns={[
  { title: text('完成时间', 'Completed at'), dataIndex: 'completedAt', width: 175, render: (value: string) => new Date(value).toLocaleString('zh-CN') },
  { title: text('来源', 'Source'), dataIndex: 'source', width: 90 },
  { title: text('模式', 'Mode'), width: 90, render: (_: unknown, row) => row.scheduled ? text('定时', 'Scheduled') : text('立即', 'Immediate') },
  { title: text('同步偏差', 'Sync skew'), width: 110, render: (_: unknown, row) => row.triggerSkewUs == null ? '—' : `${row.triggerSkewUs.toFixed(1)} µs` },
  { title: text('结果', 'Result'), width: 100, render: (_: unknown, row) => <Tag color={row.outcome === 'Completed' && row.withinTolerance ? 'green' : row.outcome === 'Completed' ? 'gold' : 'red'}>{row.outcome === 'Completed' ? (row.withinTolerance ? text('在容差内', 'Within tolerance') : text('超出容差', 'Out of tolerance')) : localizeStatus(row.outcome)}</Tag> },
  { title: text('PTP 就绪', 'PTP ready'), width: 120, render: (_: unknown, row) => row.ptpSnapshots.length === 0 ? '—' : text(`${row.ptpSnapshots.filter((x) => ['Locked','Slave','Master'].includes(x.state)).length}/${row.ptpSnapshots.length} 台`, `${row.ptpSnapshots.filter((x) => ['Locked','Slave','Master'].includes(x.state)).length}/${row.ptpSnapshots.length} cameras`) },
  { title: text('帧', 'Frames'), render: (_: unknown, row) => row.frames.map((x) => `${x.cameraId}#${x.sequence}`).join(' · ') }
]} />

<Form form={syncForm} layout="vertical" onFinish={saveSyncGroup} initialValues={{ id: 'sync-group-1', name: 'Synchronized Cameras', driver: 'basler-pylon', cameraIds: [], deviceKey: 1, groupKey: 1, groupMask: -1, broadcastAddress: '255.255.255.255', requirePtpLocked: true, maxPtpOffsetNs: 1000000, maxTriggerSkewUs: 100, scheduledLeadTimeMs: 100 }}>
  <div className="camera-file-form">
    <Form.Item label={text('分组 ID', 'Group ID')} name="id" rules={[{ required: true }]}><Input /></Form.Item>
    <Form.Item label={text('名称', 'Name')} name="name" rules={[{ required: true }]}><Input /></Form.Item>
  </div>
  <div className="camera-file-form">
    <Form.Item label={text('驱动', 'Driver')} name="driver" rules={[{ required: true }]}><Select options={adapters.filter((x) => x.isSdkAvailable).map((x) => ({ value: x.driver, label: `${x.vendor} · ${x.driver}` }))} /></Form.Item>
    <Form.Item label={text('相机', 'Camera')} name="cameraIds" rules={[{ required: true }]}><Select mode="multiple" options={cameras.filter((x) => x.driver.includes('basler') || x.driver.includes('hikrobot')).map((x) => ({ value: x.id, label: `${x.name} · ${x.driver}` }))} /></Form.Item>
  </div>
  <div className="camera-settings-grid">
    <Form.Item label={text('设备密钥', 'Device key')} name="deviceKey"><InputNumber style={{ width: '100%' }} /></Form.Item>
    <Form.Item label={text('组密钥', 'Group key')} name="groupKey"><InputNumber style={{ width: '100%' }} /></Form.Item>
    <Form.Item label={text('组掩码', 'Group mask')} name="groupMask"><InputNumber style={{ width: '100%' }} /></Form.Item>
    <Form.Item label={text('定时提前量（毫秒）', 'Scheduled lead time (ms)')} name="scheduledLeadTimeMs"><InputNumber min={10} max={60000} style={{ width: '100%' }} /></Form.Item>
    <Form.Item label={text('最大 PTP 偏移（ns）', 'Max PTP offset (ns)')} name="maxPtpOffsetNs"><InputNumber min={0} style={{ width: '100%' }} /></Form.Item>
    <Form.Item label={text('最大触发偏差（µs）', 'Max trigger skew (µs)')} name="maxTriggerSkewUs"><InputNumber min={0.01} style={{ width: '100%' }} /></Form.Item>
  </div>
  <Form.Item label={text('广播地址', 'Broadcast address')} name="broadcastAddress"><Input /></Form.Item>
  <Form.Item label={text('要求 PTP 锁定', 'Require PTP lock')} name="requirePtpLocked" valuePropName="checked"><Switch /></Form.Item>
  <Button htmlType="submit" loading={busy === 'sync-save'}>{text('保存同步组', 'Save sync group')}</Button>
</Form>

    </>
  );
}
