/**
 * NodeConfigurationDialog 的渲染层（巨型组件拆分，2026-11-13）。
 *
 * 纯展示：状态与派生值来自 ./useNodeConfigurationDialogModel，交互动作由弹窗外壳
 * （NodeConfigurationDialog）注入。文案、data-testid 与 ARIA 名称与拆分前保持一致。
 */
import { useEffect, useMemo, useRef, type CSSProperties } from 'react';
import type { Node } from '@xyflow/react';
import { Alert, Button, Collapse, InputNumber, Popconfirm, Segmented, Select, Space, Tag, Tooltip } from 'antd';
import type { VisionRoi, PortDescriptor, NodeCatalogItem } from '../domain/types';
import NodeDescription from './NodeDescription';
import NodeGuideView from './NodeGuideView';
import MetrologyObjectEditor from './MetrologyObjectEditor';
import ImageViewer from './ImageViewer';
import PropertyPanel from './PropertyPanel';
import { AssemblyRuleEditor } from './AssemblyRuleEditor';
import MorphologyPanel from './MorphologyPanel';
import MetrologyModelPanel from './MetrologyModelPanel';
import WorldPlanePanel from './WorldPlanePanel';
import GridRectificationPanel from './GridRectificationPanel';
import MatchingAutoTunePanel from './MatchingAutoTunePanel';
import CaliperCircleQuickSettings from './CaliperCircleQuickSettings';
import CaliperCircleDiagnosticsPanel from './CaliperCircleDiagnosticsPanel';
import CaliperEdgeQuickSettings from './CaliperEdgeQuickSettings';
import CaliperEdgeDiagnosticsPanel from './CaliperEdgeDiagnosticsPanel';
import SplitHandle from './SplitHandle';
import SwitchCaseEditor from './SwitchCaseEditor';
import { runImagePortLabel } from '../hooks/useRunImages';
import { cloneParameters } from '../editor/nodeConfigurationState';
import { switchBranchConnections, SWITCH_CASE_PORTS, withSwitchPorts } from '../domain/switchPorts';
import { canonicalParameterGroup, portDisplayName } from '../i18n/catalog';
import { useI18n } from '../i18n/provider';
import { parameterMeta } from './nodeConfigurationGeometry';
import { buildTransformComposeChain } from './transformComposeChain';
import { parameterVisibility } from './nodeConfigurationDialogModel';
import type { useNodeConfigurationDialogModel } from './useNodeConfigurationDialogModel';

export type NodeConfigurationActions = {
  changeParameter: (key: string, value: unknown) => void;
  changeParameters: (patch: Record<string, unknown>) => void;
  changeCropRoi: (roi?: VisionRoi) => void;
  changePerspectiveQuad: (roi?: VisionRoi) => void;
  runPreview: () => Promise<void>;
  loadMetrologyImage: () => Promise<void>;
  captureRoiReference: () => Promise<void>;
  saveAsAsset: () => Promise<void>;
  clearCropSelection: () => void;
  undoCropSelectionClear: () => void;
  locateRoi: (key?: string) => void;
  connectCropRoi: () => void;
};

export type NodeConfigurationView = ReturnType<typeof useNodeConfigurationDialogModel> & NodeConfigurationActions;

function PortTable({ ports, input, switchOutputs, focusPort, focusTick }: {
  ports: PortDescriptor[]; input?: boolean; switchOutputs?: boolean; focusPort?: string; focusTick?: number;
}) {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const focusRef = useRef<HTMLTableRowElement>(null);
  useEffect(() => {
    if (!focusPort) return;
    focusRef.current?.scrollIntoView({ block: 'nearest' });
  }, [focusPort, focusTick]);
  if (!ports.length) return <p className="node-info-muted">{input ? text('无输入端口', 'No input ports') : text('无输出端口', 'No output ports')}</p>;
  return <div className="node-info-table-wrap"><table className="node-info-table">
    <thead><tr><th scope="col">{text('端口', 'Port')}</th><th scope="col">{text('数据类型', 'Data type')}</th>{input && <th scope="col">{text('连接要求', 'Requirement')}</th>}</tr></thead>
    <tbody>{ports.map((port) => <tr key={port.name} data-port={port.name}
      ref={port.name === focusPort ? focusRef : undefined}
      className={port.name === focusPort ? 'node-info-port-focus' : undefined}>
      <td title={port.label && port.label !== port.name ? port.name : undefined}>
        {switchOutputs && SWITCH_CASE_PORTS.includes(port.name) && port.label ? port.label : portDisplayName(port.name, port.label)}
      </td>
      <td>{port.dataType}</td>
      {input && <td>{port.required ? text('必需', 'Required') : port.requiredWhen ? text('所选操作需要时必需', 'Required for the selected operation') : text('可选', 'Optional')}</td>}
    </tr>)}</tbody>
  </table></div>;
}

export function NodeConfigurationDetails({ model, focusPort }: {
  model: NodeConfigurationView;
  focusPort?: { name: string; tick: number };
  catalog?: NodeCatalogItem[];
}) {
  const { catalogItem, draft, hasOverlayPort } = model;
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  return <div className="node-info">
    <NodeDescription text={catalogItem.description ?? undefined} />
    <NodeGuideView item={catalogItem} nodeSchemaVersion={typeof (model.node.data as { schemaVersion?: unknown }).schemaVersion === 'number' ? (model.node.data as { schemaVersion?: number }).schemaVersion : undefined} />
    <h3>{text('输入端口', 'Input ports')}</h3><PortTable ports={catalogItem.inputs} input focusPort={focusPort?.name} focusTick={focusPort?.tick} />
    <h3>{text('输出端口', 'Output ports')}</h3><PortTable ports={withSwitchPorts(catalogItem, draft).outputs} switchOutputs={catalogItem.type === 'flow.switch'} />
    {catalogItem.parameters.some((parameter) => !parameter.internal) && <>
      <h3>{text('参数说明', 'Parameters')}</h3>
      <dl className="node-info-parameters">{catalogItem.parameters.filter((parameter) => !parameter.internal).map((parameter) => {
        // P1（评审）：说明行补充“默认值 · 范围 · 步进”，描述缺失时不再重复兜底句
        const meta = parameterMeta(parameter);
        return <div key={parameter.name}>
          <dt>{parameter.label}{parameter.unit ? text(`（${parameter.unit}）`, ` (${parameter.unit})`) : ''}</dt>
          <dd>
            {parameter.description && <span>{parameter.description}</span>}
            {meta && <span className="node-info-param-meta">{meta}</span>}
            {parameter.options?.length ? <span>{text('可选：', 'Options: ')}{parameter.options.map((option) => option.label).join(text('、', ', '))}</span> : null}
          </dd>
        </div>;
      })}</dl>
    </>}
    <Collapse size="small" items={[{ key: 'technical', label: text('技术信息', 'Technical information'), children: <div className="node-info-technical">
      <span>{text('节点类型：', 'Node type: ')}<code>{catalogItem.type}</code></span>
      <span>{text('来源：', 'Source: ')}{catalogItem.pluginId ?? 'builtin'}</span>
      <div>
        {catalogItem.capabilities?.supportsRoi && <Tag>{text('支持 ROI', 'ROI support')}</Tag>}
        {hasOverlayPort && <Tag>{text('overlay 图像端口', 'overlay image port')}</Tag>}
        {catalogItem.capabilities?.emitsOverlay && !hasOverlayPort && <Tag>{text('可视化叠加', 'Visual overlay')}</Tag>}
        {catalogItem.capabilities?.deterministic !== undefined && <Tag>{catalogItem.capabilities.deterministic ? text('确定性执行', 'Deterministic') : text('非确定性执行', 'Non-deterministic')}</Tag>}
      </div>
    </div> }]} />
  </div>;
}

