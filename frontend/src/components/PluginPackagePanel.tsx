import { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Divider, InputNumber, message, Modal, Popconfirm, Select, Space, Table, Tag, Typography, Upload } from 'antd';
import type { UploadFile } from 'antd/es/upload/interface';
import type { ContractDto, PluginBenchmarkRun, PluginLoadInfo, PluginPackagePreflightResult, PluginPackageVersionInfo, PluginWorkerPerformanceProfile, PluginWorkerStatus, TrustedPluginPublisher, ValidationDatasetSummary, ValidationRunRecord } from '../domain/types';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { APP_VERSION } from '../domain/version';
import { apiFetch, apiJson, readJsonResponse, NO_TIMEOUT } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { plugins, validation } from '../services/endpoints';
import { useSecurityAccount } from '../services/security';
import DataErrorAlert from './DataErrorAlert';
import PanelTable from './PanelTable';

type PluginSdkInfo = ContractDto<'PluginSdkInfo'>;
type PluginRescanResult = ContractDto<'PluginRescanResult'>;
type PluginPackageInstallResult = ContractDto<'PluginPackageInstallResult'>;
type PluginPackageSelectionResult = ContractDto<'PluginPackageSelectionResult'>;

type Props = { open: boolean; onClose: () => void; onCatalogRefresh: () => Promise<void> };

