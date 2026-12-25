import { useEffect, useRef, useState } from 'react';
import { Alert, Button, Card, Descriptions, Empty, Popconfirm, Space, Table, Tag, Typography, message } from 'antd';
import { apiFetch, apiJson, readJsonResponse } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { ai, templateAssets } from '../services/endpoints';
import { bytesToBase64 } from '../services/modelAssets';
import { useI18n } from '../i18n/provider';
import DataErrorAlert from './DataErrorAlert';

type TemplateVersion = {
  version: number; sha256: string; sizeBytes: number; width: number; height: number;
  contentType: string; note: string; createdAt: string; createdBy: string;
};
type TemplateAsset = {
  id: string; name: string; description: string; createdAt: string; updatedAt: string;
  latestVersion: number; versions: TemplateVersion[];
};
type TemplateGcExplainResponse = {
  totalAssets: number;
  reclaimableCount: number;
  reclaimableBytes: number;
  protectedCount: number;
  riskLevel: string;
  summary: string;
  recommendations: string[];
  auditTraceId: string;
};

const formatBytes = (value: number) => value >= 1024 * 1024
  ? `${(value / 1024 / 1024).toFixed(2)} MB`
  : value >= 1024 ? `${(value / 1024).toFixed(1)} KB` : `${value} B`;
const latest = (asset: TemplateAsset) => asset.versions.find((item) => item.version === asset.latestVersion);

/**
 * 模板图资产列表与上传（P2）。
 *
 * 尺寸由服务端解码后确定（前端只传字节），所以这里不读图片宽高——避免浏览器解码失败或声明值与实际不符。
 * 上传即创建新资产；同一张图的不同版本走 append（节点侧仍可 pin 具体版本）。
 */
