import { useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Card, Empty, Form, InputNumber, message, Modal, Select, Space, Statistic, Switch, Table, Tag, Typography } from 'antd';
import type { RobotCommandTraceRecord, RobotDescriptor, RobotRuntimeSettings } from '../domain/types';
import { localizeStatus } from '../i18n';
import { responseErrorMessage } from '../services/apiErrors';
import { apiFetch, apiJson, readJsonResponse } from '../services/apiClient';
import { ai, robots as robotEndpoints, robotTraces } from '../services/endpoints';
import { useMonitorSnapshot } from '../hooks/useMonitorStream';
import { useI18n } from '../i18n/provider';

// R04：轮询超时——请求挂起时必须暴露失败，而不是让旧数据静默伪装成最新。
const ROBOT_POLL_TIMEOUT_MS = 5000;

type Props = { open: boolean; onClose: () => void };

type TargetForm = {
  x: number;
  y: number;
  rDeg: number;
  action: string;
  waitForInPosition: boolean;
  maxRetries: number;
  retryDelayMs: number;
  autoAck: boolean;
  timeoutMs: number;
};

const connectionColor: Record<string, string> = {
  Connected: 'green', Connecting: 'blue', Disconnected: 'default', Faulted: 'red'
};
const handshakeColor: Record<string, string> = {
  Ready: 'green', TargetAccepted: 'gold', Executing: 'blue', InPosition: 'cyan', Stopped: 'orange', Faulted: 'red', Disconnected: 'default'
};
const signalColor = (value: boolean, danger = false) => value ? (danger ? 'red' : 'green') : 'default';

export type HandshakeAiFinding = {
  severity: string;
  category: string;
  title: string;
  detail: string;
  recommendedAction: string;
  stationId?: string | null;
};

export type StationHandshakePersistenceMetrics = {
  totalWrites: number;
  failedWrites: number;
  readOnlyQueries: number;
  lastWriteDurationMs: number;
  averageWriteDurationMs: number;
  maxWriteDurationMs: number;
  p95WriteDurationMs: number;
};

export type VisionStationHandshakeSummary = {
  stationId: string;
  state: string;
  connected: boolean;
  recipeVersion: string;
  faultCode?: string | null;
  lastStatusCode?: string | null;
  updatedAt: string;
  busy: boolean;
  ack: boolean;
  done: boolean;
  ready: boolean;
};

export type HandshakeAiDiagnoseResponse = {
  diagnosisId: string;
  stationId?: string | null;
  overallHealth: string;
  writeOperationIssued: boolean;
  totalStations: number;
  faultedStations: number;
  pendingAckStations: number;
  persistenceMetrics: StationHandshakePersistenceMetrics;
  stations: VisionStationHandshakeSummary[];
  findings: HandshakeAiFinding[];
  recommendations: string[];
  summary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};

const aiHealthColor = (health: string) => {
  const normalized = health.trim().toLowerCase();
  if (normalized === 'critical') return 'red';
  if (normalized === 'warning') return 'orange';
  return 'green';
};

const aiSeverityColor = (severity: string) => {
  const normalized = severity.trim().toLowerCase();
  if (normalized === 'critical' || normalized === 'error') return 'red';
  if (normalized === 'warning' || normalized === 'warn') return 'orange';
  return 'blue';
};

