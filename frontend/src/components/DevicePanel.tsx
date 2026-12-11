import { useEffect, useMemo, useRef, useState } from 'react';
import { Alert, Button, Empty, Form, Input, InputNumber, message, Modal, Popconfirm, Select, Space, Statistic, Table, Tag, Typography } from 'antd';
import type { DeviceDescriptor, DeviceRuntimeSettings, DeviceTagDefinition } from '../domain/types';
import { localizeStatus } from '../i18n';
import { apiJson, apiJsonResult } from '../services/apiClient';
import { apiUrl, devices as deviceEndpoints } from '../services/endpoints';
import { useMonitorSnapshot } from '../hooks/useMonitorStream';
import { useI18n } from '../i18n/provider';

type Props = { open: boolean; onClose: () => void };
type WriteForm = { tagId: string; value: string };
type RegisterForm = {
  kind: 'modbus' | 's7'; id: string; name: string; host: string; port: number; timeoutMs: number;
  unitId?: number; registerOrder?: 'ABCD' | 'CDAB' | 'BADC' | 'DCBA'; cpuType?: string; rack?: number; slot?: number; tagsJson: string;
};

const connectionColor: Record<string, string> = {
  Connected: 'green', Connecting: 'blue', Reconnecting: 'gold', Disconnected: 'default', Faulted: 'red'
};
const qualityColor: Record<string, string> = { Good: 'green', Uncertain: 'gold', Bad: 'red', Disconnected: 'default' };

// Q11：单请求超时与数据 TTL（原 500 ms 轮询的 6 倍）。超过 TTL 没有新的成功刷新即标记陈旧。
const DEVICE_POLL_TIMEOUT_MS = 5000;
const DEVICE_STALE_TTL_MS = 3000;
// 2026-11-12：变化由服务端推送触发，定时器退回"断线兜底"角色；陈旧判定另有独立节拍（见下方 effect）。
const DEVICE_POLL_FALLBACK_MS = 10_000;
const DEVICE_STALE_CHECK_MS = 500;

const modbusTags: DeviceTagDefinition[] = [
  { id: 'ready', name: 'PLC Ready', address: 'C:0', dataType: 'Boolean', writable: false },
  { id: 'trigger', name: 'Vision Trigger', address: 'C:1', dataType: 'Boolean', writable: false },
  { id: 'resultReady', name: 'Result Ready', address: 'C:2', dataType: 'Boolean', writable: true },
  { id: 'resultOk', name: 'Result OK', address: 'C:3', dataType: 'Boolean', writable: true },
  { id: 'hostHeartbeat', name: 'Host Heartbeat', address: 'C:4', dataType: 'Boolean', writable: true },
  { id: 'deviceHeartbeat', name: 'PLC Heartbeat', address: 'C:5', dataType: 'Boolean', writable: false },
  { id: 'resultX', name: 'Result X', address: 'HR:0', dataType: 'Double', writable: true, unit: 'mm' },
  { id: 'resultY', name: 'Result Y', address: 'HR:2', dataType: 'Double', writable: true, unit: 'mm' },
  { id: 'resultR', name: 'Result R', address: 'HR:4', dataType: 'Double', writable: true, unit: 'deg' },
  { id: 'recipe', name: 'Recipe', address: 'HR:6', dataType: 'Integer', writable: true }
];

