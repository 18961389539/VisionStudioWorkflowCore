import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import {
  Alert, Button, Card, Checkbox, Form, Input, InputNumber, Modal, Popconfirm, Select, Space, Switch, Table, Tabs, Tag, Typography, message
} from 'antd';
import type { ContractDto } from '../domain/types';
import { apiFetch } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { ai, security } from '../services/endpoints';
import { localizeStatus } from '../i18n';
import { useSecurityAccount } from '../services/security';
import { useI18n } from '../i18n/provider';
import type { Lang } from '../i18n/lang';

type SecurityUserDto = ContractDto<'SecurityUserDto'>;
type ServiceTokenDto = ContractDto<'ServiceTokenDto'>;
type ServiceTokenCreated = ContractDto<'ServiceTokenCreated'>;
type AuditEventDto = ContractDto<'AuditEventDto'>;
type AuditChainVerification = ContractDto<'AuditChainVerification'>;
type SecurityAuditAnomaly = {
  anomalyType: string;
  severity: string;
  title: string;
  description: string;
  occurrenceCount: number;
  relatedActors: string[];
  relatedActions: string[];
};
type SecurityAuditExplainResponse = {
  evaluationId: string;
  lookbackHours: number;
  inspectedEventCount: number;
  failedEventCount: number;
  chainValid: boolean;
  chainCheckedCount: number;
  chainFirstInvalidSeq?: number | null;
  chainFirstInvalidReason?: string | null;
  riskLevel: string;
  anomalies: SecurityAuditAnomaly[];
  summary: string;
  narrative: string;
  providerId: string;
  modelVersion: string;
  aiUsed: boolean;
  auditTraceId: string;
  createdAt: string;
};
// 2026-12-18 权限细化：6 角色 + 遗留 Engineer（存量账号保留，持有全部工程域能力）。
type UserRole = 'Operator' | 'ProcessEngineer' | 'VisionEngineer' | 'DeviceEngineer' | 'Engineer' | 'Administrator' | 'Auditor';

const txt = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

function roleOptions(lang: Lang): Array<{ value: UserRole; label: string }> {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { value: 'Operator', label: text('操作员 (Operator)', 'Operator') },
    { value: 'ProcessEngineer', label: text('工艺工程师 (Process Engineer)', 'Process Engineer') },
    { value: 'VisionEngineer', label: text('视觉工程师 (Vision Engineer)', 'Vision Engineer') },
    { value: 'DeviceEngineer', label: text('设备工程师 (Device Engineer)', 'Device Engineer') },
    { value: 'Administrator', label: text('管理员 (Administrator)', 'Administrator') },
    { value: 'Auditor', label: text('审计员 (Auditor)', 'Auditor') },
    { value: 'Engineer', label: text('工程师-兼容 (Engineer, legacy)', 'Engineer (legacy)') },
  ];
}

function serviceScopeOptions(lang: Lang) {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { value: 'results:read', label: text('results:read · 读取追溯与统计', 'results:read · Read traces and statistics') },
    { value: 'stations:read', label: text('stations:read · 读取工位状态', 'stations:read · Read station status') },
    { value: 'stations:deliver', label: text('stations:deliver · 接收下发配方', 'stations:deliver · Receive delivered recipes') },
    { value: 'stations:control', label: text('stations:control · 启停生产', 'stations:control · Start and stop production') },
    { value: 'runs:run', label: text('runs:run · 触发流程运行', 'runs:run · Trigger workflow runs') },
  ];
}

type Props = { open: boolean; onClose: () => void };