export default function RobotPanel({ open, onClose }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const monitorSnapshot = useMonitorSnapshot(open);
  const [robots, setRobots] = useState<RobotDescriptor[]>([]);
  const [traces, setTraces] = useState<RobotCommandTraceRecord[]>([]);
  const [selectedId, setSelectedId] = useState('virtual-abb-1');
  const [busy, setBusy] = useState('');
  const [aiDiagnosing, setAiDiagnosing] = useState(false);
  const [aiError, setAiError] = useState<string>();
  const [aiDiagnosis, setAiDiagnosis] = useState<HandshakeAiDiagnoseResponse>();
  const [settingsForm] = Form.useForm<RobotRuntimeSettings>();
  const [targetForm] = Form.useForm<TargetForm>();
  const [messageApi, contextHolder] = message.useMessage();

  const selected = useMemo(() => robots.find((x) => x.id === selectedId) ?? robots[0], [robots, selectedId]);

  // R04：轮询代次 + 取消 + 超时——旧响应绝不覆盖新结果，挂起请求可被显式中断。
  const refreshGeneration = useRef(0);
  const refreshAbort = useRef<AbortController | null>(null);
  const refreshInFlight = useRef(false);

  const refresh = async (quiet = false) => {
    // F04：单次刷新完成前跳过本轮 tick——不取消仍在进行的请求（否则慢但健康的接口永远拿不到结果）。
    if (refreshInFlight.current) return;
    refreshInFlight.current = true;
    const generation = ++refreshGeneration.current;
    const controller = new AbortController();
    refreshAbort.current = controller;
    const timeout = window.setTimeout(() => controller.abort(), ROBOT_POLL_TIMEOUT_MS);
    try {
      const [data, traceResponse] = await Promise.all([
        apiJson<RobotDescriptor[]>(robotEndpoints.list, { signal: controller.signal, errorLabel: text('机器人接口不可用', 'Robot API unavailable') }),
        apiFetch(robotTraces.page(`take=20${selectedId ? `&robotId=${encodeURIComponent(selectedId)}` : ''}`), { signal: controller.signal })
      ]);
      // 旧响应：丢弃
      if (generation !== refreshGeneration.current) return;
      // C06：JSON body 解析是异步边界——解析完成后必须再次核对代次，迟到 body 不得覆盖新状态。
      if (generation !== refreshGeneration.current) return;
      setRobots(data);
      if (traceResponse.ok) {
        const traces = await readJsonResponse<RobotCommandTraceRecord[]>(traceResponse, { errorLabel: text('机器人指令记录加载失败', 'Failed to load robot command traces') });
        if (generation !== refreshGeneration.current) return;
        setTraces(traces);
      }
      if (!data.some((x) => x.id === selectedId) && data[0]) setSelectedId(data[0].id);
    } catch (error) {
      if (generation !== refreshGeneration.current) return;
      if (!quiet) messageApi.error(error instanceof Error ? error.message : 'Robot refresh failed');
    } finally {
      window.clearTimeout(timeout);
      if (refreshAbort.current === controller) refreshAbort.current = null;
      refreshInFlight.current = false;
    }
  };

  const monitorCapturedAt = monitorSnapshot?.capturedAt;
  const selectedRobotId = selected?.id;
  const effectContextRef = useRef({ refresh, selected, settingsForm, targetForm });
  effectContextRef.current = { refresh, selected, settingsForm, targetForm };

  useEffect(() => {
    if (!open) return;
    void effectContextRef.current.refresh();
    // 2026-11-12：300 ms 轮询改为推送触发（服务端内容变化才广播），定时器只做断线兜底。
    const timer = window.setInterval(() => { void effectContextRef.current.refresh(true); }, 10_000);
    return () => window.clearInterval(timer);
  }, [open, selectedId]);

  // 推送到达即刷新：状态变化（连上/掉线/故障）在 1 s 内反映到面板，不再靠高频轮询去撞。
  useEffect(() => {
    if (monitorCapturedAt !== undefined) void effectContextRef.current.refresh(true);
  }, [monitorCapturedAt]);

  useEffect(() => {
    const current = effectContextRef.current.selected;
    if (!current) return;
    effectContextRef.current.settingsForm.setFieldsValue(current.settings);
    effectContextRef.current.targetForm.setFieldsValue({
      x: current.activeTarget?.x ?? current.currentPose.x,
      y: current.activeTarget?.y ?? current.currentPose.y,
      rDeg: current.activeTarget?.rDeg ?? current.currentPose.thetaDeg,
      action: 'Handshake',
      waitForInPosition: true,
      maxRetries: 1,
      retryDelayMs: 100,
      autoAck: true,
      timeoutMs: 5000
    });
  }, [selectedRobotId]);

  const command = async (id: string, action: 'connect' | 'disconnect' | 'stop' | 'reset') => {
    setBusy(action);
    try {
      const response = await apiFetch(robotEndpoints.action(id, action), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text(`${localizeStatus(action)}失败`, `${localizeStatus(action)} failed`)));
      await refresh(true);
      messageApi.success(text(`${localizeStatus(action)}成功`, `${localizeStatus(action)} succeeded`));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text(`${localizeStatus(action)}失败`, `${localizeStatus(action)} failed`));
    } finally { setBusy(''); }
  };

  const acknowledge = async () => {
    if (!selected?.lastCommandId) return;
    setBusy('ack');
    try {
      const response = await apiFetch(robotEndpoints.ack(selected.id, String(selected.lastCommandId)), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('确认失败', 'Acknowledge failed')));
      await refresh(true);
      messageApi.success(text('握手已确认', 'Handshake acknowledged'));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('确认失败', 'Acknowledge failed'));
    } finally { setBusy(''); }
  };

  const saveSettings = async (values: RobotRuntimeSettings) => {
    if (!selected) return;
    setBusy('settings');
    try {
      const response = await apiFetch(robotEndpoints.settings(selected.id), {
        method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(values)
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('应用设置失败', 'Failed to apply settings')));
      await refresh(true);
      messageApi.success(text('机器人设置已应用', 'Robot settings applied'));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('应用设置失败', 'Failed to apply settings'));
    } finally { setBusy(''); }
  };

  const runHandshakeDiagnosis = async () => {
    if (aiDiagnosing) return;
    setAiDiagnosing(true);
    setAiError(undefined);
    try {
      // 严格只读：仅查询工位握手快照与持久化指标，绝不触发运动控制或设备 ACK。
      const result = await apiJson<HandshakeAiDiagnoseResponse>(ai.devicesHandshakeDiagnose, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ useAiNarrative: true }),
        errorLabel: text('AI 握手与通信诊断失败', 'AI handshake & comm diagnosis failed')
      });
      setAiDiagnosis(result);
    } catch (error) {
      setAiError(error instanceof Error ? error.message : text('AI 握手与通信诊断失败', 'AI handshake & comm diagnosis failed'));
    } finally {
      setAiDiagnosing(false);
    }
  };

  const sendTarget = async (values: TargetForm) => {
    if (!selected) return;
    setBusy('target');
    try {
      const response = await apiFetch(robotEndpoints.target(selected.id), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          ...values,
          frame: selected.baseFrame,
          unit: selected.unit,
          robot: selected.vendor === 'PLC Bridge' ? 'ABB' : selected.vendor,
          guidanceMode: 'Manual'
        })
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('机器人目标指令失败', 'Robot target command failed')));
      await refresh(true);
      messageApi.success(values.action === 'Handshake' ? text('工业握手已完成', 'Industrial handshake completed') : text('机器人指令已接受', 'Robot command accepted'));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('机器人目标指令失败', 'Robot target command failed'));
    } finally { setBusy(''); }
  };

  return (
    <Modal open={open} onCancel={onClose} footer={null} width="min(1280px, calc(100vw - 32px))" title={text('机器人运行时 · 适配器 SDK / 工业握手', 'Robot runtime · Adapter SDK / Industrial handshake')} destroyOnHidden>
      {contextHolder}
      <div className="robot-runtime-grid">
        <section>
          <Space style={{ marginBottom: 10 }} wrap>
            <Button onClick={() => refresh()}>{text('刷新', 'Refresh')}</Button>
            <Button type="primary" ghost loading={aiDiagnosing} onClick={() => void runHandshakeDiagnosis()}>
              {text('AI 握手与通信诊断', 'AI handshake & comm diagnosis')}
            </Button>
            <Tag color="red">IRobot2DAdapter</Tag>
            <Tag color="blue">RobotManager</Tag>
            <Tag color="purple">{text('6 位握手信号', '6-bit handshake signals')}</Tag>
            <Tag color="cyan">TCP JSON :40501</Tag>
          </Space>
          {(aiError || aiDiagnosis) && (
            <Card
              size="small"
              style={{ marginBottom: 12 }}
              title={text('AI 握手与通信诊断（只读）', 'AI Handshake & Comm Diagnosis (Read-only)')}
              extra={aiDiagnosis && (
                <Space size={4} wrap>
                  <Tag color={aiHealthColor(aiDiagnosis.overallHealth)}>{localizeStatus(aiDiagnosis.overallHealth)}</Tag>
                  <Tag color={aiDiagnosis.writeOperationIssued ? 'red' : 'green'}>
                    {aiDiagnosis.writeOperationIssued
                      ? text('存在写操作', 'Write issued')
                      : text('只读未写 ACK/运动', 'Read-only · No ACK/motion')}
                  </Tag>
                </Space>
              )}
            >
              {aiError && <Alert type="error" showIcon message={aiError} style={{ marginBottom: aiDiagnosis ? 8 : 0 }} />}
              {aiDiagnosis && (
                <Space orientation="vertical" size={8} style={{ width: '100%' }}>
                  <Typography.Text strong>{aiDiagnosis.summary}</Typography.Text>
                  <Typography.Paragraph style={{ marginBottom: 0, whiteSpace: 'pre-wrap' }}>
                    {aiDiagnosis.narrative}
                  </Typography.Paragraph>
                  <Space wrap size={6}>
                    <Tag>{text(`工位总数: ${aiDiagnosis.totalStations}`, `Stations: ${aiDiagnosis.totalStations}`)}</Tag>
                    <Tag color={aiDiagnosis.faultedStations > 0 ? 'red' : 'default'}>
                      {text(`故障工位: ${aiDiagnosis.faultedStations}`, `Faulted: ${aiDiagnosis.faultedStations}`)}
                    </Tag>
                    <Tag color={aiDiagnosis.pendingAckStations > 0 ? 'orange' : 'default'}>
                      {text(`待确认积压: ${aiDiagnosis.pendingAckStations}`, `Pending ACK: ${aiDiagnosis.pendingAckStations}`)}
                    </Tag>
                    <Tag>{text(`总写入: ${aiDiagnosis.persistenceMetrics.totalWrites}`, `Writes: ${aiDiagnosis.persistenceMetrics.totalWrites}`)}</Tag>
                    <Tag color={aiDiagnosis.persistenceMetrics.failedWrites > 0 ? 'red' : 'default'}>
                      {text(`写入失败: ${aiDiagnosis.persistenceMetrics.failedWrites}`, `Failed writes: ${aiDiagnosis.persistenceMetrics.failedWrites}`)}
                    </Tag>
                    <Tag color={aiDiagnosis.persistenceMetrics.p95WriteDurationMs > 50 ? 'orange' : 'default'}>
                      {text(`P95 延迟: ${aiDiagnosis.persistenceMetrics.p95WriteDurationMs.toFixed(2)} ms`, `P95 write: ${aiDiagnosis.persistenceMetrics.p95WriteDurationMs.toFixed(2)} ms`)}
                    </Tag>
                  </Space>
                  {aiDiagnosis.stations.length > 0 && (
                    <div>
                      <Typography.Text type="secondary" style={{ display: 'block', marginBottom: 4 }}>
                        {text('工位状态快照', 'Station status snapshot')}
                      </Typography.Text>
                      <Space wrap size={6}>
                        {aiDiagnosis.stations.map((station) => (
                          <Tag key={station.stationId} color={station.state === 'Faulted' ? 'red' : station.connected ? 'blue' : 'orange'}>
                            {`${station.stationId}: ${localizeStatus(station.state)} (${station.connected ? text('已连接', 'Connected') : text('断开', 'Disconnected')}${station.faultCode ? ` · ${station.faultCode}` : ''})`}
                          </Tag>
                        ))}
                      </Space>
                    </div>
                  )}
                  {aiDiagnosis.findings.length > 0 && (
                    <Space orientation="vertical" size={6} style={{ width: '100%' }}>
                      <Typography.Text strong>{text('异常发现与排障建议', 'Findings & troubleshooting advice')}</Typography.Text>
                      {aiDiagnosis.findings.map((finding, index) => (
                        <Alert
                          key={`${finding.category}-${finding.stationId ?? 'all'}-${index}`}
                          type={aiSeverityColor(finding.severity) === 'red' ? 'error' : aiSeverityColor(finding.severity) === 'orange' ? 'warning' : 'info'}
                          showIcon
                          message={
                            <Space size={6} wrap>
                              <Tag color={aiSeverityColor(finding.severity)}>{finding.severity}</Tag>
                              <span>{finding.title}</span>
                              {finding.stationId && <Tag>{finding.stationId}</Tag>}
                            </Space>
                          }
                          description={
                            <div>
                              <div>{finding.detail}</div>
                              <div style={{ marginTop: 4 }}>
                                <strong>{text('排障建议：', 'Recommended action: ')}</strong>
                                {finding.recommendedAction}
                              </div>
                            </div>
                          }
                        />
                      ))}
                    </Space>
                  )}
                  <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                    {text(
                      `提供方: ${aiDiagnosis.providerId} (${aiDiagnosis.modelVersion}) · 审计追踪: ${aiDiagnosis.auditTraceId}`,
                      `Provider: ${aiDiagnosis.providerId} (${aiDiagnosis.modelVersion}) · Audit trace: ${aiDiagnosis.auditTraceId}`
                    )}
                  </Typography.Text>
                </Space>
              )}
            </Card>
          )}
          <Table<RobotDescriptor>
            size="small"
            pagination={false}
            rowKey="id"
            dataSource={robots}
            rowClassName={(row) => row.id === selected?.id ? 'robot-selected-row' : ''}
            onRow={(row) => ({ onClick: () => setSelectedId(row.id) })}
            columns={[
              { title: 'ID', dataIndex: 'id', width: 125 },
              { title: text('驱动', 'Driver'), dataIndex: 'driver', width: 110 },
              // 虚拟适配器必须一眼可辨：模拟器命令全部成功，产线上却没有任何动作。
              { title: text('类型', 'Type'), width: 64, render: (_: unknown, row) => row.simulated ? <Tag color="orange">{text('虚拟', 'Simulated')}</Tag> : <Tag color="green">{text('实机', 'Real')}</Tag> },
              { title: text('连接状态', 'Connection state'), width: 95, render: (_: unknown, row) => <Tag color={connectionColor[row.connectionState]}>{localizeStatus(row.connectionState)}</Tag> },
              { title: text('状态', 'State'), width: 105, render: (_: unknown, row) => <Tag color={handshakeColor[row.handshakeState]}>{localizeStatus(row.handshakeState)}</Tag> },
              { title: text('指令编号', 'Command ID'), dataIndex: 'lastCommandId', width: 55 },
              { title: text('位姿', 'Pose'), render: (_: unknown, row) => `${row.currentPose.x.toFixed(2)}, ${row.currentPose.y.toFixed(2)}, ${row.currentPose.thetaDeg.toFixed(2)}°` }
            ]}
          />

          {selected && <>
            <div className="robot-command-row">
              <Button loading={busy === 'connect'} onClick={() => command(selected.id, 'connect')}>{text('连接', 'Connect')}</Button>
              <Button loading={busy === 'disconnect'} onClick={() => command(selected.id, 'disconnect')}>{text('断开', 'Disconnect')}</Button>
              <Button danger loading={busy === 'stop'} onClick={() => command(selected.id, 'stop')}>{text('停止', 'Stop')}</Button>
              <Button loading={busy === 'reset'} onClick={() => command(selected.id, 'reset')}>{text('复位故障', 'Reset fault')}</Button>
              <Button loading={busy === 'ack'} disabled={!selected.handshake.complete && !selected.handshake.error} onClick={acknowledge}>{text('确认', 'Acknowledge')}</Button>
            </div>

            <div className="robot-stats-grid">
              <Statistic title="X" value={selected.currentPose.x} precision={3} suffix={selected.unit} />
              <Statistic title="Y" value={selected.currentPose.y} precision={3} suffix={selected.unit} />
              <Statistic title="R" value={selected.currentPose.thetaDeg} precision={3} suffix="°" />
              <Statistic title={text('指令编号', 'Command ID')} value={selected.lastCommandId} />
            </div>

            <Typography.Title level={5}>{text('工业握手信号', 'Industrial handshake signals')}</Typography.Title>
            <Space wrap style={{ marginBottom: 12 }}>
              <Tag color={signalColor(selected.handshake.targetReady)}>{text('目标就绪', 'Target ready')} {selected.handshake.targetReady ? '1' : '0'}</Tag>
              <Tag color={signalColor(selected.handshake.execute)}>{text('执行', 'Execute')} {selected.handshake.execute ? '1' : '0'}</Tag>
              <Tag color={signalColor(selected.handshake.busy)}>{text('忙碌', 'Busy')} {selected.handshake.busy ? '1' : '0'}</Tag>
              <Tag color={signalColor(selected.handshake.complete)}>{text('完成', 'Complete')} {selected.handshake.complete ? '1' : '0'}</Tag>
              <Tag color={signalColor(selected.handshake.error, true)}>{text('错误', 'Error')} {selected.handshake.error ? '1' : '0'}</Tag>
              <Tag color={signalColor(selected.handshake.ack)}>{text('确认', 'Ack')} {selected.handshake.ack ? '1' : '0'}</Tag>
            </Space>

            <Typography.Title level={5}>{text('运行时设置', 'Runtime settings')}</Typography.Title>
            <Form form={settingsForm} layout="vertical" onFinish={saveSettings}>
              <div className="robot-settings-grid">
                <Form.Item label={text('直线速度（毫米/秒）', 'Linear speed (mm/s)')} name="linearSpeedMmPerSec"><InputNumber min={1} max={selected.capabilities.maxLinearSpeedMmPerSec} style={{ width: '100%' }} /></Form.Item>
                <Form.Item label={text('角速度（度/秒）', 'Angular speed (deg/s)')} name="angularSpeedDegPerSec"><InputNumber min={1} max={selected.capabilities.maxAngularSpeedDegPerSec} style={{ width: '100%' }} /></Form.Item>
                <Form.Item label={text('位置容差（毫米）', 'Position tolerance (mm)')} name="positionToleranceMm"><InputNumber min={0.001} max={10} step={0.01} style={{ width: '100%' }} /></Form.Item>
                <Form.Item label={text('角度容差（度）', 'Angle tolerance (deg)')} name="angleToleranceDeg"><InputNumber min={0.001} max={10} step={0.01} style={{ width: '100%' }} /></Form.Item>
              </div>
              <Button htmlType="submit" loading={busy === 'settings'}>{text('应用设置', 'Apply settings')}</Button>
            </Form>
          </>}
        </section>

        <section className="robot-command-panel">
          <Typography.Title level={5}>{text('手动目标 / 握手测试', 'Manual target / handshake test')}</Typography.Title>
          {selected ? <>
            <Alert
              type="warning"
              showIcon
              title={text('仅用于模拟和协议验证', 'Simulation and protocol verification only')}
              description={text('ABB、PLC 和 TCP 模拟器用于验证软件握手，不提供控制器安全、RAPID 运动规划、轴限位或碰撞检测。', 'The ABB, PLC, and TCP simulators verify software handshakes only. They provide no controller safety, RAPID motion planning, axis limits, or collision detection.')}
            />
            <Form form={targetForm} layout="vertical" onFinish={sendTarget} style={{ marginTop: 12 }}>
              <div className="robot-target-grid">
                <Form.Item label={`X (${selected.unit})`} name="x"><InputNumber style={{ width: '100%' }} /></Form.Item>
                <Form.Item label={`Y (${selected.unit})`} name="y"><InputNumber style={{ width: '100%' }} /></Form.Item>
              <Form.Item label={text('R（度）', 'R (deg)')} name="rDeg"><InputNumber style={{ width: '100%' }} /></Form.Item>
              </div>
              <Form.Item label={text('操作', 'Action')} name="action"><Select options={[{ value: 'Handshake', label: text('工业握手', 'Handshake') }, { value: 'Move', label: text('移动', 'Move') }, { value: 'SendTarget', label: text('仅发送目标', 'Send target only') }]} /></Form.Item>
              <div className="robot-settings-grid">
                <Form.Item label={text('等待完成', 'Wait for completion')} name="waitForInPosition" valuePropName="checked"><Switch /></Form.Item>
                <Form.Item label={text('自动确认', 'Auto-acknowledge')} name="autoAck" valuePropName="checked"><Switch /></Form.Item>
                <Form.Item label={text('最大重试次数', 'Max retries')} name="maxRetries"><InputNumber min={0} max={10} style={{ width: '100%' }} /></Form.Item>
                <Form.Item label={text('重试间隔（毫秒）', 'Retry interval (ms)')} name="retryDelayMs"><InputNumber min={0} max={10000} style={{ width: '100%' }} /></Form.Item>
                <Form.Item label={text('超时（毫秒）', 'Timeout (ms)')} name="timeoutMs"><InputNumber min={50} max={120000} style={{ width: '100%' }} /></Form.Item>
              </div>
              <Button type="primary" htmlType="submit" loading={busy === 'target'}>{text('执行测试目标', 'Run test target')}</Button>
            </Form>

            <Typography.Title level={5} style={{ marginTop: 18 }}>{text('机器人指令追踪', 'Robot command traces')}</Typography.Title>
            <Table<RobotCommandTraceRecord>
              size="small"
              rowKey="traceId"
              dataSource={traces}
              pagination={{ pageSize: 5, size: 'small' }}
              expandable={{
                expandedRowRender: (trace) => <Table
                  size="small"
                  pagination={false}
                  rowKey={(event) => `${event.timestamp}-${event.stage}-${event.attempt}`}
                  dataSource={trace.events}
                  columns={[
                    { title: text('时间', 'Time'), width: 92, render: (_: unknown, e) => new Date(e.timestamp).toLocaleTimeString('zh-CN') },
                    { title: text('尝试', 'Attempt'), dataIndex: 'attempt', width: 42 },
                    { title: text('阶段', 'Stage'), dataIndex: 'stage', width: 95, render: (v: string) => localizeStatus(v) },
                    { title: text('消息', 'Message'), dataIndex: 'message' }
                  ]}
                />
              }}
              columns={[
                { title: text('追踪 ID', 'Trace ID'), width: 94, render: (_: unknown, row) => <code>{row.traceId.slice(0, 8)}</code> },
                { title: text('指令编号', 'Command ID'), dataIndex: 'commandId', width: 48 },
                { title: text('尝试次数', 'Max attempts'), dataIndex: 'maxAttempt', width: 42 },
                { title: text('阶段', 'Stage'), dataIndex: 'lastStage', width: 92, render: (v: string) => localizeStatus(v) },
                { title: text('状态', 'Status'), width: 85, render: (_: unknown, row) => <Tag color={row.status === 'Complete' ? 'green' : row.status === 'Error' ? 'red' : 'blue'}>{localizeStatus(row.status)}</Tag> }
              ]}
            />
            {selected.error && <Alert type="error" showIcon title={selected.error} />}
          </> : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('尚未注册机器人。添加控制器地址与协议后，这里会显示连接状态与运行指令。', 'No robot registered yet. Add a controller address and protocol, and connection state and running commands will appear here.')} />}
        </section>
      </div>
    </Modal>
  );
}
