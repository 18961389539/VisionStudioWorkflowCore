import { useCallback, useEffect, useState } from 'react';
import { Alert, Button, Card, Descriptions, Modal, Popconfirm, Select, Space, Statistic, Switch, Table, Tabs, Tag, Typography, message } from 'antd';
import type {
  ContractMigrationExecutionResult,
  FieldDataProtectionEntry,
  MigrationBlockingReason,
  NodeContractDiffEntry,
  RecipeCompatibilityItem,
  SiteVerificationChecklistItem,
  UpgradePreflightBundle,
  UpgradePreflightSummary
} from '../domain/upgradeTypes';
import { useI18n } from '../i18n/provider';
import { apiFetch, apiJson, NO_TIMEOUT, readJsonResponse } from '../services/apiClient';
import { ai, upgrade } from '../services/endpoints';

type UpgradeAiFinding = {
  code: string;
  category: string;
  severity: string;
  title: string;
  detail: string;
  affectedDocuments?: string[] | null;
  affectedNodeTypes?: string[] | null;
  remediation?: string | null;
};

type UpgradeAiExplainResponse = {
  explanationId: string;
  bundleId: string;
  sourceMode: string;
  targetRuntimeVersion: string;
  catalogHash: string;
  riskLevel: string;
  totalDocumentsScanned: number;
  compatibleCount: number;
  needsMigrationCount: number;
  blockedCount: number;
  deprecatedNodeTypeCount: number;
  contractBreakingChangeCount: number;
  findings: UpgradeAiFinding[];
  suggestedMigrationOrder: string[];
  executiveSummary: string;
  ruleSummary: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  generatedAt: string;
};

function riskTagColor(risk: string): string {
  const normalized = risk.toLowerCase();
  if (normalized === 'critical' || normalized === 'high') return 'red';
  if (normalized === 'medium' || normalized === 'warn' || normalized === 'warning') return 'orange';
  return 'green';
}

function findingSeverityColor(severity: string): string {
  const normalized = severity.toLowerCase();
  if (normalized === 'critical' || normalized === 'high' || normalized === 'error') return 'red';
  if (normalized === 'medium' || normalized === 'warning' || normalized === 'warn') return 'orange';
  return 'blue';
}

type Props = { open: boolean; onClose: () => void; onMigrated?: () => void };

