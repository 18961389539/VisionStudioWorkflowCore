import { Suspense, lazy, useEffect, useRef, useState } from 'react';
import { Alert, Button, Modal, Popconfirm, Space, Statistic, Switch, Table, Tag, Typography, message } from 'antd';
import type { SchemaMigrationStatus, StorageBackupDescriptor, StorageCapacityStatus, StorageRestoreResult } from '../domain/types';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { apiFetch, apiJson, NO_TIMEOUT, readJsonResponse } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { apiUrl, storage, workflows } from '../services/endpoints';

const UpgradePreflightModal = lazy(() => import('./UpgradePreflightModal'));

type LegacyNodeReference = { documentId: string; nodeId: string; legacyType: string; canonicalType: string };
type LegacyNodeReport = {
  workflowDocumentsScanned: number;
  workflowDocumentsChanged: number;
  nodesRewritten: number;
  workflowReferences: LegacyNodeReference[];
  jobReferences: LegacyNodeReference[];
  moduleReferences: LegacyNodeReference[];
  telemetry: { legacyType: string; loadCount: number; compileCount: number }[];
  errors: string[];
};

type Props = { open: boolean; onClose: () => void };

const mb = (bytes?: number) => ((bytes ?? 0) / 1024 / 1024).toFixed(1);
const gb = (bytes?: number) => ((bytes ?? 0) / 1024 / 1024 / 1024).toFixed(2);