export default function PluginPackagePanel({ open, onClose, onCatalogRefresh }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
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
    const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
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
      const read = async <T,>(response: Response, errorLabel: string): Promise<T | undefined> => {
        try {
          return await readJsonResponse<T>(response, { errorLabel });
        } catch (error) {
          failures.push(error instanceof Error ? error.message : errorLabel);
          return undefined;
        }
      };
      const runtimeData = await read<PluginLoadInfo[]>(runtimeResponse, text('插件运行时读取失败', 'Failed to read plugin runtime'));
      const sdkData = sdkResponse && sdkResponse.ok
        ? await readJsonResponse<PluginSdkInfo>(sdkResponse, { errorLabel: text('插件 SDK 信息读取失败', 'Failed to read plugin SDK info') }).catch(() => undefined)
        : undefined;
      const packageData = await read<PluginPackageVersionInfo[]>(packageResponse, text('已安装版本读取失败', 'Failed to read installed versions'));
      const publisherData = await read<TrustedPluginPublisher[]>(publisherResponse, text('受信任发布者读取失败', 'Failed to read trusted publishers'));
      const workerData = await read<PluginWorkerStatus[]>(workerResponse, text('进程池状态读取失败', 'Failed to read worker pool status'));
      const performanceData = await read<PluginWorkerPerformanceProfile[]>(performanceResponse, text('性能统计读取失败', 'Failed to read performance statistics'));
      const benchmarkData = await read<PluginBenchmarkRun[]>(benchmarkResponse, text('基准测试读取失败', 'Failed to read benchmarks'));
      const datasetData = await read<ValidationDatasetSummary[]>(datasetResponse, text('验证数据集读取失败', 'Failed to read validation datasets'));
      if (runtimeData) setRuntime(runtimeData);
      if (sdkData && typeof sdkData.apiVersion === 'number') setSdkInfo(sdkData);
      if (packageData) setPackages(packageData);
      if (publisherData) setPublishers(publisherData);
      if (workerData) setWorkers(workerData);
      if (performanceData) setPerformance(performanceData);
      if (benchmarkData) setBenchmarks(benchmarkData);
      if (datasetData) setDatasets(datasetData);
      setLoadError(failures.length > 0 ? failures.join(text('；', '; ')) : undefined);
    } catch (error) {
      setLoadError(error instanceof Error ? text(`读取插件包数据失败：${error.message}`, `Failed to read plugin package data: ${error.message}`) : text('读取插件包数据失败：网络请求未完成', 'Failed to read plugin package data: the network request did not complete'));
    }
  }, [lang]);

  useEffect(() => { if (open) void refresh(); }, [open, refresh]);

  const submitPackage = async (mode: 'preflight' | 'install') => {
    const native = packageFile?.originFileObj;
    if (!native) return messageApi.warning(text('请先选择 .vspkg 插件包文件', 'Select a .vspkg plugin package file first'));
    setBusy(true);
    try {
      const form = new FormData(); form.append('file', native, native.name);
      // 安装要上传并解压整个 .vspkg，时长由包体积决定。
      const body = await apiJson<PluginPackagePreflightResult | PluginPackageInstallResult>(plugins.install(mode), {
        method: 'POST', body: form, timeoutMs: NO_TIMEOUT,
        errorLabel: mode === 'preflight' ? text('插件包预检失败', 'Plugin package preflight failed') : text('插件包安装失败', 'Plugin package installation failed')
      });
      if (mode === 'preflight') {
        const result = body as PluginPackagePreflightResult;
        setPreflight(result);
        messageApi.success(result.valid ? text('插件包预检通过', 'Plugin package preflight passed') : text('插件包预检未通过', 'Plugin package preflight did not pass'));
      } else {
        const result = body as PluginPackageInstallResult;
        setPreflight(undefined);
        messageApi.success(result.message ?? text('插件包安装成功', 'Plugin package installed'));
        await refresh();
        await onCatalogRefresh();
      }
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('插件包操作失败', 'Plugin package operation failed')); }
    finally { setBusy(false); }
  };

  const selectVersion = async (id: string, version: string) => {
    setBusy(true);
    try {
      const body = await apiJson<PluginPackageSelectionResult>(plugins.selectVersion(id, version), {
        method: 'POST', errorLabel: text('选择版本失败', 'Failed to select version')
      });
      messageApi.success(body.message ?? text('已选择版本', 'Version selected')); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('选择版本失败', 'Failed to select version')); }
    finally { setBusy(false); }
  };

  const rollback = async (id: string) => {
    setBusy(true);
    try {
      const body = await apiJson<PluginPackageSelectionResult>(plugins.packageRollback(id), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ targetVersion: null }),
        errorLabel: text('回滚失败', 'Rollback failed')
      });
      messageApi.success(body.message ?? text('已提交回滚操作', 'Rollback submitted')); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('回滚失败', 'Rollback failed')); }
    finally { setBusy(false); }
  };

  const removeVersion = async (id: string, version: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.packageVersion(id, version), { method: 'DELETE' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('移除失败', 'Failed to remove')));
      messageApi.success(text('已移除已安装版本', 'Installed version removed')); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('移除失败', 'Failed to remove')); }
    finally { setBusy(false); }
  };

  const trustPublisher = async () => {
    const native = publisherFile?.originFileObj;
    if (!native) return messageApi.warning(text('请先选择发布者证书', 'Select a publisher certificate first'));
    setBusy(true);
    try {
      const form = new FormData(); form.append('file', native, native.name);
      const response = await apiFetch(plugins.publisherTrust, { method: 'POST', body: form });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('信任发布者失败', 'Failed to trust publisher')));
      messageApi.success(text('已信任该发布者', 'Publisher trusted')); setPublisherFile(undefined); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('信任发布者失败', 'Failed to trust publisher')); }
    finally { setBusy(false); }
  };

  const untrustPublisher = async (thumbprint: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.publisherByThumbprint(thumbprint), { method: 'DELETE' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('移除发布者失败', 'Failed to remove publisher')));
      messageApi.success(text('已从信任库移除发布者', 'Publisher removed from the trust store')); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('移除发布者失败', 'Failed to remove publisher')); }
    finally { setBusy(false); }
  };

  const restartWorker = async (pluginId: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.workerRestart(pluginId), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('工作进程重启失败', 'Worker restart failed')));
      messageApi.success(text(`插件 ${pluginId} 的工作进程已重启`, `Worker for plugin ${pluginId} restarted`)); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('工作进程重启失败', 'Worker restart failed')); }
    finally { setBusy(false); }
  };

  const rescanPlugins = async () => {
    setBusy(true);
    try {
      const result = await apiJson<PluginRescanResult>(plugins.rescan, { method: 'POST', errorLabel: text('插件目录重扫失败', 'Plugin catalog rescan failed') });
      messageApi.success(text(`插件目录重扫完成：新加载 ${result.loadedNow} 个插件，当前共 ${result.plugins.length} 个（需重启 ${result.restartRequired} 个）`, `Plugin catalog rescan complete: ${result.loadedNow} newly loaded, ${result.plugins.length} total (${result.restartRequired} require restart)`));
      await refresh();
      await onCatalogRefresh();
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('插件目录重扫失败', 'Plugin catalog rescan failed'));
    } finally {
      setBusy(false);
    }
  };

  const resetPerformance = async (pluginId: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.workerPerformanceReset(pluginId), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('重置性能统计失败', 'Failed to reset performance statistics')));
      messageApi.success(text(`已重置插件 ${pluginId} 的性能统计窗口`, `Performance statistics window for plugin ${pluginId} reset`)); await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('重置性能统计失败', 'Failed to reset performance statistics')); }
    finally { setBusy(false); }
  };


  const chooseBenchmarkDataset = async (datasetId?: string) => {
    setBenchmarkDatasetId(datasetId);
    setBenchmarkValidationRunId(undefined);
    setValidationRuns([]);
    if (!datasetId) return;
    try {
      const runs = await apiJson<ValidationRunRecord[]>(validation.datasetRuns(datasetId), { errorLabel: text('读取验证记录失败', 'Failed to read validation runs') });
      setValidationRuns(runs.filter(x => x.status === 'Completed'));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('读取验证记录失败', 'Failed to read validation runs'));
    }
  };

  const startBenchmark = async () => {
    if (!benchmarkDatasetId || !benchmarkValidationRunId || !benchmarkPluginId) return messageApi.warning(text('请选择数据集、已完成的验证运行和 WorkerProcess 插件', 'Select a dataset, a completed validation run, and a WorkerProcess plugin'));
    setBusy(true);
    try {
      const body = await apiJson<PluginBenchmarkRun>(plugins.benchmarks, {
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
        }),
        errorLabel: text('启动基准测试失败', 'Failed to start benchmark')
      });
      messageApi.success(text(`基准测试 ${body.runId} 已启动`, `Benchmark ${body.runId} started`));
      await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('启动基准测试失败', 'Failed to start benchmark')); }
    finally { setBusy(false); }
  };

  const cancelBenchmark = async (runId: string) => {
    setBusy(true);
    try {
      const response = await apiFetch(plugins.benchmarkCancel(runId), { method: 'POST' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('取消基准测试失败', 'Failed to cancel benchmark')));
      messageApi.success(text('已请求取消基准测试', 'Benchmark cancellation requested'));
      await refresh();
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('取消基准测试失败', 'Failed to cancel benchmark')); }
    finally { setBusy(false); }
  };

  const downloadCiSpec = async (runId: string) => {
    setBusy(true);
    try {
      const specText = JSON.stringify(await apiJson<unknown>(plugins.benchmarkCiSpec(runId), { errorLabel: text('CI 规范导出失败', 'Failed to export CI spec') }), null, 2);
      const blob = new Blob([specText], { type: 'application/json' });
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement('a');
      anchor.href = url; anchor.download = `${runId}-ci-spec.json`; document.body.appendChild(anchor); anchor.click(); anchor.remove();
      URL.revokeObjectURL(url);
      messageApi.success(text('便携式 CI 基准测试规范已导出', 'Portable CI benchmark spec exported'));
    } catch (error) { messageApi.error(error instanceof Error ? error.message : text('CI 规范导出失败', 'Failed to export CI spec')); }
    finally { setBusy(false); }
  };

  return <Modal open={open} title={text(`插件包管理器 · V${APP_VERSION}`, `Plugin package manager · V${APP_VERSION}`)} width="min(1280px, calc(100vw - 32px))" footer={null} onCancel={onClose}>
    {contextHolder}
    <DataErrorAlert scope={text('插件包数据', 'Plugin package data')} error={loadError} onRetry={() => void refresh()} />
    <Alert type="info" showIcon title={text('签名插件包与 CI 性能回归门禁', 'Signed plugin packages and CI performance regression gates')} description={text('保留可重复的进程池 1/2/4 基准测试，并增加便携式基线 CI 规范和无界面运行器。导出已完成的基线并提交规范，GitHub Actions/Jenkins 会在 P95/P99、吞吐量、内存或失败率超出预算时使构建失败。', 'Keep repeatable 1/2/4 worker pool benchmarks, and add portable baseline CI specs and a headless runner. Export a completed baseline and commit the spec; GitHub Actions/Jenkins fail the build when P95/P99, throughput, memory, or failure rate exceeds budget.')} />

    <Divider titlePlacement="left">{text('安装插件包', 'Install plugin package')}</Divider>
    {!canAdmin && (
      <Alert
        type="info"
        showIcon
        style={{ marginBottom: 10 }}
        title={text('当前角色仅支持预检、进程池重启、性能分析与基准测试', 'The current role only supports preflight, worker pool restart, performance analysis, and benchmarks')}
        description={text('安装、切换生效版本、回滚、移除插件包以及信任/移除发布者证书需要管理员（Administrator）权限。', 'Installing, switching the active version, rolling back, removing plugin packages, and trusting/removing publisher certificates require Administrator permission.')}
      />
    )}
    <Space wrap>
      <Upload accept=".vspkg,.zip" maxCount={1} fileList={packageFile ? [packageFile] : []} beforeUpload={() => false} onChange={(info) => { setPackageFile(info.fileList.at(-1)); setPreflight(undefined); }} onRemove={() => { setPackageFile(undefined); setPreflight(undefined); return true; }}>
        <Button>{text('选择 .vspkg 文件', 'Select .vspkg file')}</Button>
      </Upload>
      <Button loading={busy} disabled={!packageFile} onClick={() => submitPackage('preflight')}>{text('预检', 'Preflight')}</Button>
      <Button type="primary" loading={busy} disabled={!canAdmin || !packageFile || (preflight ? !preflight.valid : false)} onClick={() => submitPackage('install')}>{text('安装', 'Install')}</Button>
    </Space>
    {preflight && <Alert style={{ marginTop: 10 }} type={preflight.valid ? (preflight.publisherTrusted ? 'success' : 'warning') : 'error'} showIcon
      title={`${preflight.id ?? text('插件包', 'plugin package')} ${preflight.version ?? ''} · ${preflight.signed ? (preflight.signatureValid ? text('签名有效', 'signature valid') : text('签名无效', 'invalid signature')) : text('未签名', 'unsigned')}`}
      description={<div><div>{text('发布者：', 'Publisher: ')}{preflight.publisherSubject ?? '—'} {preflight.publisherTrusted ? text('（可信）', '(trusted)') : text('（不可信）', '(untrusted)')}</div><div>{text('内容 SHA-256：', 'Content SHA-256: ')}<code>{preflight.contentSha256 || '—'}</code></div>{preflight.warnings?.map((x) => <div key={x}>{x}</div>)}</div>} />}

    <Divider titlePlacement="left">{text('已安装版本', 'Installed versions')}</Divider>
    <PanelTable emptyText={text('还没有安装任何插件包。先在上方选择 .vspkg 预检并安装。', 'No plugin packages installed yet. Select a .vspkg above to preflight and install.')} rowKey={(x) => `${x.id}@${x.version}`} dataSource={packages} columns={[
      { title: text('插件', 'Plugin'), render: (_: unknown, row: PluginPackageVersionInfo) => <><b>{row.name}</b><br/><code>{row.id}</code></> },
      { title: text('版本', 'Version'), dataIndex: 'version', width: 100 },
      { title: text('状态', 'Status'), width: 160, render: (_: unknown, row: PluginPackageVersionInfo) => <Space wrap>{row.active && <Tag color="green">{text('生效中', 'Active')}</Tag>}{row.pending && <Tag color="orange">{text('待启用', 'Pending activation')}</Tag>}{!row.active && !row.pending && <Tag>{text('已安装', 'Installed')}</Tag>}{row.restartRequired && <Tag color="volcano">{text('需重启', 'Restart required')}</Tag>}</Space> },
      { title: text('发布者', 'Publisher'), render: (_: unknown, row: PluginPackageVersionInfo) => <div>{row.publisherSubject ?? text('未签名', 'Unsigned')}<br/><Tag color={row.publisherTrusted ? 'green' : 'default'}>{row.publisherTrusted ? text('可信', 'Trusted') : text('不可信', 'Untrusted')}</Tag></div> },
      { title: text('插件包 SHA', 'Package SHA'), render: (_: unknown, row: PluginPackageVersionInfo) => <code>{row.packageSha256.slice(0, 12)}…</code> },
      { title: text('操作', 'Actions'), width: 260, render: (_: unknown, row: PluginPackageVersionInfo) => <Space>
        <Button size="small" disabled={!canAdmin || row.active} onClick={() => selectVersion(row.id, row.version)}>{text('选择', 'Select')}</Button>
        <Popconfirm title={text('回滚插件版本', 'Roll back plugin version')} description={text(`将 ${row.id} 切回其他已安装版本，正在使用该插件的流程需要重启后生效。`, `Switch ${row.id} back to another installed version; workflows using this plugin take effect after a restart.`)} okText={text('回滚', 'Roll back')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }} onConfirm={() => rollback(row.id)}>
          <Button size="small" disabled={!canAdmin || !row.active}>{text('回滚', 'Roll back')}</Button>
        </Popconfirm>
        <Popconfirm title={text('移除已安装版本', 'Remove installed version')} description={text(`从磁盘移除 ${row.id} V${row.version}。该操作不可撤销，需要重新安装才能恢复。`, `Remove ${row.id} V${row.version} from disk. This cannot be undone and requires reinstalling to restore.`)} okText={text('移除', 'Remove')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }} onConfirm={() => removeVersion(row.id, row.version)}>
          <Button size="small" danger disabled={!canAdmin || row.active || row.pending}>{text('移除', 'Remove')}</Button>
        </Popconfirm>
      </Space> }
    ]} />

    <Divider titlePlacement="left">{text('受信任的发布者', 'Trusted publishers')}</Divider>
    <Space wrap style={{ marginBottom: 8 }}>
      <Upload accept=".cer,.crt" maxCount={1} fileList={publisherFile ? [publisherFile] : []} beforeUpload={() => false} onChange={(info) => setPublisherFile(info.fileList.at(-1))} onRemove={() => { setPublisherFile(undefined); return true; }}><Button disabled={!canAdmin}>{text('选择证书', 'Select certificate')}</Button></Upload>
      <Button type="primary" loading={busy} disabled={!canAdmin || !publisherFile} onClick={trustPublisher}>{text('信任发布者', 'Trust publisher')}</Button>
    </Space>
    <PanelTable emptyText={text('尚未信任任何发布者；未签名插件包会在预检时提示警告。', 'No trusted publishers yet; unsigned plugin packages raise a warning during preflight.')} rowKey="thumbprint" dataSource={publishers} columns={[
      { title: text('发布者', 'Publisher'), render: (_: unknown, row: TrustedPluginPublisher) => <><b>{row.displayName ?? row.subject}</b><br/><Typography.Text type="secondary">{row.subject}</Typography.Text></> },
      { title: text('证书指纹', 'Certificate thumbprint'), render: (_: unknown, row: TrustedPluginPublisher) => <code>{row.thumbprint}</code> },
      { title: text('有效期', 'Validity'), render: (_: unknown, row: TrustedPluginPublisher) => `${row.notBefore?.slice(0,10) ?? '—'} → ${row.notAfter?.slice(0,10) ?? '—'}` },
      { title: text('操作', 'Actions'), width: 100, render: (_: unknown, row: TrustedPluginPublisher) => <Popconfirm
        title={text('移除受信任发布者', 'Remove trusted publisher')}
        description={text(`移除后，由 ${row.displayName ?? row.subject} 签名的插件包将不再被信任，后续安装需要重新选择证书。`, `After removal, plugin packages signed by ${row.displayName ?? row.subject} are no longer trusted; later installs must select the certificate again.`)}
        okText={text('移除', 'Remove')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }}
        onConfirm={() => untrustPublisher(row.thumbprint)}>
        <Button danger size="small" disabled={!canAdmin}>{text('移除', 'Remove')}</Button>
      </Popconfirm> }
    ]} />

    <Divider titlePlacement="left">{text('运行时注册表', 'Runtime registry')}</Divider>
    <Space wrap style={{ marginBottom: 8 }}>
      {canEngineer && (
        <Button size="small" loading={busy} onClick={() => void rescanPlugins()}>
          {text('重新扫描插件目录', 'Rescan plugin catalog')}
        </Button>
      )}
      {sdkInfo && (
        <Typography.Text type="secondary">
          SDK v{sdkInfo.apiVersion} · {text('清单 Schema', 'Manifest schema')} v{sdkInfo.packageManifestSchemaVersion} · {text('支持隔离模式：', 'Supported isolation modes: ')}{sdkInfo.supportedIsolationModes.join(' / ')} · {text('生命周期：', 'Lifetimes: ')}{sdkInfo.supportedLifetimes.join(' / ')}
        </Typography.Text>
      )}
    </Space>
    {sdkInfo?.isolationBoundary && (
      <Alert type="info" showIcon style={{ marginBottom: 8 }} title={text('插件隔离边界说明', 'Plugin isolation boundary notes')} description={sdkInfo.isolationBoundary} />
    )}
    <PanelTable emptyText={text('运行时没有加载任何插件。', 'No plugins loaded at runtime.')} rowKey={(p) => `${p.id}-${p.assemblyPath}`} dataSource={runtime} columns={[
      { title: text('状态', 'Status'), width: 150, render: (_: unknown, row: PluginLoadInfo) => <Space wrap><Tag color={row.loaded ? 'green' : 'red'}>{row.loaded ? text('已加载', 'Loaded') : text('失败', 'Failed')}</Tag>{row.restartRequired && <Tag color="orange">{text('需要重启', 'Restart required')}</Tag>}</Space> },
      { title: text('插件', 'Plugin'), render: (_: unknown, row: PluginLoadInfo) => <><b>{row.name}</b> <code>{row.id}</code></> },
      { title: text('版本', 'Version'), dataIndex: 'version', width: 100 },
      { title: text('工具数', 'Tools'), dataIndex: 'nodeCount', width: 70 },
      { title: text('隔离模式', 'Isolation mode'), width: 220, render: (_: unknown, row: PluginLoadInfo) => <Space wrap><Tag color={row.isolationMode === 'WorkerProcess' ? 'blue' : 'default'}>{row.isolationMode === 'WorkerProcess' ? text('独立进程', 'Separate process') : text('进程内', 'In-process')}</Tag>{row.workerPoolSize ? <Tag>{text(`进程池 ${row.workerPoolSize}`, `Pool ${row.workerPoolSize}`)}</Tag> : null}</Space> },
      { title: text('程序集', 'Assembly'), render: (_: unknown, row: PluginLoadInfo) => row.error ? <Typography.Text type="danger">{row.error}</Typography.Text> : <code>{row.assemblyPath}</code> }
    ]} />
    <Divider titlePlacement="left">{text('插件工作进程池', 'Plugin worker pools')}</Divider>
    <Table size="small" pagination={false} rowKey="pluginId" dataSource={workers} expandable={{ expandedRowRender: (row) => <Table size="small" pagination={false} rowKey="workerIndex" dataSource={row.workers ?? []} columns={[
      { title: '#', dataIndex: 'workerIndex', width: 50 },
      { title: text('状态', 'Status'), render: (_: unknown, worker) => <Space><Tag color={worker.state === 'Running' ? 'green' : worker.circuitOpen ? 'red' : 'default'}>{worker.state === 'Running' ? text('运行中', 'Running') : localizeStatus(worker.state)}</Tag>{worker.busy ? <Tag color="blue">{text('忙碌', 'Busy')}</Tag> : null}</Space> },
      { title: text('进程 ID', 'Process ID'), dataIndex: 'processId', width: 90, render: (value?: number) => value ?? '—' },
      { title: text('重启次数', 'Restarts'), dataIndex: 'restartCount', width: 90 },
      { title: text('工作集', 'Working set'), render: (_: unknown, worker) => worker.workingSetBytes ? `${(worker.workingSetBytes / 1024 / 1024).toFixed(1)} MB` : '—' },
      { title: text('最近错误', 'Last error'), render: (_: unknown, worker) => worker.lastError ? <Typography.Text type="danger">{worker.lastError}</Typography.Text> : '—' }
    ]} /> }} columns={[
      { title: text('插件', 'Plugin'), dataIndex: 'pluginId' },
      { title: text('状态', 'Status'), width: 120, render: (_: unknown, row: PluginWorkerStatus) => <Tag color={row.state === 'Running' ? 'green' : row.circuitOpen ? 'red' : 'default'}>{row.state === 'Running' ? text('运行中', 'Running') : localizeStatus(row.state)}</Tag> },
      { title: text('进程池', 'Pool'), width: 110, render: (_: unknown, row: PluginWorkerStatus) => text(`${row.runningWorkers}/${row.poolSize} 个运行中`, `${row.runningWorkers}/${row.poolSize} running`) },
      { title: text('忙碌数', 'Busy count'), width: 70, dataIndex: 'busyWorkers' },
      { title: text('请求数', 'Requests'), width: 90, dataIndex: 'requestCount' },
      { title: text('图像传输', 'Image transport'), width: 230, render: (_: unknown, row: PluginWorkerStatus) => <><div>{row.imageTransport}</div><Typography.Text type="secondary">{text(`阈值 ${(row.sharedMemoryThresholdBytes / 1024).toFixed(0)} KB · 共享传输 ${row.sharedMemoryTransfers} 次`, `Threshold ${(row.sharedMemoryThresholdBytes / 1024).toFixed(0)} KB · ${row.sharedMemoryTransfers} shared transfers`)}</Typography.Text></> },
      { title: text('工作集', 'Working set'), width: 120, render: (_: unknown, row: PluginWorkerStatus) => row.workingSetBytes ? `${(row.workingSetBytes / 1024 / 1024).toFixed(1)} MB` : '—' },
      { title: text('最近错误', 'Last error'), render: (_: unknown, row: PluginWorkerStatus) => row.lastError ? <Typography.Text type="danger">{row.lastError}</Typography.Text> : '—' },
      { title: text('操作', 'Actions'), width: 100, render: (_: unknown, row: PluginWorkerStatus) => <Popconfirm
        title={text('重启插件工作进程池', 'Restart plugin worker pool')}
        description={text('正在执行的插件调用会被中断，产线流程可能出现该节点的失败结果。', 'In-flight plugin calls are interrupted; production workflows may report a failed result for that node.')}
        okText={text('重启', 'Restart')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }}
        onConfirm={() => restartWorker(row.pluginId)}>
        <Button size="small" loading={busy}>{text('重启进程池', 'Restart pool')}</Button>
      </Popconfirm> }
    ]} />

    <Divider titlePlacement="left">{text('工作进程性能分析', 'Worker performance analysis')}</Divider>
    <Table size="small" pagination={false} rowKey="pluginId" dataSource={performance} expandable={{ expandedRowRender: (row) => <Table size="small" pagination={false} rowKey="nodeType" dataSource={row.tools ?? []} columns={[
      { title: text('工具', 'Tool'), dataIndex: 'nodeType' },
      { title: text('样本数', 'Samples'), dataIndex: 'sampleCount', width: 90 },
      { title: text('失败数', 'Failures'), dataIndex: 'failureCount', width: 90 },
      { title: text('队列 P95', 'Queue P95'), width: 100, render: (_: unknown, tool) => text(`${tool.queueWait.p95Ms.toFixed(2)} 毫秒`, `${tool.queueWait.p95Ms.toFixed(2)} ms`) },
      { title: text('执行 P95', 'Execute P95'), width: 110, render: (_: unknown, tool) => text(`${tool.pluginExecute.p95Ms.toFixed(2)} 毫秒`, `${tool.pluginExecute.p95Ms.toFixed(2)} ms`) },
      { title: text('总耗时 P95', 'Total P95'), width: 100, render: (_: unknown, tool) => text(`${tool.total.p95Ms.toFixed(2)} 毫秒`, `${tool.total.p95Ms.toFixed(2)} ms`) }
    ]} /> }} columns={[
      { title: text('插件', 'Plugin'), dataIndex: 'pluginId' },
      { title: text('样本数', 'Samples'), width: 90, render: (_: unknown, row: PluginWorkerPerformanceProfile) => `${row.successCount}/${row.sampleCount}` },
      { title: text('队列 P95', 'Queue P95'), width: 100, render: (_: unknown, row: PluginWorkerPerformanceProfile) => text(`${row.queueWait.p95Ms.toFixed(2)} 毫秒`, `${row.queueWait.p95Ms.toFixed(2)} ms`) },
      { title: text('执行 P95', 'Execute P95'), width: 110, render: (_: unknown, row: PluginWorkerPerformanceProfile) => text(`${row.pluginExecute.p95Ms.toFixed(2)} 毫秒`, `${row.pluginExecute.p95Ms.toFixed(2)} ms`) },
      { title: 'IPC P95', width: 100, render: (_: unknown, row: PluginWorkerPerformanceProfile) => text(`${row.ipcOverhead.p95Ms.toFixed(2)} 毫秒`, `${row.ipcOverhead.p95Ms.toFixed(2)} ms`) },
      { title: text('总耗时 P95 / P99', 'Total P95 / P99'), width: 150, render: (_: unknown, row: PluginWorkerPerformanceProfile) => text(`${row.total.p95Ms.toFixed(2)} / ${row.total.p99Ms.toFixed(2)} 毫秒`, `${row.total.p95Ms.toFixed(2)} / ${row.total.p99Ms.toFixed(2)} ms`) },
      { title: text('主要阶段', 'Dominant stage'), width: 150, dataIndex: 'dominantStage' },
      { title: text('自适应进程池', 'Adaptive pool'), width: 130, render: (_: unknown, row: PluginWorkerPerformanceProfile) => <Tag color={!row.recommendationReady ? 'default' : row.recommendedPoolSize > row.poolSize ? 'orange' : row.recommendedPoolSize < row.poolSize ? 'blue' : 'green'}>{row.recommendationReady ? `${row.poolSize} → ${row.recommendedPoolSize}` : text(`正在收集 ${row.sampleCount} 个样本`, `Collecting ${row.sampleCount} samples`)}</Tag> },
      { title: text('建议', 'Recommendation'), render: (_: unknown, row: PluginWorkerPerformanceProfile) => <Typography.Text type="secondary">{row.recommendation}</Typography.Text> },
      { title: text('操作', 'Actions'), width: 90, render: (_: unknown, row: PluginWorkerPerformanceProfile) => <Popconfirm
        title={text('重置性能统计', 'Reset performance statistics')}
        description={text('该插件的样本数与 P95/P99 基线会被清空，自适应进程池建议需要重新积累样本。', 'This plugin\'s sample counts and P95/P99 baselines are cleared; the adaptive pool recommendation must accumulate samples again.')}
        okText={text('重置', 'Reset')} cancelText={text('取消', 'Cancel')}
        onConfirm={() => resetPerformance(row.pluginId)}>
        <Button size="small" loading={busy}>{text('重置', 'Reset')}</Button>
      </Popconfirm> }
    ]} />


    <Divider titlePlacement="left">{text('性能基准测试与回归门禁', 'Performance benchmarks and regression gates')}</Divider>
    <Alert type="info" showIcon style={{ marginBottom: 10 }} title={text('基准测试使用临时进程池', 'Benchmarks use temporary worker pools')} description={text('同一数据集和已完成的验证工作流将分别在临时的 1/2/4 个工作进程中回放。不会修改当前插件配置、已发布配方或生产依赖来源记录。', 'The same dataset and completed validation workflow are replayed on temporary 1/2/4 workers. Current plugin configuration, published recipes, and production dependency source records are not modified.')} />
    <Space wrap style={{ marginBottom: 10 }}>
      <Select style={{ width: 220 }} placeholder={text('选择数据集', 'Select dataset')} value={benchmarkDatasetId} onChange={chooseBenchmarkDataset} options={datasets.map(x => ({ value: x.id, label: `${x.name} (${x.itemCount})` }))} />
      <Select style={{ width: 250 }} placeholder={text('选择已完成的验证运行', 'Select a completed validation run')} value={benchmarkValidationRunId} onChange={setBenchmarkValidationRunId} options={validationRuns.map(x => ({ value: x.runId, label: `${x.runId.slice(0, 16)}… · ${x.workflowHash.slice(0, 8)}` }))} />
      <Select style={{ width: 220 }} placeholder={text('选择 WorkerProcess 插件', 'Select a WorkerProcess plugin')} value={benchmarkPluginId} onChange={setBenchmarkPluginId} options={runtime.filter(x => x.loaded && x.isolationMode === 'WorkerProcess').map(x => ({ value: x.id, label: `${x.name} ${x.version}` }))} />
      <Space.Compact>
        <Space.Addon>{text('样本数', 'Samples')}</Space.Addon>
        <InputNumber min={1} max={1000} value={benchmarkItems} onChange={(value) => setBenchmarkItems(value ?? 50)} />
      </Space.Compact>
      <Select allowClear style={{ width: 260 }} placeholder={text('可选：选择基线基准测试', 'Optional: select a baseline benchmark')} value={benchmarkBaselineRunId} onChange={setBenchmarkBaselineRunId} options={benchmarks.filter(x => x.status === 'Completed' && (!benchmarkPluginId || x.pluginId === benchmarkPluginId) && (!benchmarkDatasetId || x.datasetId === benchmarkDatasetId)).map(x => ({ value: x.runId, label: `${x.pluginVersion} · ${x.runId.slice(0, 12)}…` }))} />
      <Button type="primary" loading={busy} onClick={startBenchmark}>{text('运行进程池 1 / 2 / 4 对比', 'Run 1 / 2 / 4 worker pool comparison')}</Button>
    </Space>
    <Table size="small" pagination={{ pageSize: 8 }} rowKey="runId" dataSource={benchmarks} expandable={{ expandedRowRender: (row) => <Table size="small" pagination={false} rowKey="poolSize" dataSource={row.results ?? []} columns={[
      { title: text('进程池', 'Pool'), dataIndex: 'poolSize', width: 70 },
      { title: text('吞吐量', 'Throughput'), render: (_: unknown, x) => text(`${x.throughputPerSecond.toFixed(2)} 项/秒`, `${x.throughputPerSecond.toFixed(2)} items/s`) },
      { title: text('工作流 P95 / P99', 'Workflow P95 / P99'), render: (_: unknown, x) => text(`${x.workflowDuration.p95Ms.toFixed(2)} / ${x.workflowDuration.p99Ms.toFixed(2)} 毫秒`, `${x.workflowDuration.p95Ms.toFixed(2)} / ${x.workflowDuration.p99Ms.toFixed(2)} ms`) },
      { title: text('插件执行 P95', 'Plugin execute P95'), render: (_: unknown, x) => text(`${x.workerPerformance.pluginExecute.p95Ms.toFixed(2)} 毫秒`, `${x.workerPerformance.pluginExecute.p95Ms.toFixed(2)} ms`) },
      { title: text('队列 P95', 'Queue P95'), render: (_: unknown, x) => text(`${x.workerPerformance.queueWait.p95Ms.toFixed(2)} 毫秒`, `${x.workerPerformance.queueWait.p95Ms.toFixed(2)} ms`) },
      { title: text('内存', 'Memory'), render: (_: unknown, x) => `${(x.observedWorkingSetBytes / 1024 / 1024).toFixed(1)} MB` },
      { title: text('失败数', 'Failures'), render: (_: unknown, x) => `${x.failureCount}/${x.itemCount}` }
    ]} /> }} columns={[
      { title: text('插件', 'Plugin'), render: (_: unknown, row: PluginBenchmarkRun) => <><b>{row.pluginId}</b><br/><Typography.Text type="secondary">v{row.pluginVersion}</Typography.Text></> },
      { title: text('数据集 / 工作流', 'Dataset / workflow'), render: (_: unknown, row: PluginBenchmarkRun) => <><code>{row.datasetId}</code><br/><code>{row.workflowHash.slice(0, 10)}…</code></> },
      { title: text('状态', 'Status'), width: 120, render: (_: unknown, row: PluginBenchmarkRun) => <Tag color={row.status === 'Completed' ? 'green' : row.status === 'Failed' ? 'red' : row.status === 'Cancelled' ? 'default' : 'blue'}>{localizeStatus(row.status)}</Tag> },
      { title: text('建议进程池', 'Recommended pool'), width: 110, render: (_: unknown, row: PluginBenchmarkRun) => row.recommendation ? <Tag color="blue">{text(`${row.recommendation.recommendedPoolSize} 个工作进程`, `${row.recommendation.recommendedPoolSize} workers`)}</Tag> : '—' },
      { title: text('回归门禁', 'Regression gate'), width: 130, render: (_: unknown, row: PluginBenchmarkRun) => row.regressionGate ? <Tag color={row.regressionGate.status === 'PASS' ? 'green' : row.regressionGate.status === 'FAIL' ? 'red' : 'default'}>{{ PASS: text('通过', 'Pass'), FAIL: text('失败', 'Fail') }[row.regressionGate.status] ?? row.regressionGate.status}</Tag> : '—' },
      { title: text('建议 / 原因', 'Recommendation / reason'), render: (_: unknown, row: PluginBenchmarkRun) => <Typography.Text type={row.regressionGate?.status === 'FAIL' ? 'danger' : 'secondary'}>{row.regressionGate?.reasons?.length ? row.regressionGate.reasons.join(' ') : row.recommendation?.reason ?? row.error ?? text('基准测试运行中…', 'Benchmark running…')}</Typography.Text> },
      { title: text('操作', 'Actions'), width: 170, render: (_: unknown, row: PluginBenchmarkRun) => <Space>{row.status === 'Running' ? <Button size="small" danger loading={busy} onClick={() => cancelBenchmark(row.runId)}>{text('取消', 'Cancel')}</Button> : row.status === 'Completed' ? <Button size="small" loading={busy} onClick={() => downloadCiSpec(row.runId)}>{text('CI 规范', 'CI spec')}</Button> : null}</Space> }
    ]} />

    <div className="modal-actions"><Button onClick={() => refresh()}>{text('刷新', 'Refresh')}</Button><Button onClick={onCatalogRefresh}>{text('刷新节点目录', 'Refresh node catalog')}</Button></div>
  </Modal>;
}