const s7Tags: DeviceTagDefinition[] = [
  { id: 'ready', name: 'PLC Ready', address: 'DB10.DBX0.0', dataType: 'Boolean', writable: false },
  { id: 'trigger', name: 'Vision Trigger', address: 'DB10.DBX0.1', dataType: 'Boolean', writable: false },
  { id: 'resultReady', name: 'Result Ready', address: 'DB10.DBX0.2', dataType: 'Boolean', writable: true },
  { id: 'resultOk', name: 'Result OK', address: 'DB10.DBX0.3', dataType: 'Boolean', writable: true },
  { id: 'hostHeartbeat', name: 'Host Heartbeat', address: 'DB10.DBX0.4', dataType: 'Boolean', writable: true },
  { id: 'deviceHeartbeat', name: 'PLC Heartbeat', address: 'DB10.DBX0.5', dataType: 'Boolean', writable: false },
  { id: 'resultX', name: 'Result X', address: 'DB10.DBD4', dataType: 'Double', writable: true, unit: 'mm' },
  { id: 'resultY', name: 'Result Y', address: 'DB10.DBD8', dataType: 'Double', writable: true, unit: 'mm' },
  { id: 'resultR', name: 'Result R', address: 'DB10.DBD12', dataType: 'Double', writable: true, unit: 'deg' },
  { id: 'recipe', name: 'Recipe', address: 'DB10.DBD16', dataType: 'Integer', writable: true }
];

const prettyTags = (tags: DeviceTagDefinition[]) => JSON.stringify(tags, null, 2);
const displayValue = (value: unknown) => {
  if (typeof value === 'boolean') return value ? 'TRUE' : 'FALSE';
  if (typeof value === 'number') return Number.isInteger(value) ? String(value) : value.toFixed(3);
  if (value == null) return '—';
  return String(value);
};

