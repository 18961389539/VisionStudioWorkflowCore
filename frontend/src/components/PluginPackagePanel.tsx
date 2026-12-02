import { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Divider, InputNumber, message, Modal, Popconfirm, Select, Space, Table, Tag, Typography, Upload } from 'antd';
import type { UploadFile } from 'antd/es/upload/interface';
import type { ContractDto, PluginBenchmarkRun, PluginLoadInfo, PluginPackagePreflightResult, PluginPackageVersionInfo, PluginWorkerPerformanceProfile, PluginWorkerStatus, TrustedPluginPublisher, ValidationDatasetSummary, ValidationRunRecord } from '../types';
import { localizeStatus } from '../i18n';
import { APP_VERSION } from '../version';
import { apiFetch, NO_TIMEOUT } from '../apiClient';
import { responseErrorMessage } from '../apiErrors';
import { plugins, validation } from '../endpoints';
import { useSecurityAccount } from '../security';
import DataErrorAlert from './DataErrorAlert';
import PanelTable from './PanelTable';

type PluginSdkInfo = ContractDto<'PluginSdkInfo'>;
type PluginRescanResult = ContractDto<'PluginRescanResult'>;

type Props = { open: boolean; onClose: () => void; onCatalogRefresh: () => Promise<void> };

export default function PluginPackagePanel({ open, onClose, onCatalogRefresh }: Props) {
  const { enabled: securityEnabled, user } = useSecurityAccount();
  const canAdmin = !securityEnabled || user?.role === 'Administrator';
  const canEngineer = !securityEnabled || user?.role === 'Engineer' || user?.role === 'Administrator';
  const [runtime, setRuntime] = useState<PluginLoadInfo[]>([]);
  const [sdkInfo, setSdkInfo] = useState<PluginSdkInfo>();
  const [packages, setPackages] = useState<PluginPackageVersionInfo[]>([]);
  const [publishers, setPublishers] = useState<TrustedPluginPublisher[]>([]);
  const [workers, setWorkers] = useState<PluginWorkerStatus[]>([]);
  const [performance, setPerformance] = useState<PluginWorkerPerformanceProfile[]>([]);
  const [benchmarks, setBenchmarks] = useState<PluginBenchmarkRun[]>([]);
  const [datasets, setDatasets] = useState<ValidationDatasetSummary[]>([]);
  const [validationRuns, setValidationRuns] = useState<ValidationRunRecord[]>([]);
  const [benchmarkDatasetId, setBenchmarkDatasetId] = useState<string>();
  const [benchmarkValidationRunId, setBenchmarkValidationRunId] = useState<string>();
  const [benchmarkPluginId, setBenchmarkPluginId] = useState<string>();
  const [benchmarkBaselineRunId, setBenchmarkBaselineRunId] = useState<string>();
  const [benchmarkItems, setBenchmarkItems] = useState<number>(50);
  const [packageFile, setPackageFile] = useState<UploadFile>();
  const [publisherFile, setPublisherFile] = useState<UploadFile>();
  const [preflight, setPreflight] = useState<PluginPackagePreflightResult>();
  const [busy, setBusy] = useState(false);
  const [loadError, setLoadError] = useState<string>();
  const [messageApi, contextHolder] = message.useMessage();

  const refresh = useCallback(async () => {
    try {
      const [runtimeResponse, sdkResponse, packageResponse, publisherResponse, workerResponse, performanceResponse, benchmarkResponse, datasetResponse] = await Promise.all([
        apiFetch(plugins.list),
        apiFetch(plugins.sdk).catch(() => undefined),
        apiFetch(plugins.packages),
        apiFetch(plugins.publishers),
        apiFetch(plugins.workers),
        apiFetch(plugins.workerPerformance),
        apiFetch(plugins.benchmarks),
        apiFetch(validation.datasets)
      ]);
      // 失败不等于"没有"：逐项收集失败原因，成功的项照常更新，失败的项保留上一次已知列表。
      const failures: string[] = [];
      const read = async <T,>(response: Response, what: string): Promise<T | undefined> => {
        if (!response.ok) {
          failures.push(await responseErrorMessage(response, `${what}读取失败（HTTP ${response.status}）`));
          return undefined;
        }
        return response.json() as Promise<T>;
      };
      const runtimeData = await read<PluginLoadInfo[]>(runtimeResponse, '插件运行时');
      const sdkData = sdkResponse && sdkResponse.ok ? await sdkResponse.json().catch(() => undefined) as PluginSdkInfo | undefined : undefined;
      const packageData = await read<PluginPackageVersionInfo[]>(packageResponse, '已安装版本');
      const publisherData = await read<TrustedPluginPublisher[]>(publisherResponse, '受信任发布者');
      const workerData = await read<PluginWorkerStatus[]>(workerResponse, '进程池状态');
      const performanceData = await read<PluginWorkerPerformanceProfile[]>(performanceResponse, '性能统计');
      const benchmarkData = await read<PluginBenchmarkRun[]>(benchmarkResponse, '基准测试');
      const datasetData = await read<ValidationDatasetSummary[]>(datasetResponse, '验证数据集');
      if (runtimeData) setRuntime(runtimeData);
      if (sdkData && typeof sdkData.apiVersion === 'number') setSdkInfo(sdkData);
      if (packageData) setPackages(packageData);
      if (publisherData) setPublishers(publisherData);
      if (workerData) setWorkers(workerData);
      if (performanceData) setPerformance(performanceData);
      if (benchmarkData) setBenchmarks(benchmarkData);
      if (datasetData) setDatasets(datasetData);
      setLoadError(failures.length > 0 ? failures.join('；') : undefined);
    } catch (error) {
      setLoadError(error instanceof Error ? `读取插件包数据失败：${error.message}` : '读取插件包数据失败：网络请求未完成');
    }
  }, []);

  useEffect(() => { if (open) void refresh(); }, [open, refresh]);

  const submitPackage = async (mode: 'preflight' | 'install') => {
    const native = packageFile?.originFileObj;
    if (!native) return messageApi.warning('请先选择 .vspkg 插件包文件');
    setBusy(true);
    try {
      const form = new FormData(); form.append('file', native, native.name);
      // 安装要上传并解压整个 .vspkg，时长由包体积决定。
      const response = await apiFetch(plugins.install(mode), { method: 'POST', body: form, timeoutMs: NO_TIMEOUT });
      if (!response.ok) throw new Error(await responseErrorMessage(response, mode === 'preflight' ? '插件包预检失败' : '插件包安装失败'));
      const body = await response.json();
      if (mode === 'preflight') {
        setPreflight(body);
        messageApi.success(body.valid ? '插件包预检通过' : '插件包预检未通过');
      } else {
        setPreflight(undefined);
        messageApi.success(body.message ?? '插件包安装成功');
        await refresh();
        await onCatalogRefresh();
      }
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '插件包操作失败'); }
    finally { setBusy(false); }
  };

  const selectVersion = async (id: string, version: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.selectVersion(id, version), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '选择版本失败'));
      const body = await response.json(); messageApi.success(body.message ?? '已选择版本'); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '选择版本失败'); }
    finally { setBusy(false); }
  };

  const rollback = async (id: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.packageRollback(id), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ targetVersion: null })
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '回滚失败'));
      const body = await response.json(); messageApi.success(body.message ?? '已提交回滚操作'); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '回滚失败'); }
    finally { setBusy(false); }
  };

  const removeVersion = async (id: string, version: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.packageVersion(id, version), { method: 'DELETE' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '移除失败'));
      messageApi.success('已移除已安装版本'); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '移除失败'); }
    finally { setBusy(false); }
  };

  const trustPublisher = async () => {
    const native = publisherFile?.originFileObj;
    if (!native) return messageApi.warning('请先选择发布者证书');
    setBusy(true);
    try {
      const form = new FormData(); form.append('file', native, native.name);
      const response = await apiFetch(plugins.publisherTrust, { method: 'POST', body: form });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '信任发布者失败'));
      messageApi.success('已信任该发布者'); setPublisherFile(undefined); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '信任发布者失败'); }
    finally { setBusy(false); }
  };

  const untrustPublisher = async (thumbprint: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.publisherByThumbprint(thumbprint), { method: 'DELETE' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '移除发布者失败'));
      messageApi.success('已从信任库移除发布者'); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '移除发布者失败'); }
    finally { setBusy(false); }
  };

  const restartWorker = async (pluginId: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.workerRestart(pluginId), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '工作进程重启失败'));
      messageApi.success(`插件 ${pluginId} 的工作进程已重启`); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '工作进程重启失败'); }
    finally { setBusy(false); }
  };

  const rescanPlugins = async () => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.rescan, { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '插件目录重扫失败'));
      const result = await response.json() as PluginRescanResult;
      messageApi.success(`插件目录重扫完成：新加载 ${result.loadedNow} 个插件，当前共 ${result.plugins.length} 个（需重启 ${result.restartRequired} 个）`);
      await refresh();
      await onCatalogRefresh();
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : '插件目录重扫失败');
    } finally {
      setBusy(false);
    }
  };

  const resetPerformance = async (pluginId: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.workerPerformanceReset(pluginId), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '重置性能统计失败'));
      messageApi.success(`已重置插件 ${pluginId} 的性能统计窗口`); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '重置性能统计失败'); }
    finally { setBusy(false); }
  };


  const chooseBenchmarkDataset = async (datasetId?: string) => {
    setBenchmarkDatasetId(datasetId);
    setBenchmarkValidationRunId(undefined);
    setValidationRuns([]);
    if (!datasetId) return;
    const response = await apiFetch(validation.datasetRuns(datasetId));
    if (!response.ok) return messageApi.error(await responseErrorMessage(response, '读取验证记录失败'));
    const runs: ValidationRunRecord[] = await response.json();
    setValidationRuns(runs.filter(x => x.status === 'Completed'));
  };

  const startBenchmark = async () => {
    if (!benchmarkDatasetId || !benchmarkValidationRunId || !benchmarkPluginId) return messageApi.warning('请选择数据集、已完成的验证运行和 WorkerProcess 插件');
    setBusy(true);
    try {
      const response = await apiFetch(plugins.benchmarks, {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          datasetId: benchmarkDatasetId,
          validationRunId: benchmarkValidationRunId,
          pluginId: benchmarkPluginId,
          poolSizes: [1, 2, 4],
          maxItems: benchmarkItems,
          warmupItems: Math.min(5, benchmarkItems),
          workloadConcurrency: 4,
          baselineRunId: benchmarkBaselineRunId ?? null
        })
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '启动基准测试失败'));
      const body: PluginBenchmarkRun = await response.json();
      messageApi.success(`基准测试 ${body.runId} 已启动`);
      await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '启动基准测试失败'); }
    finally { setBusy(false); }
  };

  const cancelBenchmark = async (runId: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.benchmarkCancel(runId), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '取消基准测试失败'));
      messageApi.success('已请求取消基准测试');
      await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : '取消基准测试失败'); }
    finally { setBusy(false); }
  };

  const downloadCiSpec = async (runId: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.benchmarkCiSpec(runId));
      if (!response.ok) throw new Error(await responseErrorMessage(response, 'CI 规范导出失败'));
      const text = JSON.stringify(await response.json(), null, 2);
      const blob = new Blob([text], { type: 'application/json' });
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement('a');
      anchor.href = url; anchor.download = `${runId}-ci-spec.json`; document.body.appendChild(anchor); anchor.click(); anchor.remove();
      URL.revokeObjectURL(url);
      messageApi.success('便携式 CI 基准测试规范已导出');
    } catch (error) { messageApi.error(error instanceof Error ? error.message : 'CI 规范导出失败'); }
    finally { setBusy(false); }
  };

  return <Modal open={open} title={`插件包管理器 · V${APP_VERSION}`} width="min(1280px, calc(100vw - 32px))" footer={null} onCancel={onClose}>
    {contextHolder}
    <DataErrorAlert scope="插件包数据" error={loadError} onRetry={() => void refresh()} />
    <Alert type="info" showIcon title="签名插件包与 CI 性能回归门禁" description="保留可重复的进程池 1/2/4 基准测试，并增加便携式基线 CI 规范和无界面运行器。导出已完成的基线并提交规范，GitHub Actions/Jenkins 会在 P95/P99、吞吐量、内存或失败率超出预算时使构建失败。" />

    <Divider titlePlacement="left">安装插件包</Divider>
    {!canAdmin && (
      <Alert
        type="info"
        showIcon
        style={{ marginBottom: 10 }}
        title="当前角色仅支持预检、进程池重启、性能分析与基准测试"
        description="安装、切换生效版本、回滚、移除插件包以及信任/移除发布者证书需要管理员（Administrator）权限。"
      />
    )}
    <Space wrap>
      <Upload accept=".vspkg,.zip" maxCount={1} fileList={packageFile ? [packageFile] : []} beforeUpload={() => false} onChange={(info) => { setPackageFile(info.fileList.at(-1)); setPreflight(undefined); }} onRemove={() => { setPackageFile(undefined); setPreflight(undefined); return true; }}>
        <Button>选择 .vspkg 文件</Button>
      </Upload>
      <Button loading={busy} disabled={!packageFile} onClick={() => submitPackage('preflight')}>预检</Button>
      <Button type="primary" loading={busy} disabled={!canAdmin || !packageFile || (preflight ? !preflight.valid : false)} onClick={() => submitPackage('install')}>安装</Button>
    </Space>
    {preflight && <Alert style={{ marginTop: 10 }} type={preflight.valid ? (preflight.publisherTrusted ? 'success' : 'warning') : 'error'} showIcon
      title={`${preflight.id ?? '插件包'} ${preflight.version ?? ''} · ${preflight.signed ? (preflight.signatureValid ? '签名有效' : '签名无效') : '未签名'}`}
      description={<div><div>发布者：{preflight.publisherSubject ?? '—'} {preflight.publisherTrusted ? '（可信）' : '（不可信）'}</div><div>内容 SHA-256：<code>{preflight.contentSha256 || '—'}</code></div>{preflight.warnings?.map((x) => <div key={x}>{x}</div>)}</div>} />}

    <Divider titlePlacement="left">已安装版本</Divider>
    <PanelTable emptyText="还没有安装任何插件包。先在上方选择 .vspkg 预检并安装。" rowKey={(x) => `${x.id}@${x.version}`} dataSource={packages} columns={[
      { title: '插件', render: (_: unknown, row: PluginPackageVersionInfo) => <><b>{row.name}</b><br/><code>{row.id}</code></> },
      { title: '版本', dataIndex: 'version', width: 100 },
      { title: '状态', width: 160, render: (_: unknown, row: PluginPackageVersionInfo) => <Space wrap>{row.active && <Tag color="green">生效中</Tag>}{row.pending && <Tag color="orange">待启用</Tag>}{!row.active && !row.pending && <Tag>已安装</Tag>}{row.restartRequired && <Tag color="volcano">需重启</Tag>}</Space> },
      { title: '发布者', render: (_: unknown, row: PluginPackageVersionInfo) => <div>{row.publisherSubject ?? '未签名'}<br/><Tag color={row.publisherTrusted ? 'green' : 'default'}>{row.publisherTrusted ? '可信' : '不可信'}</Tag></div> },
      { title: '插件包 SHA', render: (_: unknown, row: PluginPackageVersionInfo) => <code>{row.packageSha256.slice(0, 12)}…</code> },
      { title: '操作', width: 260, render: (_: unknown, row: PluginPackageVersionInfo) => <Space>
        <Button size="small" disabled={!canAdmin || row.active} onClick={() => selectVersion(row.id, row.version)}>选择</Button>
        <Popconfirm title="回滚插件版本" description={`将 ${row.id} 切回其他已安装版本，正在使用该插件的流程需要重启后生效。`} okText="回滚" cancelText="取消" okButtonProps={{ danger: true }} onConfirm={() => rollback(row.id)}>
          <Button size="small" disabled={!canAdmin || !row.active}>回滚</Button>
        </Popconfirm>
        <Popconfirm title="移除已安装版本" description={`从磁盘移除 ${row.id} V${row.version}。该操作不可撤销，需要重新安装才能恢复。`} okText="移除" cancelText="取消" okButtonProps={{ danger: true }} onConfirm={() => removeVersion(row.id, row.version)}>
          <Button size="small" danger disabled={!canAdmin || row.active || row.pending}>移除</Button>
        </Popconfirm>
      </Space> }
    ]} />

    <Divider titlePlacement="left">受信任的发布者</Divider>
    <Space wrap style={{ marginBottom: 8 }}>
      <Upload accept=".cer,.crt" maxCount={1} fileList={publisherFile ? [publisherFile] : []} beforeUpload={() => false} onChange={(info) => setPublisherFile(info.fileList.at(-1))} onRemove={() => { setPublisherFile(undefined); return true; }}><Button disabled={!canAdmin}>选择证书</Button></Upload>
      <Button type="primary" loading={busy} disabled={!canAdmin || !publisherFile} onClick={trustPublisher}>信任发布者</Button>
    </Space>
    <PanelTable emptyText="尚未信任任何发布者；未签名插件包会在预检时提示警告。" rowKey="thumbprint" dataSource={publishers} columns={[
      { title: '发布者', render: (_: unknown, row: TrustedPluginPublisher) => <><b>{row.displayName ?? row.subject}</b><br/><Typography.Text type="secondary">{row.subject}</Typography.Text></> },
      { title: '证书指纹', render: (_: unknown, row: TrustedPluginPublisher) => <code>{row.thumbprint}</code> },
      { title: '有效期', render: (_: unknown, row: TrustedPluginPublisher) => `${row.notBefore?.slice(0,10) ?? '—'} → ${row.notAfter?.slice(0,10) ?? '—'}` },
      { title: '操作', width: 100, render: (_: unknown, row: TrustedPluginPublisher) => <Popconfirm
        title="移除受信任发布者"
        description={`移除后，由 ${row.displayName ?? row.subject} 签名的插件包将不再被信任，后续安装需要重新选择证书。`}
        okText="移除" cancelText="取消" okButtonProps={{ danger: true }}
        onConfirm={() => untrustPublisher(row.thumbprint)}>
        <Button danger size="small" disabled={!canAdmin}>移除</Button>
      </Popconfirm> }
    ]} />

    <Divider titlePlacement="left">运行时注册表</Divider>
    <Space wrap style={{ marginBottom: 8 }}>
      {canEngineer && (
        <Button size="small" loading={busy} onClick={() => void rescanPlugins()}>
          重新扫描插件目录
        </Button>
      )}
      {sdkInfo && (
        <Typography.Text type="secondary">
          SDK v{sdkInfo.apiVersion} · 清单 Schema v{sdkInfo.packageManifestSchemaVersion} · 支持隔离模式：{sdkInfo.supportedIsolationModes.join(' / ')} · 生命周期：{sdkInfo.supportedLifetimes.join(' / ')}
        </Typography.Text>
      )}
    </Space>
    {sdkInfo?.isolationBoundary && (
      <Alert type="info" showIcon style={{ marginBottom: 8 }} title="插件隔离边界说明" description={sdkInfo.isolationBoundary} />
    )}
    <PanelTable emptyText="运行时没有加载任何插件。" rowKey={(p) => `${p.id}-${p.assemblyPath}`} dataSource={runtime} columns={[
      { title: '状态', width: 150, render: (_: unknown, row: PluginLoadInfo) => <Space wrap><Tag color={row.loaded ? 'green' : 'red'}>{row.loaded ? '已加载' : '失败'}</Tag>{row.restartRequired && <Tag color="orange">需要重启</Tag>}</Space> },
      { title: '插件', render: (_: unknown, row: PluginLoadInfo) => <><b>{row.name}</b> <code>{row.id}</code></> },
      { title: '版本', dataIndex: 'version', width: 100 },
      { title: '工具数', dataIndex: 'nodeCount', width: 70 },
      { title: '隔离模式', width: 220, render: (_: unknown, row: PluginLoadInfo) => <Space wrap><Tag color={row.isolationMode === 'WorkerProcess' ? 'blue' : 'default'}>{row.isolationMode === 'WorkerProcess' ? '独立进程' : '进程内'}</Tag>{row.workerPoolSize ? <Tag>进程池 {row.workerPoolSize}</Tag> : null}</Space> },
      { title: '程序集', render: (_: unknown, row: PluginLoadInfo) => row.error ? <Typography.Text type="danger">{row.error}</Typography.Text> : <code>{row.assemblyPath}</code> }
    ]} />
    <Divider titlePlacement="left">插件工作进程池</Divider>
    <Table size="small" pagination={false} rowKey="pluginId" dataSource={workers} expandable={{ expandedRowRender: (row) => <Table size="small" pagination={false} rowKey="workerIndex" dataSource={row.workers ?? []} columns={[
      { title: '#', dataIndex: 'workerIndex', width: 50 },
      { title: '状态', render: (_: unknown, worker) => <Space><Tag color={worker.state === 'Running' ? 'green' : worker.circuitOpen ? 'red' : 'default'}>{worker.state === 'Running' ? '运行中' : localizeStatus(worker.state)}</Tag>{worker.busy ? <Tag color="blue">忙碌</Tag> : null}</Space> },
      { title: '进程 ID', dataIndex: 'processId', width: 90, render: (value?: number) => value ?? '—' },
      { title: '重启次数', dataIndex: 'restartCount', width: 90 },
      { title: '工作集', render: (_: unknown, worker) => worker.workingSetBytes ? `${(worker.workingSetBytes / 1024 / 1024).toFixed(1)} MB` : '—' },
      { title: '最近错误', render: (_: unknown, worker) => worker.lastError ? <Typography.Text type="danger">{worker.lastError}</Typography.Text> : '—' }
    ]} /> }} columns={[
      { title: '插件', dataIndex: 'pluginId' },
      { title: '状态', width: 120, render: (_: unknown, row: PluginWorkerStatus) => <Tag color={row.state === 'Running' ? 'green' : row.circuitOpen ? 'red' : 'default'}>{row.state === 'Running' ? '运行中' : localizeStatus(row.state)}</Tag> },
      { title: '进程池', width: 110, render: (_: unknown, row: PluginWorkerStatus) => `${row.runningWorkers}/${row.poolSize} 个运行中` },
      { title: '忙碌数', width: 70, dataIndex: 'busyWorkers' },
      { title: '请求数', width: 90, dataIndex: 'requestCount' },
      { title: '图像传输', width: 230, render: (_: unknown, row: PluginWorkerStatus) => <><div>{row.imageTransport}</div><Typography.Text type="secondary">阈值 {(row.sharedMemoryThresholdBytes / 1024).toFixed(0)} KB · 共享传输 {row.sharedMemoryTransfers} 次</Typography.Text></> },
      { title: '工作集', width: 120, render: (_: unknown, row: PluginWorkerStatus) => row.workingSetBytes ? `${(row.workingSetBytes / 1024 / 1024).toFixed(1)} MB` : '—' },
      { title: '最近错误', render: (_: unknown, row: PluginWorkerStatus) => row.lastError ? <Typography.Text type="danger">{row.lastError}</Typography.Text> : '—' },
      { title: '操作', width: 100, render: (_: unknown, row: PluginWorkerStatus) => <Popconfirm
        title="重启插件工作进程池"
        description="正在执行的插件调用会被中断，产线流程可能出现该节点的失败结果。"
        okText="重启" cancelText="取消" okButtonProps={{ danger: true }}
        onConfirm={() => restartWorker(row.pluginId)}>
        <Button size="small" loading={busy}>重启进程池</Button>
      </Popconfirm> }
    ]} />

    <Divider titlePlacement="left">工作进程性能分析</Divider>
    <Table size="small" pagination={false} rowKey="pluginId" dataSource={performance} expandable={{ expandedRowRender: (row) => <Table size="small" pagination={false} rowKey="nodeType" dataSource={row.tools ?? []} columns={[
      { title: '工具', dataIndex: 'nodeType' },
      { title: '样本数', dataIndex: 'sampleCount', width: 90 },
      { title: '失败数', dataIndex: 'failureCount', width: 90 },
      { title: '队列 P95', width: 100, render: (_: unknown, tool) => `${tool.queueWait.p95Ms.toFixed(2)} 毫秒` },
      { title: '执行 P95', width: 110, render: (_: unknown, tool) => `${tool.pluginExecute.p95Ms.toFixed(2)} 毫秒` },
      { title: '总耗时 P95', width: 100, render: (_: unknown, tool) => `${tool.total.p95Ms.toFixed(2)} 毫秒` }
    ]} /> }} columns={[
      { title: '插件', dataIndex: 'pluginId' },
      { title: '样本数', width: 90, render: (_: unknown, row: PluginWorkerPerformanceProfile) => `${row.successCount}/${row.sampleCount}` },
      { title: '队列 P95', width: 100, render: (_: unknown, row: PluginWorkerPerformanceProfile) => `${row.queueWait.p95Ms.toFixed(2)} 毫秒` },
      { title: '执行 P95', width: 110, render: (_: unknown, row: PluginWorkerPerformanceProfile) => `${row.pluginExecute.p95Ms.toFixed(2)} 毫秒` },
      { title: 'IPC P95', width: 100, render: (_: unknown, row: PluginWorkerPerformanceProfile) => `${row.ipcOverhead.p95Ms.toFixed(2)} 毫秒` },
      { title: '总耗时 P95 / P99', width: 150, render: (_: unknown, row: PluginWorkerPerformanceProfile) => `${row.total.p95Ms.toFixed(2)} / ${row.total.p99Ms.toFixed(2)} 毫秒` },
      { title: '主要阶段', width: 150, dataIndex: 'dominantStage' },
      { title: '自适应进程池', width: 130, render: (_: unknown, row: PluginWorkerPerformanceProfile) => <Tag color={!row.recommendationReady ? 'default' : row.recommendedPoolSize > row.poolSize ? 'orange' : row.recommendedPoolSize < row.poolSize ? 'blue' : 'green'}>{row.recommendationReady ? `${row.poolSize} → ${row.recommendedPoolSize}` : `正在收集 ${row.sampleCount} 个样本`}</Tag> },
      { title: '建议', render: (_: unknown, row: PluginWorkerPerformanceProfile) => <Typography.Text type="secondary">{row.recommendation}</Typography.Text> },
      { title: '操作', width: 90, render: (_: unknown, row: PluginWorkerPerformanceProfile) => <Popconfirm
        title="重置性能统计"
        description="该插件的样本数与 P95/P99 基线会被清空，自适应进程池建议需要重新积累样本。"
        okText="重置" cancelText="取消"
        onConfirm={() => resetPerformance(row.pluginId)}>
        <Button size="small" loading={busy}>重置</Button>
      </Popconfirm> }
    ]} />


    <Divider titlePlacement="left">性能基准测试与回归门禁</Divider>
    <Alert type="info" showIcon style={{ marginBottom: 10 }} title="基准测试使用临时进程池" description="同一数据集和已完成的验证工作流将分别在临时的 1/2/4 个工作进程中回放。不会修改当前插件配置、已发布配方或生产依赖来源记录。" />
    <Space wrap style={{ marginBottom: 10 }}>
      <Select style={{ width: 220 }} placeholder="选择数据集" value={benchmarkDatasetId} onChange={chooseBenchmarkDataset} options={datasets.map(x => ({ value: x.id, label: `${x.name} (${x.itemCount})` }))} />
      <Select style={{ width: 250 }} placeholder="选择已完成的验证运行" value={benchmarkValidationRunId} onChange={setBenchmarkValidationRunId} options={validationRuns.map(x => ({ value: x.runId, label: `${x.runId.slice(0, 16)}… · ${x.workflowHash.slice(0, 8)}` }))} />
      <Select style={{ width: 220 }} placeholder="选择 WorkerProcess 插件" value={benchmarkPluginId} onChange={setBenchmarkPluginId} options={runtime.filter(x => x.loaded && x.isolationMode === 'WorkerProcess').map(x => ({ value: x.id, label: `${x.name} ${x.version}` }))} />
      <Space.Compact>
        <Space.Addon>样本数</Space.Addon>
        <InputNumber min={1} max={1000} value={benchmarkItems} onChange={(value) => setBenchmarkItems(value ?? 50)} />
      </Space.Compact>
      <Select allowClear style={{ width: 260 }} placeholder="可选：选择基线基准测试" value={benchmarkBaselineRunId} onChange={setBenchmarkBaselineRunId} options={benchmarks.filter(x => x.status === 'Completed' && (!benchmarkPluginId || x.pluginId === benchmarkPluginId) && (!benchmarkDatasetId || x.datasetId === benchmarkDatasetId)).map(x => ({ value: x.runId, label: `${x.pluginVersion} · ${x.runId.slice(0, 12)}…` }))} />
      <Button type="primary" loading={busy} onClick={startBenchmark}>运行进程池 1 / 2 / 4 对比</Button>
    </Space>
    <Table size="small" pagination={{ pageSize: 8 }} rowKey="runId" dataSource={benchmarks} expandable={{ expandedRowRender: (row) => <Table size="small" pagination={false} rowKey="poolSize" dataSource={row.results ?? []} columns={[
      { title: '进程池', dataIndex: 'poolSize', width: 70 },
      { title: '吞吐量', render: (_: unknown, x) => `${x.throughputPerSecond.toFixed(2)} 项/秒` },
      { title: '工作流 P95 / P99', render: (_: unknown, x) => `${x.workflowDuration.p95Ms.toFixed(2)} / ${x.workflowDuration.p99Ms.toFixed(2)} 毫秒` },
      { title: '插件执行 P95', render: (_: unknown, x) => `${x.workerPerformance.pluginExecute.p95Ms.toFixed(2)} 毫秒` },
      { title: '队列 P95', render: (_: unknown, x) => `${x.workerPerformance.queueWait.p95Ms.toFixed(2)} 毫秒` },
      { title: '内存', render: (_: unknown, x) => `${(x.observedWorkingSetBytes / 1024 / 1024).toFixed(1)} MB` },
      { title: '失败数', render: (_: unknown, x) => `${x.failureCount}/${x.itemCount}` }
    ]} /> }} columns={[
      { title: '插件', render: (_: unknown, row: PluginBenchmarkRun) => <><b>{row.pluginId}</b><br/><Typography.Text type="secondary">v{row.pluginVersion}</Typography.Text></> },
      { title: '数据集 / 工作流', render: (_: unknown, row: PluginBenchmarkRun) => <><code>{row.datasetId}</code><br/><code>{row.workflowHash.slice(0, 10)}…</code></> },
      { title: '状态', width: 120, render: (_: unknown, row: PluginBenchmarkRun) => <Tag color={row.status === 'Completed' ? 'green' : row.status === 'Failed' ? 'red' : row.status === 'Cancelled' ? 'default' : 'blue'}>{localizeStatus(row.status)}</Tag> },
      { title: '建议进程池', width: 110, render: (_: unknown, row: PluginBenchmarkRun) => row.recommendation ? <Tag color="blue">{row.recommendation.recommendedPoolSize} 个工作进程</Tag> : '—' },
      { title: '回归门禁', width: 130, render: (_: unknown, row: PluginBenchmarkRun) => row.regressionGate ? <Tag color={row.regressionGate.status === 'PASS' ? 'green' : row.regressionGate.status === 'FAIL' ? 'red' : 'default'}>{{ PASS: '通过', FAIL: '失败' }[row.regressionGate.status] ?? row.regressionGate.status}</Tag> : '—' },
      { title: '建议 / 原因', render: (_: unknown, row: PluginBenchmarkRun) => <Typography.Text type={row.regressionGate?.status === 'FAIL' ? 'danger' : 'secondary'}>{row.regressionGate?.reasons?.length ? row.regressionGate.reasons.join(' ') : row.recommendation?.reason ?? row.error ?? '基准测试运行中…'}</Typography.Text> },
      { title: '操作', width: 170, render: (_: unknown, row: PluginBenchmarkRun) => <Space>{row.status === 'Running' ? <Button size="small" danger loading={busy} onClick={() => cancelBenchmark(row.runId)}>取消</Button> : row.status === 'Completed' ? <Button size="small" loading={busy} onClick={() => downloadCiSpec(row.runId)}>CI 规范</Button> : null}</Space> }
    ]} />

    <div className="modal-actions"><Button onClick={() => refresh()}>刷新</Button><Button onClick={onCatalogRefresh}>刷新节点目录</Button></div>
  </Modal>;
}
