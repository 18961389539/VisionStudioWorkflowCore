import { useCallback, useEffect, useRef, useState } from 'react';
import {
  Alert, Button, Card, Col, Descriptions, Input, Modal, Row, Space, Table, Tabs, Tag, Typography, message
} from 'antd';
import { apiJson } from '../services/apiClient';
import { license, systemInfo } from '../services/endpoints';
import { useI18n } from '../i18n/provider';

type ComponentItem = {
  name: string;
  version: string;
  kind: string;
  sha256?: string | null;
  status?: string | null;
};

type SystemComponentsManifest = {
  product: string;
  apiVersion: string;
  engineVersion: string;
  runtimeOs: string;
  frameworkDescription: string;
  targetDbSchemaVersion: number;
  currentDbSchemaVersion: number;
  dbSchemaUpToDate: boolean;
  hasReleaseManifest: boolean;
  hasChecksums: boolean;
  hasSignature: boolean;
  hasSbom: boolean;
  components: ComponentItem[];
};

type DeviceFingerprint = {
  fingerprint: string;
  machineName: string;
  osDescription: string;
  signals: string[];
};

type LicenseStatus = {
  effectiveMode: string;
  present: boolean;
  valid: boolean;
  expired: boolean;
  revoked: boolean;
  fingerprintMatched: boolean;
  currentFingerprint: string;
  licenseId?: string | null;
  customer?: string | null;
  tier?: string | null;
  issuedAt?: string | null;
  expiresAt?: string | null;
  daysUntilExpiry?: number | null;
  expiryWarning: boolean;
  entitledFeatures: string[];
  entitledNodeTypes: string[];
  entitledPackages: string[];
  maxWorkflowNodes?: number | null;
  maxConcurrentCameras?: number | null;
  thumbprint?: string | null;
  error?: string | null;
};

type RevokedEntry = {
  licenseId: string;
  revokedAt: string;
  reason: string;
};

type LicenseAuditEntry = {
  seq: number;
  eventType: string;
  licenseId?: string | null;
  outcome: string;
  actor: string;
  detail: string;
  target?: string | null;
  createdAt: string;
};