export function NodeConfigurationWorkspace({ model, shapeMode, onOpenResourcePanel, focusParameter }: {
  model: NodeConfigurationView;
  shapeMode?: 'training' | 'search';
  onOpenResourcePanel?: (kind: 'camera' | 'device' | 'robot' | 'media') => void;
  focusParameter?: { name: string; tick: number };
}) {
  const {
    node, catalogItem, nodes, edges, previewBlockedReason, circleSamplingNotice,
    circleFitConditionNotice, caliperCircleBoundsNotice, caliperLineBoundsNotice, caliperSearchLineBoundsNotice, baseline, imageSource, imageViewerSource, comparisonImageSource,
    setImageSource, selectedOutputAvailable, selectedInputAvailable, imageCatalogLoading, imageCatalogError, retryImageCatalog,
    imageOutputPorts, imageOutputPortName, setImageOutputPortName, changeShapeWorkspaceTab, trainingSamples, setTrainingSamples,
    trainingImageBusy, searchImageBusy, trainedModelData, trainedSourceImage, trainedPreviewData, legacyWorkflow,
    trainedSettings, trainingStale, shapeSearchBlocked, capturedTrainingImage, hasLosslessTrainingImage, effectiveTrainingSampleCount,
    changedTrainingLabels, showTrainedTemplatePreview, fetchTrainingImage, addCurrentTrainingSample, fetchSearchImage, locateSavedTrainingImage,
    imageShare, workspaceWidth, columns, previewShare, commitShare,
    bindWorkspace, nodeDuration, draft, setDraft, assetBusy, assetMessage,
    previewNodeId, setPreviewNodeId, previewBusy, caliperDiagnosticMode, setCaliperDiagnosticMode, regionEditMode,
    roiImageView, setRoiImageView, measurementImageView, setMeasurementImageView, focusTick,
    dirty, changedCount, changedParameterNames, externalChange, locked, roiInputEdge, directCropMaskSource,
    croppedImageNeedsRoiWarning, connectCropRoiAvailable, cropGuide, connectedInputPorts, modelAssetId, modelAssetVersion, isImageCrop, isPerspective,
    isRoiTransform, isCaliperCircle, isCaliperEdge, isMetrology, connectedRoiImageFrameMismatch, connectedRoiImageFrameMismatchMessage,
    templateSourceNodeId, roiInputConnected, roiMaskInputConnected, cropRoiSourceId, cropRoiInputConnected, legacyCropBoundsPresent,
    cropClearUndoAvailable, measurementFitUndoAvailable, searchLineInputEdge, circleInputEdge, transformInputEdge, directCorrectedCircleTransformConflict,
    correctedCircleTransformConflict, correctedSearchLineTransformConflict, connectedCircleImageFrameMismatch, connectedSearchLineImageFrameMismatch, connectedCircleTransformSourceMismatch, connectedSearchLineTransformSourceMismatch,
    measurementGeometryConflict, correctedCircleTransformMessage, correctedSearchLineTransformMessage, circleImageFrameMismatchMessage, searchLineImageFrameMismatchMessage, circleTransformSourceMismatchMessage,
    searchLineTransformSourceMismatchMessage, cropMeasurementReferenceNodeId, cropMeasurementReferencePortName, debugImageConnected, poseEdge, poseSource,
    referenceImage, referenceMismatch, displayedResult, receivedAt, stale, showCaliperDiagnostics,
    caliperDiagnostics, edgeDiagnostics, edgeDiagnosticKey, edgeInspectionPosition, inspectEdgePosition, matchReport,
    matchStale, matchNumber, nodeLabels, cropRoiForImage, issues, scriptPreviewReport,
    scriptPreviewBlockedReason, measurementCurrentImageAvailable, connectedRoiPreviewGeometry, showConnectedRoiPreview, measurementGeometryFrameKind, connectedCircle,
    circleSourceRoiType, circleInputIsBoundingApproximation, connectedSearchLine, canDisplayConnectedSearchLine, canEditMeasurementGeometry, measurementImageFrameReady,
    measurementImageFrameUnavailable, measurementGeometry, measurementTransformInvalid, measurementTransformSourceNotice, showCurrentMeasurementImage, viewerMeasurementGeometry,
    currentMeasurementGeometryUnavailable, transformedBoundsPreflightUnavailable, updateMeasurementGeometry, fitMeasurementGeometryToImage, undoMeasurementGeometryFit, imageInputSourceId,
    roiSourceNode, resultOverlaysForViewer, showCapturedTrainingImage, showMeasurementReferenceImage, diagnosticImageMatches, edgeDiagnosticGeometry,
    diagnosticOverlays, diagnosticMarkers, displayImageSource, overlaysWithTrainedContour, showImage, canEditRoi, validRegion,
    canLocateRoiInImage, changeParameter, changeParameters, changeCropRoi, changePerspectiveQuad, runPreview, loadMetrologyImage,
    captureRoiReference, saveAsAsset, clearCropSelection, undoCropSelectionClear, locateRoi, connectCropRoi,
  } = model;
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const validRatioPercent = validRegion.validRatio === undefined ? undefined : (validRegion.validRatio * 100).toFixed(1);
  const validInvalidPercent = validRegion.validRatio === undefined ? undefined : Math.max(0, (1 - validRegion.validRatio) * 100).toFixed(1);
  const validUsage = validRegion.usage;
  const validUsageRoiPercent = validUsage && validUsage.roiSamples > 0 ? (validUsage.roiInvalid / validUsage.roiSamples * 100).toFixed(1) : '0.0';
  const validUsageGeometryPercent = validUsage && validUsage.geometrySamples > 0 ? (validUsage.geometryInvalid / validUsage.geometrySamples * 100).toFixed(1) : '0.0';
  const switchConnections = useMemo(() => catalogItem.type === 'flow.switch' ? switchBranchConnections(node.id, nodes, edges) : undefined,
    [catalogItem.type, node.id, nodes, edges]);
  const fuseFrameSet = catalogItem.type === 'image.fuse' && String(draft.sourceMode).trim().toLowerCase() === 'frameset';
  const legacyFuseAlignment = String(draft.alignmentPolicy).trim().toLowerCase() === 'legacy';
  const composeChain = catalogItem.type.toLowerCase() === 'coordinate.transformcompose'
    ? buildTransformComposeChain(nodes, edges, node, draft) : undefined;
  const draftNode: Node = { ...node, data: { ...node.data, parameters: draft } };
  const perspectiveRoi = (() => {
    const defaults = [0, 0, 100, 0, 100, 100, 0, 100];
    const values = ['x1', 'y1', 'x2', 'y2', 'x3', 'y3', 'x4', 'y4']
      .map((key, index) => Number(draft[key] ?? defaults[index]));
    if (values.some((value) => !Number.isFinite(value))) return undefined;
    return {
      type: 'Polygon' as const,
      points: [0, 2, 4, 6].map((index) => ({ x: values[index], y: values[index + 1] }))
    };
  })();
  const roiTransformEditHint = roiInputConnected
    ? text('roi 输入端口已连接，上游 ROI 优先于本节点参数。请在上游 ROI 节点编辑区域。', 'The roi input port is connected, so the upstream ROI takes precedence over this node parameters. Edit the region in the upstream ROI node.')
    : referenceMismatch ? text('图像或定位来源、模型原点已变化，请重新设为基准后再编辑、运行或应用。', 'The image or locate source, or the model origin, has changed. Capture a new reference before editing, running, or applying.')
      : !referenceImage ? text('先获取图像并设为基准，系统会同时保存该次图像与实际位姿，再在基准图上绘制 ROI。旧流程的手动基准参数继续兼容。', 'Capture an image and set it as the reference first: the image and the actual pose are saved together, then draw the ROI on the reference image. Manual reference parameters in older workflows are still supported.')
        : roiImageView === 'reference' ? text('在已保存基准图上编辑 ROI。重新设为基准会同步迁移已有区域；当前图与修正结果只读。', 'Edit the ROI on the saved reference image. Capturing a new reference migrates the existing regions; the current image and the corrected result stay read-only.')
          : text('当前图像只读。切回已保存基准图像编辑区域，避免对当前图上的选区重复施加位移。', 'The current image is read-only. Switch back to the saved reference image to edit regions, so the shift is not applied twice to the current selection.');
  const { portHiddenParameterNames, numericHiddenParameterNames, editorHiddenParameterNames, unsupportedCropParameterNames } = parameterVisibility({
    type: catalogItem.type, draft, connectedInputPorts, isMetrology, isCaliperCircle, isCaliperEdge
  });
  const trainingMode = shapeMode === 'training';
  const shapePanelCatalogItem = shapeMode ? {
    ...catalogItem,
    parameters: catalogItem.parameters.filter((parameter) => {
      const group = canonicalParameterGroup(parameter.group);
      if (parameter.name === 'angleRangeDeg' && !legacyWorkflow) return false;
      if (parameter.name === 'templatePath' && templateSourceNodeId) return false;
      if (parameter.name === 'scoreUsingClutter' && !draft.clutterRoi) return false;
      if (['trainingOriginX', 'trainingOriginY'].includes(parameter.name) && draft.trainingOriginMode !== 'manual') return false;
      if (parameter.name === 'scaleStepPercent' && Number(draft.scaleTolerancePercent ?? 0) === 0
        && Number(draft.scaleToleranceXPercent ?? 0) === 0 && Number(draft.scaleToleranceYPercent ?? 0) === 0) return false;
      if (parameter.name === 'minArea') return !trainingMode;
      return trainingMode
        ? ['Training', 'Origin Estimation', 'Candidates', 'Auto Tune', 'Model', 'General'].includes(group)
        : ['Matching', 'Multi-target', 'Search', 'Managed Chamfer', 'Diagnostics', 'General'].includes(group);
    }).map((parameter) => ({
      ...parameter,
      group: ({
        Training: text('模型训练', 'Model training'), 'Origin Estimation': text('原点估算', 'Origin estimation'), Candidates: text('特征筛选', 'Feature filtering'), General: text('训练图像来源', 'Training image source'),
        Matching: text('匹配条件', 'Matching criteria'), 'Multi-target': text('多目标定位', 'Multi-target locating'), Search: text('搜索范围', 'Search range')
      } as Record<string, string>)[['trainingAngleRangeDeg', 'scaleTolerancePercent', 'scaleToleranceXPercent', 'scaleToleranceYPercent'].includes(parameter.name)
        ? 'Training' : canonicalParameterGroup(parameter.group)] ?? parameter.group ?? undefined
    }))
  } : searchLineInputEdge ? { ...catalogItem, parameters: catalogItem.parameters.filter(parameter =>
    !['startX', 'startY', 'endX', 'endY'].includes(parameter.name))
  } : circleInputEdge ? { ...catalogItem, parameters: catalogItem.parameters.filter(parameter =>
    !['centerX', 'centerY', 'radius'].includes(parameter.name))
  } : isRoiTransform ? { ...catalogItem, parameters: catalogItem.parameters.filter(parameter =>
    !(referenceImage && ['baseX', 'baseY', 'baseThetaDeg'].includes(parameter.name))
    && !(poseEdge && ['currentX', 'currentY', 'currentThetaDeg'].includes(parameter.name))) } : catalogItem;
  const cropStatusDescription = cropGuide && cropGuide.partiallyClipped ? (() => {
    const clipped = cropGuide.clipped;
    const sides = [
      clipped.left > 0 ? text(`左 ${clipped.left} px`, `left ${clipped.left} px`) : undefined,
      clipped.top > 0 ? text(`上 ${clipped.top} px`, `top ${clipped.top} px`) : undefined,
      clipped.right > 0 ? text(`右 ${clipped.right} px`, `right ${clipped.right} px`) : undefined,
      clipped.bottom > 0 ? text(`下 ${clipped.bottom} px`, `bottom ${clipped.bottom} px`) : undefined
    ].filter((item): item is string => Boolean(item));
    const kept: string[] = [];
    if (clipped.left > 0 || clipped.right > 0)
      kept.push(text(`宽度只保留了 ${cropGuide.actual.width} px（请求 ${cropGuide.requested.width} px）`,
        `width keeps only ${cropGuide.actual.width} px (requested ${cropGuide.requested.width} px)`));
    if (clipped.top > 0 || clipped.bottom > 0)
      kept.push(text(`高度只保留了 ${cropGuide.actual.height} px（请求 ${cropGuide.requested.height} px）`,
        `height keeps only ${cropGuide.actual.height} px (requested ${cropGuide.requested.height} px)`));
    if (!kept.length)
      kept.push(text(`实际只保留 ${cropGuide.actual.width}×${cropGuide.actual.height} px（请求 ${cropGuide.requested.width}×${cropGuide.requested.height} px）`,
        `only ${cropGuide.actual.width}×${cropGuide.actual.height} px remain (requested ${cropGuide.requested.width}×${cropGuide.requested.height} px)`));
    const tail = cropGuide.strict
      ? text('严格边界模式已开启，运行时将失败；请把 ROI 移入图像或改回允许裁切。', 'Strict boundary mode is enabled, so the crop will fail at runtime; move the ROI inside the image or switch back to allow clipping.')
      : text('若用于尺寸测量，可启用严格边界模式，越界时直接失败。', 'For dimensional measurement, enable strict boundary mode to fail when clipped.');
    return `${kept.join(text('；', '; '))}。${text('越界截掉：', 'Clipped: ')}${sides.join(text('、', ', '))}。${tail}`;
  })() : undefined;
  const roiFields = isPerspective ? [] : shapeMode ? trainingMode
    ? [
      { key: 'roi', label: text('模型区域', 'Model region'), emptyText: text('未设置 · 使用整幅训练图像', 'Not set · the whole training image is used'), showEmpty: true },
      { key: 'clutterRoi', label: text('杂乱区域', 'Clutter region'), emptyText: text('未设置 · 不启用杂乱度评分', 'Not set · clutter scoring is disabled'), showEmpty: true }
    ]
    : [{ key: 'searchRoi', label: text('搜索区域', 'Search region'), emptyText: text('未设置 · 使用整幅场景图像', 'Not set · the whole scene image is used'), showEmpty: true }]
    : isImageCrop ? cropRoiInputConnected ? []
      : [{ key: 'roi', label: text('裁剪区域', 'Crop region'), emptyText: legacyCropBoundsPresent && !draft.roi
        ? text('正在使用旧版裁剪坐标；载入输入图像后可在画布核对或调整', 'Legacy crop coordinates are in use; load the input image to check or adjust them on the canvas') : text('未绘制 · 使用旧版坐标或整幅图像', 'Not drawn · legacy coordinates or the whole image are used'), showEmpty: true }]
    : isRoiTransform ? roiInputConnected ? [] : [{ key: 'roi', label: text('基准 ROI', 'Reference ROI'), emptyText: text('设定基准后在基准图上绘制', 'Capture a reference, then draw on the reference image'), showEmpty: true }]
      : roiMaskInputConnected || showMeasurementReferenceImage ? [] : undefined;
  return <div ref={bindWorkspace} tabIndex={-1} className={'node-configuration-workspace' + (showImage ? '' : ' without-image')}
    style={{ '--node-columns': columns(imageShare) } as CSSProperties}>
    {showImage && <section className={'node-configuration-image' + (isRoiTransform ? ' has-roi-reference' : '')} aria-label={shapeMode === 'training' ? text('模型训练图像', 'Model training image') : shapeMode === 'search' ? text('搜索推理图像', 'Search inference image') : text('图像预览', 'Image preview')}>
      <div className="node-configuration-image-source">
        {showCaliperDiagnostics ? <span>{text('诊断图像 · 已应用本次 ROI 与坐标变换', 'Diagnostic image · this run ROI and coordinate transform applied')}</span> : shapeMode ? <>
          <span>{trainingMode ? text('训练图像', 'Training image') : text('搜索场景图像', 'Search scene image')}</span>
          <Button size="small" onClick={() => void (trainingMode ? fetchTrainingImage() : fetchSearchImage())}
            loading={trainingMode ? trainingImageBusy : searchImageBusy}
            disabled={locked || externalChange || Boolean(previewBlockedReason)}
            title={previewBlockedReason || (trainingMode ? text('读取训练源图像并编辑模型区域', 'Load the training source image and edit the model region') : text('读取运行场景图像并编辑搜索区域', 'Load the runtime scene image and edit the search region'))}>
            {trainingMode ? text('获取训练图像', 'Get training image') : text('获取场景图像', 'Get scene image')}
          </Button>
          {trainingMode && trainedModelData && (trainedSourceImage || trainedPreviewData) &&
            <Button size="small" disabled={locked} onClick={locateSavedTrainingImage}>{text('查看已保存训练图像', 'View saved training image')}</Button>}
        </> : isImageCrop ? <>
          <span>{text('裁剪输入图像', 'Crop input image')}</span>
          <Segmented size="small" value={imageSource === 'output' ? 'output' : 'input'} onChange={(value) => setImageSource(value as 'input' | 'output')}
            options={[{ label: text('输入图像', 'Input image'), value: 'input', disabled: !selectedInputAvailable }, { label: text('裁剪输出', 'Crop output'), value: 'output', disabled: !selectedOutputAvailable }]} />
        </> : isRoiTransform ? <>
          <Button size="small" type={referenceImage ? 'default' : 'primary'} loading={previewBusy}
            aria-label={referenceImage ? text('重新设为基准', 'Capture a new reference') : text('获取图像并设为基准', 'Capture image as reference')}
            disabled={locked || externalChange || Boolean(previewBlockedReason) || !debugImageConnected}
            title={!debugImageConnected ? text('请先将场景图像连接到调试图像端口', 'Connect the scene image to the debug image port first') : previewBlockedReason || text('同时保存本次图像与实际定位位姿，并迁移已有 ROI', 'Save this image together with the actual locate pose and migrate the existing ROI')}
            onClick={() => void captureRoiReference()}>{referenceImage ? text('重新设为基准', 'Capture new reference') : text('获取图像并设为基准', 'Capture image as reference')}</Button>
          <Segmented size="small" value={roiImageView} onChange={value => setRoiImageView(value as typeof roiImageView)}
            options={[{ label: text('已保存基准', 'Saved reference'), value: 'reference', disabled: !referenceImage },
              { label: text('当前输入', 'Current input'), value: 'input', disabled: !selectedInputAvailable },
              { label: text('修正结果', 'Corrected result'), value: 'output', disabled: !selectedOutputAvailable }]} />
        </> : (canEditMeasurementGeometry || canDisplayConnectedSearchLine)
          && (measurementGeometryFrameKind === 'transform-input'
            || measurementGeometryFrameKind === 'saved-reference' && measurementImageFrameReady) ? <>
          <span>{text('卡尺几何图像', 'Caliper geometry image')}</span>
          <Segmented size="small" aria-label={text('卡尺几何图像坐标系', 'Caliper geometry image frame')} value={measurementImageView}
            onChange={(value) => {
              const next = value as 'reference' | 'current';
              setMeasurementImageView(next);
              if (next === 'current') { setPreviewNodeId(node.id); setImageSource('input'); }
              else if (measurementGeometryFrameKind === 'transform-input' && cropMeasurementReferenceNodeId) {
                setPreviewNodeId(cropMeasurementReferenceNodeId); setImageSource('output');
              }
            }}
            options={[{ label: text('基准图像', 'Reference image'), value: 'reference' },
              { label: text('当前测量图像', 'Current measurement image'), value: 'current', disabled: !measurementCurrentImageAvailable }]} />
        </>
          : canEditMeasurementGeometry && measurementGeometryFrameKind === 'transform-input' && cropMeasurementReferenceNodeId
            ? <span>{text('几何基准图像', 'Geometry reference image')} · {nodeLabels[cropMeasurementReferenceNodeId] ?? cropMeasurementReferenceNodeId}</span>
            : <>
          <span>{text('预览节点', 'Preview node')}</span><Select size="small" aria-label={text('预览节点', 'Preview node')} showSearch optionFilterProp="label" value={previewNodeId}
            style={{ minWidth: 130, flex: '1 1 130px' }} options={nodes.map((item) => ({ value: item.id, label: nodeLabels[item.id] }))}
            onChange={(id) => { setPreviewNodeId(id); setImageSource('output'); }} />
          <Segmented size="small" value={imageSource} onChange={(value) => setImageSource(value as 'preview' | 'output' | 'input')}
            options={[{ label: text('最终预览', 'Final preview'), value: 'preview' }, { label: text('输出', 'Output'), value: 'output', disabled: !selectedOutputAvailable }, { label: text('输入', 'Input'), value: 'input', disabled: !selectedInputAvailable }]} />
        </>}
        {!showCaliperDiagnostics && imageSource === 'output' && imageOutputPorts.length > 1 && <Select size="small" aria-label={text('输出图像端口', 'Output image port')}
          value={imageOutputPortName} style={{ minWidth: 110 }} options={imageOutputPorts.map((entry) => ({ value: entry.portName, label: runImagePortLabel(nodes, previewNodeId, entry.portName) }))}
          onChange={setImageOutputPortName} />}
        {!showCaliperDiagnostics && canEditMeasurementGeometry && measurementGeometry && measurementImageFrameReady && !showCurrentMeasurementImage
          && !(measurementGeometry.type === 'circle' && circleInputEdge) && <Button size="small" disabled={locked}
            onClick={fitMeasurementGeometryToImage}
            title={text('将搜索线或标称圆居中并缩放到当前几何图像内；必要时收窄沿边缘跨度或径向搜索带，保留阈值、极性、数量和圆弧设置。', 'Center the search line or nominal circle in the current geometry image and scale it to fit; narrow the along-edge span or radial search band if needed. Threshold, polarity, count, and arc settings are kept.')}>
            {text('适配几何到图像', 'Fit geometry to image')}
          </Button>}
        {!showCaliperDiagnostics && measurementFitUndoAvailable && <Button size="small" disabled={locked} onClick={undoMeasurementGeometryFit}
          title={text('撤销最近一次适配几何到图像', 'Undo the last fit-geometry-to-image')}>{text('撤销几何适配', 'Undo geometry fit')}</Button>}
      </div>
      <div className="node-image-provenance"><span>{displayImageSource.label}</span>
        {imageCatalogLoading && <span>{text('正在加载节点图像…', 'Loading node images…')}</span>}
        {imageCatalogError && <span role="alert">{text('节点图像加载失败：', 'Failed to load node images: ')}{imageCatalogError} <Button size="small" onClick={retryImageCatalog}>{text('重试加载', 'Retry')}</Button></span>}
        {isRoiTransform && roiImageView === 'reference' && draft.referenceCapturedAt
          ? <span>{text('基准采集于', 'Reference captured')} {new Date(String(draft.referenceCapturedAt)).toLocaleString()}</span>
          : showCapturedTrainingImage ? <span>{text('采集于', 'Captured')} {new Date(capturedTrainingImage!.receivedAt).toLocaleString()}</span>
            : !showTrainedTemplatePreview && receivedAt && <span>{text('更新于', 'Updated')} {new Date(receivedAt).toLocaleString()}</span>}
        {stale && displayedResult && !(isRoiTransform && roiImageView === 'reference') && <Tag color="gold">{text('上次运行图像 · 当前参数待验证', 'Last run image · current parameters unverified')}</Tag>}
      </div>
      {isRoiTransform && <Alert showIcon type={roiInputConnected || referenceMismatch || !referenceImage ? 'warning' : canEditRoi ? 'success' : 'info'}
        title={roiInputConnected ? text('当前 ROI 来自上游节点', 'The current ROI comes from an upstream node') : canEditRoi ? text('正在编辑基准 ROI', 'Editing the reference ROI') : text('基准 ROI 编辑说明', 'Reference ROI editing notes')}
        description={<Space wrap>
          <span>{roiTransformEditHint}</span>
          {roiInputConnected && roiSourceNode?.data.typeKey === 'roi.transform' && <span>
            {text('上游定位修正 ROI 已经过一次位姿变换；本节点仍会按自身的基准位姿与当前位姿再次变换。只有需要叠加第二次修正时才保留此连接；否则请将原始 ROI 接入本节点，或将上游 ROI 直接接到目标裁剪/测量节点。', 'The upstream locate-correction ROI has already been transformed once by pose; this node transforms it again with its own reference and current pose. Keep this connection only when a second correction must be stacked; otherwise feed the raw ROI into this node, or connect the upstream ROI directly to the target crop/measure node.')}
          </span>}
          {!debugImageConnected && <span>{text('获取基准前，请将场景图像连接到“调试图像”端口。', 'Before capturing a reference, connect the scene image to the debug image port.')}</span>}
          {referenceImage && roiImageView !== 'reference' && <Button size="small" disabled={locked}
            onClick={() => setRoiImageView('reference')}>{text('切换到已保存基准', 'Switch to saved reference')}</Button>}
        </Space>} />}
      {roiMaskInputConnected && <Alert showIcon type="info" title={text(`ROI 掩膜来自上游：${nodeLabels[roiInputEdge!.source] ?? roiInputEdge!.source}`, `ROI mask comes from upstream: ${nodeLabels[roiInputEdge!.source] ?? roiInputEdge!.source}`)}
        description={text('此节点的 roi 输入优先于本地选区，且按当前图像坐标解释。请在上游编辑区域；当前节点不会再次移动 ROI。有效运行报告且坐标系匹配时，轮廓会在输入图像上只读显示。', 'The roi input of this node overrides the local selection and is interpreted in the current image frame. Edit the region upstream; this node does not move the ROI again. With a valid run report and matching frames, the contour is shown read-only on the input image.')} />}
      {connectedRoiImageFrameMismatch && <Alert showIcon type="error" title={text('ROI 与目标图像坐标系不匹配', 'ROI and target image frames do not match')}
        description={connectedRoiImageFrameMismatchMessage} />}
      {croppedImageNeedsRoiWarning && <Alert showIcon type="warning" title={text('上游裁剪可能形成伪边缘', 'Upstream crop may create false edges')}
        description={directCropMaskSource
          ? <Space orientation="vertical" size={8}>
            <span>{text(`如果裁剪使用圆形、多边形或笔刷 ROI，选区外像素会清零，可能形成伪边缘。请将“${nodeLabels[directCropMaskSource.id] ?? directCropMaskSource.id}”的 croppedRoi 输出接到本节点 roi 输入，以屏蔽选区外采样；灰度转换等不改变坐标的处理可以放在两者之间，模糊等邻域滤波后请避开 ROI 边界测量。`, `If the crop uses a circular, polygon, or brush ROI, pixels outside the selection are cleared and can create false edges. Connect the croppedRoi output of "${nodeLabels[directCropMaskSource.id] ?? directCropMaskSource.id}" to this node roi input to mask out sampling outside the selection. Steps that keep coordinates, such as grayscale conversion, may sit in between; after neighborhood filtering such as blur, avoid measuring at the ROI border.`)}</span>
            {connectCropRoiAvailable && <Popconfirm
              title={text(`确认将“${nodeLabels[directCropMaskSource.id] ?? directCropMaskSource.id}”的 croppedRoi 连接到本节点 roi？连接后会屏蔽选区外采样，且不会覆盖已有接线。`,
                `Connect the croppedRoi output of "${nodeLabels[directCropMaskSource.id] ?? directCropMaskSource.id}" to this node roi? This masks sampling outside the selection and does not overwrite existing wiring.`)}
              okText={text('确认连接', 'Connect')} cancelText={text('取消', 'Cancel')} disabled={locked}
              onConfirm={connectCropRoi}>
              <Button size="small" type="primary" disabled={locked}>{text('连接 croppedRoi → roi', 'Connect croppedRoi → roi')}</Button>
            </Popconfirm>}
          </Space>
          : <span>{text('图像处理链中存在非矩形裁剪，选区外像素会清零，可能形成伪边缘；多次裁剪或坐标变换后，单个 croppedRoi 可能无法直接覆盖当前图像。请在当前图像坐标系提供完整 ROI 掩膜，或调整流程避免将裁剪边界当作真实边缘。', 'The image-processing chain contains a non-rectangular crop, so pixels outside the selection are cleared and can create false edges; after several crops or coordinate transforms a single croppedRoi may not cover the current image. Provide a complete ROI mask in the current image frame, or restructure the workflow so the crop border is not treated as a real edge.')}</span>} />}
      {circleSamplingNotice && <Alert showIcon type="info" title={text('圆卡尺实际步长已自动调整', 'Circle caliper step was adjusted automatically')} description={circleSamplingNotice} />}
      {circleFitConditionNotice && <Alert showIcon type="warning" title={text('圆弧覆盖可能不足以稳定拟合', 'Arc coverage may be too small for a stable fit')} description={circleFitConditionNotice} />}
      {measurementTransformInvalid && <Alert showIcon type="warning" title={text('当前 transform 不符合卡尺测量要求', 'Current transform does not meet caliper requirements')}
        description={text('本提示依据最近一次运行报告中的实际输入。卡尺只接受有限、方向保持的 px→px 刚性变换（平移和旋转）；缩放、剪切、透视、镜像或非像素单位会导致测量失败。请改用刚性像素变换，或让测量几何直接使用当前图像坐标。', 'This notice is based on the actual inputs in the last run report. Calipers accept only finite, orientation-preserving px→px rigid transforms (translation and rotation); scaling, shear, perspective, mirroring, or non-pixel units make the measurement fail. Use a rigid pixel transform, or let the measurement geometry use the current image frame directly.')} />}
      {!showCaliperDiagnostics && measurementImageFrameUnavailable && <Alert showIcon type="warning" title={text('当前图像不能用于测量几何编辑', 'This image cannot be used to edit measurement geometry')}
        description={measurementGeometryFrameKind === 'transform-input' && measurementImageView === 'reference'
          ? text(`基准图像必须来自裁剪输入实际连接的端口“${cropMeasurementReferencePortName}”。请切回该输出端口；若未保存该端口图像，请重新运行以获取基准。其它端口和最终预览不会替代基准图像。`, `The reference image must come from the port actually connected to the crop input ("${cropMeasurementReferencePortName}"). Switch back to that output port; if its image was not saved, run again to get the reference. Other ports and the final preview do not substitute for the reference image.`)
          : text('只有实际连接的测量输入图像或节点的 image 透传输出可用于当前坐标系编辑。其它端口和最终预览仅供查看；请切换图像来源或重新运行以获取对应图像。', 'Only the measurement input image actually connected, or the pass-through image output of the node, can be used to edit in the current frame. Other ports and the final preview are for viewing only; switch the image source or run again to get the matching image.')} />}
      {!showCaliperDiagnostics && showCurrentMeasurementImage && viewerMeasurementGeometry && <Alert showIcon type="info" title={text('映射几何只读', 'Mapped geometry is read-only')}
        description={canEditMeasurementGeometry
          ? text('当前视图用于核对本次运行 transform 后的实际位置；请切回基准图像拖动或重绘卡尺几何。', 'This view shows the actual position after this run transform. Switch back to the reference image to drag or redraw the caliper geometry.')
          : text('当前视图用于核对本次运行 transform 后的实际位置；上游几何保持只读，请在来源节点中调整。', 'This view shows the actual position after this run transform; the upstream geometry stays read-only, so adjust it in the source node.')} />}
      {!showCaliperDiagnostics && currentMeasurementGeometryUnavailable && <Alert showIcon type="info" title={text('尚无当前图像中的卡尺位置', 'No caliper position in the current image yet')}
        description={text('运行此节点以读取本次实际使用的 transform；在此之前不会把基准图像坐标直接叠加到当前测量图像。', 'Run this node to read the transform actually used in this run; until then the reference image coordinates are not overlaid on the current measurement image.')} />}
      {measurementTransformSourceNotice && <Alert showIcon type="info" title={text('transform 来源可能不适用于卡尺', 'The transform source may not suit calipers')}
        description={measurementTransformSourceNotice} />}
      {!showCaliperDiagnostics && transformedBoundsPreflightUnavailable && <Alert showIcon type="info" title={text('暂时无法预估变换后的图像边界', 'Cannot estimate the transformed image bounds yet')}
        description={text('当前节点的有效运行报告或测量图尺寸尚不可用。预检不会用基准图坐标冒充当前图像坐标；先运行一次上游定位与变换，再检查变换后的卡尺范围。', 'A valid run report or the measurement image size is not available for this node yet. The pre-check does not pass off reference image coordinates as current image coordinates; run the upstream locate and transform once, then check the transformed caliper range.')} />}
      {!showCaliperDiagnostics && caliperCircleBoundsNotice && <Alert showIcon type={caliperCircleBoundsNotice.type} title={caliperCircleBoundsNotice.title}
        description={caliperCircleBoundsNotice.description} />}
      {caliperLineBoundsNotice && <Alert showIcon type={caliperLineBoundsNotice.type} title={caliperLineBoundsNotice.title}
        description={caliperLineBoundsNotice.description} />}
      {!showCaliperDiagnostics && caliperSearchLineBoundsNotice && <Alert showIcon type={caliperSearchLineBoundsNotice.type} title={caliperSearchLineBoundsNotice.title}
        description={caliperSearchLineBoundsNotice.description} />}
      {searchLineInputEdge && (!showCaliperDiagnostics || measurementGeometryConflict) && <Alert showIcon type={correctedSearchLineTransformConflict || connectedSearchLineImageFrameMismatch || connectedSearchLineTransformSourceMismatch ? 'error' : 'info'}
        title={correctedSearchLineTransformConflict ? text('上游几何已处于变换目标坐标系', 'Upstream geometry is already in the transform target frame')
          : connectedSearchLineTransformSourceMismatch ? text('上游搜索线与 transform 源坐标系不匹配', 'Upstream search line and transform source frames do not match')
            : connectedSearchLineImageFrameMismatch ? text('上游搜索线与测量图像坐标不匹配', 'Upstream search line and measurement image frames do not match')
              : text(`搜索线来自上游：${nodeLabels[searchLineInputEdge.source] ?? searchLineInputEdge.source}`, `Search line comes from upstream: ${nodeLabels[searchLineInputEdge.source] ?? searchLineInputEdge.source}`)}
        description={correctedSearchLineTransformMessage ?? searchLineTransformSourceMismatchMessage ?? searchLineImageFrameMismatchMessage ?? (transformInputEdge
          ? connectedSearchLine && measurementGeometryFrameKind
            ? text(`蓝色线显示运行报告中的上游基准搜索线；它会在执行时经过“${nodeLabels[transformInputEdge.source] ?? transformInputEdge.source}”变换到当前图像。几何仅在匹配的基准图像上只读显示。`, `The blue line shows the upstream reference search line from the run report; it is transformed to the current image through "${nodeLabels[transformInputEdge.source] ?? transformInputEdge.source}" at runtime. The geometry is shown read-only on the matching reference image only.`)
            : text(`上游搜索线会再通过“${nodeLabels[transformInputEdge.source] ?? transformInputEdge.source}”的变换映射到当前图像；请确认上游线处于基准坐标，已是当前坐标的线不要重复变换。`, `The upstream search line is mapped to the current image through the transform of "${nodeLabels[transformInputEdge.source] ?? transformInputEdge.source}"; make sure the upstream line is in reference coordinates, and do not transform a line that already is in the current frame.`)
          : connectedSearchLine
            ? text('蓝色线显示本次运行实际使用的上游搜索线（只读）；要移动搜索线，请在上游节点中调整几何。', 'The blue line shows the upstream search line actually used in this run (read-only); to move the line, adjust the geometry in the upstream node.')
            : text('上游 searchLine 会覆盖本节点的起点和终点参数；运行节点以读取实际搜索线，然后可在图像上查看其位置。要移动搜索线，请在上游节点中调整几何。', 'The upstream searchLine overrides this node start and end parameters; run the node to read the actual search line, then inspect its position on the image. To move the line, adjust the geometry in the upstream node.'))} />}
      {circleInputEdge && (!showCaliperDiagnostics || measurementGeometryConflict) && <Alert showIcon type={correctedCircleTransformConflict || connectedCircleImageFrameMismatch || connectedCircleTransformSourceMismatch ? 'error' : transformInputEdge ? 'warning' : 'info'}
        title={correctedCircleTransformConflict ? directCorrectedCircleTransformConflict
          ? text('定位修正圆不能再次应用 transform', 'A locate-corrected circle cannot be transformed again') : text('上游几何已处于变换目标坐标系', 'Upstream geometry is already in the transform target frame')
          : connectedCircleTransformSourceMismatch ? text('上游圆与 transform 源坐标系不匹配', 'Upstream circle and transform source frames do not match')
            : connectedCircleImageFrameMismatch ? text('上游圆与测量图像坐标不匹配', 'Upstream circle and measurement image frames do not match')
              : text(`标称圆来自上游：${nodeLabels[circleInputEdge.source] ?? circleInputEdge.source}`, `Nominal circle comes from upstream: ${nodeLabels[circleInputEdge.source] ?? circleInputEdge.source}`)}
        description={correctedCircleTransformMessage ?? circleTransformSourceMismatchMessage ?? circleImageFrameMismatchMessage ?? (transformInputEdge
          ? connectedCircle && measurementGeometryFrameKind
            ? text(`圆心和标称半径锁定为运行报告中的上游基准圆；图像预览显示对应基准图像，可拖动圆弧和搜索带手柄，变换会在执行时映射到当前图像。`, `The center and nominal radius are locked to the upstream reference circle from the run report; the preview shows the matching reference image, and the arc and search-band handles can be dragged. The transform is mapped to the current image at runtime.`)
            : text(`该圆还会经过“${nodeLabels[transformInputEdge.source] ?? transformInputEdge.source}”的变换；请确认上游圆处于基准坐标，已是当前坐标的圆不能重复变换。`, `The circle also goes through the transform of "${nodeLabels[transformInputEdge.source] ?? transformInputEdge.source}"; make sure the upstream circle is in reference coordinates, and do not transform a circle that already is in the current frame.`)
          : connectedCircle
            ? text('圆心和标称半径锁定为本次运行的上游输入；可在图像上拖动蓝/紫圆弧端点和青/绿搜索带手柄，调整本节点的搜索范围。', 'The center and nominal radius are locked to the upstream input of this run; drag the blue/purple arc endpoints and the cyan/green search-band handles on the image to adjust this node search range.')
            : text('上游 circle 会覆盖本节点的圆心和标称半径参数；运行此节点以读取本次使用的圆，之后可在图像上调整圆弧和搜索带。', 'The upstream circle overrides this node center and nominal radius parameters; run this node to read the circle used in this run, then adjust the arc and search band on the image.'))} />}
      {circleInputIsBoundingApproximation && <Alert showIcon type="warning" title={text('上游提供的是 ROI 包围圆', 'Upstream provides an ROI bounding circle')}
        description={text(`定位修正节点的 ROI 类型为 ${circleSourceRoiType}；其 circle 端口输出包围圆，不是圆拟合结果。请核对圆心和半径，并按实际尺寸设置径向搜索带；若目标需要精确圆心/半径，请连接圆检测或圆拟合节点。`, `The ROI type of the locate-correction node is ${circleSourceRoiType}; its circle port outputs a bounding circle, not a circle fit result. Check the center and radius and set the radial search band to the actual size; if precise center/radius are required, connect a circle detection or circle fit node.`)} />}
      {!showCaliperDiagnostics && !searchLineInputEdge && !circleInputEdge && transformInputEdge && <Alert showIcon type="info"
        title={text(`几何将按变换跟随：${nodeLabels[transformInputEdge.source] ?? transformInputEdge.source}`, `Geometry follows the transform: ${nodeLabels[transformInputEdge.source] ?? transformInputEdge.source}`)}
        description={canEditMeasurementGeometry
          ? text(showMeasurementReferenceImage ? '本节点几何属于基准图像坐标；当前显示的已保存基准图像可直接拖动或重绘，transform 会在运行时映射到测量图像。ROI 掩膜仍使用当前图像坐标。' : '本节点几何属于基准图像坐标；当前显示的变换输入图像可直接拖动或重绘，transform 会在运行时映射到测量图像。ROI 掩膜仍使用当前图像坐标。', showMeasurementReferenceImage ? 'This node geometry is in reference image coordinates; the saved reference image shown here can be dragged or redrawn directly, and the transform is mapped to the measurement image at runtime. ROI masks still use the current image frame.' : 'This node geometry is in reference image coordinates; the transformed input image shown here can be dragged or redrawn directly, and the transform is mapped to the measurement image at runtime. ROI masks still use the current image frame.')
          : text('本节点几何属于基准图像坐标；transform 会在运行时映射到测量图像。可从支持的定位修正 ROI 或图像裁剪变换自动打开对应基准图像。ROI 掩膜仍使用当前图像坐标。', 'This node geometry is in reference image coordinates; the transform is mapped to the measurement image at runtime. The matching reference image opens automatically from a supported locate-correction ROI or image crop transform. ROI masks still use the current image frame.')} />}
      <div className="node-configuration-viewer">{isMetrology ? <MetrologyObjectEditor value={draft.objects}
        onChange={value => changeParameter('objects', value)} imageSrc={displayImageSource.url}
        width={displayImageSource.width} height={displayImageSource.height} disabled={locked || previewBusy}
        aligned={String(draft.alignMode ?? 'none') !== 'none'} overlays={resultOverlaysForViewer.filter(overlay => overlay.nodeId === node.id)} onLoadImage={() => void loadMetrologyImage()} /> : <ImageViewer previewUrl={displayImageSource.url}
        comparisonUrl={displayImageSource === imageViewerSource ? comparisonImageSource?.url : undefined}
        comparisonWidth={comparisonImageSource?.width} comparisonHeight={comparisonImageSource?.height} comparisonLabel={comparisonImageSource?.label}
        imageWidth={displayImageSource.width} imageHeight={displayImageSource.height}
        overlays={showCaliperDiagnostics ? diagnosticOverlays : overlaysWithTrainedContour}
        cropGuide={isImageCrop && imageSource === 'input' && previewNodeId === node.id ? cropGuide : undefined}
        validMaskOverlay={validRegion.overlay}
        roi={showCaliperDiagnostics ? undefined : canEditRoi ? (isImageCrop ? cropRoiForImage : isPerspective ? perspectiveRoi : shapeMode === 'search' ? draft.searchRoi as VisionRoi | undefined
          : regionEditMode === 'clutter' ? draft.clutterRoi as VisionRoi | undefined : draft.roi as VisionRoi | undefined)
          : showConnectedRoiPreview ? connectedRoiPreviewGeometry : undefined} showRoiTools={!showCaliperDiagnostics && (canEditRoi || isRoiTransform)}
        roiPointLimit={isPerspective ? 4 : undefined} roiClearable={!isPerspective}
        measurementGeometry={showCaliperDiagnostics ? edgeDiagnosticGeometry : viewerMeasurementGeometry}
        measurementMarkers={showCaliperDiagnostics ? diagnosticMarkers : undefined}
        measurementGeometryEditable={!showCaliperDiagnostics && Boolean(measurementGeometry) && canEditMeasurementGeometry && !locked && !showCurrentMeasurementImage}
        caliperDiagnosticSelection={isCaliperCircle && showCaliperDiagnostics && diagnosticImageMatches && caliperDiagnostics.manifest ? {
          center: caliperDiagnostics.manifest.center, radius: caliperDiagnostics.manifest.nominalRadius,
          spokes: caliperDiagnostics.manifest.spokes, index: caliperDiagnostics.index, onSelect: caliperDiagnostics.select
        } : undefined}
        onMeasurementGeometryChange={updateMeasurementGeometry}
        roiEnabled={!showCaliperDiagnostics && canEditRoi && !locked && Boolean(displayImageSource.url)} roiTargetLabel={isImageCrop ? text('裁剪输入图像', 'Crop input image')
          : isPerspective ? text('透视四边形（左上 → 右上 → 右下 → 左下）', 'Perspective quad (top-left → top-right → bottom-right → bottom-left)')
            : isRoiTransform ? text('基准 ROI', 'Reference ROI') : shapeMode === 'search' ? text('搜索区域', 'Search region')
              : regionEditMode === 'clutter' ? text('杂乱区域', 'Clutter region') : shapeMode === 'training' ? text('模型区域', 'Model region')
                : imageInputSourceId ? text(`输入图像 · ${nodeLabels[imageInputSourceId] ?? imageInputSourceId}`, `Input image · ${nodeLabels[imageInputSourceId] ?? imageInputSourceId}`) : String(node.data.label ?? node.id)}
        loading={previewBusy} onRoiChange={(roi) => isImageCrop ? changeCropRoi(roi) : isPerspective ? changePerspectiveQuad(roi) : changeParameter(shapeMode === 'search' ? 'searchRoi' : regionEditMode === 'clutter' ? 'clutterRoi' : 'roi', roi)} nodeLabels={nodeLabels} focusTick={focusTick}
        emptyHint={showCaliperDiagnostics ? (isCaliperEdge ? edgeDiagnostics.loading : caliperDiagnostics.loading) ? text('正在读取本次运行的诊断图像…', 'Reading the diagnostic image of this run…') : text('本次诊断图像不可用；请读取诊断或重新运行此节点。', 'The diagnostic image of this run is unavailable; read the diagnostics or run this node again.')
          : isRoiTransform ? text('获取图像并设为基准，然后在已保存的图像上绘制 ROI', 'Capture an image as the reference, then draw the ROI on the saved image')
            : isImageCrop ? text('运行节点以加载输入图像，然后绘制裁剪区域', 'Run the node to load the input image, then draw the crop region')
              : isPerspective ? text('运行此节点加载输入图像，然后依次点击左上、右上、右下、左下四个角', 'Run this node to load the input image, then click the four corners: top-left, top-right, bottom-right, bottom-left')
                : shapeMode === 'training' ? regionEditMode === 'clutter' ? text('在训练图像上绘制预期为空的杂乱区域', 'Draw clutter regions that should be empty on the training image') : text('获取训练图像后可绘制模型区域', 'Get a training image to draw the model region')
                  : shapeMode === 'search' ? text('获取场景图像后可绘制搜索区域', 'Get a scene image to draw the search region') : text('运行此节点以显示图像与矢量覆盖层', 'Run this node to show the image and vector overlays')}
        emptyAction={{
          label: isRoiTransform ? text('获取图像并设为基准', 'Capture image as reference') : isImageCrop ? text('运行以获取输入图像', 'Run to load the input image') : isPerspective ? text('运行以获取输入图像', 'Run to load the input image') : shapeMode === 'training' ? text('获取训练图像', 'Get training image') : shapeMode === 'search' ? text('获取场景图像', 'Get scene image') : text('运行此节点', 'Run this node'),
          onClick: () => void (isRoiTransform ? captureRoiReference() : shapeMode === 'training' ? fetchTrainingImage() : shapeMode === 'search' ? fetchSearchImage() : runPreview()),
          disabled: locked || (!shapeMode && !isRoiTransform && issues.length > 0) || externalChange || Boolean(previewBlockedReason) || (isRoiTransform && !debugImageConnected),
          title: previewBlockedReason || (shapeMode ? text('读取当前步骤的图像', 'Load the image of the current step') : text('使用暂存参数测试此节点（Ctrl+Enter）', 'Test this node with the staged parameters (Ctrl+Enter)'))
        }} />}</div>
    </section>}
    {showImage && <SplitHandle axis="x" label={text('调整图像与参数宽度', 'Resize image and parameter panes')} value={imageShare} min={35} max={80} scale={100 / workspaceWidth}
      collapsed={false} collapsible={false} collapseGlyph="" expandGlyph="" onToggleCollapse={() => {}}
      preview={previewShare} commit={commitShare} reset={() => commitShare(67)} />}
    <section className="node-configuration-parameters" aria-label={trainingMode ? text('模型训练参数', 'Model training parameters') : shapeMode === 'search' ? text('搜索推理参数', 'Search inference parameters') : text('节点参数', 'Node parameters')}>
      <div className="node-parameter-heading"><strong>{shapeMode ? trainingMode ? text('模型训练参数（暂存）', 'Model training parameters (staged)') : text('搜索推理参数（暂存）', 'Search inference parameters (staged)') : text('参数（暂存）', 'Parameters (staged)')}</strong>
        <span className="node-parameter-tools">
          {dirty && <Tag color="gold" className="node-parameter-dirty" title={text('与打开弹窗时的值不同', 'Differs from the values when the dialog opened')}>{text(`已改 ${changedCount} 项`, `${changedCount} changed`)}</Tag>}
          <Button size="small" type="link" disabled={!dirty || locked} onClick={() => setDraft(cloneParameters(baseline))}>{text('还原为打开时', 'Revert to opened values')}</Button>
        </span>
      </div>
      <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap', padding: '0 10px 8px' }}>
        <span>{text('节点超时', 'Node timeout')}</span>
        <InputNumber size="small" min={0} max={600000} step={100} style={{ width: 120 }} aria-label={text('节点超时（毫秒）', 'Node timeout (ms)')}
          value={typeof draft.__timeoutMs === 'number' ? draft.__timeoutMs : undefined} placeholder={text('不限制', 'No limit')} disabled={locked}
          onChange={(value) => changeParameter('__timeoutMs', typeof value === 'number' && value > 0 ? Math.round(value) : undefined)} />
        <span>{text('毫秒', 'ms')}</span>
        <Tooltip title={text('超过后本次运行在此节点失败并返回 node_timeout 错误码，而不是让一个慢节点吃掉整轮预算。留空表示只受整轮预算限制。取消是协作式的：卡在原生库内部且不轮询取消的调用不会被强行打断。', 'When exceeded, this run fails at this node with the node_timeout error code instead of letting one slow node consume the whole run budget. Leave it empty to be limited only by the run budget. Cancellation is cooperative: calls stuck inside a native library that does not poll for cancellation are not interrupted forcefully.')}>
          <span style={{ cursor: 'help', textDecoration: 'underline dotted' }}>{text('说明', 'Notes')}</span>
        </Tooltip>
      </div>
      {nodeDuration && <div data-testid="node-duration-hint" style={{ padding: '0 10px 8px', fontSize: 12, color: 'var(--vs-text-3)' }}>
        {nodeDuration.samples < 20
          ? text(`耗时样本 ${nodeDuration.samples}/20，P95 ${Math.round(nodeDuration.p95Ms)} 毫秒（样本不足，暂不建议超时值）`, `Duration samples ${nodeDuration.samples}/20, P95 ${Math.round(nodeDuration.p95Ms)} ms (not enough samples to suggest a timeout yet)`)
          : nodeDuration.suggestedTimeoutMs === undefined
            ? text(`P95 ${Math.round(nodeDuration.p95Ms)} 毫秒 · 暂无建议值`, `P95 ${Math.round(nodeDuration.p95Ms)} ms · no suggestion yet`)
            : text(`P95 ${Math.round(nodeDuration.p95Ms)} 毫秒 · 建议超时 ${nodeDuration.suggestedTimeoutMs} 毫秒`, `P95 ${Math.round(nodeDuration.p95Ms)} ms · suggested timeout ${nodeDuration.suggestedTimeoutMs} ms`)}
        {nodeDuration.timeoutCount > 0 && <Tag color="red" style={{ marginLeft: 6 }}>{text(`已触发超时 ${nodeDuration.timeoutCount} 次`, `${nodeDuration.timeoutCount} timeout(s) already hit`)}</Tag>}
        {nodeDuration.tooTight && <Tag color="orange" style={{ marginLeft: 6 }}>{text('最近运行配置偏紧', 'Recent run configuration is tight')}</Tag>}
      </div>}
      {(isCaliperCircle || isCaliperEdge) && <div className="caliper-workspace-mode"><Segmented size="small" aria-label={isCaliperEdge ? text('单边缘卡尺工作模式', 'Single-edge caliper mode') : text('圆卡尺工作模式', 'Circle caliper mode')}
        value={caliperDiagnosticMode ? 'diagnostics' : 'settings'}
        options={[{ label: isCaliperEdge ? text('选线与调参', 'Pick line and tune') : text('圈选与调参', 'Pick circle and tune'), value: 'settings' }, { label: isCaliperEdge ? text('边缘剖面诊断', 'Edge profile diagnostics') : text('单卡尺诊断', 'Single caliper diagnostics'), value: 'diagnostics' }]}
        onChange={value => setCaliperDiagnosticMode(value === 'diagnostics')} /></div>}
      {catalogItem.type === 'inspection.assemblyRelation' && (
        <AssemblyRuleEditor
          rulesJson={String(draft.rulesJson ?? '')}
          referenceJson={typeof draft.referenceJson === 'string' ? draft.referenceJson : undefined}
          disabled={locked}
          onChange={(nextRulesJson) => changeParameter('rulesJson', nextRulesJson)}
        />
      )}
      {composeChain && <Alert data-testid="transform-compose-chain" showIcon
        type={composeChain.tooFew || composeChain.mismatch ? 'warning' : 'info'}
        title={composeChain.order === 'innerOuter'
          ? text('组合链（内*外：按连接逆序执行）', 'Compose chain (innerOuter: reverse order)')
          : text('组合链（外*内：按连接顺序执行）', 'Compose chain (outerInner: listed order)')}
        style={{ margin: '0 10px 8px' }}
        description={composeChain.tooFew
          ? <span>{text('连接至少两个变换（transformA、transformB）后显示实际组合链。', 'Connect at least two transforms (transformA, transformB) to show the composed chain.')}</span>
          : <div>
            <div>{text('输入点：', 'Input: ')}{composeChain.inputFrame ?? '?'}</div>
            {composeChain.segments.map((segment, index) => <div key={segment.port}>
              {text(`第${index + 1}次变换（${segment.port} · ${segment.label}）：`, `Transform ${index + 1} (${segment.port} · ${segment.label}): `)}
              {segment.from ?? '?'} → {segment.to ?? '?'}
            </div>)}
            <div>{text('输出点：', 'Output: ')}{composeChain.outputFrame ?? '?'}</div>
            {composeChain.mismatch && <div>{text('相邻坐标系不匹配：组合将在运行时失败（不会自动换算）。', 'Adjacent frames do not match: composition will fail at runtime (no automatic conversion).')}</div>}
            <div>{text('相邻单位一致性在运行时校验，单位不同不会自动换算。', 'Adjacent units are checked at runtime and are never auto-converted.')}</div>
            <div data-testid="transform-compose-chain-path">{composeChain.path}</div>
          </div>} />}
      {isCaliperCircle && showCaliperDiagnostics && <CaliperCircleDiagnosticsPanel manifest={caliperDiagnostics.manifest} profile={caliperDiagnostics.profile}
        index={caliperDiagnostics.index} available={caliperDiagnostics.available} loading={caliperDiagnostics.loading} error={caliperDiagnostics.error}
        stale={stale} busy={previewBusy} onSelect={caliperDiagnostics.select} onRetry={caliperDiagnostics.retry} onRun={() => void runPreview()}
        runDisabled={locked || issues.length > 0 || externalChange || Boolean(previewBlockedReason) || measurementGeometryConflict || connectedRoiImageFrameMismatch} />}
      {isCaliperEdge && showCaliperDiagnostics && <CaliperEdgeDiagnosticsPanel key={edgeDiagnosticKey ?? 'no-edge-diagnostic'}
        data={edgeDiagnostics.data} available={edgeDiagnostics.available} loading={edgeDiagnostics.loading} error={edgeDiagnostics.error}
        stale={stale} busy={previewBusy} onRetry={edgeDiagnostics.retry} onRun={() => void runPreview()}
        inspectionPosition={edgeInspectionPosition} onInspect={inspectEdgePosition}
        runDisabled={locked || issues.length > 0 || externalChange || Boolean(previewBlockedReason) || measurementGeometryConflict || connectedRoiImageFrameMismatch} />}
      {isCaliperEdge && <CaliperEdgeQuickSettings parameters={draft} parameterDescriptors={catalogItem.parameters} disabled={locked}
        geometry={measurementGeometry?.type === 'line' ? measurementGeometry : undefined}
        geometryDisabled={showCaliperDiagnostics || !canEditMeasurementGeometry || !measurementImageFrameReady || showCurrentMeasurementImage || measurementGeometryConflict}
        geometryHint={searchLineInputEdge ? text('搜索线来自上游，几何只读；可在此调节采样参数。', 'The search line comes from upstream, so the geometry is read-only; sampling parameters can be adjusted here.')
          : showCaliperDiagnostics ? text('当前图像显示运行快照；切回“选线与调参”调整搜索线。', 'The current image shows the run snapshot; switch back to "Pick line and tune" to adjust the search line.')
            : showCurrentMeasurementImage ? text('当前映射几何只读；切回基准图像调整搜索线。', 'The mapped geometry is read-only; switch back to the reference image to adjust the search line.')
              : !measurementGeometry ? text('运行节点加载匹配的图像后，可拖动或重绘搜索线。', 'Run the node to load a matching image, then drag or redraw the search line.') : undefined}
        onGeometryChange={updateMeasurementGeometry} onChange={patch => setDraft(current => ({ ...current, ...patch }))} />}
      {isCaliperCircle && <CaliperCircleQuickSettings parameters={draft} parameterDescriptors={catalogItem.parameters} disabled={locked}
        onChange={patch => setDraft(current => ({ ...current, ...patch }))} />}
      {isRoiTransform && <div className="shape-training-panel">
        <strong>{referenceImage ? text('已保存基准位姿', 'Saved reference pose') : text('建立基准', 'Capture reference')}</strong>
        {referenceImage && <p>X {Number(draft.baseX).toFixed(2)} px · Y {Number(draft.baseY).toFixed(2)} px · {text('角度', 'Angle')} {Number(draft.baseThetaDeg).toFixed(2)}°</p>}
        <p>{poseEdge ? text(`当前位姿来自 ${String(poseSource?.data.label ?? poseEdge.source)}；以每次运行的实际定位结果为准。`, `The current pose comes from ${String(poseSource?.data.label ?? poseEdge.source)}; the actual locate result of each run takes precedence.`) : text('当前位姿使用下方手动参数。', 'The current pose uses the manual parameters below.')}</p>
        <p>{text('下游测量：将“变换”输出连接到测量节点的 transform，搜索线、方向和采样布局即可跟随。ROI 输出已经是当前图像坐标，不要重复变换。', 'Downstream measurement: connect the transform output to the measurement node transform so the search line, direction, and sampling layout follow. The ROI output is already in current image coordinates, so do not transform it again.')}</p>
      </div>}
      {shapeMode === 'training' && <div className="shape-training-panel">
        <strong>{text('建立形状模型', 'Build shape model')}</strong>
        <p>{text('获取图像 → 绘制模型区域 → 可选绘制模型周围“正常时不应有边缘”的杂乱区域 → 可重复采集并加入最多 4 张同尺寸样本 → 融合稳定轮廓训练复合模型 → 测试搜索。每张图像都会锁定；后续样本先按首张模型定位，再自动变换模型区域、杂乱区域和姿态。', 'Get an image → draw the model region → optionally draw clutter regions around the model where no edges should normally appear → capture repeatedly and add up to 4 same-size samples → fuse stable contours into a composite model → test the search. Every image is locked; later samples are located with the model from the first image, then the model region, clutter regions, and pose are transformed automatically.')}</p>
        {Boolean(draft.clutterRoi) && <Button size="small" onClick={() => changeParameter('clutterRoi', undefined)} disabled={locked}>{text('清除杂乱区域（关闭杂乱度评分）', 'Clear clutter region (disable clutter scoring)')}</Button>}
        <p>{text('训练来源：', 'Training source: ')}{templateSourceNodeId ? text(`模板输入 ← ${nodeLabels[templateSourceNodeId] ?? templateSourceNodeId}（优先使用此输入）`, `template input ← ${nodeLabels[templateSourceNodeId] ?? templateSourceNodeId} (preferred)`) : String(draft.templatePath || text('请填写下方模板图像路径或连接模板输入', 'Enter the template image path below or connect a template input'))}</p>
        {(capturedTrainingImage || trainingSamples.length > 0) && <div className="shape-training-panel">
          <p>{text(`样本训练：${effectiveTrainingSampleCount}/4 张。系统会保留达到出现比例的共同轮廓，过滤单张样本中的偶发特征；当前图像会自动参与训练。`, `Sample training: ${effectiveTrainingSampleCount}/4 images. Common contours that reach the occurrence ratio are kept while one-off features in a single sample are filtered out; the current image is included automatically.`)}</p>
          <Space wrap>
            <Button size="small" disabled={!capturedTrainingImage || locked || effectiveTrainingSampleCount >= 4}
              onClick={addCurrentTrainingSample}>{text('加入当前图像为样本', 'Add current image as sample')}</Button>
            {trainingSamples.length > 0 && <Button size="small" disabled={locked} onClick={() => setTrainingSamples([])}>{text('清空额外样本', 'Clear extra samples')}</Button>}
          </Space>
        </div>}
        {!hasLosslessTrainingImage && <Alert showIcon type="info" title={text('先获取训练图像', 'Get a training image first')} description={trainedModelData && trainedPreviewData ? text('此模型只有旧版压缩预览。请重新获取原图后再训练，避免继续使用有损预览。', 'This model only has a legacy compressed preview. Get the original image again before training so the lossy preview is no longer used.') : text('获取图像会锁定当前像素，训练和以后重新训练都会使用这份无损图像。', 'Getting an image locks the current pixels; training and later retraining both use this lossless image.')} />}
        {showCapturedTrainingImage && !capturedTrainingImage!.trained && <p>{text('当前图像尚未用于训练；测试搜索仍使用原有模型。点击“', 'The current image has not been used for training yet; search tests still use the previous model. Click "')}{trainedModelData ? text('重新训练模型', 'Retrain model') : text('训练模型', 'Train model')}{text('”后使用当前图像。', '" to use the current image.')}</p>}
        {legacyWorkflow
          ? <Alert showIcon type="info" title={text('旧模板图像兼容模式', 'Legacy template image mode')} description={text('本次运行使用 template 输入或模板路径；已保存的训练模型仍保留，训练后可切换到训练模型模式。', 'This run uses the template input or template path; the saved training model is kept, and you can switch to training-model mode after training.')} />
          : trainedModelData
            ? <Alert showIcon type={trainingStale ? 'warning' : 'success'} title={trainingStale ? text('训练参数已变化，需要重新训练', 'Training parameters changed; retrain required') : draft.trainedModelData !== baseline.trainedModelData ? text('模型已训练，待应用到工作流', 'Model trained; waiting to be applied to the workflow') : text('模型已保存在此工作流', 'Model saved in this workflow')} description={trainingStale ? text(`已修改：${changedTrainingLabels}。重新训练后即可测试搜索。`, `Changed: ${changedTrainingLabels}. Retrain to test the search.`) : text(`样本 ${draft.trainedSampleCount ?? 1} 张 · 模型尺寸 ${draft.trainedWidth ?? '—'} × ${draft.trainedHeight ?? '—'} px · ${Number(draft.trainedFeaturePointCount ?? 0).toLocaleString()} 个边缘特征点 · ${draft.trainedContourCount ?? 0} 段轮廓 · 可直接测试搜索，满意后点击“应用”。`, `${draft.trainedSampleCount ?? 1} sample(s) · model size ${draft.trainedWidth ?? '—'} × ${draft.trainedHeight ?? '—'} px · ${Number(draft.trainedFeaturePointCount ?? 0).toLocaleString()} edge feature points · ${draft.trainedContourCount ?? 0} contour segments · search can be tested right away; click Apply when satisfied.`)} />
            : <Alert showIcon type="info" title={text('尚未训练', 'Not trained yet')} description={text('先获取训练图像并设置模型区域，再训练形状模型。', 'Get a training image and set the model region, then train the shape model.')} />}
        {Array.isArray(draft.trainedModelWarnings) && draft.trainedModelWarnings.length > 0 && <Alert showIcon type="warning" title={text('训练质量提示', 'Training quality notices')} description={(draft.trainedModelWarnings as string[]).join(' ')} />}
        {trainedModelData && !legacyWorkflow && <div className="shape-asset-actions">
          <Button size="small" loading={assetBusy} disabled={locked || issues.length > 0 || trainingStale}
            onClick={() => void saveAsAsset()}>{modelAssetId ? text('追加为资产版本', 'Append as asset version') : text('保存为资产', 'Save as asset')}</Button>
          {modelAssetId && <span className="shape-asset-hint">{text('资产', 'Asset')} {modelAssetId} · v{modelAssetVersion > 0 ? modelAssetVersion : text('最新', 'latest')}</span>}
          {assetMessage && <span className="shape-asset-hint">{assetMessage}</span>}
        </div>}
        {trainedModelData && !trainingStale && !legacyWorkflow && <Button onClick={() => void runPreview()}
          disabled={locked || issues.length > 0 || externalChange || Boolean(previewBlockedReason)}>{text('下一步：测试搜索', 'Next: test search')}</Button>}
      </div>}
      {shapeMode === 'search' && <div className="shape-training-panel shape-search-panel">
        <strong>{text('搜索与定位', 'Search and locate')}</strong>
        <p>{text('设置角度/尺度窗口、最低分数、局部形变、特征对比度、杂乱评分、目标数量和搜索区域，然后运行搜索。角度与尺度窗口会限制在模型训练覆盖内，调整它们无需重训；局部形变默认关闭，增大后可容忍边缘小幅移动，但会降低定位约束。运行时对比度阈值可剔除弱边缘，设为 0 时关闭；相对阈值需要无损训练图。启用“杂乱度参与评分”后，分数按匹配分 ×（1 − 杂乱分）调整，同时保留原生分数供核对。区域留空时搜索整张场景图。', 'Set the angle/scale window, minimum score, local deformation, feature contrast, clutter scoring, target count, and search region, then run the search. The angle and scale windows are limited to the trained coverage and can be tuned without retraining; local deformation is off by default, and increasing it tolerates small edge movement but loosens the locate constraint. The runtime contrast threshold filters weak edges and is disabled at 0; the relative threshold needs a lossless training image. With clutter scoring enabled, the score is match score × (1 − clutter score) while the native score is kept for verification. Leave the region empty to search the whole scene image.')}</p>
        {matchReport?.success && typeof matchReport.summary.found === 'boolean' && <Alert showIcon
          type={matchStale ? 'info' : matchReport.summary.found ? 'success' : 'warning'}
          title={text(`${matchStale ? '上次搜索 · ' : ''}${matchReport.summary.found ? '已找到目标' : '未找到目标'}${matchStale ? ' · 当前参数待验证' : ''}`, `${matchStale ? 'Last search · ' : ''}${matchReport.summary.found ? 'Target found' : 'Target not found'}${matchStale ? ' · current parameters unverified' : ''}`)}
          description={matchReport.summary.found
            ? text(`数量 ${matchNumber('count', 'count', 0)} · 最佳分数 ${matchNumber('score', 'bestScore', 3)}${typeof matchReport.summary.matchedNativeScore === 'number' ? `（原生 ${matchNumber('nativeScore', 'matchedNativeScore', 3)}）` : ''}${typeof matchReport.summary.matchedContrast === 'number' ? ` · 特征对比度 ${matchNumber('contrast', 'matchedContrast', 1)}` : ''}${typeof matchReport.summary.matchedContrastFraction === 'number' ? ` · 相对对比度 ${matchNumber('contrastFraction', 'matchedContrastFraction', 3)}` : ''} · X ${matchNumber('x')} / Y ${matchNumber('y')} px · 角度 ${matchNumber('angle', 'matchedAngle')}°`, `Count ${matchNumber('count', 'count', 0)} · Best score ${matchNumber('score', 'bestScore', 3)}${typeof matchReport.summary.matchedNativeScore === 'number' ? ` (native ${matchNumber('nativeScore', 'matchedNativeScore', 3)})` : ''}${typeof matchReport.summary.matchedContrast === 'number' ? ` · Feature contrast ${matchNumber('contrast', 'matchedContrast', 1)}` : ''}${typeof matchReport.summary.matchedContrastFraction === 'number' ? ` · Relative contrast ${matchNumber('contrastFraction', 'matchedContrastFraction', 3)}` : ''} · X ${matchNumber('x')} / Y ${matchNumber('y')} px · angle ${matchNumber('angle', 'matchedAngle')}°`)
            : text('请检查目标是否在搜索区域内、场景与模型是否一致，以及最小匹配分数设置。', 'Check that the target is inside the search region, that the scene matches the model, and the minimum match score setting.')} />}
        {!legacyWorkflow && <p>{text('模型覆盖：角度', 'Model coverage: angle')} ±{String(trainedSettings?.trainingAngleRangeDeg ?? trainedSettings?.angleRangeDeg ?? draft.trainingAngleRangeDeg ?? 180)}° · {text('尺度', 'scale')} {Number(trainedSettings?.scaleToleranceXPercent ?? draft.scaleToleranceXPercent ?? 0) > 0 || Number(trainedSettings?.scaleToleranceYPercent ?? draft.scaleToleranceYPercent ?? 0) > 0
          ? `X ${100 - Number(trainedSettings?.scaleToleranceXPercent ?? draft.scaleToleranceXPercent ?? 0)}%～${100 + Number(trainedSettings?.scaleToleranceXPercent ?? draft.scaleToleranceXPercent ?? 0)}% · Y ${100 - Number(trainedSettings?.scaleToleranceYPercent ?? draft.scaleToleranceYPercent ?? 0)}%～${100 + Number(trainedSettings?.scaleToleranceYPercent ?? draft.scaleToleranceYPercent ?? 0)}%`
          : `${100 - Number(trainedSettings?.scaleTolerancePercent ?? draft.scaleTolerancePercent ?? 0)}%～${100 + Number(trainedSettings?.scaleTolerancePercent ?? draft.scaleTolerancePercent ?? 0)}%`}
          <Button size="small" type="link" disabled={locked} onClick={() => changeShapeWorkspaceTab('training')}>{text('调整模型范围', 'Adjust model coverage')}</Button></p>}
        {Boolean(draft.searchRoi) && <Button size="small" onClick={() => changeParameter('searchRoi', undefined)} disabled={locked}>{text('清除搜索区域（恢复全图搜索）', 'Clear search region (search the whole image)')}</Button>}
        {!trainedModelData && !legacyWorkflow && <Alert showIcon type="warning" title={text('尚未训练模型', 'Model not trained yet')} description={text('先建立模型，即可在当前窗口运行搜索；无需先应用或关闭窗口。', 'Build the model first, then run the search in this window; no need to apply or close the dialog.')} />}
        {trainedModelData && trainingStale && <Alert showIcon type="warning" title={text('训练参数已变化，需要重新训练', 'Training parameters changed; retrain required')} description={text(`已修改：${changedTrainingLabels}。`, `Changed: ${changedTrainingLabels}.`)} />}
        {shapeSearchBlocked && <Button disabled={locked} onClick={() => changeShapeWorkspaceTab('training')}>{text('前往模型训练', 'Go to model training')}</Button>}
      </div>}
      {isImageCrop && <div className="shape-training-panel crop-settings-panel">
        <strong>{text('选择裁剪区域', 'Select the crop region')}</strong>
        <p>{text('在输入图像上绘制矩形、圆形、多边形或笔刷选区；越出图像边缘的部分会裁切，完全未覆盖图像像素时会报错。笔刷支持添加和擦除，输出图像按选区与图像交集的紧包围框裁剪，选区外清零；ROI 蒙版端口输出二值选区。裁剪后原点移到新图左上角，可将“变换”端口连接到下游测量节点以换算原图坐标。', 'Draw a rectangle, circle, polygon, or brush selection on the input image; parts beyond the image edge are clipped, and a selection that covers no image pixel raises an error. The brush supports add and erase; the output image is cropped to the tight bounding box of the selection/image intersection with everything outside cleared, and the ROI mask port outputs the binary selection. After cropping the origin moves to the top-left of the new image; connect the transform port to a downstream measurement node to convert back to original coordinates.')}</p>
        {cropRoiInputConnected && <Alert showIcon type="info" title={text(`裁剪区域来自上游：${nodeLabels[cropRoiSourceId!] ?? cropRoiSourceId}`, `Crop region comes from upstream: ${nodeLabels[cropRoiSourceId!] ?? cropRoiSourceId}`)}
          description={text('已连接的 roi 输入会覆盖本节点的本地选区。请在上游 ROI 节点编辑；本地选区不会参与本次裁剪。有效运行报告且坐标系匹配时，轮廓会在输入图像上只读显示。', 'The connected roi input overrides the local selection of this node. Edit it in the upstream ROI node; the local selection is not used for this crop. With a valid run report and matching frames, the contour is shown read-only on the input image.')}
          style={{ marginBlock: 10 }} />}
        {cropGuide?.wholeImage && <Alert showIcon type="info" style={{ marginBlock: 10 }}
          title={text('未设置 ROI，使用整图', 'No ROI set; using the whole image')}
          description={text(`当前没有连接 roi 输入，也没有绘制本地选区；将输出完整输入图像（${cropGuide.tightWidth}×${cropGuide.tightHeight}）。在输入图像上绘制选区即可按需裁剪。`,
            `No roi input is connected and no local selection is drawn, so the whole input image (${cropGuide.tightWidth}×${cropGuide.tightHeight}) is output. Draw a selection on the input image to crop it.`)} />}
        {cropGuide?.partiallyClipped && cropStatusDescription && <Alert showIcon type={cropGuide.strict ? 'error' : 'warning'} style={{ marginBlock: 10 }}
          title={text('部分越界', 'Partially clipped')}
          description={cropStatusDescription} />}
        {cropGuide?.fixed && <Alert showIcon type={cropGuide.paddedPixels > 0 ? 'warning' : 'info'} style={{ marginBlock: 10 }}
          title={text(`固定尺寸输出 ${cropGuide.output?.width ?? cropGuide.tightWidth}×${cropGuide.output?.height ?? cropGuide.tightHeight}`,
            `Fixed-size output ${cropGuide.output?.width ?? cropGuide.tightWidth}×${cropGuide.output?.height ?? cropGuide.tightHeight}`)}
          description={cropGuide.paddedPixels > 0
            ? text(`实际裁剪 ${cropGuide.tightWidth}×${cropGuide.tightHeight}；右 ${cropGuide.paddedRight} px、下 ${cropGuide.paddedBottom} px 补零，补边像素在 roiMask 中标记为无效；不缩放。`,
              `Tight crop ${cropGuide.tightWidth}×${cropGuide.tightHeight}; ${cropGuide.paddedRight} px right and ${cropGuide.paddedBottom} px bottom are zero-padded and marked invalid in roiMask; no scaling.`)
            : text(`实际裁剪 ${cropGuide.tightWidth}×${cropGuide.tightHeight}；按固定画布输出，不缩放。`,
              `Tight crop ${cropGuide.tightWidth}×${cropGuide.tightHeight}; output on a fixed canvas without scaling.`)} />}
        {cropGuide && imageSource === 'input' && <p>{text('原图上红色虚线为请求 ROI，绿色实线为实际裁剪框；橙色区域为越界截掉部分，紫色区域为固定尺寸补边（蒙版无效）。',
          'On the input image, the red dashed outline is the requested ROI and the green solid frame is the actual crop box; orange areas are clipped parts and purple areas are fixed-size padding (invalid in the mask).')}</p>}
        {!cropRoiInputConnected && (draft.roi || legacyCropBoundsPresent) && <Button size="small" disabled={locked} onClick={clearCropSelection}>{text('清除选区（使用整图）', 'Clear selection (use the whole image)')}</Button>}
        {cropClearUndoAvailable && <Button size="small" disabled={locked} onClick={undoCropSelectionClear}>{text('撤销清除选区', 'Undo clearing the selection')}</Button>}
        <Button type="primary" size="small" onClick={() => void runPreview()} loading={previewBusy}
          disabled={locked || issues.length > 0 || externalChange || Boolean(previewBlockedReason) || connectedRoiImageFrameMismatch}
          title={connectedRoiImageFrameMismatchMessage || previewBlockedReason || text('按当前 ROI 预览裁剪图像与 ROI 蒙版', 'Preview the cropped image and ROI mask for the current ROI')}>{text('预览裁剪结果', 'Preview crop result')}</Button>
      </div>}
      {catalogItem.type === 'image.undistort' && validRegion.validRatio !== undefined && validRegion.validRatio < 0.9999 && <Alert showIcon type="info" style={{ marginBlock: 10 }}
        title={text(`去畸变输出有效区 ${validRatioPercent}%，黑边/无效区 ${validInvalidPercent}%`,
          `Undistorted valid region ${validRatioPercent}%, black border / invalid ${validInvalidPercent}%`)}
        description={text('validMask 只标记插值采样完全落在源图内的像素（包含边界插值的支撑像素）；validMeanIntensity / validMinIntensity / validMaxIntensity 仅统计有效区，meanIntensity / minIntensity / maxIntensity 仍按整图计算。测量 ROI 与卡尺几何请保持在有效区内。',
          'validMask marks only pixels whose interpolation samples lie fully inside the source image (including the interpolation footprint at the border); validMeanIntensity / validMinIntensity / validMaxIntensity cover the valid region only, while meanIntensity / minIntensity / maxIntensity keep the whole-image behavior. Keep measurement ROIs and caliper geometry inside the valid region.')} />}
      {validUsage?.hasOverlap && <Alert showIcon type="warning" style={{ marginBlock: 10 }}
        title={text('测量区域压到去畸变无效区', 'Measurement region overlaps the invalid undistortion border')}
        description={text(`有效区外采样：ROI ${validUsageRoiPercent}%，搜索/测量几何 ${validUsageGeometryPercent}%。请把 ROI 或卡尺几何移入有效区，或调整去畸变视场（如 fisheyeBalance）后重新建立基准。`,
          `Samples outside the valid region: ROI ${validUsageRoiPercent}%, search/measurement geometry ${validUsageGeometryPercent}%. Move the ROI or caliper geometry into the valid region, or adjust the undistortion field (for example fisheyeBalance) and re-capture the reference.`)} />}
      {catalogItem.type === 'image.morphology' && <MorphologyPanel parameters={draft as Record<string, unknown>}
        disabled={locked || referenceMismatch} onChange={changeParameter} />}
      {catalogItem.type === 'measure.metrologyModel' && <MetrologyModelPanel modelJson={String(draft.modelJson ?? '')}
        reportJson={typeof displayedResult?.nodeReports.filter(item => item.nodeId === node.id).slice(-1)[0]?.outputs?.report?.value === 'string'
          ? displayedResult.nodeReports.filter(item => item.nodeId === node.id).slice(-1)[0]?.outputs?.report?.value as string : undefined}
        disabled={locked || referenceMismatch} running={previewBusy} onRun={() => void runPreview()} />}
      {['jlvision.worldPlaneDirect', 'jlvision.worldPlaneMap', 'jlvision.worldPlaneApply', 'jlvision.worldPlaneContour'].includes(catalogItem.type)
        && <WorldPlanePanel nodeType={catalogItem.type} parameters={draft as Record<string, unknown>}
          disabled={locked || referenceMismatch} onChange={changeParameter}
          validRatio={validRegion.validRatio} validLabel={validRegion.overlay?.label} />}
      {catalogItem.type === 'calibration.gridRectification' && <GridRectificationPanel
        parameters={draft as Record<string, unknown>}
        summary={displayedResult?.nodeReports.filter(item => item.nodeId === node.id).slice(-1)[0]?.summary}
        stale={stale}
        onShowSource={selectedInputAvailable ? () => { setPreviewNodeId(node.id); setImageSource('input'); } : undefined}
        onShowOutput={selectedOutputAvailable ? () => { setPreviewNodeId(node.id); setImageSource('output'); } : undefined} />}
      {issues.length > 0 && <Alert type="error" title={text('请修正参数后再运行或应用', 'Fix the parameters before running or applying')} description={issues.join(text('；', '; '))} />}
      {(catalogItem.type === 'match.template' || (catalogItem.type === 'match.shape' && shapeMode !== 'search')) && <MatchingAutoTunePanel
        nodeType={catalogItem.type === 'match.template' ? 'match.template' : 'match.shape'}
        parameters={draft as Record<string, unknown>}
        disabled={locked || referenceMismatch}
        onApply={(values) => { for (const [key, value] of Object.entries(values)) changeParameter(key, value); }} />}
      {catalogItem.type === 'flow.switch' && <SwitchCaseEditor value={draft.casesJson} disabled={locked}
        connections={switchConnections}
        onChange={(value) => changeParameter('casesJson', value)} />}
      {fuseFrameSet && <Alert showIcon type={legacyFuseAlignment ? 'warning' : 'info'}
        title={legacyFuseAlignment ? text('当前配方跳过对齐校验', 'This recipe skips the alignment check') : text('同步帧组需要空间配准', 'Synchronized frame sets need spatial registration')}
        description={text('同步采集用于对齐拍摄时间。用「帧组图像」分别取图，再用「图像配准」和「仿射变换图像」统一到同一参考图，接入图像端口。仅在已验证像素对齐时选择「使用已配准输入」。', 'Synchronized capture only aligns the exposure time. Capture each image with "Frame set image", unify them to one reference with "Image registration" and "Affine transform image", then feed the image port. Choose "Use registered input" only when pixel alignment has been verified.')} />}
      {['coordinate.point', 'coordinate.point3D', 'coordinate.pose'].includes(catalogItem.type)
        && connectedInputPorts.some(port => ['x', 'y', 'z', 'thetaDeg'].includes(port))
        && <Alert type="info" showIcon title={text('已接线的坐标分量使用上游输入，未接线分量使用本地参数。', 'Connected coordinate components use upstream inputs; unconnected components use local parameters.')} style={{ marginBottom: 10 }} />}
      <PropertyPanel node={draftNode} catalogItem={shapePanelCatalogItem} onChange={changeParameter} onChangeMany={changeParameters} disabled={locked || referenceMismatch}
        onOpenResourcePanel={onOpenResourcePanel}
        connectedInputPorts={connectedInputPorts}
        onRunPreview={catalogItem.type === 'script.csharp' ? () => void runPreview() : undefined}
        previewBusy={previewBusy} scriptPreview={scriptPreviewReport}
        scriptPreviewBlockedReason={scriptPreviewBlockedReason}
        hiddenParameterNames={[...portHiddenParameterNames, ...numericHiddenParameterNames, ...editorHiddenParameterNames, ...unsupportedCropParameterNames]}
        roiFields={roiFields} onLocateRoi={canLocateRoiInImage ? locateRoi : undefined} focusParameter={focusParameter}
        changedParameterNames={changedParameterNames} />
    </section>
  </div>;
}
