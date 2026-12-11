import { useCallback, useEffect, useRef, useState } from 'react';
import { Alert, Button, Empty, Input, Modal, Popconfirm, Space, Table, Tag, Typography, message } from 'antd';
import { apiFetch, apiJson, NO_TIMEOUT } from '../services/apiClient';
import { responseErrorMessage } from '../services/apiErrors';
import { modelAssets } from '../services/endpoints';
import { useI18n } from '../i18n/provider';
import DataErrorAlert from './DataErrorAlert';
import TemplateAssetTable from './TemplateAssetTable';

type VersionInfo = {
  version: number; sha256: string; sizeBytes: number; trainingConfig: string;
  sourceImageSha256: string; note: string; createdAt: string; createdBy: string;
};
type AssetDescriptor = {
  id: string; name: string; description: string; createdAt: string; updatedAt: string;
  latestVersion: number; versions: VersionInfo[];
};
type AssetReference = { workflowId: string; nodeId: string };
type GcCandidate = { assetId: string; version: number; sha256: string; sizeBytes: number };
type GcPlan = {
  candidates: GcCandidate[]; reclaimableBytes: number; totalVersions: number;
  protectedAsLatest: number; protectedByReference: number;
};

type Props = { open: boolean; onClose: () => void };

const formatBytes = (value: number) => value >= 1024 * 1024
  ? `${(value / 1024 / 1024).toFixed(2)} MB`
  : value >= 1024 ? `${(value / 1024).toFixed(1)} KB` : `${value} B`;

/**
 * 形状模型资产管理（P1）。
 *
 * 只做"看得到、改得动、删得安全"：版本字节不可变，重命名只改元数据；删除前由后端扫描工作流引用，
 * 被引用时返回 409 并把引用节点列出来——这里直接展示服务端文案，不在前端重复实现引用判断。
 */
