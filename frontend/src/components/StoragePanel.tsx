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
    if (capacityResponse.ok) setCapacity(await readJsonResponse<StorageCapacityStatus>(capacityResponse, { errorLabel: text('存储容量读取失败', 'Failed to read storage capacity') }));

    const [schemaResponse, backupResponse] = await Promise.all([
      apiFetch(apiUrl('storage/schema')), apiFetch(apiUrl('storage/backups'))
    ]);
    if (schemaResponse.ok) setSchema(await readJsonResponse<SchemaMigrationStatus>(schemaResponse, { errorLabel: text('存储架构读取失败', 'Failed to read storage schema') }));
    if (backupResponse.ok) setBackups(await readJsonResponse<StorageBackupDescriptor[]>(backupResponse, { errorLabel: text('备份列表读取失败', 'Failed to read backup list') }));
    else if (backupResponse.status === 403) setError(t('storage.error.adminRequired'));
    else setError(await responseErrorMessage(backupResponse, `HTTP ${backupResponse.status}`));

    const legacyResponse = await apiFetch(workflows.legacyNodes);
    if (legacyResponse.ok) setLegacy(await readJsonResponse<LegacyNodeReport>(legacyResponse, { errorLabel: text('旧节点扫描失败', 'Failed to scan legacy nodes') }));
    else if (legacyResponse.status !== 403) setError(await responseErrorMessage(legacyResponse, `HTTP ${legacyResponse.status}`));
  };

  const migrateLegacyNodes = async () => {
    setBusy('legacy');
    try {
      const report = await apiJson<LegacyNodeReport>(workflows.migrateLegacyNodes, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ write: true }),
        errorLabel: text('旧节点迁移失败', 'Failed to migrate legacy nodes')
      });
      setLegacy(report);
      const held = report.jobReferences.length + report.moduleReferences.length;
      messageApi.success(held > 0
        ? text(`已改写 ${report.nodesRewritten} 个已保存节点。配方和模块里还有 ${held} 处旧类型，请在编辑器中重新保存。`,
          `Rewrote ${report.nodesRewritten} saved node(s). ${held} legacy type(s) remain in recipes and modules; reopen and save them in the editor.`)
        : text(`已改写 ${report.nodesRewritten} 个已保存节点。`, `Rewrote ${report.nodesRewritten} saved node(s).`));
    } catch (e) { messageApi.error(e instanceof Error ? e.message : text('旧节点迁移失败', 'Failed to migrate legacy nodes')); }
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
            setRestartNotice(text(`已从备份 ${result.backupId} 恢复（schema v${result.sourceSchemaVersion} → v${result.currentSchemaVersion}）。`,
              `Restored from backup ${result.backupId} (schema v${result.sourceSchemaVersion} → v${result.currentSchemaVersion}). `) +
              text('请立即重启服务以重新加载设备/插件/配置；重启前业务请求将保持 503（restart_required）。',
                'Restart the service now to reload devices, plugins and configuration; business requests return 503 (restart_required) until then.'));
            messageApi.warning(text('恢复完成，需要重启服务', 'Restore complete; restart required'));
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
  return <Modal open={open} onCancel={onClose} footer={null} width="min(1120px, calc(100vw - 32px))" title={text('存储维护 · 架构 / 容量 / 备份 / 还原', 'Storage · Schema / Capacity / Backup / Restore')} destroyOnHidden>
    {contextHolder}
    <Space orientation="vertical" size={12} style={{ width: '100%' }}>
      {restartNotice && (
        <Alert
          type="error"
          showIcon
          title={text('恢复已完成，等待服务重启', 'Restore complete; waiting for restart')}
          description={<Space orientation="vertical" size={4}>
            <span>{restartNotice}</span>
            <span>{text('重启后本页面应恢复正常；若仍需恢复，请先确认服务和数据根已重新加载。', 'This page should recover after restart; if restoration is still needed, verify the service and data root reloaded.')}</span>
          </Space>}
        />
      )}
      {error && <Alert type="warning" showIcon title={error} />}
      {capacity && <>
        <Alert type={capacity.level === 'Critical' ? 'error' : capacity.level === 'Warning' ? 'warning' : 'success'} showIcon
          title={<Space>{text('存储容量', 'Storage capacity')} <Tag color={levelColor}>{localizeStatus(capacity.level)}</Tag></Space>}
          description={text(`生产启动${capacity.productionStartAllowed ? '允许' : '已阻止'} · 预览文件写入${capacity.artifactWritesAllowed ? '允许' : '已阻止'}`,
            `Production start ${capacity.productionStartAllowed ? 'allowed' : 'blocked'} · artifact writes ${capacity.artifactWritesAllowed ? 'allowed' : 'blocked'}`)} />
        <div className="trace-stats">
          <Statistic title={text('可用空间', 'Available space')} value={gb(capacity.availableFreeBytes)} suffix="GB" />
          <Statistic title={text('数据库', 'Database')} value={mb(capacity.databaseBytes)} suffix="MB" />
          <Statistic title={text('文件产物', 'Artifacts')} value={gb(capacity.artifactBytes)} suffix="GB" />
          <Statistic title={text('备份', 'Backups')} value={gb(capacity.backupBytes)} suffix="GB" />
        </div>
      </>}

      {schema && <Alert type={schema.upToDate ? 'success' : 'warning'} showIcon
        title={text(`SQLite 数据库架构 v${schema.currentVersion} / 目标 v${schema.targetVersion}`, `SQLite schema v${schema.currentVersion} / target v${schema.targetVersion}`)}
        description={text(`${schema.history.length} 条迁移记录 · ${schema.history.filter(x => x.baselined).length} 条来自 V0.28 之前安装的基线记录`,
          `${schema.history.length} migration(s) · ${schema.history.filter(x => x.baselined).length} baseline entries from pre-V0.28 installations`)} />}

      {legacy && <Alert type={legacy.workflowReferences.length + legacy.jobReferences.length + legacy.moduleReferences.length > 0 ? 'warning' : 'success'} showIcon
        title={text('历史节点别名', 'Legacy node aliases')}
        description={<Space orientation="vertical" size={8}>
          <span>
            {text(`已保存流程 ${legacy.workflowReferences.length} 处 · 配方版本 ${legacy.jobReferences.length} 处 · 模块版本 ${legacy.moduleReferences.length} 处`,
              `Saved workflows ${legacy.workflowReferences.length} · recipe versions ${legacy.jobReferences.length} · module versions ${legacy.moduleReferences.length}`)}
            {text(` （已扫描 ${legacy.workflowDocumentsScanned} 份流程）。`, ` (${legacy.workflowDocumentsScanned} workflows scanned).`)}
            {text(`本进程还观察到加载 ${legacy.telemetry.reduce((sum, item) => sum + item.loadCount, 0)} 次、编译 ${legacy.telemetry.reduce((sum, item) => sum + item.compileCount, 0)} 次。`,
              `This process also observed ${legacy.telemetry.reduce((sum, item) => sum + item.loadCount, 0)} loads and ${legacy.telemetry.reduce((sum, item) => sum + item.compileCount, 0)} compiles.`)}
          </span>
          <span>{text('一键迁移只改写已保存的流程。配方和模块的内容哈希属于发布记录，打开编辑器重新保存后才会换成规范类型。编译时仍会在内存里改写，节点可以继续运行。',
            'One-click migration rewrites only saved workflows. Recipe and module content hashes are publication records and change to canonical types only after reopening and saving them in the editor. Compilation still rewrites them in memory, so nodes keep running.')}</span>
          {legacy.errors.length > 0 && <span>{text('未能读取：', 'Failed to read: ')}{legacy.errors.slice(0, 3).join(text('；', '; '))}</span>}
          <Space wrap>
            <Popconfirm title={text('把已保存流程中的旧节点改成现在的规范类型？', 'Rewrite legacy nodes in saved workflows to the current canonical types?')} okText={text('迁移', 'Migrate')} cancelText={text('取消', 'Cancel')} onConfirm={() => void migrateLegacyNodes()}>
              <Button size="small" type="primary" disabled={legacy.workflowReferences.length === 0} loading={busy === 'legacy'}>{text('迁移已保存流程', 'Migrate saved workflows')}</Button>
            </Popconfirm>
            <Button size="small" onClick={() => setUpgradeOpen(true)}>{text('升级前兼容检查与5项报告', 'Pre-Upgrade Check & 5 Reports')}</Button>
          </Space>
        </Space>} />}

      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <Typography.Title level={5} style={{ margin: 0 }}>{text('本地备份', 'Local backups')}</Typography.Title>
        <Space>
          <span>{text('包含预览文件', 'Include previews')}</span><Switch checked={includeArtifacts} onChange={setIncludeArtifacts} />
          <Button type="primary" loading={busy === 'create'} onClick={() => void createBackup()}>{text('创建备份', 'Create backup')}</Button>
          <Button onClick={() => void refresh()}>{text('刷新', 'Refresh')}</Button>
        </Space>
      </div>

      <Table size="small" rowKey="backupId" dataSource={backups} pagination={{ pageSize: 6 }} columns={[
        { title: text('创建时间', 'Created'), dataIndex: 'createdAt', width: 180, render: (v: string) => new Date(v).toLocaleString(lang === 'en' ? 'en-US' : 'zh-CN') },
        { title: text('备份 ID', 'Backup ID'), dataIndex: 'backupId', render: (v: string) => <Typography.Text code>{v}</Typography.Text> },
        { title: text('架构版本', 'Schema'), dataIndex: 'schemaVersion', width: 90, render: (v: number) => `v${v}` },
        { title: text('备份大小', 'Size'), dataIndex: 'archiveBytes', width: 100, render: (v: number) => `${mb(v)} MB` },
        { title: text('文件产物', 'Artifacts'), width: 130, render: (_: unknown, row: StorageBackupDescriptor) => row.includesArtifacts ? `${row.artifactCount} ${text('个', 'items')} · ${mb(row.artifactBytes)} MB` : text('仅元数据', 'Metadata only') },
        { title: text('操作', 'Actions'), width: 190, render: (_: unknown, row: StorageBackupDescriptor) => <Space>
          <Button size="small" danger loading={busy === `restore:${row.backupId}`} onClick={() => restore(row)}>{text('还原', 'Restore')}</Button>
          <Popconfirm title={text('确定删除此备份吗？', 'Delete this backup?')} okText={text('删除', 'Delete')} cancelText={text('取消', 'Cancel')} onConfirm={() => void deleteBackup(row.backupId)}>
            <Button size="small" loading={busy === `delete:${row.backupId}`}>{text('删除', 'Delete')}</Button>
          </Popconfirm>
        </Space> }
      ]} />

      <Typography.Text type="secondary">{text('备份包含 SQLite 元数据和可选的追溯预览文件。插件二进制文件和外部控制器程序通过运行时依赖清单进行漂移校验，不会复制到备份中。',
        'Backups contain SQLite metadata and optional trace previews. Plugin binaries and external controller programs are drift-checked through the runtime dependency manifest and are not copied into backups.')}</Typography.Text>
    </Space>
    <Suspense fallback={null}>
      {upgradeOpen && <UpgradePreflightModal open={upgradeOpen} onClose={() => setUpgradeOpen(false)} onMigrated={() => void refresh()} />}
    </Suspense>
  </Modal>;
}
