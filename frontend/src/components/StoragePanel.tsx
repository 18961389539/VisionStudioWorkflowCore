import { Suspense, lazy, useEffect, useRef, useState } from 'react';
import { Alert, Button, Modal, Popconfirm, Space, Statistic, Switch, Table, Tag, Typography, message } from 'antd';
import type {
  PostRestoreIntegrityReport,
  SchemaMigrationStatus,
  StorageBackupDescriptor,
  StorageCapacityStatus,
  StorageRestoreResult,
  StorageTierBreakdown,
  TraceArchiveDescriptor,
  TraceArchiveVerificationReport,
  TraceIntegrityBatchReport,
  TraceStorageStatus,
} from '../domain/types';
import { localizeStatus } from '../i18n';
import { useI18n } from '../i18n/provider';
import { apiFetch, apiJson, NO_TIMEOUT, readJsonResponse } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { apiUrl, storage, traces, workflows } from '../services/endpoints';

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
  const [tierBreakdown, setTierBreakdown] = useState<StorageTierBreakdown>();
  const [backups, setBackups] = useState<StorageBackupDescriptor[]>([]);
  const [archives, setArchives] = useState<TraceArchiveDescriptor[]>([]);
  const [archiveChecks, setArchiveChecks] = useState<Record<string, TraceArchiveVerificationReport>>({});
  const [integrityReport, setIntegrityReport] = useState<TraceIntegrityBatchReport>();
  const [restoreIntegrity, setRestoreIntegrity] = useState<PostRestoreIntegrityReport>();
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

    const [schemaResponse, backupResponse, statusResponse, archivesResponse] = await Promise.all([
      apiFetch(apiUrl('storage/schema')),
      apiFetch(apiUrl('storage/backups')),
      apiFetch(storage.status),
      apiFetch(traces.archives),
    ]);
    if (schemaResponse.ok) setSchema(await readJsonResponse<SchemaMigrationStatus>(schemaResponse, { errorLabel: text('存储架构读取失败', 'Failed to read storage schema') }));
    if (statusResponse.ok) {
      const st = await readJsonResponse<TraceStorageStatus & { tierBreakdown?: StorageTierBreakdown }>(statusResponse, { errorLabel: text('存储状态读取失败', 'Failed to read storage status') });
      setTierBreakdown(st.tierBreakdown);
    }
    if (archivesResponse.ok) {
      setArchives(await readJsonResponse<TraceArchiveDescriptor[]>(archivesResponse, { errorLabel: text('归档列表读取失败', 'Failed to read archives') }));
    }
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
          const result = await apiJson<StorageRestoreResult & { integrityReport?: PostRestoreIntegrityReport | null }>(apiUrl('storage/restore'), {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ backupId: backup.backupId, restoreArtifacts: backup.includesArtifacts }),
            errorLabel: t('storage.restoreFailed')
          });
          setRestoreIntegrity(result.integrityReport ?? undefined);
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

  const runTieringMigration = async () => {
    setBusy('tiering');
    try {
      const res = await apiJson<{ movedToWarm: number; movedToCold: number; bytesMigrated: number; failed: number }>(storage.tieringRun, {
        method: 'POST',
        errorLabel: text('分层迁移失败', 'Tiering migration failed'),
      });
      messageApi.success(text(`分层迁移完成：Warm +${res.movedToWarm}，Cold +${res.movedToCold}（失败 ${res.failed}）`,
        `Tiering complete: Warm +${res.movedToWarm}, Cold +${res.movedToCold} (failed ${res.failed})`));
      await refresh();
    } catch (e) { messageApi.error(e instanceof Error ? e.message : text('分层迁移失败', 'Tiering migration failed')); }
    finally { setBusy(undefined); }
  };

  const runIntegrityVerification = async () => {
    setBusy('integrity');
    try {
      const report = await apiJson<TraceIntegrityBatchReport>(traces.integrityVerify, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ limit: 500, scanOrphanArtifacts: true }),
        errorLabel: text('数据完整性校验失败', 'Integrity verification failed'),
      });
      setIntegrityReport(report);
      if (report.invalidCount === 0 && report.orphanArtifactCount === 0) {
        messageApi.success(text(`已校验 ${report.checkedCount} 条记录，全部完整`, `Verified ${report.checkedCount} record(s), all valid`));
      } else {
        messageApi.warning(text(`校验完成：异常 ${report.invalidCount} 条，孤立文件 ${report.orphanArtifactCount} 个`,
          `Verification finished: ${report.invalidCount} invalid, ${report.orphanArtifactCount} orphan file(s)`));
      }
    } catch (e) { messageApi.error(e instanceof Error ? e.message : text('数据完整性校验失败', 'Integrity verification failed')); }
    finally { setBusy(undefined); }
  };

  const verifyArchive = async (archiveId: string) => {
    setBusy(`verify-archive:${archiveId}`);
    try {
      const report = await apiJson<TraceArchiveVerificationReport>(traces.archiveVerify(archiveId), {
        method: 'POST',
        errorLabel: text('归档包校验失败', 'Archive verification failed'),
      });
      setArchiveChecks((prev) => ({ ...prev, [archiveId]: report }));
      if (report.isValid) {
        messageApi.success(text(`归档包 ${archiveId} 校验通过（${report.verifiedEntries} 项）`, `Archive ${archiveId} verified (${report.verifiedEntries} entries)`));
      } else {
        messageApi.error(text(`归档包 ${archiveId} 校验失败：${report.errors[0] ?? ''}`, `Archive ${archiveId} failed: ${report.errors[0] ?? ''}`));
      }
    } catch (e) { messageApi.error(e instanceof Error ? e.message : text('归档包校验失败', 'Archive verification failed')); }
    finally { setBusy(undefined); }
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

      {restoreIntegrity && (
        <Alert
          type={restoreIntegrity.passed ? 'success' : 'error'}
          showIcon
          title={text('恢复后完整性检查报告', 'Post-Restore Integrity Report')}
          description={text(
            `SQLite=${restoreIntegrity.sqliteIntegrityCheck} · 外键=${restoreIntegrity.foreignKeyCheckPassed ? '通过' : '异常'} · 抽检运行=${restoreIntegrity.checkedTraces}（异常 ${restoreIntegrity.invalidTraces}）`,
            `SQLite=${restoreIntegrity.sqliteIntegrityCheck} · FK=${restoreIntegrity.foreignKeyCheckPassed ? 'OK' : 'Failed'} · Traces=${restoreIntegrity.checkedTraces} (invalid ${restoreIntegrity.invalidTraces})`
          )}
        />
      )}

      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
        <Typography.Title level={5} style={{ margin: 0 }}>{text('数据分层与完整性校验', 'Data Tiering & Integrity Verification')}</Typography.Title>
        <Space>
          <Button size="small" loading={busy === 'tiering'} onClick={() => void runTieringMigration()}>{text('执行分层迁移', 'Run tier migration')}</Button>
          <Button size="small" type="primary" ghost loading={busy === 'integrity'} onClick={() => void runIntegrityVerification()}>{text('校验记录与图像关联', 'Verify trace integrity')}</Button>
        </Space>
      </div>

      {tierBreakdown && (
        <div className="trace-stats">
          <Statistic title={text('热数据 (Hot)', 'Hot Tier')} value={tierBreakdown.hotCount} suffix={`(${mb(tierBreakdown.hotBytes)} MB)`} />
          <Statistic title={text('温数据 (Warm)', 'Warm Tier')} value={tierBreakdown.warmCount} suffix={`(${mb(tierBreakdown.warmBytes)} MB)`} />
          <Statistic title={text('冷数据 (Cold)', 'Cold Tier')} value={tierBreakdown.coldCount} suffix={`(${mb(tierBreakdown.coldBytes)} MB)`} />
          <Statistic title={text('已清理 (Deleted)', 'Deleted Audit')} value={tierBreakdown.deletedCount} suffix={`(${mb(tierBreakdown.deletedArtifactBytesFreed)} MB)`} />
        </div>
      )}

      {integrityReport && (
        <Alert
          type={integrityReport.invalidCount === 0 && integrityReport.orphanArtifactCount === 0 ? 'success' : 'warning'}
          showIcon
          title={text(
            `完整性校验：已检 ${integrityReport.checkedCount} 条 · 通过 ${integrityReport.validCount} · 异常 ${integrityReport.invalidCount} · 孤立文件 ${integrityReport.orphanArtifactCount}`,
            `Integrity Check: Checked ${integrityReport.checkedCount} · Valid ${integrityReport.validCount} · Invalid ${integrityReport.invalidCount} · Orphans ${integrityReport.orphanArtifactCount}`
          )}
          description={integrityReport.failedRuns.length > 0
            ? integrityReport.failedRuns.slice(0, 3).map((r) => `${r.runId.slice(0, 12)}: ${r.issues.map((i) => i.code).join(', ')}`).join(' | ')
            : undefined}
        />
      )}

      {archives.length > 0 && (
        <>
          <Typography.Title level={5} style={{ margin: 0 }}>{text('追溯归档包 (.vsarchive)', 'Trace Archives (.vsarchive)')}</Typography.Title>
          <Table size="small" rowKey="archiveId" dataSource={archives} pagination={{ pageSize: 4 }} columns={[
            { title: text('归档 ID', 'Archive ID'), dataIndex: 'archiveId', render: (v: string) => <Typography.Text code>{v}</Typography.Text> },
            { title: text('记录数', 'Traces'), dataIndex: 'traceCount', width: 80 },
            { title: text('大小', 'Size'), dataIndex: 'archiveBytes', width: 90, render: (v: number) => `${mb(v)} MB` },
            {
              title: text('校验状态', 'Verification'),
              width: 150,
              render: (_: unknown, row: TraceArchiveDescriptor) => {
                const chk = archiveChecks[row.archiveId];
                if (!chk) return <Tag>{text('未校验', 'Unverified')}</Tag>;
                return chk.isValid
                  ? <Tag color="green">{text(`通过 (${chk.verifiedEntries})`, `Valid (${chk.verifiedEntries})`)}</Tag>
                  : <Tag color="red">{text(`异常 (${chk.failedEntries})`, `Failed (${chk.failedEntries})`)}</Tag>;
              }
            },
            {
              title: text('操作', 'Actions'),
              width: 150,
              render: (_: unknown, row: TraceArchiveDescriptor) => (
                <Space>
                  <Button size="small" loading={busy === `verify-archive:${row.archiveId}`} onClick={() => void verifyArchive(row.archiveId)}>{text('校验', 'Verify')}</Button>
                  <Button size="small" href={traces.archiveDownload(row.archiveId)}>{text('下载', 'Download')}</Button>
                </Space>
              )
            }
          ]} />
        </>
      )}
    </Space>
    <Suspense fallback={null}>
      {upgradeOpen && <UpgradePreflightModal open={upgradeOpen} onClose={() => setUpgradeOpen(false)} onMigrated={() => void refresh()} />}
    </Suspense>
  </Modal>;
}
