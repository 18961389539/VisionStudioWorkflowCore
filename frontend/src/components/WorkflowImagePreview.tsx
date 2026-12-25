import { useEffect, useState } from 'react';
import { STORAGE_KEYS, readStoredJson, removeStored, writeStoredJson } from '../services/storage';
import { apiFetch, apiJson } from '../services/apiClient';
import { debugResultLock } from '../services/endpoints';
import type { Edge, Node } from '@xyflow/react';
import { Button, Segmented, Select, Tag } from 'antd';
import type { NodeCatalogItem, RunResult } from '../domain/types';
import { runImagePortLabel, useRunImages } from '../hooks/useRunImages';
import { moduleCatalogFromNode } from '../editor/appEditorShared';
import ImageViewer from './ImageViewer';
import PropertyPanel from './PropertyPanel';
import { useI18n } from '../i18n/provider';

type Props = {
  workflowId?: string;
  nodes: Node[];
  edges: Edge[];
  selectedId: string;
  nodeLabels: Record<string, string>;
  catalog?: NodeCatalogItem[];
  result?: RunResult;
  stale: boolean;
  running: boolean;
  onClose: () => void;
  onParameterChange?: (nodeId: string, key: string, value: unknown) => void;
  onParameterPatch?: (nodeId: string, patch: Record<string, unknown>) => void;
  onOpenConfiguration?: (nodeId: string) => void;
};

const quickParameterTypes = new Set(['number', 'boolean', 'string', 'enum', 'select']);