export default function StoragePanel({ open, onClose }: Props) {
  const { t, lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [capacity, setCapacity] = useState<StorageCapacityStatus>();
  const [schema, setSchema] = useState<SchemaMigrationStatus>();
  const [backups, setBackups] = useState<StorageBackupDescriptor[]>([]);
  const [includeArtifacts, setIncludeArtifacts] = useState(true);
  const [busy, setBusy] = useState<string>();
  const [error, setError] = useState<string>();
  // R05：恢复成功后的"待重启"结果——主机在重启前会对业务请求返回 503（restart_required）。
  const [restartNotice, setRestartNotice] = useState<string>();
  const [legacy, setLegacy] = useState<LegacyNodeReport>();
  const [upgradeOpen, setUpgradeOpen] = useState(false);
  const [messageApi, contextHolder] = message.useMessage();

  const refresh = async () => {
    setError(undefined);
    const capacityResponse = await apiFetch(apiUrl('storage/capacity'));
    if (capacityResponse.ok) setCapacity(await readJsonResponse<StorageCapacityStatus>(capacityResponse, { errorLabel: '存储容量读取失败' }));

    const [schemaResponse, backupResponse] = await Promise.all([
      apiFetch(apiUrl('storage/schema')), apiFetch(apiUrl('storage/backups'))
    ]);
    if (schemaResponse.ok) setSchema(await readJsonResponse<SchemaMigrationStatus>(schemaResponse, { errorLabel: '存储架构读取失败' }));
    if (backupResponse.ok) setBackups(await readJsonResponse<StorageBackupDescriptor[]>(backupResponse, { errorLabel: '备份列表读取失败' }));
    else if (backupResponse.status === 403) setError(t('storage.error.adminRequired'));
    else setError(await responseErrorMessage(backupResponse, `HTTP ${backupResponse.status}`));

    const legacyResponse = await apiFetch(workflows.legacyNodes);
    if (legacyResponse.ok) setLegacy(await readJsonResponse<LegacyNodeReport>(legacyResponse, { errorLabel: '旧节点扫描失败' }));
    else if (legacyResponse.status !== 403) setError(await responseErrorMessage(legacyResponse, `HTTP ${legacyResponse.status}`));
  };

  const migrateLegacyNodes = async () => {
    setBusy('legacy');
    try {
      const report = await apiJson<LegacyNodeReport>(workflows.migrateLegacyNodes, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ write: true }),
        errorLabel: '旧节点迁移失败'
      });
      setLegacy(report);
      const held = report.jobReferences.length + report.moduleReferences.length;
      messageApi.success(held > 0
        ? `已改写 ${report.nodesRewritten} 个已保存节点。配方和模块里还有 ${held} 处旧类型，请在编辑器中重新保存。`
        : `已改写 ${report.nodesRewritten} 个已保存节点。`);
    } catch (e) { messageApi.error(e instanceof Error ? e.message : '旧节点迁移失败'); }
    finally { setBusy(undefined); }
  };

  const refreshRef = useRef(refresh);
  refreshRef.current = refresh;
  useEffect(() => { if (open) void refreshRef.current(); }, [open]);

  const createBackup = async () => {
    setBusy('create');
    try {
      const data = await apiJson<StorageBackupDescriptor>(apiUrl('storage/backups'), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ includeArtifacts }),
        // 备份要拷贝整库（可含产物），耗时由数据量决定。
        timeoutMs: NO_TIMEOUT,
        errorLabel: t('storage.backupFailed')
      });
      messageApi.success(t('storage.backupCreated', { id: data.backupId }));
      await refresh();
    } catch (e) { messageApi.error(e instanceof Error ? e.message : t('storage.backupFailed')); }
    finally { setBusy(undefined); }
  };

  const deleteBackup = async (backupId: string) => {
    setBusy(`delete:${backupId}`);
    try {
      const response = await apiFetch(storage.backup(backupId), { method: 'DELETE' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, t('storage.deleteFailed')));
      messageApi.success(t('storage.backupDeleted'));
      await refresh();
    } catch (e) { messageApi.error(e instanceof Error ? e.message : t('storage.deleteFailed')); }
    finally { setBusy(undefined); }
  };

  const restore = (backup: StorageBackupDescriptor) => {
    Modal.confirm({
      title: t('storage.restore.title', { id: backup.backupId }),
      content: t('storage.restore.content'),
      okText: t('storage.restore.ok'), okButtonProps: { danger: true },
      onOk: async () => {
        setBusy(`restore:${backup.backupId}`);
        try {
          const result = await apiJson<StorageRestoreResult>(apiUrl('storage/restore'), {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ backupId: backup.backupId, restoreArtifacts: backup.includesArtifacts }),
            errorLabel: t('storage.restoreFailed')
          });
          if (result.restartRecommended) {
            // R05：恢复成功后主机进入"待重启"门——业务请求会保持 503（restart_required），
            // 必须明确告知操作者并保留结果，而不是让面板在 503 上反复刷新却看不出原因。
            setRestartNotice(`已从备份 ${result.backupId} 恢复（schema v${result.sourceSchemaVersion} → v${result.currentSchemaVersion}）。` +
              '请立即重启服务以重新加载设备/插件/配置；重启前业务请求将保持 503（restart_required）。');
            messageApi.warning('恢复完成，需要重启服务');
          } else {
            messageApi.success(t('storage.restoreDone', { id: result.backupId }));
          }
          await refresh();
        } catch (e) { messageApi.error(e instanceof Error ? e.message : t('storage.restoreFailed')); }
        finally { setBusy(undefined); }
      }
    });
  };

  const levelColor = capacity?.level === 'Critical' ? 'red' : capacity?.level === 'Warning' ? 'orange' : 'green';
  return <Modal open={open} onCancel={onClose} footer={null} width="min(1120px, calc(100vw - 32px))" title="存储维护 · 架构 / 容量 / 备份 / 还原" destroyOnHidden>
    {contextHolder}
    <Space orientation="vertical" size={12} style={{ width: '100%' }}>
      {restartNotice && (
        <Alert
          type="error"
          showIcon
          title="恢复已完成，等待服务重启"
          description={<Space orientation="vertical" size={4}>
            <span>{restartNotice}</span>
            <span>重启后本页面应恢复正常；若仍需恢复，请先确认服务和数据根已重新加载。</span>
          </Space>}
        />
      )}
      {error && <Alert type="warning" showIcon title={error} />}
      {capacity && <>
        <Alert type={capacity.level === 'Critical' ? 'error' : capacity.level === 'Warning' ? 'warning' : 'success'} showIcon
          title={<Space>存储容量 <Tag color={levelColor}>{localizeStatus(capacity.level)}</Tag></Space>}
          description={`生产启动${capacity.productionStartAllowed ? '允许' : '已阻止'} · 预览文件写入${capacity.artifactWritesAllowed ? '允许' : '已阻止'}`} />
        <div className="trace-stats">
          <Statistic title="可用空间" value={gb(capacity.availableFreeBytes)} suffix="GB" />
          <Statistic title="数据库" value={mb(capacity.databaseBytes)} suffix="MB" />
          <Statistic title="文件产物" value={gb(capacity.artifactBytes)} suffix="GB" />
          <Statistic title="备份" value={gb(capacity.backupBytes)} suffix="GB" />
        </div>
      </>}

      {schema && <Alert type={schema.upToDate ? 'success' : 'warning'} showIcon
        title={`SQLite 数据库架构 v${schema.currentVersion} / 目标 v${schema.targetVersion}`}
        description={`${schema.history.length} 条迁移记录 · ${schema.history.filter(x => x.baselined).length} 条来自 V0.28 之前安装的基线记录`} />}

      {legacy && <Alert type={legacy.workflowReferences.length + legacy.jobReferences.length + legacy.moduleReferences.length > 0 ? 'warning' : 'success'} showIcon
        title="历史节点别名"
        description={<Space orientation="vertical" size={8}>
          <span>
            已保存流程 {legacy.workflowReferences.length} 处 · 配方版本 {legacy.jobReferences.length} 处 · 模块版本 {legacy.moduleReferences.length} 处
            （已扫描 {legacy.workflowDocumentsScanned} 份流程）。
            本进程还观察到加载 {legacy.telemetry.reduce((sum, item) => sum + item.loadCount, 0)} 次、编译 {legacy.telemetry.reduce((sum, item) => sum + item.compileCount, 0)} 次。
          </span>
          <span>一键迁移只改写已保存的流程。配方和模块的内容哈希属于发布记录，打开编辑器重新保存后才会换成规范类型。编译时仍会在内存里改写，节点可以继续运行。</span>
          {legacy.errors.length > 0 && <span>未能读取：{legacy.errors.slice(0, 3).join('；')}</span>}
          <Space wrap>
            <Popconfirm title="把已保存流程中的旧节点改成现在的规范类型？" okText="迁移" cancelText="取消" onConfirm={() => void migrateLegacyNodes()}>
              <Button size="small" type="primary" disabled={legacy.workflowReferences.length === 0} loading={busy === 'legacy'}>迁移已保存流程</Button>
            </Popconfirm>
            <Button size="small" onClick={() => setUpgradeOpen(true)}>{text('升级前兼容检查与5项报告', 'Pre-Upgrade Check & 5 Reports')}</Button>
          </Space>
        </Space>} />}

      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <Typography.Title level={5} style={{ margin: 0 }}>本地备份</Typography.Title>
        <Space>
          <span>包含预览文件</span><Switch checked={includeArtifacts} onChange={setIncludeArtifacts} />
          <Button type="primary" loading={busy === 'create'} onClick={() => void createBackup()}>创建备份</Button>
          <Button onClick={() => void refresh()}>刷新</Button>
        </Space>
      </div>

      <Table size="small" rowKey="backupId" dataSource={backups} pagination={{ pageSize: 6 }} columns={[
        { title: '创建时间', dataIndex: 'createdAt', width: 180, render: (v: string) => new Date(v).toLocaleString('zh-CN') },
        { title: '备份 ID', dataIndex: 'backupId', render: (v: string) => <Typography.Text code>{v}</Typography.Text> },
        { title: '架构版本', dataIndex: 'schemaVersion', width: 90, render: (v: number) => `v${v}` },
        { title: '备份大小', dataIndex: 'archiveBytes', width: 100, render: (v: number) => `${mb(v)} MB` },
        { title: '文件产物', width: 130, render: (_: unknown, row: StorageBackupDescriptor) => row.includesArtifacts ? `${row.artifactCount} 个 · ${mb(row.artifactBytes)} MB` : '仅元数据' },
        { title: '操作', width: 190, render: (_: unknown, row: StorageBackupDescriptor) => <Space>
          <Button size="small" danger loading={busy === `restore:${row.backupId}`} onClick={() => restore(row)}>还原</Button>
          <Popconfirm title="确定删除此备份吗？" okText="删除" cancelText="取消" onConfirm={() => void deleteBackup(row.backupId)}>
            <Button size="small" loading={busy === `delete:${row.backupId}`}>删除</Button>
          </Popconfirm>
        </Space> }
      ]} />

      <Typography.Text type="secondary">备份包含 SQLite 元数据和可选的追溯预览文件。插件二进制文件和外部控制器程序通过运行时依赖清单进行漂移校验，不会复制到备份中。</Typography.Text>
    </Space>
    <Suspense fallback={null}>
      {upgradeOpen && <UpgradePreflightModal open={upgradeOpen} onClose={() => setUpgradeOpen(false)} onMigrated={() => void refresh()} />}
    </Suspense>
  </Modal>;
}
