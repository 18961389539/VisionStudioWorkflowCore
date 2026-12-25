/**
 * 节点配置对话框（巨型组件拆分，2026-11-13）。
 *
 * 状态与派生模型见 ./useNodeConfigurationDialogModel，渲染见 ./NodeConfigurationDialogView；
 * 本文件只保留提交 / 关闭 / 测试运行等动作与弹窗外壳。行为、文案与 ARIA 名称保持不变。
 */
import { useEffect, useRef, useState } from 'react';
import type { Edge, Node } from '@xyflow/react';
import { Alert, Button, Modal, Tabs, Tooltip } from 'antd';
import type { NodeCatalogItem, RunResult, VisionRoi } from '../domain/types';
import NodeCategoryIcon from './NodeCategoryIcon';
import NodeExecutionResult from './NodeExecutionResult';
import TemplateAssetPicker from './TemplateAssetPicker';
import ParameterReuseDialog from './ParameterReuseDialog';
import { useI18n } from '../i18n/provider';
import {
  cloneParameters, parameterFingerprint, stripInlineModelWhenAssetBound, withParameter, type NodeParameters
} from '../editor/nodeConfigurationState';
import { appendShapeModelVersion, createShapeModelAsset } from '../services/modelAssets';
import { capturedReference } from '../domain/roiReference';
import { maturityLabel, maturityTitle } from '../domain/nodeMaturity';
import { isMultiOperatorEntry } from '../editor/toolboxModel';
import { useNodeConfigurationDialogModel } from './useNodeConfigurationDialogModel';
import {
  NodeConfigurationDetails, NodeConfigurationWorkspace, type NodeConfigurationView
} from './NodeConfigurationDialogView';

export type NodeConfigurationTab = 'parameters' | 'image' | 'details' | 'result';

export type Props = {
  node: Node;
  catalogItem: NodeCatalogItem;
  catalogItems?: NodeCatalogItem[];
  nodes: Node[];
  edges: Edge[];
  open: boolean;
  disabled: boolean;
  onClose: () => void;
  onRequestRename?: (nodeId: string) => void;
  onOpenResourcePanel?: (kind: 'camera' | 'device' | 'robot' | 'media') => void;
  onApply: (parameters: NodeParameters) => boolean | void;
  onPreview: (parameters: NodeParameters) => Promise<RunResult>;
  /** 用户确认后把上游裁剪节点的 croppedRoi 连接到本测量节点的 roi（不覆盖已有接线）。 */
  onConnectCropRoi?: (sourceNodeId: string, targetNodeId: string) => void;
  previewBlockedReason?: string;
  initialTab?: NodeConfigurationTab;
  result?: RunResult;
  resultReceivedAt?: string;
  resultStale?: boolean;
  /** 从校验问题跳转时定位到指定参数（tick 保证重复点击同一问题也会重新高亮）。 */
  focusParameter?: { name: string; tick: number };
  /** 从"必需输入未连接"问题跳转时高亮指定输入端口（tick 同上）。 */
  focusPort?: { name: string; tick: number };
  /** 把当前暂存参数批量应用到同类型节点；返回 false 表示未应用。 */
  onApplyToNodes?: (parameters: NodeParameters, nodeIds: string[]) => boolean | void;
};