export default function UpgradePreflightModal({ open, onClose, onMigrated }: Props) {
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const [bundle, setBundle] = useState<UpgradePreflightBundle>();
  const [history, setHistory] = useState<UpgradePreflightSummary[]>([]);
  const [migrationResult, setMigrationResult] = useState<ContractMigrationExecutionResult>();
  const [createRollbackPoint, setCreateRollbackPoint] = useState(true);
  const [includeArtifacts, setIncludeArtifacts] = useState(false);
  const [busy, setBusy] = useState<string>();
  const [aiExplain, setAiExplain] = useState<UpgradeAiExplainResponse>();
  const [aiExplainError, setAiExplainError] = useState<string>();
  const [messageApi, contextHolder] = message.useMessage();

  const loadHistory = useCallback(async () => {
    const res = await apiFetch(upgrade.reports);
    if (res.ok) {
      const list = await readJsonResponse<UpgradePreflightSummary[]>(res, { errorLabel: text('升级报告读取失败', 'Failed to load upgrade reports') });
      setHistory(list);
      if (list.length > 0 && !bundle) {
        const detailRes = await apiFetch(upgrade.report(list[0].bundleId));
        if (detailRes.ok) {
          setBundle(await readJsonResponse<UpgradePreflightBundle>(detailRes, { errorLabel: text('报告详情读取失败', 'Failed to load report bundle') }));
        }
      }
    }
  }, [bundle, text]);

  useEffect(() => {
    if (open) void loadHistory();
  }, [open, loadHistory]);

  const runPreflight = async () => {
    setBusy('preflight');
    try {
      const generated = await apiJson<UpgradePreflightBundle>(upgrade.preflight, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ createRollbackPoint, includeArtifactsInRollback: includeArtifacts, persistBundle: true }),
        timeoutMs: NO_TIMEOUT,
        errorLabel: text('升级前检查生成失败', 'Pre-upgrade check failed')
      });
      setBundle(generated);
      setAiExplain(undefined);
      setAiExplainError(undefined);
      messageApi.success(text(`已生成升级前检查包 ${generated.bundleId}`, `Generated pre-upgrade bundle ${generated.bundleId}`));
      await loadHistory();
    } catch (e) {
      messageApi.error(e instanceof Error ? e.message : text('升级前检查失败', 'Pre-upgrade check failed'));
    } finally {
      setBusy(undefined);
    }
  };

  const runAiExplain = async () => {
    setBusy('ai-explain');
    setAiExplainError(undefined);
    try {
      const result = await apiJson<UpgradeAiExplainResponse>(ai.upgradeExplain, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ bundleId: bundle?.bundleId ?? null, useAiNarrative: true }),
        errorLabel: text('AI 兼容性解读失败', 'AI compatibility analysis failed')
      });
      setAiExplain(result);
    } catch (e) {
      const msg = e instanceof Error ? e.message : text('AI 兼容性解读失败', 'AI compatibility analysis failed');
      setAiExplainError(msg);
      messageApi.error(msg);
    } finally {
      setBusy(undefined);
    }
  };

  const executeMigration = async (write: boolean) => {
    setBusy(write ? 'migrate-write' : 'migrate-preview');
    try {
      const result = await apiJson<ContractMigrationExecutionResult>(upgrade.migrateContracts, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ write, createRollbackPoint: write && createRollbackPoint, includeArtifactsInRollback: includeArtifacts }),
        timeoutMs: NO_TIMEOUT,
        errorLabel: text('契约迁移执行失败', 'Contract migration failed')
      });
      setMigrationResult(result);
      if (write) {
        messageApi.success(text(`已迁移 ${result.workflowDocumentsMigrated} 份工作流（${result.nodesMigrated} 个节点）`, `Migrated ${result.workflowDocumentsMigrated} workflows (${result.nodesMigrated} nodes)`));
        onMigrated?.();
      } else {
        messageApi.info(text(`预演扫描 ${result.workflowDocumentsScanned} 份工作流，阻断 ${result.workflowDocumentsBlocked} 份`, `Dry-run scanned ${result.workflowDocumentsScanned} workflows, ${result.workflowDocumentsBlocked} blocked`));
      }
    } catch (e) {
      messageApi.error(e instanceof Error ? e.message : text('契约迁移失败', 'Contract migration failed'));
    } finally {
      setBusy(undefined);
    }
  };

  const selectHistoricalBundle = async (bundleId: string) => {
    const res = await apiFetch(upgrade.report(bundleId));
    if (res.ok) {
      setBundle(await readJsonResponse<UpgradePreflightBundle>(res, { errorLabel: text('报告读取失败', 'Failed to load bundle') }));
      setAiExplain(undefined);
      setAiExplainError(undefined);
    }
  };

  const downloadBundleJson = () => {
    if (!bundle) return;
    const blob = new Blob([JSON.stringify(bundle, null, 2)], { type: 'application/json' });
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `${bundle.bundleId}.json`;
    link.click();
    URL.revokeObjectURL(url);
  };

  const statusTag = (status: string) => {
    if (status === 'Blocked') return <Tag color="red">{text('阻断', 'Blocked')}</Tag>;
    if (status === 'NeedsMigration') return <Tag color="orange">{text('待迁移', 'Needs Migration')}</Tag>;
    return <Tag color="green">{text('兼容', 'Compatible')}</Tag>;
  };

  return (
    <Modal
      open={open}
      onCancel={onClose}
      footer={null}
      width="min(1180px, calc(100vw - 32px))"
      title={text('节点兼容性与升级前迁移检查（5项报告 + 回滚点）', 'Node Compatibility & Pre-Upgrade Check (5 Reports + Rollback Point)')}
      destroyOnHidden
    >
      {contextHolder}
      <Space orientation="vertical" size={12} style={{ width: '100%' }}>
        <Space wrap style={{ justifyContent: 'space-between', width: '100%' }}>
          <Space wrap>
            <span>{text('自动创建回滚点', 'Create Rollback Point')}</span>
            <Switch checked={createRollbackPoint} onChange={setCreateRollbackPoint} />
            <span>{text('包含预览产物', 'Include Artifacts')}</span>
            <Switch checked={includeArtifacts} onChange={setIncludeArtifacts} />
            <Button type="primary" loading={busy === 'preflight'} onClick={() => void runPreflight()}>
              {text('生成升级前检查包', 'Generate Pre-Upgrade Package')}
            </Button>
            <Button loading={busy === 'migrate-preview'} onClick={() => void executeMigration(false)}>
              {text('契约迁移预演', 'Dry-Run Migration')}
            </Button>
            <Popconfirm
              title={text('将先创建回滚点并自动迁移所有未阻断的已保存工作流，是否继续？', 'Create rollback point and migrate all unblocked saved workflows?')}
              okText={text('执行迁移', 'Migrate')}
              cancelText={text('取消', 'Cancel')}
              onConfirm={() => void executeMigration(true)}
            >
              <Button danger loading={busy === 'migrate-write'}>{text('执行契约迁移', 'Execute Contract Migration')}</Button>
            </Popconfirm>
            <Button loading={busy === 'ai-explain'} onClick={() => void runAiExplain()}>
              {text('AI 兼容性解读', 'AI Compatibility Explain')}
            </Button>
            {bundle && <Button onClick={downloadBundleJson}>{text('导出报告 JSON', 'Export JSON')}</Button>}
          </Space>
          {history.length > 0 && (
            <Select
              style={{ minWidth: 260 }}
              placeholder={text('选择历史检查报告', 'Select historical bundle')}
              value={bundle?.bundleId}
              onChange={(v) => void selectHistoricalBundle(v)}
              options={history.map((item) => ({
                value: item.bundleId,
                label: `${item.bundleId} (${new Date(item.generatedAt).toLocaleString()})`
              }))}
            />
          )}
        </Space>

        {migrationResult && (
          <Alert
            type={migrationResult.workflowDocumentsBlocked > 0 ? 'warning' : 'success'}
            showIcon
            title={text(`契约迁移结果（写入=${migrationResult.written ? '是' : '否'}）`, `Contract Migration Result (written=${String(migrationResult.written)})`)}
            description={text(`扫描 ${migrationResult.workflowDocumentsScanned} 份工作流：已迁移 ${migrationResult.workflowDocumentsMigrated} 份（${migrationResult.nodesMigrated} 个节点），阻断 ${migrationResult.workflowDocumentsBlocked} 份；不可变配方/模块待重存 ${migrationResult.immutableJobAndModuleRecords.length} 项${migrationResult.rollbackBackupId ? `，回滚点 ${migrationResult.rollbackBackupId}` : ''}。`, `Scanned ${migrationResult.workflowDocumentsScanned} workflows: migrated ${migrationResult.workflowDocumentsMigrated} (${migrationResult.nodesMigrated} nodes), blocked ${migrationResult.workflowDocumentsBlocked}; immutable job/module records ${migrationResult.immutableJobAndModuleRecords.length}${migrationResult.rollbackBackupId ? `, rollback ${migrationResult.rollbackBackupId}` : ''}.`)}
          />
        )}

        {aiExplainError && (
          <Alert
            type="error"
            showIcon
            title={text('AI 兼容性解读失败', 'AI compatibility analysis failed')}
            description={aiExplainError}
          />
        )}

        {aiExplain && (
          <Card
            size="small"
            title={(
              <Space wrap>
                <span>{text('AI 兼容性解读（只读）', 'AI Compatibility Analysis (Read-Only)')}</span>
                <Tag color={riskTagColor(aiExplain.riskLevel)}>
                  {text('风险等级', 'Risk')}: {aiExplain.riskLevel}
                </Tag>
                <Tag color={aiExplain.aiUsed ? 'purple' : 'default'}>
                  {aiExplain.aiUsed ? `${aiExplain.providerId} / ${aiExplain.modelVersion}` : text('规则引擎', 'Rule Engine')}
                </Tag>
                <Typography.Text type="secondary" style={{ fontSize: 12 }}>
                  {aiExplain.bundleId} · {aiExplain.auditTraceId}
                </Typography.Text>
              </Space>
            )}
          >
            <Space orientation="vertical" size={10} style={{ width: '100%' }}>
              <div>
                <Typography.Text strong>{text('摘要：', 'Summary: ')}</Typography.Text>
                <Typography.Text>{aiExplain.executiveSummary}</Typography.Text>
                {aiExplain.ruleSummary && aiExplain.ruleSummary !== aiExplain.executiveSummary && (
                  <div style={{ marginTop: 4 }}>
                    <Typography.Text type="secondary">{text('规则基线：', 'Rule baseline: ')}{aiExplain.ruleSummary}</Typography.Text>
                  </div>
                )}
              </div>

              <Space wrap size={12}>
                <Tag>{text('弃用节点类型', 'Deprecated Node Types')}: {aiExplain.deprecatedNodeTypeCount}</Tag>
                <Tag>{text('契约破坏项', 'Breaking Changes')}: {aiExplain.contractBreakingChangeCount}</Tag>
                <Tag>{text('待迁移', 'Needs Migration')}: {aiExplain.needsMigrationCount}</Tag>
                <Tag color={aiExplain.blockedCount > 0 ? 'red' : 'default'}>{text('阻断', 'Blocked')}: {aiExplain.blockedCount}</Tag>
              </Space>

              <div>
                <Typography.Text strong>{text('关键发现', 'Findings')} ({aiExplain.findings.length})</Typography.Text>
                {aiExplain.findings.length === 0 ? (
                  <div style={{ marginTop: 4 }}>
                    <Typography.Text type="secondary">{text('未发现兼容性阻断或高风险项。', 'No compatibility blockers or high-risk findings detected.')}</Typography.Text>
                  </div>
                ) : (
                  <Space orientation="vertical" size={6} style={{ width: '100%', marginTop: 6 }}>
                    {aiExplain.findings.map((f, idx) => (
                      <Alert
                        key={`${f.code}-${idx}`}
                        type={findingSeverityColor(f.severity) === 'red' ? 'error' : findingSeverityColor(f.severity) === 'orange' ? 'warning' : 'info'}
                        showIcon
                        title={(
                          <Space wrap size={6}>
                            <Tag color={findingSeverityColor(f.severity)}>{f.severity}</Tag>
                            <span>[{f.code}] {f.title}</span>
                          </Space>
                        )}
                        description={(
                          <div>
                            <div>{f.detail}</div>
                            {f.affectedDocuments && f.affectedDocuments.length > 0 && (
                              <div style={{ marginTop: 4 }}>
                                <Typography.Text type="secondary">{text('受影响文档：', 'Affected documents: ')}{f.affectedDocuments.join(', ')}</Typography.Text>
                              </div>
                            )}
                            {f.remediation && (
                              <div style={{ marginTop: 4 }}>
                                <Typography.Text type="secondary">{text('建议：', 'Remediation: ')}{f.remediation}</Typography.Text>
                              </div>
                            )}
                          </div>
                        )}
                      />
                    ))}
                  </Space>
                )}
              </div>

              {aiExplain.suggestedMigrationOrder.length > 0 && (
                <div>
                  <Typography.Text strong>{text('建议迁移顺序', 'Suggested Migration Order')}</Typography.Text>
                  <ol style={{ margin: '6px 0 0 18px', padding: 0 }}>
                    {aiExplain.suggestedMigrationOrder.map((step, idx) => (
                      <li key={idx}><Typography.Text>{step}</Typography.Text></li>
                    ))}
                  </ol>
                </div>
              )}
            </Space>
          </Card>
        )}

        {!bundle ? (
          <Alert
            type="info"
            showIcon
            title={text('点击“生成升级前检查包”以扫描全部老配方、节点契约、配置差异与现场数据基线', 'Click "Generate Pre-Upgrade Package" to scan recipes, node contracts, config diffs, and field assets')}
          />
        ) : (
          <>
            <div className="trace-stats">
              <Statistic title={text('扫描配方/模块总数', 'Documents Scanned')} value={bundle.recipeCompatibility.totalDocumentsScanned} />
              <Statistic title={text('完全兼容', 'Compatible')} value={bundle.recipeCompatibility.compatibleCount} />
              <Statistic title={text('待自动迁移', 'Needs Migration')} value={bundle.recipeCompatibility.needsMigrationCount} />
              <Statistic title={text('迁移阻断', 'Blocked')} value={bundle.recipeCompatibility.blockedCount} />
              <Statistic title={text('配置差异项', 'Config Diffs')} value={bundle.configDiff.totalDiffEntries} />
            </div>

            <Tabs
              defaultActiveKey="1"
              items={[
                {
                  key: '1',
                  label: text('1. 配方兼容性报告', '1. Recipe Compatibility'),
                  children: (
                    <Table<RecipeCompatibilityItem>
                      size="small"
                      rowKey="documentId"
                      dataSource={bundle.recipeCompatibility.items}
                      pagination={{ pageSize: 8 }}
                      columns={[
                        { title: text('文档 ID', 'Document ID'), dataIndex: 'documentId', width: 200 },
                        { title: text('类型', 'Kind'), dataIndex: 'documentKind', width: 120 },
                        { title: text('名称', 'Name'), dataIndex: 'displayName', width: 180 },
                        { title: text('状态', 'Status'), dataIndex: 'status', width: 110, render: statusTag },
                        { title: text('节点数 / 待迁', 'Nodes / Migrate'), width: 120, render: (_, r) => `${r.nodeCount} / ${r.migratedNodeCount}` },
                        { title: text('跨平台差异节点', 'Platform Variance'), dataIndex: 'platformVarianceNodeTypes', render: (v: string[]) => v.slice(0, 4).join(', ') || '-' },
                        { title: text('阻断原因', 'Blockers'), dataIndex: 'blockingReasons', render: (v: MigrationBlockingReason[]) => v.map((b) => `[${b.code}] ${b.message}`).join('；') || '-' }
                      ]}
                    />
                  )
                },
                {
                  key: '2',
                  label: text('2. 节点迁移报告', '2. Node Migration'),
                  children: (
                    <Space orientation="vertical" size={8} style={{ width: '100%' }}>
                      {bundle.nodeMigration.blockingReasons.length > 0 && (
                        <Alert
                          type="error"
                          showIcon
                          title={text(`发现 ${bundle.nodeMigration.blockingReasons.length} 项迁移阻断原因`, `${bundle.nodeMigration.blockingReasons.length} Migration Blocker(s)`)}
                          description={bundle.nodeMigration.blockingReasons.map((b) => `[${b.code}] ${b.documentId}.${b.nodeId ?? '-'}: ${b.message} (${b.remediation})`).join(' | ')}
                        />
                      )}
                      <Table
                        size="small"
                        rowKey={(r) => `${r.documentId}:${r.nodeId}`}
                        dataSource={bundle.nodeMigration.documents.flatMap((d) => d.nodeSnapshots.map((s) => ({ ...s, documentId: d.documentId })))}
                        pagination={{ pageSize: 8 }}
                        columns={[
                          { title: text('文档', 'Document'), dataIndex: 'documentId', width: 180 },
                          { title: text('节点', 'Node'), dataIndex: 'nodeId', width: 120 },
                          { title: text('迁移前类型/版本', 'Before'), render: (_, r) => `${r.beforeType} (v${r.beforeSchemaVersion ?? 0})` },
                          { title: text('迁移后类型/版本', 'After'), render: (_, r) => `${r.afterType} (v${r.afterSchemaVersion})` },
                          { title: text('迁移规则', 'Rule'), dataIndex: 'migrationRuleId', render: (v?: string | null) => v ?? '-' },
                          { title: text('前后快照参数变更', 'Parameter Changes'), render: (_, r) => r.parameterChanges.map((p) => `${p.parameter}:${p.changeKind}`).join(', ') || text('仅版本号升级', 'Schema bump only') }
                        ]}
                      />
                    </Space>
                  )
                },
                {
                  key: '3',
                  label: text('3. 配置差异报告', '3. Config Diff'),
                  children: (
                    <Table<NodeContractDiffEntry>
                      size="small"
                      rowKey={(r) => `${r.documentId}:${r.nodeId}`}
                      dataSource={bundle.configDiff.nodeDiffs}
                      pagination={{ pageSize: 8 }}
                      columns={[
                        { title: text('文档/节点', 'Doc / Node'), render: (_, r) => `${r.documentId} · ${r.nodeId}` },
                        { title: text('节点类型', 'Node Type'), render: (_, r) => (r.beforeType === r.afterType ? r.afterType : `${r.beforeType} → ${r.afterType}`) },
                        { title: text('默认值变化', 'Defaults'), render: (_, r) => r.parameterDefaultChanges.map((d) => `${d.parameter}: ${d.fromDefault}→${d.toDefault}`).join('; ') || '-' },
                        { title: text('单位变化', 'Units'), render: (_, r) => r.unitChanges.map((u) => `${u.fromUnit}→${u.toUnit}`).join('; ') || '-' },
                        { title: text('坐标系变化', 'Coordinates'), render: (_, r) => r.coordinateSystemChanges.map((c) => `${c.fromFrame}→${c.toFrame}`).join('; ') || '-' },
                        { title: text('后端变化', 'Backend'), render: (_, r) => r.algorithmBackendChanges.map((b) => `${b.fromBackend}→${b.toBackend}`).join('; ') || '-' },
                        { title: text('Win/Linux 差异', 'Win/Linux'), render: (_, r) => (r.platformVariance?.hasVariance ? r.platformVariance.summary : '-') }
                      ]}
                    />
                  )
                },
                {
                  key: '4',
                  label: text('4. 回滚点与现场数据保护', '4. Rollback & Field Data'),
                  children: (
                    <Space orientation="vertical" size={10} style={{ width: '100%' }}>
                      <Descriptions size="small" bordered column={2}>
                        <Descriptions.Item label={text('回滚点已创建', 'Rollback Created')}>{bundle.rollbackPoint.created ? text('是', 'Yes') : text('否（预演）', 'No (Dry-Run)')}</Descriptions.Item>
                        <Descriptions.Item label={text('备份 ID', 'Backup ID')}><Typography.Text code>{bundle.rollbackPoint.backupId ?? '-'}</Typography.Text></Descriptions.Item>
                        <Descriptions.Item label={text('运行时版本', 'Runtime Version')}>{bundle.rollbackPoint.visionStudioVersion}</Descriptions.Item>
                        <Descriptions.Item label={text('数据库架构', 'Schema Version')}>v{bundle.rollbackPoint.schemaVersion}</Descriptions.Item>
                        <Descriptions.Item label={text('恢复指令', 'Restore Instructions')} span={2}>{bundle.rollbackPoint.restoreInstructions}</Descriptions.Item>
                      </Descriptions>
                      <Table<FieldDataProtectionEntry>
                        size="small"
                        rowKey="category"
                        pagination={false}
                        dataSource={bundle.rollbackPoint.protectedData}
                        columns={[
                          { title: text('现场数据类型', 'Field Data Category'), dataIndex: 'label', width: 230 },
                          { title: text('记录/文件数', 'Records'), dataIndex: 'recordCount', width: 100 },
                          { title: text('回滚保护', 'Protected'), dataIndex: 'protectedByRollback', width: 90, render: (v: boolean) => <Tag color={v ? 'green' : 'red'}>{v ? text('已保护', 'Yes') : text('否', 'No')}</Tag> },
                          { title: text('状态', 'Status'), dataIndex: 'integrityStatus', width: 100 },
                          { title: text('存储位置', 'Location'), dataIndex: 'storageLocation', width: 260 },
                          { title: text('详情', 'Notes'), dataIndex: 'notes' }
                        ]}
                      />
                    </Space>
                  )
                },
                {
                  key: '5',
                  label: text('5. 现场验证清单', '5. Verification Checklist'),
                  children: (
                    <Table<SiteVerificationChecklistItem>
                      size="small"
                      rowKey="id"
                      pagination={false}
                      dataSource={bundle.verificationChecklist.items}
                      columns={[
                        { title: text('优先级', 'Priority'), dataIndex: 'priority', width: 120, render: (v: string) => <Tag color={v === 'P0-Blocker' ? 'red' : 'blue'}>{v}</Tag> },
                        { title: text('分类', 'Category'), dataIndex: 'category', width: 140 },
                        { title: text('检查项', 'Check Item'), dataIndex: 'title', width: 260 },
                        { title: text('验证步骤', 'Steps'), dataIndex: 'verificationSteps', render: (v: string[]) => v.join('；') },
                        { title: text('通过标准', 'Pass Criteria'), dataIndex: 'passCriteria', width: 240 }
                      ]}
                    />
                  )
                }
              ]}
            />
          </>
        )}
      </Space>
    </Modal>
  );
}
