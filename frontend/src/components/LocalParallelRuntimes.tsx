import { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Checkbox, Form, Input, InputNumber, Modal, Popconfirm, Select, Space, Table, Tag, message } from 'antd';
import { apiFetch, apiJson, readJsonResponse } from '../services/apiClient';
import { production } from '../services/endpoints';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import type { ContractDto } from '../domain/types';
import type { ProductionJobItem } from '../hooks/useProductionMonitor';
import { useMonitorSnapshot } from '../hooks/useMonitorStream';

type StationRuntimeStatus = ContractDto<'ProductionStationRuntimeStatus'>;
type StationRuntimeConfig = ContractDto<'ProductionRuntimeConfig'>;
type PendingDeviceAction = ContractDto<'ProductionDeviceActionPendingState'>;

const stateColor = (state: StationRuntimeStatus['state']) => {
  if (state === 'Running') return 'green';
  if (state === 'Faulted') return 'red';
  if (state === 'Recovering' || state === 'Starting' || state === 'Stopping') return 'orange';
  return 'default';
};

export default function LocalParallelRuntimes({ jobs, canConfigure, canReconcile = false }: {
  jobs: ProductionJobItem[];
  canConfigure: boolean;
  canReconcile?: boolean;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [messageApi, contextHolder] = message.useMessage();
  const [runtimes, setRuntimes] = useState<StationRuntimeStatus[]>([]);
  const [loading, setLoading] = useState(false);
  const [busyKey, setBusyKey] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [newStationId, setNewStationId] = useState('');
  const [newJobId, setNewJobId] = useState<string | undefined>(undefined);
  const [configStationId, setConfigStationId] = useState<string | null>(null);
  const [configEtag, setConfigEtag] = useState<string | null>(null);
  const [configDraft, setConfigDraft] = useState<StationRuntimeConfig | null>(null);
  const [configSaving, setConfigSaving] = useState(false);
  const [resolveStationId, setResolveStationId] = useState<string | null>(null);
  const [pendingState, setPendingState] = useState<PendingDeviceAction | null>(null);
  const [resolveSubmitting, setResolveSubmitting] = useState(false);
  const [resolveForm] = Form.useForm<{ evidence: string; identityEvidence: string; reason?: string }>();

  const publishedJobs = jobs.filter((job) => job.publishedVersion != null);

  const loadRuntimes = useCallback(async (signal?: AbortSignal) => {
    const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
    try {
      const list = await apiJson<StationRuntimeStatus[]>(production.runtimes, {
        signal,
        errorLabel: text('本机多工位状态读取失败', 'Failed to read the local multi-station status'),
      });
      setRuntimes(list);
      setError(null);
    } catch (err) {
      if ((err as { name?: string })?.name === 'AbortError') return;
      setError(err instanceof Error ? err.message : text('本机多工位状态读取失败', 'Failed to read the local multi-station status'));
    }
  }, [lang]);

  const monitorSnapshot = useMonitorSnapshot(true);

  useEffect(() => {
    if (monitorSnapshot?.runtimes) {
      setRuntimes(monitorSnapshot.runtimes);
      setError(null);
    }
  }, [monitorSnapshot?.runtimes]);

  useEffect(() => {
    const controller = new AbortController();
    setLoading(true);
    void loadRuntimes(controller.signal).finally(() => setLoading(false));
    const timer = window.setInterval(() => {
      void loadRuntimes(controller.signal);
    }, 10_000);
    return () => {
      controller.abort();
      window.clearInterval(timer);
    };
  }, [loadRuntimes]);

  const runAction = async (key: string, task: () => Promise<unknown>, successText: string) => {
    setBusyKey(key);
    try {
      await task();
      void messageApi.success(successText);
      await loadRuntimes();
    } catch (err) {
      const rawText = err instanceof Error ? err.message : text('操作失败', 'Operation failed');
      setError(rawText);
      void messageApi.error(rawText);
    } finally {
      setBusyKey(null);
    }
  };

  const handleCreateAndStart = async () => {
    const stationId = newStationId.trim();
    if (!stationId) {
      void messageApi.warning(text('请输入工位 ID（字母、数字、- 或 _）', 'Enter a station ID (letters, digits, - or _)'));
      return;
    }
    if (!newJobId) {
      void messageApi.warning(text('请选择该工位要运行的已发布配方', 'Select the published recipe this station should run'));
      return;
    }
    await runAction(
      `create:${stationId}`,
      () => apiJson(production.runtimeStart(stationId), {
        method: 'POST',
        body: JSON.stringify({ jobId: newJobId }),
        errorLabel: text(`启动工位 ${stationId} 失败`, `Failed to start station ${stationId}`),
      }),
      text(`工位 ${stationId} 已启动`, `Station ${stationId} started`)
    );
    setNewStationId('');
  };

  const openConfigModal = async (stationId: string) => {
    setBusyKey(`cfg:${stationId}`);
    try {
      const response = await apiFetch(production.runtimeConfig(stationId));
      const data = await readJsonResponse<StationRuntimeConfig>(response, { errorLabel: text(`读取 ${stationId} 配置失败`, `Failed to read the configuration of ${stationId}`) });
      const etag = response.headers.get('ETag');
      setConfigStationId(stationId);
      setConfigEtag(etag);
      setConfigDraft(data);
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('读取工位配置失败', 'Failed to read the station configuration'));
    } finally {
      setBusyKey(null);
    }
  };

  const saveConfigModal = async () => {
    if (!configStationId || !configDraft || !configEtag) return;
    setConfigSaving(true);
    try {
      await apiJson(production.runtimeConfig(configStationId), {
        method: 'PUT',
        headers: { 'If-Match': configEtag },
        body: JSON.stringify(configDraft),
        errorLabel: text(`保存 ${configStationId} 配置失败`, `Failed to save the configuration of ${configStationId}`),
      });
      void messageApi.success(text(`工位 ${configStationId} 配置已保存`, `Configuration of station ${configStationId} saved`));
      setConfigStationId(null);
      setConfigDraft(null);
      await loadRuntimes();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('保存工位配置失败', 'Failed to save the station configuration'));
    } finally {
      setConfigSaving(false);
    }
  };

  const openResolveModal = async (stationId: string) => {
    setBusyKey(`pending:${stationId}`);
    try {
      const response = await apiFetch(production.runtimePendingActions(stationId));
      if (response.status === 204) {
        void messageApi.info(text(`工位 ${stationId} 当前没有待核对的设备动作`, `Station ${stationId} has no device actions awaiting reconciliation`));
        return;
      }
      const pending = await readJsonResponse<PendingDeviceAction>(response, { errorLabel: text(`读取 ${stationId} 待核对动作失败`, `Failed to read the pending actions of ${stationId}`) });
      setResolveStationId(stationId);
      setPendingState(pending);
      resolveForm.resetFields();
    } catch (err) {
      void messageApi.error(err instanceof Error ? err.message : text('读取待核对动作失败', 'Failed to read the pending actions'));
    } finally {
      setBusyKey(null);
    }
  };

  const submitResolve = async () => {
    if (!resolveStationId || !pendingState) return;
    setResolveSubmitting(true);
    try {
      const values = await resolveForm.validateFields();
      await apiJson(production.runtimeResolveAction(resolveStationId), {
        method: 'POST',
        body: JSON.stringify({
          runId: pendingState.runId ?? '',
          manifestHash: pendingState.manifestHash ?? '',
          deviceIds: pendingState.deviceIds ?? [],
          robotIds: pendingState.robotIds ?? [],
          cameraIds: pendingState.cameraIds ?? [],
          reason: values.reason ?? 'manual reconciliation',
          evidence: values.evidence,
          deviceIdentityEvidence: values.identityEvidence,
        }),
        errorLabel: text(`提交 ${resolveStationId} 核对证据失败`, `Failed to submit the reconciliation evidence of ${resolveStationId}`),
      });
      void messageApi.success(text(`工位 ${resolveStationId} 设备动作已核对解除`, `Device actions of station ${resolveStationId} reconciled and released`));
      setResolveStationId(null);
      setPendingState(null);
      await loadRuntimes();
    } catch (err) {
      if (err instanceof Error) void messageApi.error(err.message);
    } finally {
      setResolveSubmitting(false);
    }
  };

  return (
    <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
      {contextHolder}
      <Alert
        type="info"
        showIcon
        title={text('本机多工位并行生产', 'Local multi-station parallel production')}
        description={text('单个宿主进程内可同时运行多个独立工位与不同工作流。共享同一相机、PLC 或机器人的工位会自动按硬件租约互斥（409 冲突提示）；互不重叠硬件的工位独立循环、独立计数且互不阻塞故障。', 'Multiple independent stations running different workflows can operate at the same time inside a single host process. Stations that share the same camera, PLC, or robot are automatically mutually exclusive under hardware leases (HTTP 409 conflict notice); stations with non-overlapping hardware cycle and count independently and never block each other on faults.')}
      />
      {error && <Alert type="error" showIcon title={text('多工位操作提示', 'Multi-station operation notice')} description={error} />}
      <Space wrap>
        <Button
          type="primary"
          loading={busyKey === 'start-all'}
          disabled={busyKey !== null}
          onClick={() => void runAction('start-all', () => apiJson(production.runtimesStartAll, { method: 'POST', errorLabel: text('全部启动失败', 'Failed to start all') }), text('已触发全部已配置工位启动', 'Start triggered for all configured stations'))}
        >
          {text('全部启动', 'Start all')}
        </Button>
        <Button
          danger
          loading={busyKey === 'stop-all'}
          disabled={busyKey !== null}
          onClick={() => void runAction('stop-all', () => apiJson(production.runtimesStopAll, { method: 'POST', errorLabel: text('全部停止失败', 'Failed to stop all') }), text('已停止全部工位', 'All stations stopped'))}
        >
          {text('全部停止', 'Stop all')}
        </Button>
        <Button disabled={busyKey !== null} onClick={() => void loadRuntimes()}>{text('刷新', 'Refresh')}</Button>
      </Space>

      {canConfigure && (
        <Space wrap>
          <Input
            style={{ width: 180 }}
            placeholder={text('新工位 ID，如 line-2', 'New station ID, e.g. line-2')}
            value={newStationId}
            disabled={busyKey !== null}
            onChange={(event) => setNewStationId(event.target.value)}
          />
          <Select
            style={{ width: 260 }}
            placeholder={text('选择已发布配方', 'Select a published recipe')}
            value={newJobId}
            disabled={busyKey !== null}
            options={publishedJobs.map((job) => ({ value: job.id, label: `${job.name} · V${job.publishedVersion}` }))}
            onChange={(value) => setNewJobId(value)}
          />
          <Button
            type="primary"
            ghost
            loading={busyKey?.startsWith('create:') ?? false}
            disabled={busyKey !== null}
            onClick={() => void handleCreateAndStart()}
          >
            {text('添加并启动工位', 'Add and start station')}
          </Button>
        </Space>
      )}

      <Table<StationRuntimeStatus>
        rowKey="stationId"
        size="small"
        loading={loading && runtimes.length === 0}
        pagination={false}
        dataSource={runtimes}
        columns={[
          {
            title: text('工位 ID', 'Station ID'),
            dataIndex: 'stationId',
            render: (value: string) => value === 'default' ? <Space><strong>default</strong><Tag>{text('默认', 'Default')}</Tag></Space> : <strong>{value}</strong>,
          },
          {
            title: text('状态', 'Status'),
            dataIndex: 'state',
            render: (value: StationRuntimeStatus['state']) => <Tag color={stateColor(value)}>{localizeStatus(value)}</Tag>,
          },
          {
            title: text('配方 / 版本', 'Recipe / version'),
            render: (_, row) => row.jobId ? `${row.jobId}${row.lockedJobVersion != null ? ` · V${row.lockedJobVersion}` : ''}` : '—',
          },
          {
            title: text('周期 / OK / NG / 异常', 'Cycle / OK / NG / error'),
            render: (_, row) => `${row.cycleCount} / ${row.okCount} / ${row.ngCount} / ${row.errorCount}`,
          },
          {
            title: text('最近耗时', 'Last duration'),
            dataIndex: 'lastDurationMs',
            render: (value: number) => value > 0 ? `${value.toFixed(1)} ms` : '—',
          },
          {
            title: text('最近错误', 'Last error'),
            dataIndex: 'lastError',
            ellipsis: true,
            render: (value?: string | null) => value || '—',
          },
          {
            title: text('操作', 'Actions'),
            render: (_, row) => {
              const isStopped = row.state === 'Stopped';
              const isFaulted = row.state === 'Faulted';
              return (
                <Space size="small" wrap>
                  {row.state === 'Running' && (
                    <Button
                      size="small"
                      disabled={busyKey !== null}
                      loading={busyKey === `trigger:${row.stationId}`}
                      onClick={() => void runAction(
                        `trigger:${row.stationId}`,
                        () => apiJson(production.runtimeTrigger(row.stationId), { method: 'POST', errorLabel: text(`触发 ${row.stationId} 失败`, `Failed to trigger ${row.stationId}`) }),
                        text(`已向工位 ${row.stationId} 发送触发信号`, `Trigger signal sent to station ${row.stationId}`),
                      )}
                    >
                      {text('触发一次', 'Trigger once')}
                    </Button>
                  )}
                  <Button
                    size="small"
                    href={`/?view=operator&stationId=${encodeURIComponent(row.stationId)}`}
                    target="_blank"
                    rel="noreferrer"
                  >
                    {text('大屏', 'Big screen')}
                  </Button>
                  {isStopped && (
                    <Button
                      size="small"
                      type="primary"
                      disabled={busyKey !== null || !row.jobId}
                      loading={busyKey === `start:${row.stationId}`}
                      onClick={() => void runAction(
                        `start:${row.stationId}`,
                        () => apiJson(production.runtimeStart(row.stationId), {
                          method: 'POST',
                          body: JSON.stringify({ jobId: row.jobId }),
                          errorLabel: text(`启动 ${row.stationId} 失败`, `Failed to start ${row.stationId}`),
                        }),
                        text(`工位 ${row.stationId} 已启动`, `Station ${row.stationId} started`),
                      )}
                    >
                      {text('启动', 'Start')}
                    </Button>
                  )}
                  {!isStopped && (
                    <Button
                      size="small"
                      danger
                      disabled={busyKey !== null}
                      loading={busyKey === `stop:${row.stationId}`}
                      onClick={() => void runAction(
                        `stop:${row.stationId}`,
                        () => apiJson(production.runtimeStop(row.stationId), { method: 'POST', errorLabel: text(`停止 ${row.stationId} 失败`, `Failed to stop ${row.stationId}`) }),
                        text(`工位 ${row.stationId} 已停止`, `Station ${row.stationId} stopped`),
                      )}
                    >
                      {text('停止', 'Stop')}
                    </Button>
                  )}
                  {isFaulted && (
                    <Button
                      size="small"
                      disabled={busyKey !== null}
                      loading={busyKey === `recover:${row.stationId}`}
                      onClick={() => void runAction(
                        `recover:${row.stationId}`,
                        () => apiJson(production.runtimeRecover(row.stationId), { method: 'POST', errorLabel: text(`恢复 ${row.stationId} 失败`, `Failed to recover ${row.stationId}`) }),
                        text(`工位 ${row.stationId} 已恢复`, `Station ${row.stationId} recovered`),
                      )}
                    >
                      {text('恢复', 'Recover')}
                    </Button>
                  )}
                  {canReconcile && isStopped && (
                    <Button
                      size="small"
                      disabled={busyKey !== null}
                      loading={busyKey === `pending:${row.stationId}`}
                      onClick={() => void openResolveModal(row.stationId)}
                    >
                      {text('核对动作', 'Reconcile actions')}
                    </Button>
                  )}
                  {canConfigure && isStopped && (
                    <Button
                      size="small"
                      disabled={busyKey !== null}
                      loading={busyKey === `cfg:${row.stationId}`}
                      onClick={() => void openConfigModal(row.stationId)}
                    >
                      {text('配置', 'Configure')}
                    </Button>
                  )}
                  {canConfigure && row.stationId !== 'default' && isStopped && (
                    <Popconfirm
                      title={text(`确认移除工位 ${row.stationId}？`, `Remove station ${row.stationId}?`)}
                      onConfirm={() => void runAction(
                        `remove:${row.stationId}`,
                        () => apiJson(production.runtimeRemove(row.stationId), { method: 'DELETE', errorLabel: text(`移除 ${row.stationId} 失败`, `Failed to remove ${row.stationId}`) }),
                        text(`工位 ${row.stationId} 已移除`, `Station ${row.stationId} removed`),
                      )}
                    >
                      <Button size="small" disabled={busyKey !== null}>{text('移除', 'Remove')}</Button>
                    </Popconfirm>
                  )}
                </Space>
              );
            },
          },
        ]}
      />
      <Modal
        open={configStationId !== null}
        title={text(`工位配置 · ${configStationId ?? ''}`, `Station configuration · ${configStationId ?? ''}`)}
        okText={text('保存', 'Save')}
        cancelText={text('取消', 'Cancel')}
        confirmLoading={configSaving}
        onCancel={() => { if (!configSaving) { setConfigStationId(null); setConfigDraft(null); } }}
        onOk={() => void saveConfigModal()}
      >
        {configDraft && (
          <Space orientation="vertical" size="middle" style={{ width: '100%' }}>
            <Space wrap>
              <span>{text('生产配方', 'Production recipe')}</span>
              <Select
                style={{ width: 280 }}
                value={configDraft.jobId ?? undefined}
                placeholder={text('选择已发布配方', 'Select a published recipe')}
                options={publishedJobs.map((job) => ({ value: job.id, label: `${job.name} · V${job.publishedVersion}` }))}
                onChange={(jobId) => setConfigDraft({ ...configDraft, jobId })}
              />
            </Space>
            <Space wrap>
              <Checkbox checked={configDraft.autoStart} onChange={(e) => setConfigDraft({ ...configDraft, autoStart: e.target.checked })}>
                {text('自动启动', 'Auto start')}
              </Checkbox>
              <Checkbox checked={configDraft.autoRecover} onChange={(e) => setConfigDraft({ ...configDraft, autoRecover: e.target.checked })}>
                {text('自动恢复', 'Auto recover')}
              </Checkbox>
            </Space>
            <Space wrap>
              <span>{text('周期延迟', 'Cycle delay')}</span>
              <Space.Compact>
                <InputNumber min={0} max={60000} value={configDraft.cycleDelayMs}
                  onChange={(v) => setConfigDraft({ ...configDraft, cycleDelayMs: Number(v ?? 0) })} />
                <Space.Addon>ms</Space.Addon>
              </Space.Compact>
              <span>{text('看门狗超时', 'Watchdog timeout')}</span>
              <Space.Compact>
                <InputNumber min={100} max={600000} value={configDraft.maxCycleMs}
                  onChange={(v) => setConfigDraft({ ...configDraft, maxCycleMs: Number(v ?? 15000) })} />
                <Space.Addon>ms</Space.Addon>
              </Space.Compact>
              <span>{text('连续失败上限', 'Consecutive failure limit')}</span>
              <InputNumber min={1} max={1000} value={configDraft.maxConsecutiveFailures}
                onChange={(v) => setConfigDraft({ ...configDraft, maxConsecutiveFailures: Number(v ?? 3) })} />
            </Space>
            <Space wrap>
              <span>{text('触发模式', 'Trigger mode')}</span>
              <Select
                style={{ width: 160 }}
                value={configDraft.triggerMode ?? 'Continuous'}
                options={[
                  { value: 'Continuous', label: text('连续循环', 'Continuous cycle') },
                  { value: 'ExternalSignal', label: text('外部信号触发', 'External signal trigger') },
                ]}
                onChange={(triggerMode) => setConfigDraft({ ...configDraft, triggerMode })}
              />
              <span>{text('触发等待超时', 'Trigger wait timeout')}</span>
              <Space.Compact>
                <InputNumber
                  min={100}
                  max={300000}
                  disabled={(configDraft.triggerMode ?? 'Continuous') !== 'ExternalSignal'}
                  value={configDraft.triggerTimeoutMs ?? 30000}
                  onChange={(v) => setConfigDraft({ ...configDraft, triggerTimeoutMs: Number(v ?? 30000) })}
                />
                <Space.Addon>ms</Space.Addon>
              </Space.Compact>
            </Space>
          </Space>
        )}
      </Modal>
      <Modal
        open={canReconcile && resolveStationId !== null}
        title={text(`核对未确认设备动作 · ${resolveStationId ?? ''}`, `Reconcile unconfirmed device actions · ${resolveStationId ?? ''}`)}
        okText={text('提交核对并解除', 'Submit reconciliation and release')}
        cancelText={text('取消', 'Cancel')}
        confirmLoading={resolveSubmitting}
        onCancel={() => { if (!resolveSubmitting) { setResolveStationId(null); setPendingState(null); } }}
        onOk={() => void submitResolve()}
      >
        {pendingState && (
          <Space orientation="vertical" size="small" style={{ width: '100%' }}>
            <div>{text('运行 ID：', 'Run ID: ')}{pendingState.runId ?? text('未知', 'Unknown')}</div>
            <div>{text('清单哈希：', 'Manifest hash: ')}{pendingState.manifestHash ?? text('未知', 'Unknown')}</div>
            <Form form={resolveForm} layout="vertical" disabled={resolveSubmitting}>
              <Form.Item name="evidence" label={text('现场核对证据（必填）', 'On-site reconciliation evidence (required)')} rules={[{ required: true, message: text('请填写现场核对证据', 'Enter the on-site reconciliation evidence') }]}>
                <Input.TextArea rows={3} placeholder={text('例：PLC 触发位已复位，机器人已回安全位', 'e.g. the PLC trigger bit has reset and the robot has returned to its safe position')} />
              </Form.Item>
              <Form.Item name="identityEvidence" label={text('设备身份证据（必填）', 'Device identity evidence (required)')} rules={[{ required: true, message: text('请填写设备身份证据', 'Enter the device identity evidence') }]}>
                <Input.TextArea rows={2} placeholder={text('例：设备序列号与在线诊断端点一致', 'e.g. the device serial number matches the online diagnostic endpoint')} />
              </Form.Item>
              <Form.Item name="reason" label={text('核对说明（可选）', 'Reconciliation note (optional)')}>
                <Input placeholder={text('例：现场确认动作已完成或已撤销', 'e.g. confirm on site that the action completed or was rolled back')} />
              </Form.Item>
            </Form>
          </Space>
        )}
      </Modal>
    </Space>
  );
}