export default function DevicePanel({ open, onClose }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const monitorSnapshot = useMonitorSnapshot(open);
  const [devices, setDevices] = useState<DeviceDescriptor[]>([]);
  // F11：最近一次成功刷新的时间与陈旧标识——静默轮询失败不能只是"保留旧数据"而不留痕迹。
  const [lastSuccessAt, setLastSuccessAt] = useState<number | null>(null);
  const [stale, setStale] = useState(false);
  const [selectedId, setSelectedId] = useState('virtual-modbus-1');
  const [selectedTagId, setSelectedTagId] = useState('trigger');
  const [busy, setBusy] = useState('');
  const [registerOpen, setRegisterOpen] = useState(false);
  const [settingsForm] = Form.useForm<DeviceRuntimeSettings>();
  const [writeForm] = Form.useForm<WriteForm>();
  const [registerForm] = Form.useForm<RegisterForm>();
  const [messageApi, contextHolder] = message.useMessage();

  const selected = useMemo(() => devices.find((x) => x.id === selectedId) ?? devices[0], [devices, selectedId]);
  const selectedTag = useMemo(() => selected?.tags.find((x) => x.id === selectedTagId), [selected, selectedTagId]);

  // Q11：轮询的代次与超时控制。
  // - 每次刷新取消上一请求（串行化），旧响应绝不覆盖新结果；
  // - 请求显式超时（AbortController）——否则请求一直 pending 时 catch 不触发、stale 永远不会置位；
  // - TTL 判定与请求解耦：超时阈值内没有新的成功刷新即视为陈旧（数据新鲜度 ≠ HTTP 完成时间）。
  const refreshGeneration = useRef(0);
  const refreshAbort = useRef<AbortController | null>(null);
  const lastSuccessRef = useRef<number | null>(null);
  const openedAtRef = useRef<number | null>(null);
  // 兜底轮询的上次触发时刻：与"上次成功时刻"分开记，否则每次成功刷新都会把兜底窗口重新推后。
  const lastPollRef = useRef<number>(0);
  const selectedIdRef = useRef(selectedId);
  selectedIdRef.current = selectedId;
  const refreshInFlight = useRef(false);

  const refresh = async (quiet = false) => {
    if (refreshInFlight.current) return;
    refreshInFlight.current = true;
    const generation = ++refreshGeneration.current;
    refreshAbort.current?.abort();
    const controller = new AbortController();
    refreshAbort.current = controller;
    let timedOut = false;
    const timeout = window.setTimeout(() => { timedOut = true; controller.abort(); }, DEVICE_POLL_TIMEOUT_MS);
    try {
      const data = await apiJson<DeviceDescriptor[]>(apiUrl('devices'), { signal: controller.signal, errorLabel: 'Device runtime unavailable' });
      // 旧响应/已取消请求不得提交
      if (generation !== refreshGeneration.current || (controller.signal.aborted && !timedOut)) return;
      setDevices(data);
      lastSuccessRef.current = Date.now();
      setLastSuccessAt(Date.now());
      setStale(false);
      if (!data.some((x) => x.id === selectedIdRef.current) && data[0]) setSelectedId(data[0].id);
    } catch (error) {
      if (generation !== refreshGeneration.current || (controller.signal.aborted && !timedOut)) return;
      // F11：无论手动还是静默轮询，失败/超时都标记陈旧；已有数据保留但显示"可能已过期"。
      setStale(true);
      if (!quiet) messageApi.error(error instanceof Error ? error.message : 'Device refresh failed');
    } finally {
      window.clearTimeout(timeout);
      // A closed/reopened panel may already own a newer request. Its state must never be
      // released by this request's late finally block.
      if (generation === refreshGeneration.current && refreshAbort.current === controller) {
        refreshAbort.current = null;
        refreshInFlight.current = false;
      }
    }
  };

  const monitorCapturedAt = monitorSnapshot?.capturedAt;
  const selectedIdSnapshot = selected?.id;
  const selectedUpdatedAt = selected?.updatedAt;
  const effectContextRef = useRef({ refresh, selected, selectedTagId, settingsForm, writeForm });
  effectContextRef.current = { refresh, selected, selectedTagId, settingsForm, writeForm };

  useEffect(() => {
    if (!open) return;
    const generationRef = refreshGeneration;
    const abortRef = refreshAbort;
    const inFlightRef = refreshInFlight;
    openedAtRef.current = Date.now();
    lastPollRef.current = Date.now();
    void effectContextRef.current.refresh();
    // 2026-11-12：轮询由 500 ms 降为 10 s 兜底（变化改由服务端推送触发），但**陈旧判定不能
    // 跟着放慢**——否则数据烂了 10 s 才提示，面板大部分时间在骗人。所以这里把两件事拆开：
    // 每 500 ms 只做一次时间戳比较（决定"多久没刷新算旧"），真正发请求要等满 10 s 兜底窗口。
    const timer = window.setInterval(() => {
      const freshnessAnchor = lastSuccessRef.current ?? openedAtRef.current;
      if (freshnessAnchor != null && Date.now() - freshnessAnchor > DEVICE_STALE_TTL_MS) setStale(true);
      if (Date.now() - lastPollRef.current >= DEVICE_POLL_FALLBACK_MS) {
        lastPollRef.current = Date.now();
        void effectContextRef.current.refresh(true);
      }
    }, DEVICE_STALE_CHECK_MS);
    return () => {
      window.clearInterval(timer);
      generationRef.current++;
      abortRef.current?.abort();
      abortRef.current = null;
      inFlightRef.current = false;
    };
  }, [open]);

  // 设备状态变化（连上/掉线/故障）由服务端推送通知，面板立即拉详情。
  useEffect(() => {
    if (monitorCapturedAt !== undefined) void effectContextRef.current.refresh(true);
  }, [monitorCapturedAt]);

  useEffect(() => {
    const current = effectContextRef.current.selected;
    if (!current) return;
    effectContextRef.current.settingsForm.setFieldsValue(current.settings);
    const firstWritable = current.tags.find((x) => x.writable);
    if (!current.tags.some((x) => x.id === effectContextRef.current.selectedTagId)) {
      setSelectedTagId(firstWritable?.id ?? current.tags[0]?.id ?? '');
    }
  }, [selectedIdSnapshot]);

  useEffect(() => {
    const sample = effectContextRef.current.selected?.values[selectedTagId];
    effectContextRef.current.writeForm.setFieldsValue({ tagId: selectedTagId, value: sample?.value == null ? '' : String(sample.value) });
  }, [selectedTagId, selectedUpdatedAt]);

  const command = async (action: 'connect' | 'disconnect') => {
    if (!selected) return;
    setBusy(action);
    try {
      const result = await apiJsonResult<unknown>(deviceEndpoints.action(selected.id, action), { method: 'POST', errorLabel: `${action} failed` });
      if (!result.ok) throw new Error(result.message);
      await refresh(true);
      messageApi.success(`${action} OK`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : `${action} failed`); }
    finally { setBusy(''); }
  };

  const readAll = async () => {
    if (!selected) return;
    setBusy('readAll');
    try {
      const result = await apiJsonResult<unknown>(deviceEndpoints.readAll(selected.id), { method: 'POST', errorLabel: 'Batch read failed' });
      if (!result.ok) throw new Error(result.message);
      await refresh(true);
      messageApi.success(`Fresh read OK · ${Array.isArray(result.data) ? result.data.length : 0} tags`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : 'Batch read failed'); }
    finally { setBusy(''); }
  };

  const saveSettings = async (values: DeviceRuntimeSettings) => {
    if (!selected) return;
    setBusy('settings');
    try {
      const result = await apiJsonResult<unknown>(deviceEndpoints.settings(selected.id), {
        method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(values), errorLabel: 'Settings failed'
      });
      if (!result.ok) throw new Error(result.message);
      await refresh(true);
      messageApi.success('Device settings applied');
    } catch (error) { messageApi.error(error instanceof Error ? error.message : 'Settings failed'); }
    finally { setBusy(''); }
  };

  const parseValue = (tag: DeviceTagDefinition | undefined, value: string): unknown => {
    if (!tag) return value;
    if (tag.dataType === 'Boolean') return ['true', '1', 'on', 'yes'].includes(value.trim().toLowerCase());
    if (tag.dataType === 'Integer') return Number.parseInt(value || '0', 10);
    if (tag.dataType === 'Double') return Number(value || '0');
    return value;
  };

  const writeTag = async (values: WriteForm) => {
    if (!selected || !selectedTag?.writable) return;
    setBusy('write');
    try {
      const result = await apiJsonResult<unknown>(deviceEndpoints.tag(selected.id, values.tagId), {
        method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ value: parseValue(selectedTag, values.value) }), errorLabel: 'Tag write failed'
      });
      if (!result.ok) throw new Error(result.message);
      await refresh(true);
      messageApi.success(`${values.tagId} written`);
    } catch (error) { messageApi.error(error instanceof Error ? error.message : 'Tag write failed'); }
    finally { setBusy(''); }
  };

  const openRegistration = (kind: 'modbus' | 's7') => {
    registerForm.setFieldsValue(kind === 'modbus' ? {
      kind, id: 'modbus-tcp-1', name: 'Modbus TCP PLC', host: '192.168.0.10', port: 502, timeoutMs: 3000, unitId: 1, registerOrder: 'ABCD', tagsJson: prettyTags(modbusTags)
    } : {
      kind, id: 's7-1500-1', name: 'Siemens S7-1500', host: '192.168.0.20', port: 102, timeoutMs: 3000, cpuType: 'S71500', rack: 0, slot: 0, tagsJson: prettyTags(s7Tags)
    });
    setRegisterOpen(true);
  };

  const registerDevice = async (values: RegisterForm) => {
    setBusy('register');
    try {
      const tags = JSON.parse(values.tagsJson) as DeviceTagDefinition[];
      if (!Array.isArray(tags) || tags.length === 0) throw new Error('Tag Mapping JSON must be a non-empty array');
      const endpoint = values.kind === 'modbus' ? apiUrl('devices/register/modbus-tcp') : apiUrl('devices/register/s7');
      const payload = values.kind === 'modbus'
        ? { id: values.id, name: values.name, host: values.host, port: values.port, unitId: values.unitId ?? 1, registerOrder: values.registerOrder ?? 'ABCD', timeoutMs: values.timeoutMs, tags }
        : { id: values.id, name: values.name, host: values.host, port: values.port, cpuType: values.cpuType ?? 'S71500', rack: values.rack ?? 0, slot: values.slot ?? 0, timeoutMs: values.timeoutMs, tags };
      const result = await apiJsonResult<unknown>(endpoint, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload), errorLabel: 'Device registration failed' });
      if (!result.ok) throw new Error(result.message);
      setRegisterOpen(false);
      setSelectedId(values.id);
      await refresh(true);
      messageApi.success(text(`设备 ${values.id} 已注册`, `Device ${values.id} registered`));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('设备注册失败', 'Device registration failed')); }
    finally { setBusy(''); }
  };

  const removeSelected = async () => {
    if (!selected || selected.id === 'virtual-modbus-1') return;
    setBusy('remove');
    try {
      const result = await apiJsonResult<unknown>(deviceEndpoints.byId(selected.id), { method: 'DELETE', errorLabel: text('移除失败', 'Failed to remove') });
      if (!result.ok) throw new Error(result.message);
      setSelectedId('virtual-modbus-1');
      await refresh(true);
      messageApi.success(text('设备已移除', 'Device removed'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('移除失败', 'Failed to remove')); }
    finally { setBusy(''); }
  };

  const registerKind = Form.useWatch('kind', registerForm);

  // F11：面板头部的时间/状态标签——轮询失败时明确提示数据可能过期，而不是静默展示旧值。
  const freshnessTag = lastSuccessAt === null
    ? { color: stale ? 'red' : 'default', text: stale ? text('设备数据暂不可用', 'Device data temporarily unavailable') : text('等待首次刷新', 'Waiting for first refresh') }
    : {
        color: stale ? 'red' : 'green',
        text: text(`最后更新 ${new Date(lastSuccessAt).toLocaleTimeString('zh-CN', { hour12: false })}${stale ? ' · 数据可能已过期' : ''}`, `Last updated ${new Date(lastSuccessAt).toLocaleTimeString('zh-CN', { hour12: false })}${stale ? ' · Data may be stale' : ''}`)
      };

  return (
    <Modal open={open} onCancel={onClose} footer={null} width="min(1360px, calc(100vw - 32px))" title={text('设备运行时 · NModbus / Siemens S7 / 标签 / 诊断', 'Device runtime · NModbus / Siemens S7 / Tags / Diagnostics')} destroyOnHidden>
      {contextHolder}
      <Space style={{ marginBottom: 10 }} wrap>
        <Button onClick={() => refresh()}>{text('刷新', 'Refresh')}</Button>
        <Button type="primary" onClick={() => openRegistration('modbus')}>+ Modbus TCP</Button>
        <Button onClick={() => openRegistration('s7')}>+ Siemens S7</Button>
        <Tag color="blue">{text('设备驱动', 'Device driver')}</Tag><Tag color="purple">{text('批量设备驱动', 'Batch device driver')}</Tag><Tag color="cyan">{text('强类型标签', 'Strongly typed tags')}</Tag><Tag color="gold">{text('质量状态 + 时间戳', 'Quality status + timestamp')}</Tag>
        <Tag color={freshnessTag.color}>{freshnessTag.text}</Tag>
      </Space>

      <Table<DeviceDescriptor>
        size="small" pagination={false} rowKey="id" dataSource={devices}
        rowClassName={(row) => row.id === selected?.id ? 'robot-selected-row' : ''}
        onRow={(row) => ({ onClick: () => setSelectedId(row.id) })}
        columns={[
          { title: 'ID', dataIndex: 'id', width: 150 },
          { title: text('协议', 'Protocol'), dataIndex: 'protocol', width: 125 },
          { title: text('连接状态', 'Connection state'), width: 110, render: (_: unknown, row) => <Tag color={connectionColor[row.connectionState]}>{localizeStatus(row.connectionState)}</Tag> },
          { title: text('轮询频率', 'Poll rate'), width: 82, render: (_: unknown, row) => `${row.stats.actualPollHz.toFixed(1)} Hz` },
          { title: text('批量读取', 'Batch reads'), width: 70, render: (_: unknown, row) => row.stats.batchReadCycles },
          { title: text('往返耗时', 'Round-trip time'), width: 86, render: (_: unknown, row) => `${row.diagnostics.lastRoundTripMs.toFixed(1)} ${text('毫秒', 'ms')}` },
          { title: text('终端地址', 'Endpoint'), render: (_: unknown, row) => row.endpoint }
        ]}
      />

      {selected ? <div style={{ display: 'grid', gridTemplateColumns: '1.25fr .75fr', gap: 18, marginTop: 14 }}>
        <section>
          <Space wrap style={{ marginBottom: 10 }}>
            <Button loading={busy === 'connect'} onClick={() => command('connect')}>{text('连接', 'Connect')}</Button>
            <Button loading={busy === 'disconnect'} onClick={() => command('disconnect')}>{text('断开', 'Disconnect')}</Button>
            <Button loading={busy === 'readAll'} onClick={readAll}>{text('读取最新数据', 'Read latest data')}</Button>
            {selected.id !== 'virtual-modbus-1' && <Popconfirm title={text('移除此设备？', 'Remove this device?')} onConfirm={removeSelected}><Button danger loading={busy === 'remove'}>{text('移除', 'Remove')}</Button></Popconfirm>}
            <Tag color={selected.capabilities.realIo ? 'green' : 'default'}>{selected.capabilities.realIo ? text('真实 I/O', 'Real I/O') : text('模拟器', 'Simulator')}</Tag>
            {selected.capabilities.supportsBatchRead && <Tag color="cyan">{text('支持批量读取', 'Supports batch read')}</Tag>}
          </Space>

          <div className="robot-stats-grid">
            <Statistic title={text('轮询频率（Hz）', 'Poll rate (Hz)')} value={selected.stats.actualPollHz} precision={1} />
            <Statistic title={text('I/O 操作数', 'I/O transactions')} value={selected.diagnostics.transactions} />
            <Statistic title={text('平均往返耗时（毫秒）', 'Avg round-trip (ms)')} value={selected.diagnostics.averageRoundTripMs} precision={2} />
            <Statistic title={text('重连次数', 'Reconnects')} value={selected.stats.reconnectCount} />
          </div>

          <Typography.Text type="secondary">{selected.driver} · {selected.vendor} · {selected.model}</Typography.Text>
          <Typography.Title level={5}>{text('标签监视', 'Tag monitoring')}</Typography.Title>
          <Table<DeviceTagDefinition>
            size="small" rowKey="id" pagination={{ pageSize: 8, size: 'small' }} dataSource={selected.tags}
            rowClassName={(row) => row.id === selectedTagId ? 'robot-selected-row' : ''}
            onRow={(row) => ({ onClick: () => setSelectedTagId(row.id) })}
            columns={[
              { title: text('标签', 'Tag'), dataIndex: 'id', width: 118 },
              { title: text('地址', 'Address'), dataIndex: 'address', width: 130 },
              { title: text('类型', 'Type'), dataIndex: 'dataType', width: 72 },
              { title: text('读 / 写', 'Read / Write'), width: 50, render: (_: unknown, row) => row.writable ? text('读写', 'Read/write') : text('只读', 'Read-only') },
              { title: text('数值', 'Value'), width: 115, render: (_: unknown, row) => displayValue(selected.values[row.id]?.value) },
              { title: text('质量状态', 'Quality'), width: 90, render: (_: unknown, row) => { const q = selected.values[row.id]?.quality ?? 'Disconnected'; return <Tag color={qualityColor[q]}>{localizeStatus(q)}</Tag>; } },
              { title: text('单位', 'Unit'), dataIndex: 'unit', width: 58 },
              { title: text('时间戳', 'Timestamp'), render: (_: unknown, row) => selected.values[row.id]?.timestamp ? new Date(selected.values[row.id].timestamp).toLocaleTimeString('zh-CN') : '—' }
            ]}
          />
        </section>

        <section>
          <Typography.Title level={5}>{text('通信诊断', 'Communication diagnostics')}</Typography.Title>
          <div className="robot-stats-grid">
            <Statistic title={text('事务数', 'Transactions')} value={selected.diagnostics.transactions} />
            <Statistic title={text('批量读取', 'Batch reads')} value={selected.diagnostics.batchReads} />
            <Statistic title={text('批量写入', 'Batch writes')} value={selected.diagnostics.batchWrites} />
            <Statistic title={text('最近往返耗时（毫秒）', 'Last round-trip (ms)')} value={selected.diagnostics.lastRoundTripMs} precision={2} />
          </div>
          <Space wrap style={{ margin: '8px 0 14px' }}>
            <Tag color={selected.stats.hostHeartbeat ? 'green' : 'default'}>{text('主机心跳', 'Host heartbeat')} {selected.stats.hostHeartbeat ? '1' : '0'}</Tag>
            <Tag color={selected.stats.deviceHeartbeat ? 'green' : 'default'}>{text('设备心跳', 'Device heartbeat')} {selected.stats.deviceHeartbeat ? '1' : '0'}</Tag>
            <Tag>{text('读取错误', 'Read errors')} {selected.stats.readErrors}</Tag><Tag>{text('写入错误', 'Write errors')} {selected.stats.writeErrors}</Tag>
          </Space>
          {selected.diagnostics.lastProtocolError && <Alert type="error" showIcon title={text('最近的协议错误', 'Last protocol error')} description={selected.diagnostics.lastProtocolError} style={{ marginBottom: 10 }} />}

          <Typography.Title level={5}>{text('运行时设置', 'Runtime settings')}</Typography.Title>
          <Form form={settingsForm} layout="vertical" onFinish={saveSettings}>
            <div className="robot-settings-grid">
              <Form.Item label={text('轮询间隔（毫秒）', 'Poll interval (ms)')} name="pollIntervalMs"><InputNumber min={20} max={60000} style={{ width: '100%' }} /></Form.Item>
              <Form.Item label={text('重连延迟（毫秒）', 'Reconnect delay (ms)')} name="reconnectDelayMs"><InputNumber min={100} max={60000} style={{ width: '100%' }} /></Form.Item>
              <Form.Item label={text('心跳间隔（毫秒）', 'Heartbeat interval (ms)')} name="heartbeatIntervalMs"><InputNumber min={100} max={60000} style={{ width: '100%' }} /></Form.Item>
            </div>
            <Form.Item label={text('主机心跳标签', 'Host heartbeat tag')} name="hostHeartbeatTagId"><Input /></Form.Item>
            <Form.Item label={text('设备心跳标签', 'Device heartbeat tag')} name="deviceHeartbeatTagId"><Input /></Form.Item>
            <Button htmlType="submit" loading={busy === 'settings'}>{text('应用设置', 'Apply settings')}</Button>
          </Form>

          <Typography.Title level={5} style={{ marginTop: 18 }}>{text('手动写入标签', 'Manual tag write')}</Typography.Title>
          {selectedTag?.writable ? <Form form={writeForm} layout="vertical" onFinish={writeTag}>
            <Form.Item label={text('设备标签', 'Device tag')} name="tagId"><Select options={selected.tags.filter((x) => x.writable).map((x) => ({ value: x.id, label: `${x.id} · ${x.address}` }))} onChange={setSelectedTagId} /></Form.Item>
            <Form.Item label={`Value (${selectedTag.dataType})`} name="value"><Input /></Form.Item>
            <Button type="primary" htmlType="submit" loading={busy === 'write'}>{text('写入标签', 'Write tag')}</Button>
          </Form> : <Alert type="info" showIcon title={text('所选标签为只读', 'The selected tag is read-only')} />}
          {selected.error && <Alert style={{ marginTop: 10 }} type="error" showIcon title={selected.error} />}
        </section>
      </div> : <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={text('尚未注册设备。先在左侧填写端点与协议，注册后会出现在这里。', 'No device registered yet. Fill in the endpoint and protocol on the left; registered devices will appear here.')} />}

      <Modal open={registerOpen} onCancel={() => setRegisterOpen(false)} footer={null} width="min(900px, calc(100vw - 32px))" title={text('注册真实 PLC 驱动', 'Register a real PLC driver')} destroyOnHidden>
        <Form form={registerForm} layout="vertical" onFinish={registerDevice}>
          <div className="robot-settings-grid">
            <Form.Item label={text('驱动', 'Driver')} name="kind" rules={[{ required: true }]}><Select options={[{ value: 'modbus', label: 'NModbus · Modbus TCP' }, { value: 's7', label: 'S7.Net Plus · Siemens S7' }]} /></Form.Item>
            <Form.Item label={text('设备 ID', 'Device ID')} name="id" rules={[{ required: true }]}><Input /></Form.Item>
            <Form.Item label={text('显示名称', 'Display name')} name="name" rules={[{ required: true }]}><Input /></Form.Item>
            <Form.Item label={text('主机 / IP', 'Host / IP')} name="host" rules={[{ required: true }]}><Input /></Form.Item>
            <Form.Item label={text('端口', 'Port')} name="port"><InputNumber min={1} max={65535} style={{ width: '100%' }} /></Form.Item>
            <Form.Item label={text('超时（毫秒）', 'Timeout (ms)')} name="timeoutMs"><InputNumber min={100} max={60000} style={{ width: '100%' }} /></Form.Item>
            {registerKind === 'modbus' ? <>
              <Form.Item label={text('单元 ID', 'Unit ID')} name="unitId"><InputNumber min={0} max={247} style={{ width: '100%' }} /></Form.Item>
              <Form.Item label={text('32 位字节序', '32-bit byte order')} name="registerOrder"><Select options={['ABCD', 'CDAB', 'BADC', 'DCBA'].map((x) => ({ value: x, label: x }))} /></Form.Item>
            </> : <>
              <Form.Item label={text('CPU 类型', 'CPU type')} name="cpuType"><Select options={['S7200', 'S7300', 'S7400', 'S71200', 'S71500'].map((x) => ({ value: x, label: x }))} /></Form.Item>
              <Form.Item label={text('机架', 'Rack')} name="rack"><InputNumber min={0} max={7} style={{ width: '100%' }} /></Form.Item>
              <Form.Item label={text('插槽', 'Slot')} name="slot"><InputNumber min={0} max={31} style={{ width: '100%' }} /></Form.Item>
            </>}
          </div>
          <Form.Item label={text('标签映射 JSON', 'Tag mapping JSON')} name="tagsJson" rules={[{ required: true }]} extra={registerKind === 'modbus' ? text('地址示例：C:0 / DI:0 / HR:0 / IR:0，索引从 0 开始。', 'Example addresses: C:0 / DI:0 / HR:0 / IR:0; indexes start at 0.') : text('地址示例：DB10.DBX0.0 / DB10.DBW2 / DB10.DBD4 / M10.0 / MW20 / MD24。', 'Example addresses: DB10.DBX0.0 / DB10.DBW2 / DB10.DBD4 / M10.0 / MW20 / MD24.')}>
            <Input.TextArea rows={15} spellCheck={false} />
          </Form.Item>
          <Alert type="info" showIcon style={{ marginBottom: 12 }} title={text('标签 ID 是工作流接口约定', 'Tag IDs are the workflow interface contract')} description={text('只要 trigger / resultOk / resultX 等标签 ID 保持不变，之后可以调整协议地址而无需修改工作流节点。', 'As long as tag IDs such as trigger / resultOk / resultX stay unchanged, protocol addresses can be adjusted later without modifying workflow nodes.')} />
          <Button type="primary" htmlType="submit" loading={busy === 'register'}>{text('注册驱动', 'Register driver')}</Button>
        </Form>
      </Modal>
    </Modal>
  );
}