export default function WorkflowImagePreview({ workflowId = 'default', nodes, edges, selectedId, nodeLabels, catalog = [], result, stale, running, onClose,
  onParameterChange = () => {}, onParameterPatch, onOpenConfiguration = () => {} }: Props) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [pinnedId, setPinnedId] = useState<string>();
  const [lockedResult, setLockedResult] = useState<{ result: RunResult; runId: string } | undefined>(() =>
    readStoredJson<{ result: RunResult; runId: string } | undefined>(
      STORAGE_KEYS.debugLockedResult,
      (v) => (v && typeof v === 'object' && 'runId' in v && 'result' in v && typeof (v as { runId?: unknown }).runId === 'string')
        ? (v as { result: RunResult; runId: string })
        : undefined,
      undefined
    ));
  const activeResult = lockedResult?.result ?? result;
  // 删除固定的节点后立即跟随当前选择，避免固定入口指向不存在的节点。
  const pinned = Boolean(pinnedId && nodes.some((node) => node.id === pinnedId));
  const targetId = (pinned ? pinnedId : selectedId) ?? '';

  useEffect(() => {
    if (lockedResult) return;
    let cancelled = false;
    void apiJson<{ runId?: string; resultSnapshot?: RunResult }>(debugResultLock.byWorkflow(workflowId))
      .then((remote) => {
        if (!cancelled && remote?.runId && remote?.resultSnapshot) {
          setLockedResult({ runId: remote.runId, result: remote.resultSnapshot });
        }
      })
      .catch(() => undefined);
    return () => { cancelled = true; };
  }, [workflowId, lockedResult]);

  useEffect(() => {
    if (lockedResult) {
      writeStoredJson(STORAGE_KEYS.debugLockedResult, lockedResult);
      void apiJson(debugResultLock.byWorkflow(workflowId), {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ runId: lockedResult.runId, nodeId: targetId || null, resultSnapshot: lockedResult.result })
      }).catch(() => undefined);
    } else {
      removeStored(STORAGE_KEYS.debugLockedResult);
      void apiFetch(debugResultLock.byWorkflow(workflowId), { method: 'DELETE' }).catch(() => undefined);
    }
  }, [lockedResult, workflowId, targetId]);
  const targetNode = nodes.find((node) => node.id === targetId);
  const targetType = String(targetNode?.data.typeKey ?? '');
  const targetCatalog = moduleCatalogFromNode(targetNode) ?? catalog.find((item) => item.type === targetType);
  const quickParameters = targetCatalog?.parameters.filter((parameter) => quickParameterTypes.has(parameter.type)).slice(0, 6) ?? [];
  const hiddenQuickParameterNames = targetCatalog?.parameters
    .filter((parameter) => !quickParameters.some((quick) => quick.name === parameter.name))
    .map((parameter) => parameter.name) ?? [];
  useEffect(() => {
    if (pinnedId && !pinned) setPinnedId(undefined);
  }, [pinnedId, pinned]);
  const { imageSource, setImageSource, imageViewerSource, comparisonImageSource, viewerOverlays, selectedInputAvailable,
    selectedOutputAvailable, imageCatalogLoading, imageCatalogError, retryImageCatalog,
    imageOutputPorts, imageOutputPortName, setImageOutputPortName } = useRunImages({
    result: activeResult, selectedId: targetId, nodes, edges, nodeLabels
  });

  return <aside className="workflow-image-preview" aria-label="图像预览">
    <div className="preview-heading">
      <strong>图像预览</strong>
      <Button size="small" type={pinned ? 'primary' : 'default'} disabled={!targetId}
        aria-pressed={pinned} title={pinned ? '取消固定，跟随画布选择' : '固定当前节点，切换画布选择时保持查看此节点'}
        onClick={() => setPinnedId(pinned ? undefined : targetId)}>{pinned ? '取消固定' : '固定节点'}</Button>
      {result && <Button size="small" type={lockedResult ? 'primary' : 'default'} aria-pressed={Boolean(lockedResult)}
        title={lockedResult ? text('取消锁定，显示最新运行结果', 'Unlock to show the latest run result') : text('锁定当前运行的中间结果与图像，后续运行不覆盖本面板显示', 'Lock intermediate results and images from the current run so later runs do not replace this panel')}
        onClick={() => setLockedResult(lockedResult ? undefined : { result, runId: result.runId })}>{lockedResult ? text('解锁结果', 'Unlock result') : text('锁定结果', 'Lock result')}</Button>}
      <Button size="small" aria-label="关闭图像预览" onClick={onClose}>收起</Button>
    </div>
    <div className="preview-context">
      <span title={targetId}>{nodeLabels[targetId] ?? '选择节点查看图像'}</span>
      <small>{pinned ? '已固定节点' : '跟随画布选择'}</small>
    </div>
    <Segmented className="preview-source" block size="small" value={imageSource}
      onChange={(value) => setImageSource(value as typeof imageSource)} options={[
        { label: '最终预览', value: 'preview' },
        { label: '节点输入', value: 'input', disabled: !selectedInputAvailable },
        { label: '节点输出', value: 'output', disabled: !selectedOutputAvailable }
      ]} />
    {imageSource === 'output' && imageOutputPorts.length > 1 && <Select className="preview-source-port" size="small"
      aria-label="输出图像端口" value={imageOutputPortName} options={imageOutputPorts.map((entry) => ({ value: entry.portName, label: runImagePortLabel(nodes, targetId, entry.portName) }))}
      onChange={setImageOutputPortName} />}
    <div className="preview-provenance" aria-live="polite">
      <span>{imageViewerSource.label}</span>
      {lockedResult && <Tag color="blue">{text(`已锁定运行 ${lockedResult.runId.slice(0, 12)}`, `Locked run ${lockedResult.runId.slice(0, 12)}`)}</Tag>}
      {stale && !lockedResult && <Tag color="gold">当前流程尚未验证 · 上次结果</Tag>}
      <small title={activeResult?.runId}>运行批次：{activeResult?.runId ?? '尚未运行'}</small>
      {lockedResult && result && result.runId !== lockedResult.runId && <small>{text('新运行结果已到达，当前仍显示锁定结果', 'A new run result arrived; still showing the locked result')}</small>}
      {running && <small>{activeResult ? '正在运行，当前显示上次结果…' : '正在运行，等待首张图像…'}</small>}
      {imageCatalogLoading && <small>正在加载节点图像…</small>}
      {imageCatalogError && <div className="preview-load-error" role="alert">
        <span>节点图像加载失败：{imageCatalogError}{imageViewerSource.url ? '，当前显示最终预览' : ''}</span>
        <Button size="small" onClick={retryImageCatalog}>重试加载</Button>
      </div>}
      {result && !imageCatalogLoading && !imageCatalogError && !selectedInputAvailable && !selectedOutputAvailable &&
        <small>此节点没有可用的输入、输出图像，可查看最终预览。</small>}
    </div>
    <div className="preview-viewer">
      <ImageViewer previewUrl={imageViewerSource.url} imageWidth={imageViewerSource.width}
        comparisonUrl={comparisonImageSource?.url} comparisonWidth={comparisonImageSource?.width}
        comparisonHeight={comparisonImageSource?.height} comparisonLabel={comparisonImageSource?.label}
        imageHeight={imageViewerSource.height} overlays={viewerOverlays} nodeLabels={nodeLabels}
        roiEnabled={false} showRoiTools={false} onRoiChange={() => {}}
        loading={imageCatalogLoading && !imageViewerSource.url}
        emptyHint={running ? '正在运行，等待图像…' : activeResult ? '本次运行未产生可显示的图像，请检查运行结果。' : '运行流程后可查看最终预览及捕获的节点输入、输出图像'} />
    </div>
    <section className="preview-quick-settings" aria-label="节点快速调参">
      <div className="preview-quick-heading">
        <strong>快速调参</strong>
        <Button size="small" type="link" disabled={!targetNode || running}
          onClick={() => targetNode && onOpenConfiguration(targetNode.id)}>完整配置…</Button>
      </div>
      {targetNode && targetCatalog && quickParameters.length
        ? <PropertyPanel node={targetNode} catalogItem={targetCatalog} hiddenParameterNames={hiddenQuickParameterNames} disabled={running}
          onChange={(key, value) => onParameterChange(targetNode.id, key, value)}
          onChangeMany={onParameterPatch ? (patch) => onParameterPatch(targetNode.id, patch) : undefined} />
        : <small className="preview-quick-empty">{targetNode ? '此节点没有可快速调整的标量参数。' : '选择节点后可在此调整常用参数。'}</small>}
    </section>
  </aside>;
}