export default function TemplateAssetTable() {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [assets, setAssets] = useState<TemplateAsset[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [gcLoading, setGcLoading] = useState(false);
  const [gcResult, setGcResult] = useState<TemplateGcExplainResponse | null>(null);
  const inputRef = useRef<HTMLInputElement | null>(null);
  const [messageApi, holder] = message.useMessage();

  const load = async () => {
    setBusy(true);
    try {
      const response = await apiFetch(templateAssets.list);
      if (!response.ok) {
        setError(await responseErrorMessage(response, `读取模板图资产失败（HTTP ${response.status}）`));
        return;
      }
      setAssets(await readJsonResponse<TemplateAsset[]>(response, { errorLabel: '读取模板图资产失败' }));
      setError(undefined);
    } catch (loadError) {
      setError(loadError instanceof Error ? `读取模板图资产失败：${loadError.message}` : '读取模板图资产失败：网络请求未完成');
    } finally { setBusy(false); }
  };

  useEffect(() => { void load(); }, []);

  const upload = async (file: File) => {
    setBusy(true);
    try {
      const base64 = bytesToBase64(new Uint8Array(await file.arrayBuffer()));
      const created = await apiJson<TemplateAsset>(templateAssets.create, {
        method: 'POST', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          name: file.name.replace(/\.[^.]+$/, ''),
          imageBase64: base64,
          contentType: file.type || 'image/png',
          width: 0,
          height: 0,
          note: `Uploaded ${file.name}`
        }),
        errorLabel: '上传失败'
      });
      const version = latest(created);
      messageApi.success(`已创建模板资产 ${created.id}（${version?.width ?? '?'} × ${version?.height ?? '?'}）`);
      await load();
    } catch (uploadError) {
      messageApi.error(uploadError instanceof Error ? uploadError.message : '上传失败');
    } finally {
      setBusy(false);
      if (inputRef.current) inputRef.current.value = '';
    }
  };

  const remove = async (asset: TemplateAsset) => {
    setBusy(true);
    try {
      const response = await apiFetch(templateAssets.byId(asset.id), { method: 'DELETE' });
      if (!response.ok) throw new Error(await responseErrorMessage(response, '删除失败'));
      messageApi.success(`已删除模板资产 ${asset.id}`);
      await load();
    } catch (removeError) {
      messageApi.error(removeError instanceof Error ? removeError.message : '删除失败');
    } finally { setBusy(false); }
  };

  const explainGc = async () => {
    setGcLoading(true);
    try {
      const res = await apiJson<TemplateGcExplainResponse>(ai.templatesGcExplain, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          assetKind: 'Template',
          retainLatestVersions: 1,
          useAiNarrative: false
        }),
        errorLabel: text('AI 清理影响评估失败', 'AI cleanup impact assessment failed')
      });
      setGcResult(res);
    } catch (explainError) {
      messageApi.error(explainError instanceof Error ? explainError.message : text('AI 清理影响评估失败', 'AI cleanup impact assessment failed'));
    } finally {
      setGcLoading(false);
    }
  };

  const formatRiskLevel = (level: string) => {
    switch (level) {
      case 'Low':
        return { label: text('Low (低风险)', 'Low'), color: 'success' as const };
      case 'Medium':
        return { label: text('Medium (中风险)', 'Medium'), color: 'warning' as const };
      case 'High':
        return { label: text('High (高风险)', 'High'), color: 'error' as const };
      default:
        return { label: level, color: 'default' as const };
    }
  };

  return (
    <Space orientation="vertical" style={{ width: '100%' }}>
      {holder}
      <Space wrap>
        <Button size="small" onClick={() => void load()} loading={busy}>刷新</Button>
        <Button size="small" type="primary" loading={busy} onClick={() => inputRef.current?.click()}>上传模板图</Button>
        <Button
          size="small"
          type="primary"
          ghost
          loading={gcLoading}
          onClick={() => void explainGc()}
          data-testid="ai-template-gc-explain-btn"
        >
          {text('AI 清理影响评估', 'AI Cleanup Impact Assessment')}
        </Button>
        <Typography.Text type="secondary">上传后尺寸由服务端解码确定；节点里用「从资产选择」引用。</Typography.Text>
        <input ref={inputRef} type="file" accept="image/png,image/jpeg,image/bmp,image/tiff" style={{ display: 'none' }}
          onChange={(event) => { const file = event.target.files?.[0]; if (file) void upload(file); }} />
      </Space>
      {error && <DataErrorAlert scope="模板图资产" error={error} onRetry={() => void load()} retrying={busy} />}
      {gcResult && (() => {
        const risk = formatRiskLevel(gcResult.riskLevel);
        return (
          <Card
            size="small"
            title={text('AI 清理影响评估（只读，绝不自动删除）', 'AI Cleanup Impact Assessment (Read-only, never auto-deletes)')}
            extra={<Button size="small" type="text" onClick={() => setGcResult(null)}>{text('收起', 'Close')}</Button>}
            data-testid="ai-template-gc-result"
          >
            <Space orientation="vertical" style={{ width: '100%' }} size="small">
              <Descriptions bordered size="small" column={2}>
                <Descriptions.Item label={text('可回收版本数', 'Reclaimable Versions')}>
                  <span data-testid="ai-template-gc-reclaimable-count">{gcResult.reclaimableCount}</span>
                </Descriptions.Item>
                <Descriptions.Item label={text('预计释放空间', 'Estimated Reclaimable Space')}>
                  <span data-testid="ai-template-gc-reclaimable-bytes">{formatBytes(gcResult.reclaimableBytes)}</span>
                </Descriptions.Item>
                <Descriptions.Item label={text('受保护版本数', 'Protected Versions')}>
                  <span data-testid="ai-template-gc-protected-count">{gcResult.protectedCount}</span>
                </Descriptions.Item>
                <Descriptions.Item label={text('风险等级', 'Risk Level')}>
                  <Tag color={risk.color} data-testid="ai-template-gc-risk-level">{risk.label}</Tag>
                </Descriptions.Item>
              </Descriptions>
              {gcResult.summary && (
                <Alert
                  type={risk.color === 'error' ? 'error' : risk.color === 'warning' ? 'warning' : 'info'}
                  showIcon
                  message={gcResult.summary}
                />
              )}
              {gcResult.recommendations.length > 0 && (
                <Space orientation="vertical" size={2} data-testid="ai-template-gc-recommendations">
                  <Typography.Text strong>{text('清理建议：', 'Recommendations:')}</Typography.Text>
                  {gcResult.recommendations.map((rec, index) => (
                    <Typography.Text key={index} type="secondary">• {rec}</Typography.Text>
                  ))}
                </Space>
              )}
            </Space>
          </Card>
        );
      })()}
      <Table<TemplateAsset>
        size="small"
        rowKey="id"
        loading={busy}
        dataSource={assets}
        pagination={false}
        locale={{ emptyText: <Empty description="还没有模板图资产：点「上传模板图」选一张本地图片" /> }}
        columns={[
          { title: '资产', dataIndex: 'name', render: (_: string, asset) => (
            <Space orientation="vertical" size={0}>
              <Typography.Text strong>{asset.name}</Typography.Text>
              <Typography.Text type="secondary" code>{asset.id}</Typography.Text>
            </Space>
          ) },
          { title: '最新版本', dataIndex: 'latestVersion', width: 100, render: (value: number) => <Tag>v{value}</Tag> },
          { title: '尺寸', width: 130, render: (_: unknown, asset) => {
            const version = latest(asset);
            return version ? `${version.width} × ${version.height}` : '—';
          } },
          { title: '大小', width: 100, render: (_: unknown, asset) => {
            const version = latest(asset);
            return version ? formatBytes(version.sizeBytes) : '—';
          } },
          { title: '更新时间', dataIndex: 'updatedAt', width: 180, render: (value: string) => new Date(value).toLocaleString() },
          { title: '操作', width: 100, render: (_: unknown, asset) => (
            <Popconfirm title={`删除模板图资产 ${asset.id}？`} description="被工作流节点引用时会被拒绝。"
              okText="删除" cancelText="取消" onConfirm={() => void remove(asset)}>
              <Button size="small" danger>删除</Button>
            </Popconfirm>
          ) }
        ]}
      />
    </Space>
  );
}