export default function CommercialDeliveryPanel() {
  const { lang } = useI18n();
  const langRef = useRef(lang);
  langRef.current = lang;
  const text = useCallback((zh: string, en: string) => (langRef.current === 'en' ? en : zh), []);

  const [components, setComponents] = useState<SystemComponentsManifest | null>(null);
  const [fingerprint, setFingerprint] = useState<DeviceFingerprint | null>(null);
  const [licenseStatus, setLicenseStatus] = useState<LicenseStatus | null>(null);
  const [revocations, setRevocations] = useState<RevokedEntry[]>([]);
  const [auditLogs, setAuditLogs] = useState<LicenseAuditEntry[]>([]);
  const [loading, setLoading] = useState(false);

  const [importModalOpen, setImportModalOpen] = useState(false);
  const [licenseJson, setLicenseJson] = useState('');
  const [crlModalOpen, setCrlModalOpen] = useState(false);
  const [crlJson, setCrlJson] = useState('');

  const refresh = useCallback(async () => {
    setLoading(true);
    try {
      const [comp, fp, status, rev, audit] = await Promise.all([
        apiJson<SystemComponentsManifest>(systemInfo.components),
        apiJson<DeviceFingerprint>(license.fingerprint),
        apiJson<LicenseStatus>(license.status),
        apiJson<RevokedEntry[]>(license.revocations).catch(() => []),
        apiJson<LicenseAuditEntry[]>(license.audit(100)).catch(() => [])
      ]);
      setComponents(comp);
      setFingerprint(fp);
      setLicenseStatus(status);
      setRevocations(rev);
      setAuditLogs(audit);
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('加载交付与授权信息失败', 'Failed to load delivery info'));
    } finally {
      setLoading(false);
    }
  }, [text]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const handleImportLicense = async () => {
    try {
      const payload = JSON.parse(licenseJson);
      await apiJson<LicenseStatus>(license.import, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload)
      });
      message.success(text('离线授权导入成功', 'Offline license imported'));
      setImportModalOpen(false);
      setLicenseJson('');
      await refresh();
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('导入失败', 'Import failed'));
    }
  };

  const handleImportCrl = async () => {
    try {
      const payload = JSON.parse(crlJson);
      await apiJson(license.revocations, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload)
      });
      message.success(text('授权撤销列表导入成功', 'CRL imported'));
      setCrlModalOpen(false);
      setCrlJson('');
      await refresh();
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('CRL 导入失败', 'CRL import failed'));
    }
  };

  const handleVerifyNow = async () => {
    try {
      await apiJson<LicenseStatus>(license.verify, { method: 'POST' });
      message.success(text('授权校验已执行并记录审计', 'License verified and audited'));
      await refresh();
    } catch (err) {
      message.error(err instanceof Error ? err.message : text('校验失败', 'Verify failed'));
    }
  };

  return (
    <div style={{ padding: 16 }}>
      <Space style={{ marginBottom: 12, justifyContent: 'space-between', width: '100%' }}>
        <Typography.Title level={4} style={{ margin: 0 }}>
          {text('商业交付：升级安全与授权管理', 'Commercial Delivery: Upgrade Security & Licensing')}
        </Typography.Title>
        <Button onClick={() => void refresh()} loading={loading}>{text('刷新', 'Refresh')}</Button>
      </Space>

      <Tabs
        items={[
          {
            key: 'license',
            label: text('授权管理', 'License Management'),
            children: (
              <Space direction="vertical" style={{ width: '100%' }} size="middle">
                {licenseStatus && (
                  <Alert
                    type={licenseStatus.valid ? (licenseStatus.expiryWarning ? 'warning' : 'success') : 'error'}
                    showIcon
                    title={
                      <Space>
                        <span>{text('授权状态', 'License Status')}:</span>
                        <Tag color={licenseStatus.valid ? 'green' : 'red'}>
                          {licenseStatus.valid ? text('有效', 'VALID') : text('无效/未授权', 'INVALID')}
                        </Tag>
                        <Tag color="blue">{text('模式', 'Mode')}: {licenseStatus.effectiveMode}</Tag>
                        {licenseStatus.error && <span>{licenseStatus.error}</span>}
                      </Space>
                    }
                  />
                )}

                <Card
                  size="small"
                  title={text('当前设备指纹与授权概览', 'Device Fingerprint & License Overview')}
                  extra={
                    <Space>
                      <Button size="small" onClick={() => void handleVerifyNow()}>{text('立即校验', 'Verify Now')}</Button>
                      <Button size="small" onClick={() => setCrlModalOpen(true)}>{text('导入 CRL', 'Import CRL')}</Button>
                      <Button size="small" type="primary" onClick={() => setImportModalOpen(true)}>
                        {text('导入离线授权', 'Import License')}
                      </Button>
                    </Space>
                  }
                >
                  <Descriptions size="small" column={2} bordered>
                    <Descriptions.Item label={text('设备指纹', 'Device Fingerprint')} span={2}>
                      <Typography.Text code copyable>{fingerprint?.fingerprint ?? licenseStatus?.currentFingerprint ?? '-'}</Typography.Text>
                    </Descriptions.Item>
                    <Descriptions.Item label={text('授权编号', 'License ID')}>{licenseStatus?.licenseId ?? '-'}</Descriptions.Item>
                    <Descriptions.Item label={text('客户 / 等级', 'Customer / Tier')}>
                      {licenseStatus?.customer ? `${licenseStatus.customer} (${licenseStatus.tier})` : '-'}
                    </Descriptions.Item>
                    <Descriptions.Item label={text('到期时间', 'Expires At')}>
                      {licenseStatus?.expiresAt ? `${new Date(licenseStatus.expiresAt).toLocaleDateString()} (${licenseStatus.daysUntilExpiry ?? '-'}d)` : '-'}
                    </Descriptions.Item>
                    <Descriptions.Item label={text('节点上限 / 相机上限', 'Max Nodes / Cameras')}>
                      {`${licenseStatus?.maxWorkflowNodes ?? '∞'} / ${licenseStatus?.maxConcurrentCameras ?? '∞'}`}
                    </Descriptions.Item>
                    <Descriptions.Item label={text('功能授权', 'Features')} span={2}>
                      {(licenseStatus?.entitledFeatures ?? []).map((f) => <Tag key={f}>{f}</Tag>)}
                    </Descriptions.Item>
                    <Descriptions.Item label={text('节点授权', 'Node Types')} span={2}>
                      {(licenseStatus?.entitledNodeTypes ?? []).map((n) => <Tag key={n}>{n}</Tag>)}
                    </Descriptions.Item>
                  </Descriptions>
                </Card>

                <Row gutter={12}>
                  <Col span={10}>
                    <Card size="small" title={text('授权撤销列表 (CRL)', 'Revocation List (CRL)')}>
                      <Table
                        size="small"
                        rowKey="licenseId"
                        pagination={{ pageSize: 5 }}
                        dataSource={revocations}
                        columns={[
                          { title: text('授权 ID', 'License ID'), dataIndex: 'licenseId' },
                          { title: text('原因', 'Reason'), dataIndex: 'reason' },
                          { title: text('撤销时间', 'Revoked At'), dataIndex: 'revokedAt', render: (v: string) => new Date(v).toLocaleDateString() }
                        ]}
                      />
                    </Card>
                  </Col>
                  <Col span={14}>
                    <Card size="small" title={text('授权审计日志', 'License Audit Logs')}>
                      <Table
                        size="small"
                        rowKey="seq"
                        pagination={{ pageSize: 5 }}
                        dataSource={auditLogs}
                        columns={[
                          { title: text('事件', 'Event'), dataIndex: 'eventType' },
                          { title: text('结果', 'Outcome'), dataIndex: 'outcome', render: (v: string) => <Tag color={v === 'Success' ? 'green' : v === 'Denied' ? 'red' : 'orange'}>{v}</Tag> },
                          { title: text('操作人', 'Actor'), dataIndex: 'actor' },
                          { title: text('详情', 'Detail'), dataIndex: 'detail', ellipsis: true }
                        ]}
                      />
                    </Card>
                  </Col>
                </Row>
              </Space>
            )
          },
          {
            key: 'upgrade',
            label: text('组件清单与数据库版本', 'Components & DB Migration'),
            children: (
              <Space direction="vertical" style={{ width: '100%' }} size="middle">
                {components && (
                  <Card size="small" title={text('运行时版本与完整性', 'Runtime Versions & Integrity')}>
                    <Descriptions size="small" column={3} bordered>
                      <Descriptions.Item label="API">{components.apiVersion}</Descriptions.Item>
                      <Descriptions.Item label="Engine">{components.engineVersion}</Descriptions.Item>
                      <Descriptions.Item label={text('数据库迁移版本', 'DB Schema')}>
                        <Tag color={components.dbSchemaUpToDate ? 'green' : 'orange'}>
                          v{components.currentDbSchemaVersion} / v{components.targetDbSchemaVersion}
                        </Tag>
                      </Descriptions.Item>
                      <Descriptions.Item label="manifest.json"><Tag>{components.hasReleaseManifest ? 'OK' : 'N/A'}</Tag></Descriptions.Item>
                      <Descriptions.Item label="SHA256SUMS / Signature"><Tag>{components.hasChecksums && components.hasSignature ? 'OK' : 'N/A'}</Tag></Descriptions.Item>
                      <Descriptions.Item label="SBOM (sbom.cdx.json)"><Tag>{components.hasSbom ? 'OK' : 'N/A'}</Tag></Descriptions.Item>
                    </Descriptions>
                  </Card>
                )}
                <Card size="small" title={text('组件版本清单', 'Component Version Manifest')}>
                  <Table
                    size="small"
                    rowKey={(r) => `${r.kind}-${r.name}`}
                    pagination={{ pageSize: 10 }}
                    dataSource={components?.components ?? []}
                    columns={[
                      { title: text('类型', 'Kind'), dataIndex: 'kind', width: 100 },
                      { title: text('组件名称', 'Component'), dataIndex: 'name' },
                      { title: text('版本', 'Version'), dataIndex: 'version', width: 130 },
                      { title: 'SHA-256', dataIndex: 'sha256', ellipsis: true, render: (v: string | null) => v ?? '-' },
                      { title: text('状态', 'Status'), dataIndex: 'status', width: 100 }
                    ]}
                  />
                </Card>
              </Space>
            )
          }
        ]}
      />

      <Modal
        open={importModalOpen}
        title={text('导入离线授权文件 (JSON)', 'Import Offline License (JSON)')}
        onCancel={() => setImportModalOpen(false)}
        onOk={() => void handleImportLicense()}
      >
        <Input.TextArea
          rows={10}
          value={licenseJson}
          onChange={(e) => setLicenseJson(e.target.value)}
          placeholder={text('粘贴离线授权 JSON 内容...', 'Paste signed license JSON...')}
        />
      </Modal>

      <Modal
        open={crlModalOpen}
        title={text('导入授权撤销列表 (CRL JSON)', 'Import Revocation List (CRL JSON)')}
        onCancel={() => setCrlModalOpen(false)}
        onOk={() => void handleImportCrl()}
      >
        <Input.TextArea
          rows={8}
          value={crlJson}
          onChange={(e) => setCrlJson(e.target.value)}
          placeholder={text('粘贴签名 CRL JSON 内容...', 'Paste signed CRL JSON...')}
        />
      </Modal>
    </div>
  );
}