export default function NodeConfigurationDialog(props: Props) {
  const { onClose, onApply } = props;
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const [reuseOpen, setReuseOpen] = useState(false);
  const model = useNodeConfigurationDialogModel(props);
  const {
    node, catalogItem, open, onPreview, previewBlockedReason,
    initialTab, result, resultReceivedAt, setImageSource, selectedInputAvailable, shapeWorkspaceTab,
    setShapeWorkspaceTab, changeShapeWorkspaceTab, setShapeImageKind, setTrainingView, setShowSavedTrainingImage, setSearchWorkspacePreview,
    trainingBusy, trainedModelData, legacyWorkflow, trainingStale, shapeSearchBlocked, hasLosslessTrainingImage,
    fetchTrainingImage, fetchSearchImage, trainShapeModel, catalogMaturity, activeTab, setActiveTab,
    maximized, setMaximized, workspaceRef, resultRef, focusResult, draft,
    setDraft, setAssetBusy, setAssetMessage, cropClearUndo, setCropClearUndo, setPreviewNodeId,
    previewBusy, setPreviewBusy, setRegionEditMode, setRoiImageView, previewError, setPreviewError,
    preview, setPreview, searchPreview, setSearchPreview, setFocusTick, dirty,
    changedCount, discardOpen, setDiscardOpen, externalChange, locked, isShapeMatch,
    modelAssetId, isImageCrop, isRoiTransform, connectedRoiImageFrameMismatch, roiInputConnected,
    cropRoiInputConnected, legacyCropBoundsPresent, cropClearUndoAvailable, measurementGeometryConflict, measurementGeometryConflictMessage, debugImageConnected,
    directCropMaskSource, connectCropRoiAvailable,
    referenceBindings, referenceMismatch, displayedResult, resultExpanded, setResultExpanded,
    receivedAt, stale, matchStale, issues,
  } = model;
  const similarNodeCount = props.onApplyToNodes && !['flow.switch', 'module.call'].includes(catalogItem.type.toLowerCase())
    ? props.nodes.filter((candidate) => candidate.id !== node.id && candidate.type !== 'canvasGroup'
      && String(candidate.data.typeKey ?? '').toLowerCase() === catalogItem.type.toLowerCase()).length
    : 0;
  const changeParameter = (key: string, value: unknown) => {
    if (locked) return;
    setDraft((current) => withParameter(current, key, value));
    if (isImageCrop && key === 'roi') setImageSource('input');
  };
  const changeParameters = (patch: Record<string, unknown>) => {
    if (locked) return;
    setDraft((current) => Object.entries(patch).reduce(
      (next, [key, value]) => withParameter(next, key, value), current));
  };
  const changeCropRoi = (roi?: VisionRoi) => {
    if (locked) return;
    setCropClearUndo(undefined);
    setImageSource('input');
    setDraft((current) => {
      const next = { ...current };
      for (const key of ['x', 'y', 'width', 'height']) delete next[key];
      if (roi) next.roi = roi; else delete next.roi;
      return next;
    });
  };
  const changePerspectiveQuad = (roi?: VisionRoi) => {
    if (locked) return;
    setImageSource('input');
    setDraft((current) => {
      const next = { ...current };
      const points = roi?.type === 'Polygon' && roi.points.length === 4 ? roi.points : undefined;
      if (!points) {
        for (const key of ['x1', 'y1', 'x2', 'y2', 'x3', 'y3', 'x4', 'y4']) delete next[key];
        return next;
      }
      points.forEach((point, index) => {
        next[`x${index + 1}`] = Number(point.x.toFixed(3));
        next[`y${index + 1}`] = Number(point.y.toFixed(3));
      });
      return next;
    });
  };
  const clearCropSelection = () => {
    if (locked || cropRoiInputConnected || (!draft.roi && !legacyCropBoundsPresent)) return;
    const next = { ...draft };
    for (const key of ['x', 'y', 'width', 'height']) delete next[key];
    delete next.roi;
    setCropClearUndo({ previous: cloneParameters(draft), afterFingerprint: parameterFingerprint(next) });
    setImageSource('input');
    setDraft(next);
  };
  const undoCropSelectionClear = () => {
    if (!cropClearUndoAvailable || !cropClearUndo) return;
    setDraft(cloneParameters(cropClearUndo.previous));
    setCropClearUndo(undefined);
    setImageSource('input');
  };
  const connectCropRoi = () => {
    if (locked || !connectCropRoiAvailable || !directCropMaskSource) return;
    props.onConnectCropRoi?.(directCropMaskSource.id, node.id);
  };
  const runPreview = async () => {
    if (locked || issues.length || externalChange || previewBlockedReason || shapeSearchBlocked || referenceMismatch || measurementGeometryConflict
      || connectedRoiImageFrameMismatch) return;
    if (isShapeMatch) { setShapeWorkspaceTab('search'); setShapeImageKind(undefined); setRegionEditMode('search'); }
    setTrainingView(false);
    setShowSavedTrainingImage(false);
    const submitted = cloneParameters(draft);
    if (isRoiTransform && debugImageConnected && !roiInputConnected && !draft.roi)
      submitted.debugImagePreviewOnly = true;
    else
      delete submitted.debugImagePreviewOnly;
    setPreviewBusy(true);
    setPreviewError(undefined);
    try {
      const next = await onPreview(submitted);
      const completedPreview = { result: next, fingerprint: parameterFingerprint(submitted), receivedAt: new Date().toISOString() };
      setPreview(completedPreview);
      if (isShapeMatch) { setSearchPreview(completedPreview); setSearchWorkspacePreview(completedPreview); setPreviewNodeId(node.id); setImageSource('output'); }
      if (isRoiTransform) { setRoiImageView('output'); setImageSource('output'); }
      if (isShapeMatch) setShapeImageKind('search');
      if (isImageCrop) { setPreviewNodeId(node.id); setImageSource('output'); }
    } catch (error) {
      setPreviewError(error instanceof Error ? error.message : text('节点测试失败。', 'Node test failed.'));
    } finally { setPreviewBusy(false); }
  };
  const loadMetrologyImage = async () => {
    if (locked || externalChange || previewBlockedReason) return;
    setPreviewBusy(true); setPreviewError(undefined);
    try {
      const next = await onPreview({ ...cloneParameters(draft), debugImagePreviewOnly: true });
      if (!next.success) throw new Error(next.error || text('无法获取输入图像。', 'Could not obtain the input image.'));
      setPreview({ result: next, fingerprint: parameterFingerprint(draft), receivedAt: new Date().toISOString() });
      setPreviewNodeId(node.id); setImageSource('input');
    } catch (error) { setPreviewError(error instanceof Error ? error.message : text('无法获取输入图像。', 'Could not obtain the input image.')); }
    finally { setPreviewBusy(false); }
  };
  const captureReplayManifest = async () => {
    if (locked || externalChange || previewBlockedReason) return;
    setPreviewBusy(true); setPreviewError(undefined);
    try {
      const next = await onPreview({
        ...cloneParameters(draft), pathMode: 'directory', captureManifest: true, indexPolicy: 'wrap', pageIndex: 0
      });
      const report = next.nodeReports.filter(item => item.nodeId === node.id).slice(-1)[0];
      const manifest = report?.outputs?.manifestJson?.value;
      if (!next.success || !report?.success || typeof manifest !== 'string' || !manifest)
        throw new Error(report?.error || next.error || text('未生成回放清单。', 'No replay manifest was generated.'));
      setDraft(current => ({ ...current, pathMode: 'manifest', manifestJson: manifest }));
    } catch (error) {
      setPreviewError(error instanceof Error ? error.message : text('未生成回放清单。', 'No replay manifest was generated.'));
    } finally { setPreviewBusy(false); }
  };
  const captureRoiReference = async () => {
    if (locked || externalChange || previewBlockedReason || !debugImageConnected) return;
    setPreviewBusy(true); setPreviewError(undefined);
    try {
      const next = await onPreview({ ...cloneParameters(draft), captureReference: true });
      const report = next.nodeReports.filter(item => item.nodeId === node.id).slice(-1)[0];
      if (!next.success || !report?.success)
        throw new Error(report?.error || next.error || text('无法建立基准，请确认定位已找到目标。', 'Could not capture the reference; make sure the locate step found the target.'));
      const receivedAt = new Date().toISOString();
      const completed = capturedReference(draft, report.summary, referenceBindings, receivedAt);
      setDraft(completed); setRoiImageView('reference'); setPreviewNodeId(node.id); setResultExpanded(false);
      const safeResult = { ...next, nodeReports: next.nodeReports.map(item => ({ ...item,
        summary: Object.fromEntries(Object.entries(item.summary).filter(([key]) => key !== 'referenceImage')) })) };
      setPreview({ result: safeResult, fingerprint: parameterFingerprint(completed), receivedAt, preserveTrainingWorkspace: true });
    } catch (error) {
      setPreviewError(error instanceof Error ? error.message : text('基准建立失败。', 'Failed to capture the reference.'));
    } finally { setPreviewBusy(false); }
  };
  const saveAsAsset = async () => {
    const modelBase64 = typeof draft.trainedModelData === 'string' ? draft.trainedModelData : '';
    if (!modelBase64) return;
    const trainingConfig = typeof draft.trainedModelConfig === 'string' ? draft.trainedModelConfig : '';
    setAssetBusy(true);
    try {
      if (modelAssetId) {
        const version = await appendShapeModelVersion(modelAssetId, { modelBase64, trainingConfig, note: 'Saved from training workspace' });
        setDraft((previous) => ({ ...previous, modelAssetVersion: version.version, modelAssetSha256: version.sha256 }));
        setAssetMessage(text(`已追加为资产 ${modelAssetId} v${version.version}；应用后节点优先使用该版本。`, `Appended as asset ${modelAssetId} v${version.version}; after you apply, the node prefers this version.`));
      } else {
        const created = await createShapeModelAsset({
          name: `${catalogItem.displayName} · ${node.id}`,
          description: `Saved from node ${node.id}`,
          modelBase64,
          trainingConfig,
          note: 'Saved from training workspace'
        });
        const latest = created.versions.find((item) => item.version === created.latestVersion);
        setDraft((previous) => ({ ...previous, modelAssetId: created.id, modelAssetVersion: created.latestVersion, modelAssetSha256: latest?.sha256 ?? '' }));
        setAssetMessage(text(`已保存为资产 ${created.id} v${created.latestVersion}；应用后节点优先使用该资产。`, `Saved as asset ${created.id} v${created.latestVersion}; after you apply, the node prefers this asset.`));
      }
    } catch (error) {
      setAssetMessage(error instanceof Error ? text(`保存模型资产失败：${error.message}`, `Failed to save the model asset: ${error.message}`) : text('保存模型资产失败。', 'Failed to save the model asset.'));
    } finally {
      setAssetBusy(false);
    }
  };
  const apply = () => {
    if (locked || issues.length || externalChange || referenceMismatch || !dirty || isShapeMatch && !legacyWorkflow && trainingStale) return;
    // 已保存为资产后不再把内联模型写回文档：体积从 MB 级降到 KB 级；再次调参时由资产回读。
    const parameters = stripInlineModelWhenAssetBound(catalogItem.type, cloneParameters(draft));
    if (onApply(parameters) !== false) onClose();
  };

  // P0（评审，实测复现）：预览结束后运行按钮短暂 disabled，焦点落回 body——antd Modal 的 Esc
  // 监听依赖弹窗内焦点，于是“运行完按 Esc 关不掉”。完成后把焦点还给弹窗（正在输入参数时不抢焦点）。
  const previewPreviousBusy = useRef(false);
  useEffect(() => {
    const wasBusy = previewPreviousBusy.current;
    previewPreviousBusy.current = previewBusy;
    if (!wasBusy || previewBusy) return;
    const active = document.activeElement as HTMLElement | null;
    if (active && active.closest('input, textarea, select, [contenteditable="true"], .ant-select, .ant-input-number')) return;
    workspaceRef.current?.focus({ preventScroll: true });
  }, [previewBusy, workspaceRef]);

  // P1（评审）：弹窗打开时主程序会吞掉 Ctrl+S（preventDefault 后无动作，属“按键黑洞”）。
  // 这里把它变成“应用”，并补 Ctrl+Enter“运行此节点”；用 ref 读取最新闭包，避免每次渲染重注册监听。
  const applyRef = useRef(apply); applyRef.current = apply;
  const runPreviewRef = useRef(runPreview); runPreviewRef.current = isShapeMatch && shapeWorkspaceTab === 'training' ? trainShapeModel : runPreview;
  useEffect(() => {
    if (!open) return;
    const onKeyDown = (event: KeyboardEvent) => {
      if (!(event.ctrlKey || event.metaKey) || event.altKey) return;
      const key = event.key.toLowerCase();
      if (key === 's') { event.preventDefault(); applyRef.current(); }
      else if (key === 'enter') { event.preventDefault(); runPreviewRef.current(); }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [open]);

  // P0（评审）：未应用的修改不能再被 ✕/Esc 静默丢弃——“取消”保持直接废弃语义，
  // 但 ✕ 与 Esc（遮罩关闭本来就没开）统一先确认，避免误按丢失整轮参数调整。
  const requestClose = () => {
    if (dirty) { setDiscardOpen(true); return; }
    onClose();
  };
  const locateRoi = (key?: string) => {
    if (isShapeMatch) {
      if (key === 'searchRoi') { setShapeWorkspaceTab('search'); void fetchSearchImage(); return; }
      setShapeWorkspaceTab('training');
      setRegionEditMode(key === 'clutterRoi' ? 'clutter' : 'model');
      void fetchTrainingImage();
      return;
    }
    setActiveTab('workspace');
    setPreviewNodeId(node.id);
    if (isRoiTransform) { setRoiImageView('reference'); setFocusTick(value => value + 1); return; }
    if (isImageCrop) {
      setImageSource('input');
      setFocusTick((value) => value + 1);
      return;
    }
    setImageSource(selectedInputAvailable ? 'input' : 'output');
    setFocusTick((value) => value + 1);
  };

  const view: NodeConfigurationView = {
    ...model, changeParameter, changeParameters, changeCropRoi, changePerspectiveQuad, runPreview, loadMetrologyImage,
    captureRoiReference, saveAsAsset, clearCropSelection, undoCropSelectionClear, locateRoi, connectCropRoi
  };

  // 白平衡「锁定本次增益」：把当前暂存参数预览得到的实际应用增益写进锁定模式，
  // 之后运行不再重新估计，也不再经过 preserveBrightness 二次缩放，能复现预览结果。
  const whiteBalanceReport = catalogItem.type === 'image.whiteBalance' && !stale
    ? displayedResult?.nodeReports.filter(item => item.nodeId === node.id).slice(-1)[0]
    : undefined;
  const whiteBalanceGains = (() => {
    if (!whiteBalanceReport?.success) return undefined;
    const readGain = (output: string, summaryKey: string) => {
      const value = whiteBalanceReport.outputs?.[output]?.value ?? whiteBalanceReport.summary?.[summaryKey];
      return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
    };
    const r = readGain('gainR', 'gainR');
    const g = readGain('gainG', 'gainG');
    const b = readGain('gainB', 'gainB');
    return r !== undefined && g !== undefined && b !== undefined ? { r, g, b } : undefined;
  })();
  const lockWhiteBalanceGains = () => {
    if (locked || !whiteBalanceGains) return;
    setDraft((current) => ({ ...current, mode: 'locked', lockedR: whiteBalanceGains.r, lockedG: whiteBalanceGains.g, lockedB: whiteBalanceGains.b }));
  };
  const imageLoadReport = catalogItem.type === 'image.load' && !stale
    ? displayedResult?.nodeReports.filter(item => item.nodeId === node.id).slice(-1)[0]
    : undefined;
  const imageLoadPreview = (() => {
    if (!imageLoadReport?.success) return undefined;
    const read = (key: string) => imageLoadReport.outputs?.[key]?.value ?? imageLoadReport.summary?.[key];
    const firstFile = read('firstFile');
    const lastFile = read('lastFile');
    const sequence = read('sequence');
    const frameCount = read('frameCount');
    if (typeof firstFile !== 'string' || typeof lastFile !== 'string'
      || typeof sequence !== 'number' || !Number.isFinite(sequence)
      || typeof frameCount !== 'number' || !Number.isFinite(frameCount)) return undefined;
    const requestedIndex = read('requestedIndex');
    const indexPolicy = read('indexPolicy');
    return {
      firstFile, lastFile,
      sequence: Math.trunc(sequence),
      frameCount: Math.trunc(frameCount),
      requestedIndex: typeof requestedIndex === 'number' && Number.isFinite(requestedIndex) ? Math.trunc(requestedIndex) : undefined,
      indexPolicy: typeof indexPolicy === 'string' ? indexPolicy : undefined
    };
  })();

  const runButtonLabel = isShapeMatch
    ? shapeWorkspaceTab === 'training'
      ? legacyWorkflow ? text('训练并切换到训练模式', 'Train and switch to training mode')
        : trainedModelData ? text('重新训练模型', 'Retrain model') : text('训练模型', 'Train model')
      : text('运行搜索', 'Run search')
    : text('运行此节点', 'Run this node');

  return <>
    <Modal open={open} onCancel={requestClose} mask={{ closable: false }} destroyOnHidden
      afterOpenChange={(visible) => { if (visible && initialTab === 'result') focusResult(); }}
      className={'node-configuration-modal' + (maximized ? ' is-maximized' : '')} width={maximized ? '100vw' : 'min(1680px, calc(100vw - 32px))'} style={{ top: maximized ? 0 : 16 }}
      title={<div className="node-configuration-title"><NodeCategoryIcon type={catalogItem.type} label={String(node.data.label ?? catalogItem.displayName)} /><span>{text('节点配置', 'Node configuration')} · {String(node.data.label ?? catalogItem.displayName)}</span>
        {props.onRequestRename && <Button type="text" size="small" aria-label={text('重命名节点', 'Rename node')} title={text('重命名节点（F2）', 'Rename node (F2)')}
          onClick={() => props.onRequestRename?.(node.id)}>✎</Button>}
        {catalogMaturity !== 'stable' && <span className={`maturity-badge maturity-${catalogMaturity}`}
          data-maturity={catalogMaturity} title={maturityTitle(catalogMaturity, lang, catalogItem)}>{maturityLabel(catalogMaturity, lang)}</span>}
        {isMultiOperatorEntry(catalogItem.type) && <span className="maturity-badge entry-advanced"
          title={text('万能算子入口：下拉里标注"推荐 X"的算子与标准节点 X 重复。单步操作请优先用标准节点（自带 ROI、像素预算与质量诊断）；本节点用于需要原生算子全集的场景。',
            'Multi-operator entry: options marked "prefer X" duplicate standard node X. Prefer the standard node for single-step workflows (ROI, pixel budgets, quality diagnostics); use this node when you need the full native operator catalogue.')}>{text('高级', 'Advanced')}</span>}
        <Button className="node-dialog-maximize" size="small" type="text" aria-label={maximized ? text('还原窗口', 'Restore window') : text('最大化窗口', 'Maximize window')} title={maximized ? text('还原窗口', 'Restore window') : text('最大化窗口', 'Maximize window')} onClick={() => setMaximized((value) => !value)}>{maximized ? '⤡' : '⤢'}</Button>
      </div>}
      footer={<div className="node-configuration-footer">
        <span>{dirty ? text('修改已暂存；取消或关闭将丢弃本次修改', 'Changes are staged; Cancel or close discards them') : text('参数与当前流程一致', 'Parameters match the workflow')}{previewBusy ? text(' · 测试中', ' · Testing') : ''}</span>
        <div>
          <Tooltip title={measurementGeometryConflictMessage || previewBlockedReason || (isShapeMatch && shapeWorkspaceTab === 'training'
            ? text('使用当前显示的训练图像建立模型（Ctrl+Enter）', 'Build the model from the training image shown (Ctrl+Enter)')
            : shapeSearchBlocked ? text('请先训练或重新训练模型', 'Train or retrain the model first')
              : text('使用暂存参数测试此节点，并预热上游输入；不写回流程参数。（Ctrl+Enter）', 'Test this node with the staged parameters and warm up upstream inputs; workflow parameters are not written back. (Ctrl+Enter)'))}>
            <Button aria-label={runButtonLabel}
              onClick={() => void (isShapeMatch && shapeWorkspaceTab === 'training' ? trainShapeModel() : runPreview())} loading={isShapeMatch && shapeWorkspaceTab === 'training' ? trainingBusy : previewBusy}
              disabled={locked || issues.length > 0 || externalChange || Boolean(previewBlockedReason) || measurementGeometryConflict || connectedRoiImageFrameMismatch || (shapeWorkspaceTab !== 'training' && shapeSearchBlocked) || (isShapeMatch && shapeWorkspaceTab === 'training' && !hasLosslessTrainingImage) || referenceMismatch}>
              {runButtonLabel}
            </Button>
          </Tooltip>
          {/* 关闭语义（2026-10-25 复核）：✕/Esc 是"手滑也会碰到"的路径，因此二次确认；
              "取消"是明确点选的动作，保持一次点击关闭——差异是刻意的，不强行统一。
              仅补 title 说明后果，避免用户以为"取消"会保留暂存修改。 */}
          <Button onClick={() => setReuseOpen(true)} disabled={locked || similarNodeCount === 0 || !props.onApplyToNodes}
            title={similarNodeCount === 0 ? text('流程中没有其它同类型节点', 'No other nodes of this type in the workflow')
              : text('把当前暂存参数应用到同类型节点；应用前可核对差异', 'Apply the current draft parameters to similar nodes; review differences first')}>
            {text(`复制到同类节点（${similarNodeCount}）`, `Copy to similar nodes (${similarNodeCount})`)}
          </Button>
          <Button onClick={onClose} title={dirty ? text('丢弃本次未应用的参数修改并关闭', 'Discard the unapplied parameter changes and close') : text('关闭', 'Close')}>{text('取消', 'Cancel')}</Button>
          <Button type="primary" onClick={apply} disabled={locked || !dirty || issues.length > 0 || externalChange || referenceMismatch || isShapeMatch && !legacyWorkflow && trainingStale}
            title={text('应用暂存参数到流程（Ctrl+S）', 'Apply the staged parameters to the workflow (Ctrl+S)')}>{text('应用', 'Apply')}</Button>
        </div>
      </div>}>
      {externalChange && <Alert type="warning" showIcon title={text('流程中的节点参数已更新，请关闭后重新打开，避免覆盖其他修改。', 'Node parameters in the workflow have changed. Close and reopen this dialog to avoid overwriting other edits.')} />}
      {catalogItem.type === 'image.load' && imageLoadPreview && <div className="image-load-preview-bar" style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap', marginBottom: 8 }}>
        <span className="node-info-muted">
          {text(`排序首条目：${imageLoadPreview.firstFile} · 排序末条目：${imageLoadPreview.lastFile} · 实际序号：${imageLoadPreview.sequence} / ${imageLoadPreview.frameCount}`,
            `Sorted first: ${imageLoadPreview.firstFile} · Sorted last: ${imageLoadPreview.lastFile} · Effective sequence: ${imageLoadPreview.sequence} / ${imageLoadPreview.frameCount}`)}
          {imageLoadPreview.requestedIndex !== undefined && imageLoadPreview.requestedIndex !== imageLoadPreview.sequence
            ? text(`（请求 ${imageLoadPreview.requestedIndex}，${imageLoadPreview.indexPolicy === 'wrap' ? '按环绕解析' : '越界失败'}）`,
              ` (requested ${imageLoadPreview.requestedIndex}, ${imageLoadPreview.indexPolicy === 'wrap' ? 'wrapped' : 'out of range'})`)
            : ''}
        </span>
      </div>}
      {catalogItem.type === 'image.load' && draft.pathMode !== 'file' && <Button
        size="small" disabled={locked || externalChange || Boolean(previewBlockedReason)}
        onClick={() => void captureReplayManifest()}>{draft.pathMode === 'manifest' ? text('重新生成回放清单', 'Regenerate replay manifest') : text('生成回放清单', 'Generate replay manifest')}</Button>}
      {['match.template', 'match.feature'].includes(catalogItem.type) && <TemplateAssetPicker
        assetId={typeof draft.templateAssetId === 'string' ? draft.templateAssetId.trim() : ''}
        version={Number(draft.templateAssetVersion ?? 0)}
        disabled={locked}
        onChange={(assetId, version) => setDraft((previous) => ({ ...previous, templateAssetId: assetId, templateAssetVersion: version }))} />}
      {catalogItem.type === 'image.whiteBalance' && <div className="white-balance-lock-bar" style={{ display: 'flex', gap: 8, alignItems: 'center', flexWrap: 'wrap', marginBottom: 8 }}>
        {whiteBalanceGains && <span className="node-info-muted">
          {text(`预览实际增益 R ${whiteBalanceGains.r.toFixed(4)} · G ${whiteBalanceGains.g.toFixed(4)} · B ${whiteBalanceGains.b.toFixed(4)}`,
            `Previewed applied gains R ${whiteBalanceGains.r.toFixed(4)} · G ${whiteBalanceGains.g.toFixed(4)} · B ${whiteBalanceGains.b.toFixed(4)}`)}
        </span>}
        <Tooltip title={text('把本次预览实际应用的增益写为锁定值；之后运行不再重新估计，也不会再按「保持亮度」缩放。',
          'Write the currently previewed applied gains as locked values; later runs skip estimation and preserveBrightness rescaling.')}>
          <Button size="small" disabled={locked || externalChange || Boolean(previewBlockedReason) || !whiteBalanceGains} onClick={lockWhiteBalanceGains}>
            {text('锁定本次增益', 'Lock these gains')}
          </Button>
        </Tooltip>
      </div>}
      <Tabs activeKey={activeTab} onChange={setActiveTab} items={[
        { key: 'workspace', label: text('配置', 'Configure'), forceRender: true, children: <>
          {isShapeMatch
            ? <Tabs className="shape-match-workspace-tabs" activeKey={shapeWorkspaceTab} onChange={changeShapeWorkspaceTab} items={[
              { key: 'training', label: text('模型训练', 'Model training'), disabled: locked, children: shapeWorkspaceTab === 'training' ? <NodeConfigurationWorkspace model={view} shapeMode="training" onOpenResourcePanel={props.onOpenResourcePanel} focusParameter={props.focusParameter} /> : null },
              { key: 'search', label: text('搜索推理', 'Search inference'), disabled: locked, children: shapeWorkspaceTab === 'search' ? <NodeConfigurationWorkspace model={view} shapeMode="search" onOpenResourcePanel={props.onOpenResourcePanel} focusParameter={props.focusParameter} /> : null }
            ]} />
            : <NodeConfigurationWorkspace model={view} onOpenResourcePanel={props.onOpenResourcePanel} focusParameter={props.focusParameter} />}
          <div ref={resultRef} tabIndex={-1} className="node-result-anchor">
            <NodeExecutionResult nodeId={node.id} catalog={catalogItem} result={isShapeMatch ? searchPreview?.result ?? result : displayedResult}
              receivedAt={isShapeMatch ? searchPreview?.receivedAt ?? resultReceivedAt : receivedAt}
              stale={isShapeMatch ? matchStale : stale} draftResult={isShapeMatch ? Boolean(searchPreview) : Boolean(preview)}
              expanded={resultExpanded} onExpandedChange={setResultExpanded} requestError={previewError} />
          </div>
        </> },
        { key: 'details', label: text('详细说明', 'Details'), children: <NodeConfigurationDetails model={view} focusPort={props.focusPort} catalog={props.catalogItems} /> }
      ]} />
    </Modal>
    {/* P0（评审）：✕ / Esc 丢弃未应用修改前的确认（“取消”按钮保持直接废弃语义） */}
    <Modal open={discardOpen} title={text('放弃未应用的参数修改？', 'Discard unapplied parameter changes?')} width={440} centered
      onCancel={() => setDiscardOpen(false)}
      footer={[
        <Button key="edit" onClick={() => setDiscardOpen(false)}>{text('继续编辑', 'Keep editing')}</Button>,
        <Button key="discard" danger onClick={() => { setDiscardOpen(false); onClose(); }}>{text('放弃修改', 'Discard changes')}</Button>
      ]}>
      <p className="node-discard-hint">{text(`当前有 ${changedCount} 项参数修改尚未“应用”，关闭弹窗后将被丢弃。若要保留，请返回并点击“应用”。`, `${changedCount} parameter change(s) have not been applied and will be lost when this dialog closes. To keep them, go back and click Apply.`)}</p>
    </Modal>
    {reuseOpen && props.onApplyToNodes && <ParameterReuseDialog
      open
      sourceNode={node}
      catalogItem={catalogItem}
      nodes={props.nodes}
      parameters={draft}
      disabled={locked}
      onClose={() => setReuseOpen(false)}
      onApply={(nodeIds, parameters) => props.onApplyToNodes?.(parameters, nodeIds)} />}
  </>;
}