export default function SecurityAdminPanel({ open, onClose }: Props) {
  const { lang } = useI18n();
  const langRef = useRef(lang);
  langRef.current = lang;
  const text = useCallback((zh: string, en: string) => txt(langRef.current, zh, en), []);
  const roleItems = useMemo(() => roleOptions(lang), [lang]);
  const scopeItems = useMemo(() => serviceScopeOptions(lang), [lang]);
  const { enabled: securityEnabled, user } = useSecurityAccount();
  const canAdmin = !securityEnabled || user?.role === 'Administrator';
  const [messageApi, contextHolder] = message.useMessage();
  const [activeTab, setActiveTab] = useState<'users' | 'tokens' | 'audit'>('users');
  const [busyKey, setBusyKey] = useState<string>();
  const [loadError, setLoadError] = useState<string>();

  const [users, setUsers] = useState<SecurityUserDto[]>([]);
  const [createUserOpen, setCreateUserOpen] = useState(false);
  const [editingUser, setEditingUser] = useState<SecurityUserDto>();
  const [resetUser, setResetUser] = useState<SecurityUserDto>();
  const [createUserForm] = Form.useForm<{ username: string; displayName: string; role: UserRole; password: string }>();
  const [editUserForm] = Form.useForm<{ displayName: string; role: UserRole; enabled: boolean }>();
  const [resetPasswordForm] = Form.useForm<{ password: string }>();

  const [tokens, setTokens] = useState<ServiceTokenDto[]>([]);
  const [createTokenOpen, setCreateTokenOpen] = useState(false);
  const [revealedToken, setRevealedToken] = useState<ServiceTokenCreated>();
  const [createTokenForm] = Form.useForm<{ name: string; scopes: string[]; expiresInDays?: number }>();

  const [auditEvents, setAuditEvents] = useState<AuditEventDto[]>([]);
  const [auditUsername, setAuditUsername] = useState('');
  const [auditAction, setAuditAction] = useState('');
  const [verification, setVerification] = useState<AuditChainVerification>();
  const [auditAiLookbackHours, setAuditAiLookbackHours] = useState<number>(24);
  const [auditAiResult, setAuditAiResult] = useState<SecurityAuditExplainResponse>();
  const [auditAiError, setAuditAiError] = useState<string>();

  const buildAuditUrl = useCallback(() => {
    const params = new URLSearchParams({ offset: '0', limit: '100' });
    if (auditUsername.trim()) params.set('username', auditUsername.trim());
    if (auditAction.trim()) params.set('action', auditAction.trim());
    return security.audit(params.toString());
  }, [auditAction, auditUsername]);

  const refreshAll = useCallback(async () => {
    if (!canAdmin) return;
    setLoadError(undefined);
    try {
      const [usersRes, tokensRes, auditRes] = await Promise.all([
        apiFetch(security.users),
        apiFetch(security.serviceTokens),
        apiFetch(buildAuditUrl()),
      ]);
      const failures: string[] = [];
      if (usersRes.ok) setUsers(await usersRes.json() as SecurityUserDto[]);
      else failures.push(await responseErrorMessage(usersRes, text('用户列表读取失败', 'Failed to read the user list')));

      if (tokensRes.ok) setTokens(await tokensRes.json() as ServiceTokenDto[]);
      else failures.push(await responseErrorMessage(tokensRes, text('服务令牌读取失败', 'Failed to read service tokens')));

      if (auditRes.ok) setAuditEvents(await auditRes.json() as AuditEventDto[]);
      else failures.push(await responseErrorMessage(auditRes, text('审计日志读取失败', 'Failed to read the audit log')));

      if (failures.length > 0) setLoadError(failures.join('；'));
    } catch (ex) {
      setLoadError(ex instanceof Error ? ex.message : text('安全管理数据读取失败', 'Failed to read security administration data'));
    }
  }, [buildAuditUrl, canAdmin, text]);

  useEffect(() => {
    if (open && canAdmin) void refreshAll();
  }, [open, canAdmin, refreshAll]);

  const queryAudit = async () => {
    setBusyKey('audit-query');
    try {
      const res = await apiFetch(buildAuditUrl());
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('审计日志查询失败', 'Audit log query failed')));
      setAuditEvents(await res.json() as AuditEventDto[]);
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('审计日志查询失败', 'Audit log query failed'));
    } finally {
      setBusyKey(undefined);
    }
  };

  const verifyAuditChain = async () => {
    setBusyKey('audit-verify');
    try {
      const res = await apiFetch(security.verifyAudit);
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('审计链校验失败', 'Audit chain verification failed')));
      const result = await res.json() as AuditChainVerification;
      setVerification(result);
      if (result.valid) messageApi.success(text(`审计链校验通过（共校验 ${result.checked} 条）`, `Audit chain verified (${result.checked} entries checked)`));
      else messageApi.error(text(`发现异常：第 ${result.firstInvalidSeq ?? '?'} 条 (${result.firstInvalidReason ?? 'unknown'})`, `Anomaly found: entry ${result.firstInvalidSeq ?? '?'} (${result.firstInvalidReason ?? 'unknown'})`));
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('审计链校验失败', 'Audit chain verification failed'));
    } finally {
      setBusyKey(undefined);
    }
  };

  const explainAuditWithAi = async () => {
    setBusyKey('audit-ai');
    setAuditAiError(undefined);
    try {
      const res = await apiFetch(ai.securityAuditExplain, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          lookbackHours: auditAiLookbackHours,
          maxEvents: 500,
          useAiNarrative: true,
        }),
      });
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('AI 审计异常分析失败', 'AI audit anomaly analysis failed')));
      const result = await res.json() as SecurityAuditExplainResponse;
      setAuditAiResult(result);
    } catch (ex) {
      const errMsg = ex instanceof Error ? ex.message : text('AI 审计异常分析失败', 'AI audit anomaly analysis failed');
      setAuditAiError(errMsg);
      messageApi.error(errMsg);
    } finally {
      setBusyKey(undefined);
    }
  };

  const severityColor = (level: string) => {
    switch (level) {
      case 'Critical':
        return 'red';
      case 'High':
        return 'volcano';
      case 'Medium':
        return 'gold';
      default:
        return 'green';
    }
  };

  const riskLevelText = (level: string) => {
    switch (level) {
      case 'Critical':
        return text('严重 (Critical)', 'Critical');
      case 'High':
        return text('高风险 (High)', 'High');
      case 'Medium':
        return text('中风险 (Medium)', 'Medium');
      case 'Low':
        return text('低风险 (Low)', 'Low');
      default:
        return level;
    }
  };

  const createUser = async () => {
    const values = await createUserForm.validateFields();
    setBusyKey('user-create');
    try {
      const res = await apiFetch(security.users, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(values),
      });
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('创建用户失败', 'Failed to create the user')));
      messageApi.success(text(`已创建用户 ${values.username}`, `Created user ${values.username}`));
      setCreateUserOpen(false);
      createUserForm.resetFields();
      await refreshAll();
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('创建用户失败', 'Failed to create the user'));
    } finally {
      setBusyKey(undefined);
    }
  };

  const saveEditUser = async () => {
    if (!editingUser) return;
    const values = await editUserForm.validateFields();
    setBusyKey(`user-edit:${editingUser.id}`);
    try {
      const res = await apiFetch(security.user(editingUser.id), {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(values),
      });
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('更新用户失败', 'Failed to update the user')));
      messageApi.success(text(`已更新用户 ${editingUser.username}`, `Updated user ${editingUser.username}`));
      setEditingUser(undefined);
      await refreshAll();
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('更新用户失败', 'Failed to update the user'));
    } finally {
      setBusyKey(undefined);
    }
  };

  const submitResetPassword = async () => {
    if (!resetUser) return;
    const values = await resetPasswordForm.validateFields();
    setBusyKey(`user-reset:${resetUser.id}`);
    try {
      const res = await apiFetch(security.resetPassword(resetUser.id), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(values),
      });
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('重置密码失败', 'Failed to reset the password')));
      messageApi.success(text(`已重置 ${resetUser.username} 的密码（原会话已注销）`, `Reset the password for ${resetUser.username} (existing sessions signed out)`));
      setResetUser(undefined);
      resetPasswordForm.resetFields();
      await refreshAll();
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('重置密码失败', 'Failed to reset the password'));
    } finally {
      setBusyKey(undefined);
    }
  };

  const unlockUser = async (target: SecurityUserDto) => {
    setBusyKey(`user-unlock:${target.id}`);
    try {
      const res = await apiFetch(security.unlock(target.id), { method: 'POST' });
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('解锁账号失败', 'Failed to unlock the account')));
      messageApi.success(text(`已解锁账号 ${target.username}`, `Unlocked account ${target.username}`));
      await refreshAll();
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('解锁账号失败', 'Failed to unlock the account'));
    } finally {
      setBusyKey(undefined);
    }
  };

  const createServiceToken = async () => {
    const values = await createTokenForm.validateFields();
    setBusyKey('token-create');
    try {
      const res = await apiFetch(security.serviceTokens, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          name: values.name.trim(),
          scopes: values.scopes,
          expiresInDays: values.expiresInDays ?? null,
        }),
      });
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('签发服务令牌失败', 'Failed to issue the service token')));
      const created = await res.json() as ServiceTokenCreated;
      setRevealedToken(created);
      setCreateTokenOpen(false);
      createTokenForm.resetFields();
      messageApi.success(text(`已签发服务令牌 ${created.details.name}`, `Issued service token ${created.details.name}`));
      await refreshAll();
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('签发服务令牌失败', 'Failed to issue the service token'));
    } finally {
      setBusyKey(undefined);
    }
  };

  const rotateToken = async (target: ServiceTokenDto) => {
    setBusyKey(`token-rotate:${target.id}`);
    try {
      const res = await apiFetch(security.rotateServiceToken(target.id), { method: 'POST' });
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('轮换服务令牌失败', 'Failed to rotate the service token')));
      const rotated = await res.json() as ServiceTokenCreated;
      setRevealedToken(rotated);
      messageApi.success(text(`已轮换令牌 ${target.name}，旧密钥立即失效`, `Rotated token ${target.name}; the previous secret is now invalid`));
      await refreshAll();
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('轮换服务令牌失败', 'Failed to rotate the service token'));
    } finally {
      setBusyKey(undefined);
    }
  };

  const revokeToken = async (target: ServiceTokenDto) => {
    setBusyKey(`token-revoke:${target.id}`);
    try {
      const res = await apiFetch(security.revokeServiceToken(target.id), { method: 'POST' });
      if (!res.ok) throw new Error(await responseErrorMessage(res, text('吊销服务令牌失败', 'Failed to revoke the service token')));
      messageApi.success(text(`已吊销令牌 ${target.name}`, `Revoked token ${target.name}`));
      await refreshAll();
    } catch (ex) {
      messageApi.error(ex instanceof Error ? ex.message : text('吊销服务令牌失败', 'Failed to revoke the service token'));
    } finally {
      setBusyKey(undefined);
    }
  };

  return (
    <Modal open={open} onCancel={onClose} footer={null} width="min(1160px, calc(100vw - 32px))" title={text('安全与运维管理 · 用户 / 服务令牌 / 审计', 'Security & operations · Users / Service tokens / Audit')} destroyOnHidden>
      {contextHolder}
      {!canAdmin ? (
        <Alert
          type="warning"
          showIcon
          title={text('需要管理员权限（Administrator）', 'Administrator permission required (Administrator)')}
          description={text('账号管理、服务令牌签发/吊销与审计链核验仅限管理员角色访问。', 'Account management, service token issuance/revocation, and audit chain verification are restricted to the Administrator role.')}
        />
      ) : (
        <Space orientation="vertical" size={12} style={{ width: '100%' }}>
          {loadError && <Alert type="error" showIcon title={text('部分安全管理数据加载失败', 'Some security administration data failed to load')} description={loadError} action={<Button size="small" onClick={() => void refreshAll()}>{text('重试', 'Retry')}</Button>} />}
          <Tabs
            activeKey={activeTab}
            onChange={(key) => setActiveTab(key as 'users' | 'tokens' | 'audit')}
            items={[
              {
                key: 'users',
                label: text('用户管理', 'Users'),
                children: (
                  <Space orientation="vertical" size={10} style={{ width: '100%' }}>
                    <Space>
                      <Button type="primary" onClick={() => { createUserForm.setFieldsValue({ role: 'Operator' }); setCreateUserOpen(true); }}>{text('新建用户', 'New user')}</Button>
                      <Button onClick={() => void refreshAll()}>{text('刷新', 'Refresh')}</Button>
                    </Space>
                    <Table<SecurityUserDto>
                      size="small"
                      rowKey="id"
                      dataSource={users}
                      pagination={{ pageSize: 8 }}
                      columns={[
                        { title: text('用户名', 'Username'), dataIndex: 'username' },
                        { title: text('显示名称', 'Display name'), dataIndex: 'displayName' },
                        { title: text('角色', 'Role'), dataIndex: 'role', width: 150, render: (v: string) => <Tag color={v === 'Administrator' ? 'red' : v === 'Auditor' ? 'purple' : v === 'Engineer' ? 'blue' : v === 'Operator' ? 'green' : 'geekblue'}>{localizeStatus(v)}</Tag> },
                        { title: text('状态', 'Status'), width: 90, render: (_, row) => <Tag color={row.enabled ? 'green' : 'default'}>{row.enabled ? text('启用', 'Enabled') : text('停用', 'Disabled')}</Tag> },
                        { title: text('最近登录', 'Last login'), width: 170, render: (_, row) => row.lastLoginAt ? new Date(row.lastLoginAt).toLocaleString('zh-CN') : '—' },
                        {
                          title: text('操作', 'Actions'),
                          width: 240,
                          render: (_, row) => (
                            <Space size="small">
                              <Button size="small" onClick={() => {
                                setEditingUser(row);
                                editUserForm.setFieldsValue({ displayName: row.displayName, role: row.role as UserRole, enabled: row.enabled });
                              }}>{text('编辑', 'Edit')}</Button>
                              <Button size="small" onClick={() => { setResetUser(row); resetPasswordForm.resetFields(); }}>{text('重置密码', 'Reset password')}</Button>
                              <Button size="small" loading={busyKey === `user-unlock:${row.id}`} onClick={() => void unlockUser(row)}>{text('解锁', 'Unlock')}</Button>
                            </Space>
                          ),
                        },
                      ]}
                    />
                  </Space>
                ),
              },
              {
                key: 'tokens',
                label: text('服务令牌 (MES/上位机)', 'Service tokens (MES/host)'),
                children: (
                  <Space orientation="vertical" size={10} style={{ width: '100%' }}>
                    {revealedToken && (
                      <Alert
                        type="warning"
                        showIcon
                        closable
                        onClose={() => setRevealedToken(undefined)}
                        title={text(`令牌「${revealedToken.details.name}」明文仅本次可见`, `The plaintext token "${revealedToken.details.name}" is shown only this once`)}
                        description={
                          <Space orientation="vertical" size={4}>
                            <Typography.Text copyable code>{revealedToken.token}</Typography.Text>
                            <Typography.Text type="secondary">{text(`请立即复制到 MES 或上位机密钥库；刷新或关闭后系统只保留前缀 ${revealedToken.details.prefix}。`, `Copy it into the MES or host secret store now; after a refresh or close only the prefix ${revealedToken.details.prefix} is kept.`)}</Typography.Text>
                          </Space>
                        }
                      />
                    )}
                    <Space>
                      <Button type="primary" onClick={() => { createTokenForm.setFieldsValue({ scopes: ['results:read'], expiresInDays: 180 }); setCreateTokenOpen(true); }}>{text('签发令牌', 'Issue token')}</Button>
                      <Button onClick={() => void refreshAll()}>{text('刷新', 'Refresh')}</Button>
                    </Space>
                    <Table<ServiceTokenDto>
                      size="small"
                      rowKey="id"
                      dataSource={tokens}
                      pagination={{ pageSize: 8 }}
                      columns={[
                        { title: text('名称', 'Name'), dataIndex: 'name' },
                        { title: text('前缀', 'Prefix'), dataIndex: 'prefix', width: 130, render: (v: string) => <code>{v}</code> },
                        { title: text('作用域', 'Scopes'), dataIndex: 'scopes', render: (scopes: string[]) => <Space wrap size={4}>{scopes.map((s) => <Tag key={s}>{s}</Tag>)}</Space> },
                        { title: text('状态', 'Status'), width: 90, render: (_, row) => row.revokedAt ? <Tag color="red">{text('已吊销', 'Revoked')}</Tag> : <Tag color="green">{text('有效', 'Active')}</Tag> },
                        { title: text('最近使用', 'Last used'), width: 170, render: (_, row) => row.lastUsedAt ? new Date(row.lastUsedAt).toLocaleString('zh-CN') : '—' },
                        { title: text('过期时间', 'Expires at'), width: 170, render: (_, row) => row.expiresAt ? new Date(row.expiresAt).toLocaleString('zh-CN') : text('永不过期', 'Never expires') },
                        {
                          title: text('操作', 'Actions'),
                          width: 160,
                          render: (_, row) => (
                            <Space size="small">
                              <Popconfirm title={text('轮换服务令牌', 'Rotate service token')} description={text('轮换会生成新密钥并使当前密钥立即失效，确认继续？', 'Rotating generates a new secret and invalidates the current one immediately. Continue?')} okText={text('轮换', 'Rotate')} cancelText={text('取消', 'Cancel')} onConfirm={() => void rotateToken(row)}>
                                <Button size="small" disabled={Boolean(row.revokedAt)} loading={busyKey === `token-rotate:${row.id}`}>{text('轮换', 'Rotate')}</Button>
                              </Popconfirm>
                              <Popconfirm title={text('吊销服务令牌', 'Revoke service token')} description={text(`吊销后「${row.name}」无法再访问接口且不可恢复。`, `Once revoked, "${row.name}" can no longer call the API and cannot be restored.`)} okText={text('吊销', 'Revoke')} cancelText={text('取消', 'Cancel')} okButtonProps={{ danger: true }} onConfirm={() => void revokeToken(row)}>
                                <Button size="small" danger disabled={Boolean(row.revokedAt)} loading={busyKey === `token-revoke:${row.id}`}>{text('吊销', 'Revoke')}</Button>
                              </Popconfirm>
                            </Space>
                          ),
                        },
                      ]}
                    />
                  </Space>
                ),
              },
              {
                key: 'audit',
                label: text('审计日志与链校验', 'Audit log & chain verification'),
                children: (
                  <Space orientation="vertical" size={10} style={{ width: '100%' }}>
                    <Space wrap>
                      <Input style={{ width: 180 }} placeholder={text('按用户名筛选', 'Filter by username')} value={auditUsername} onChange={(e) => setAuditUsername(e.target.value)} onPressEnter={() => void queryAudit()} />
                      <Input style={{ width: 220 }} placeholder={text('按动作筛选，如 job.publish', 'Filter by action, e.g. job.publish')} value={auditAction} onChange={(e) => setAuditAction(e.target.value)} onPressEnter={() => void queryAudit()} />
                      <Button loading={busyKey === 'audit-query'} onClick={() => void queryAudit()}>{text('查询', 'Query')}</Button>
                      <Button type="primary" ghost loading={busyKey === 'audit-verify'} onClick={() => void verifyAuditChain()}>{text('校验审计链完整性', 'Verify audit chain integrity')}</Button>
                      <Select
                        aria-label={text('AI 分析时间窗口', 'AI analysis window')}
                        style={{ width: 120 }}
                        value={auditAiLookbackHours}
                        onChange={(v) => setAuditAiLookbackHours(v)}
                        options={[
                          { value: 24, label: text('近 24 小时', 'Last 24h') },
                          { value: 72, label: text('近 72 小时', 'Last 72h') },
                          { value: 168, label: text('近 7 天', 'Last 7d') },
                        ]}
                      />
                      <Button type="primary" loading={busyKey === 'audit-ai'} onClick={() => void explainAuditWithAi()}>{text('AI 审计异常分析', 'AI Audit Anomaly Analysis')}</Button>
                    </Space>
                    {auditAiError && (
                      <Alert
                        type="error"
                        showIcon
                        closable
                        onClose={() => setAuditAiError(undefined)}
                        title={text('AI 审计异常分析失败', 'AI audit anomaly analysis failed')}
                        description={auditAiError}
                      />
                    )}
                    {auditAiResult && (
                      <Card
                        size="small"
                        title={
                          <Space wrap>
                            <span>{text('AI 安全审计异常解读', 'AI Security Audit Anomaly Analysis')}</span>
                            <Tag color={severityColor(auditAiResult.riskLevel)}>
                              {text('风险等级：', 'Risk: ')}{riskLevelText(auditAiResult.riskLevel)}
                            </Tag>
                            <Tag color={auditAiResult.chainValid ? 'green' : 'red'}>
                              {auditAiResult.chainValid
                                ? text(`哈希链健康（已核验 ${auditAiResult.chainCheckedCount} 条）`, `Hash chain healthy (${auditAiResult.chainCheckedCount} checked)`)
                                : text(`哈希链异常（序号 ${auditAiResult.chainFirstInvalidSeq ?? '?'}）`, `Hash chain broken (seq ${auditAiResult.chainFirstInvalidSeq ?? '?'})`)}
                            </Tag>
                            <Tag color="blue">{text('只读分析 · 不自动修改用户或策略', 'Read-only · No auto-changes')}</Tag>
                          </Space>
                        }
                        extra={
                          <Space size={6}>
                            <Typography.Text type="secondary">
                              {auditAiResult.aiUsed
                                ? `${auditAiResult.providerId} · ${auditAiResult.modelVersion}`
                                : text('离线规则引擎', 'Local rules')}
                            </Typography.Text>
                            <Button size="small" type="text" onClick={() => setAuditAiResult(undefined)}>{text('收起', 'Dismiss')}</Button>
                          </Space>
                        }
                      >
                        <Space orientation="vertical" size={8} style={{ width: '100%' }}>
                          <Typography.Text strong>{auditAiResult.summary}</Typography.Text>
                          <Space wrap size={12}>
                            <Typography.Text type="secondary">
                              {text(
                                `时间窗口：近 ${auditAiResult.lookbackHours} 小时 · 检查事件 ${auditAiResult.inspectedEventCount} 条 · 失败 ${auditAiResult.failedEventCount} 条`,
                                `Window: last ${auditAiResult.lookbackHours}h · Inspected ${auditAiResult.inspectedEventCount} events · Failed ${auditAiResult.failedEventCount}`
                              )}
                            </Typography.Text>
                            {!auditAiResult.chainValid && auditAiResult.chainFirstInvalidReason && (
                              <Typography.Text type="danger">
                                {text(`断链原因：${auditAiResult.chainFirstInvalidReason}`, `Chain error: ${auditAiResult.chainFirstInvalidReason}`)}
                              </Typography.Text>
                            )}
                            <Typography.Text type="secondary">
                              {text(`追踪号：${auditAiResult.auditTraceId}`, `Trace: ${auditAiResult.auditTraceId}`)}
                            </Typography.Text>
                          </Space>
                          {auditAiResult.narrative && auditAiResult.narrative !== auditAiResult.summary && (
                            <Typography.Paragraph style={{ marginBottom: 0, whiteSpace: 'pre-wrap' }}>
                              {auditAiResult.narrative}
                            </Typography.Paragraph>
                          )}
                          {auditAiResult.anomalies.length === 0 ? (
                            <Alert
                              type="success"
                              showIcon
                              title={text('统计窗口内未检测到高频登录失败、非工作时段变更或审批拒绝聚集等异常', 'No anomalies such as login failure spikes, off-hours changes, or approval rejection clusters detected')}
                            />
                          ) : (
                            <Space orientation="vertical" size={6} style={{ width: '100%' }}>
                              {auditAiResult.anomalies.map((item, idx) => (
                                <Card key={`${item.anomalyType}-${idx}`} size="small" type="inner">
                                  <Space orientation="vertical" size={4} style={{ width: '100%' }}>
                                    <Space wrap>
                                      <Tag color={severityColor(item.severity)}>{item.severity}</Tag>
                                      <Typography.Text strong>{item.title}</Typography.Text>
                                      <Tag>{text(`${item.occurrenceCount} 次`, `${item.occurrenceCount}x`)}</Tag>
                                      <Typography.Text type="secondary"><code>{item.anomalyType}</code></Typography.Text>
                                    </Space>
                                    <Typography.Text>{item.description}</Typography.Text>
                                    {(item.relatedActors.length > 0 || item.relatedActions.length > 0) && (
                                      <Space wrap size={8}>
                                        {item.relatedActors.length > 0 && (
                                          <Typography.Text type="secondary">
                                            {text('涉及账号：', 'Actors: ')}{item.relatedActors.join(', ')}
                                          </Typography.Text>
                                        )}
                                        {item.relatedActions.length > 0 && (
                                          <Typography.Text type="secondary">
                                            {text('涉及动作：', 'Actions: ')}{item.relatedActions.join(', ')}
                                          </Typography.Text>
                                        )}
                                      </Space>
                                    )}
                                  </Space>
                                </Card>
                              ))}
                            </Space>
                          )}
                        </Space>
                      </Card>
                    )}
                    {verification && (
                      <Alert
                        type={verification.valid ? 'success' : 'error'}
                        showIcon
                        title={verification.valid
                          ? text(`审计哈希链完整（已核验 ${verification.checked} 条）`, `Audit hash chain intact (${verification.checked} entries verified)`)
                          : text(`审计哈希链校验失败（异常序号 ${verification.firstInvalidSeq ?? '未知'}）`, `Audit hash chain verification failed (first invalid seq ${verification.firstInvalidSeq ?? 'unknown'})`)}
                        description={verification.valid
                          ? text(`最新序号 ${verification.lastSeq ?? 0} · 校验时间 ${new Date(verification.verifiedAt).toLocaleString('zh-CN')}`, `Last sequence ${verification.lastSeq ?? 0} · verified at ${new Date(verification.verifiedAt).toLocaleString('en-US')}`)
                          : text(`原因：${verification.firstInvalidReason ?? 'unknown'}`, `Reason: ${verification.firstInvalidReason ?? 'unknown'}`)}
                      />
                    )}
                    <Table<AuditEventDto>
                      size="small"
                      rowKey="sequence"
                      dataSource={auditEvents}
                      pagination={{ pageSize: 10 }}
                      columns={[
                        { title: text('序号', 'Seq'), dataIndex: 'sequence', width: 70 },
                        { title: text('时间', 'Time'), dataIndex: 'at', width: 170, render: (v: string) => new Date(v).toLocaleString('zh-CN') },
                        { title: text('用户 / 角色', 'User / role'), width: 180, render: (_, row) => `${row.username ?? text('匿名', 'anonymous')} (${localizeStatus(row.role) ?? '—'})` },
                        { title: text('动作', 'Action'), dataIndex: 'action', width: 190 },
                        { title: text('目标', 'Target'), dataIndex: 'target', width: 160, ellipsis: true, render: (v?: string | null) => v ?? '—' },
                        { title: text('状态', 'Status'), width: 90, render: (_, row) => <Tag color={row.success ? 'green' : 'red'}>{row.statusCode}</Tag> },
                        { title: text('路径', 'Path'), width: 200, ellipsis: true, render: (_, row) => <code>{row.method} {row.path}</code> },
                        { title: text('来源 IP', 'Client IP'), dataIndex: 'clientIp', width: 130, render: (v?: string | null) => v ?? '—' },
                      ]}
                    />
                  </Space>
                ),
              },
            ]}
          />
        </Space>
      )}

      <Modal open={createUserOpen} title={text('新建安全用户', 'New security user')} okText={text('创建', 'Create')} cancelText={text('取消', 'Cancel')} confirmLoading={busyKey === 'user-create'} onCancel={() => setCreateUserOpen(false)} onOk={() => void createUser()} destroyOnHidden>
        <Form form={createUserForm} layout="vertical">
          <Form.Item name="username" label={text('用户名', 'Username')} rules={[{ required: true, min: 3, max: 64, message: text('用户名需 3–64 个字符', 'Username must be 3–64 characters') }]}>
            <Input placeholder={text('例如 op-line1', 'e.g. op-line1')} />
          </Form.Item>
          <Form.Item name="displayName" label={text('显示名称', 'Display name')} rules={[{ max: 128 }]}>
            <Input placeholder={text('例如 一号产线操作员', 'e.g. Line 1 operator')} />
          </Form.Item>
          <Form.Item name="role" label={text('角色', 'Role')} rules={[{ required: true }]}>
            <Select options={roleItems} />
          </Form.Item>
          <Form.Item name="password" label={text('初始密码', 'Initial password')} rules={[{ required: true, min: 10, max: 256, message: text('密码需 10–256 个字符', 'Password must be 10–256 characters') }]}>
            <Input.Password />
          </Form.Item>
        </Form>
      </Modal>

      <Modal open={Boolean(editingUser)} title={text(`编辑用户 · ${editingUser?.username ?? ''}`, `Edit user · ${editingUser?.username ?? ''}`)} okText={text('保存', 'Save')} cancelText={text('取消', 'Cancel')} confirmLoading={Boolean(editingUser && busyKey === `user-edit:${editingUser.id}`)} onCancel={() => setEditingUser(undefined)} onOk={() => void saveEditUser()} destroyOnHidden>
        <Form form={editUserForm} layout="vertical">
          <Form.Item name="displayName" label={text('显示名称', 'Display name')} rules={[{ max: 128 }]}>
            <Input />
          </Form.Item>
          <Form.Item name="role" label={text('角色', 'Role')} rules={[{ required: true }]}>
            <Select options={roleItems} />
          </Form.Item>
          <Form.Item name="enabled" label={text('启用状态', 'Enabled state')} valuePropName="checked">
            <Switch checkedChildren={text('启用', 'Enabled')} unCheckedChildren={text('停用', 'Disabled')} />
          </Form.Item>
        </Form>
      </Modal>

      <Modal open={Boolean(resetUser)} title={text(`重置密码 · ${resetUser?.username ?? ''}`, `Reset password · ${resetUser?.username ?? ''}`)} okText={text('确认重置', 'Reset')} cancelText={text('取消', 'Cancel')} confirmLoading={Boolean(resetUser && busyKey === `user-reset:${resetUser.id}`)} onCancel={() => setResetUser(undefined)} onOk={() => void submitResetPassword()} destroyOnHidden>
        <Form form={resetPasswordForm} layout="vertical">
          <Form.Item name="password" label={text('新密码（10–256 个字符）', 'New password (10–256 characters)')} rules={[{ required: true, min: 10, max: 256, message: text('密码需 10–256 个字符', 'Password must be 10–256 characters') }]}>
            <Input.Password />
          </Form.Item>
        </Form>
      </Modal>

      <Modal open={createTokenOpen} title={text('签发服务令牌', 'Issue service token')} okText={text('签发', 'Issue')} cancelText={text('取消', 'Cancel')} confirmLoading={busyKey === 'token-create'} onCancel={() => setCreateTokenOpen(false)} onOk={() => void createServiceToken()} destroyOnHidden>
        <Form form={createTokenForm} layout="vertical">
          <Form.Item name="name" label={text('令牌名称', 'Token name')} rules={[{ required: true, message: text('请填写唯一的令牌名称，如 mes-line1', 'Enter a unique token name, e.g. mes-line1') }]}>
            <Input placeholder={text('例如 mes-line1', 'e.g. mes-line1')} />
          </Form.Item>
          <Form.Item name="scopes" label={text('允许作用域', 'Allowed scopes')} rules={[{ required: true, message: text('至少选择一个作用域', 'Select at least one scope') }]}>
            <Checkbox.Group options={scopeItems} />
          </Form.Item>
          <Form.Item name="expiresInDays" label={text('有效天数（留空表示永不过期，1–3650）', 'Valid days (leave empty for no expiry, 1–3650)')}>
            <InputNumber min={1} max={3650} style={{ width: '100%' }} />
          </Form.Item>
        </Form>
      </Modal>
    </Modal>
  );
}