export default function ModelAssetPanel({ open, onClose }: Props) {
  const [assets, setAssets] = useState<AssetDescriptor[]>([]);
  const [busy, setBusy] = useState(false);
  const [loadError, setLoadError] = useState<string>();
  const [renaming, setRenaming] = useState<{ asset: AssetDescriptor; name: string; description: string } | null>(null);
  const [references, setReferences] = useState<{ asset: AssetDescriptor; items: AssetReference[] } | null>(null);
  const [gcPlan, setGcPlan] = useState<GcPlan | null>(null);
  const [templateOpen, setTemplateOpen] = useState(false);
  const importInputRef = useRef<HTMLInputElement | null>(null);
  const [messageApi, holder] = message.useMessage();
  const { lang } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);

  const load = useCallback(async () => {
    setBusy(true);
    try {
      setAssets(await apiJson<AssetDescriptor[]>(modelAssets.list, { errorLabel: text('读取模型资产失败', 'Failed to load model assets') }));
      setLoadError(undefined);
    } catch (error) {
      setLoadError(error instanceof Error ? text(`读取模型资产失败：${error.message}`, `Failed to load model assets: ${error.message}`) : text('读取模型资产失败：网络请求未完成', 'Failed to load model assets: the network request did not complete'));
    } finally { setBusy(false); }
  }, [text]);

  useEffect(() => { if (open) void load(); }, [open, load]);

  const rename = async () => {
    if (!renaming) return;
    setBusy(true);
    try {
      const response = await apiFetch(modelAssets.byId(renaming.asset.id), {
        method: 'PATCH', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ name: renaming.name.trim(), description: renaming.description })
      });
      if (!response.ok) throw new Error(await responseErrorMessage(response, text(`重命名失败（HTTP ${response.status}）`, `Rename failed (HTTP ${response.status})`)));
      messageApi.success(text('已更新资产名称', 'Asset name updated'));
      setRenaming(null);
      await load();
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('重命名失败', 'Rename failed'));
    } finally { setBusy(false); }
  };

  const remove = async (asset: AssetDescriptor) => {
    setBusy(true);
    try {
      const response = await apiFetch(modelAssets.byId(asset.id), { method: 'DELETE' });
      if (response.status === 404) { messageApi.warning(text('资产已不存在，正在刷新列表', 'The asset no longer exists; refreshing the list')); await load(); return; }
      if (!response.ok) throw new Error(await responseErrorMessage(response, text('删除失败', 'Delete failed')));
      messageApi.success(text(`已删除资产 ${asset.id}`, `Deleted asset ${asset.id}`));
      await load();
    } catch (error) {
      // 409 的文案里带引用节点清单：直接展示，避免"删不掉但不知道为什么"。
      messageApi.error(error instanceof Error ? error.message : text('删除失败', 'Delete failed'));
    } finally { setBusy(false); }
  };

  const importPackage = async (file: File) => {
    setBusy(true);
    try {
      const content = await file.text();
      let payload: unknown;
      try { payload = JSON.parse(content); }
      catch { throw new Error(text(`${file.name} 不是合法的 .vsasset（JSON 解析失败）`, `${file.name} is not a valid .vsasset file (JSON parsing failed)`)); }
      const imported = await apiJson<AssetDescriptor>(modelAssets.importPackage, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload),
        // .vsasset 可能内含大块模型数据，服务端要落盘分片。
        timeoutMs: NO_TIMEOUT,
        errorLabel: text('导入失败', 'Import failed')
      });
      messageApi.success(text(`已导入资产 ${imported.id}（v${imported.latestVersion}）`, `Imported asset ${imported.id} (v${imported.latestVersion})`));
      await load();
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('导入失败', 'Import failed'));
    } finally {
      setBusy(false);
      if (importInputRef.current) importInputRef.current.value = '';
    }
  };

  const previewGc = async () => {
    setBusy(true);
    try {
      setGcPlan(await apiJson<GcPlan>(modelAssets.gcPreview, { errorLabel: text('读取回收计划失败', 'Failed to load the reclaim plan') }));
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('读取回收计划失败', 'Failed to load the reclaim plan'));
    } finally { setBusy(false); }
  };

  const applyGc = async () => {
    setBusy(true);
    try {
      const applied = await apiJson<GcPlan>(modelAssets.gc, {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ confirm: true }),
        errorLabel: text('回收失败', 'Reclaim failed')
      });
      messageApi.success(text(`已回收 ${applied.candidates.length} 个版本，释放 ${formatBytes(applied.reclaimableBytes)}`, `Reclaimed ${applied.candidates.length} versions, freeing ${formatBytes(applied.reclaimableBytes)}`));
      setGcPlan(null);
      await load();
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('回收失败', 'Reclaim failed'));
    } finally { setBusy(false); }
  };

  const showReferences = async (asset: AssetDescriptor) => {
    setBusy(true);
    try {
      setReferences({ asset, items: await apiJson<AssetReference[]>(modelAssets.references(asset.id), { errorLabel: text('读取引用失败', 'Failed to load references') }) });
    } catch (error) {
      messageApi.error(error instanceof Error ? error.message : text('读取引用失败', 'Failed to load references'));
    } finally { setBusy(false); }
  };

  return (
    <>
      {holder}
      <Modal open={open} onCancel={onClose} footer={null} width="min(1000px, calc(100vw - 32px))" title={text('模型资产', 'Model assets')}>
        <Space orientation="vertical" style={{ width: '100%' }} size="middle">
          <Space wrap>
            <Button size="small" onClick={() => void load()} loading={busy}>{text('刷新', 'Refresh')}</Button>
            <Button size="small" onClick={() => void previewGc()} loading={busy}>{text('清理未引用版本', 'Clean up unreferenced versions')}</Button>
            <Button size="small" loading={busy} onClick={() => importInputRef.current?.click()}>{text('导入 .vsasset', 'Import .vsasset')}</Button>
            <Button size="small" onClick={() => setTemplateOpen(true)}>{text('模板图资产', 'Template image assets')}</Button>
            <input ref={importInputRef} type="file" accept=".vsasset,application/json" style={{ display: 'none' }}
              onChange={(event) => { const file = event.target.files?.[0]; if (file) void importPackage(file); }} />
            <Typography.Text type="secondary">
              {text('模型字节按 SHA256 内容寻址保存；版本不可变，节点通过 modelAssetId/modelAssetVersion 引用。', 'Model bytes are stored with SHA256 content addressing; versions are immutable and nodes reference them through modelAssetId/modelAssetVersion.')}
            </Typography.Text>
          </Space>
          {loadError && <DataErrorAlert scope={text('模型资产', 'Model assets')} error={loadError} onRetry={() => void load()} retrying={busy} />}
          <Table<AssetDescriptor>
            size="small"
            rowKey="id"
            dataSource={assets}
            loading={busy}
            locale={{ emptyText: <Empty description={text('还没有模型资产：在形状匹配训练完成后点「保存为资产」', 'No model assets yet: when shape matching training completes, click "Save as asset"')} /> }}
            expandable={{
              expandedRowRender: (asset) => (
                <Table<VersionInfo>
                  size="small"
                  rowKey="version"
                  pagination={false}
                  dataSource={[...asset.versions].sort((a, b) => b.version - a.version)}
                  columns={[
                    { title: text('版本', 'Version'), dataIndex: 'version', width: 70, render: (value: number) => <Tag>v{value}</Tag> },
                    { title: 'SHA-256', dataIndex: 'sha256', width: 180, render: (value: string) => <Typography.Text code>{value.slice(0, 16)}…</Typography.Text> },
                    { title: text('大小', 'Size'), dataIndex: 'sizeBytes', width: 100, render: (value: number) => formatBytes(value) },
                    { title: text('训练配置指纹', 'Training config fingerprint'), dataIndex: 'trainingConfig', render: (value: string) => <Typography.Text type="secondary">{value || '—'}</Typography.Text> },
                    { title: text('说明', 'Note'), dataIndex: 'note', render: (value: string) => value || '—' },
                    { title: text('创建时间', 'Created at'), dataIndex: 'createdAt', width: 180, render: (value: string) => new Date(value).toLocaleString() },
                    { title: text('导出', 'Export'), width: 80, render: (_: unknown, version) => (
                      <Button size="small" onClick={() => { window.location.href = modelAssets.exportVersion(asset.id, version.version); }}>{text('导出', 'Export')}</Button>
                    ) }
                  ]}
                />
              )
            }}
            columns={[
              { title: text('资产', 'Asset'), dataIndex: 'name', render: (_: string, asset) => (
                <Space orientation="vertical" size={0}>
                  <Typography.Text strong>{asset.name}</Typography.Text>
                  <Typography.Text type="secondary" code>{asset.id}</Typography.Text>
                </Space>
              ) },
              { title: text('最新版本', 'Latest version'), dataIndex: 'latestVersion', width: 100, render: (value: number) => <Tag color="blue">v{value}</Tag> },
              { title: text('大小', 'Size'), width: 100, render: (_: unknown, asset) => formatBytes(asset.versions.find((item) => item.version === asset.latestVersion)?.sizeBytes ?? 0) },
              { title: text('版本数', 'Versions'), width: 80, render: (_: unknown, asset) => asset.versions.length },
              { title: text('更新时间', 'Updated at'), dataIndex: 'updatedAt', width: 180, render: (value: string) => new Date(value).toLocaleString() },
              { title: text('操作', 'Actions'), width: 220, render: (_: unknown, asset) => (
                <Space size="small">
                  <Button size="small" onClick={() => setRenaming({ asset, name: asset.name, description: asset.description })}>{text('重命名', 'Rename')}</Button>
                  <Button size="small" onClick={() => void showReferences(asset)}>{text('引用', 'References')}</Button>
                  <Popconfirm title={text(`删除资产 ${asset.id}？`, `Delete asset ${asset.id}?`)} description={text('版本字节会保留在库里，但资产对节点不再可见。', 'Version bytes stay in the store, but the asset is no longer visible to nodes.')}
                    okText={text('删除', 'Delete')} cancelText={text('取消', 'Cancel')} onConfirm={() => void remove(asset)}>
                    <Button size="small" danger>{text('删除', 'Delete')}</Button>
                  </Popconfirm>
                </Space>
              ) }
            ]}
          />
          <Alert type="info" showIcon message={text('删除被引用的资产会被拒绝', 'Deleting a referenced asset is rejected')}
            description={text('后端会扫描工作流引用并返回 409 与节点清单；先把节点改到其他资产或清空 modelAssetId，再删除。', 'The backend scans workflow references and returns 409 with the node list; point the nodes at another asset or clear modelAssetId before deleting.')} />
        </Space>
      </Modal>

      <Modal open={Boolean(renaming)} onCancel={() => setRenaming(null)} title={text('重命名模型资产', 'Rename model asset')}
        onOk={() => void rename()} okText={text('保存', 'Save')} cancelText={text('取消', 'Cancel')} confirmLoading={busy}>
        <Space orientation="vertical" style={{ width: '100%' }}>
          <Input value={renaming?.name ?? ''} maxLength={200} placeholder={text('资产名称', 'Asset name')}
            onChange={(event) => setRenaming((previous) => previous ? { ...previous, name: event.target.value } : previous)} />
          <Input.TextArea value={renaming?.description ?? ''} rows={3} placeholder={text('描述（可选）', 'Description (optional)')}
            onChange={(event) => setRenaming((previous) => previous ? { ...previous, description: event.target.value } : previous)} />
        </Space>
      </Modal>

      <Modal open={Boolean(references)} onCancel={() => setReferences(null)} footer={null} title={text('被哪些节点引用', 'Referenced by which nodes')}>
        {references && references.items.length === 0
          ? <Empty description={text('没有任何工作流节点引用该资产，可以安全删除', 'No workflow node references this asset; it is safe to delete')} />
          : <Table<AssetReference> size="small" rowKey={(row) => `${row.workflowId}/${row.nodeId}`}
              pagination={false} dataSource={references?.items ?? []}
              columns={[
                { title: text('工作流', 'Workflow'), dataIndex: 'workflowId' },
                { title: text('节点', 'Node'), dataIndex: 'nodeId' }
              ]} />}
      </Modal>
      <Modal open={templateOpen} onCancel={() => setTemplateOpen(false)} footer={null} width="min(900px, calc(100vw - 32px))" title={text('模板图资产', 'Template image assets')}>
        <TemplateAssetTable />
      </Modal>

      <Modal open={Boolean(gcPlan)} onCancel={() => setGcPlan(null)} title={text('回收未引用版本', 'Reclaim unreferenced versions')}
        okText={text(`回收 ${gcPlan?.candidates?.length ?? 0} 个版本`, `Reclaim ${gcPlan?.candidates?.length ?? 0} versions`)} cancelText={text('取消', 'Cancel')}
        okButtonProps={{ danger: true, disabled: !(gcPlan?.candidates?.length) }}
        confirmLoading={busy} onOk={() => void applyGc()}>
        <Space orientation="vertical" style={{ width: '100%' }}>
          <Alert type="warning" showIcon message={text('只回收确定没人使用的版本', 'Only versions that are definitely unused are reclaimed')}
            description={text(`共 ${gcPlan?.totalVersions ?? 0} 个版本：${gcPlan?.protectedAsLatest ?? 0} 个是各资产最新版、${gcPlan?.protectedByReference ?? 0} 个被工作流或历史发布清单引用，全部保留。`, `${gcPlan?.totalVersions ?? 0} versions in total: ${gcPlan?.protectedAsLatest ?? 0} are the latest of their asset and ${gcPlan?.protectedByReference ?? 0} are referenced by workflows or historical publish manifests; all are kept.`)} />
          {gcPlan?.candidates?.length
            ? <Table<GcCandidate> size="small" rowKey={(row) => `${row.assetId}@${row.version}`} pagination={false}
                dataSource={gcPlan.candidates}
                columns={[
                  { title: text('资产', 'Asset'), dataIndex: 'assetId' },
                  { title: text('版本', 'Version'), dataIndex: 'version', width: 70, render: (value: number) => `v${value}` },
                  { title: text('大小', 'Size'), dataIndex: 'sizeBytes', width: 100, render: (value: number) => formatBytes(value) },
                  { title: 'SHA-256', dataIndex: 'sha256', render: (value: string) => <Typography.Text code>{value.slice(0, 12)}…</Typography.Text> }
                ]} />
            : <Empty description={text('没有可回收的版本——所有历史版本都被工作流或发布清单引用', 'No reclaimable versions — every historical version is referenced by a workflow or a publish manifest')} />}
          <Typography.Text type="secondary">{text(`共可释放 ${formatBytes(gcPlan?.reclaimableBytes ?? 0)}；字节按 SHA256 共享，只在没有任何版本引用时才删除。`, `Up to ${formatBytes(gcPlan?.reclaimableBytes ?? 0)} can be freed; bytes are shared by SHA256 and are only deleted when no version references them.`)}</Typography.Text>
        </Space>
      </Modal>
    </>
  );
}
