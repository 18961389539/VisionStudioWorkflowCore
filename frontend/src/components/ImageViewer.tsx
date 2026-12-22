import { useEffect, useMemo, useRef, useState } from 'react';
import type Konva from 'konva';
import { roiConfigurationIssue } from '../editor/nodeConfigurationState';
import { useImagePixelSampler } from './useImagePixelSampler';
import { clipSegmentToImage, useHtmlImage, readPixelated, persistPixelated } from './imageViewerUtils';
import type { ImageViewerProps } from './imageViewerTypes';
import { useViewerViewport } from './useViewerViewport';
import { useImageViewerCompare } from './useImageViewerCompare';
import { useImageViewerOverlays } from './useImageViewerOverlays';
import { useViewerCursorStyle } from './useViewerCursorStyle';
import { useImageViewerInteractions } from './useImageViewerInteractions';
import { ImageViewerToolbar } from './ImageViewerToolbar';
import { ImageViewerStage } from './ImageViewerStage';
import { ImageViewerReadout } from './ImageViewerReadout';
import { ImageViewerDrawingHint } from './ImageViewerDrawingHint';
import { useI18n } from '../i18n/provider';
import { handleViewerKeyDown } from './imageViewerKeyboard';
export type { MeasurementGeometry } from './imageViewerUtils';
export { buildCaliperCircleAngles } from '../domain/caliperCircleSampling';

export default function ImageViewer({
  previewUrl,
  comparisonUrl,
  comparisonWidth,
  comparisonHeight,
  comparisonLabel,
  imageWidth,
  imageHeight,
  overlays,
  cropGuide,
  validMaskOverlay,
  roi: inputRoi,
  roiEnabled,
  showRoiTools = true,
  roiPointLimit,
  roiClearable = true,
  roiTargetLabel,
  loading,
  onRoiChange,
  measurementGeometry,
  measurementGeometryEditable = false,
  onMeasurementGeometryChange,
  caliperDiagnosticSelection,
  measurementMarkers = [],
  nodeLabels,
  focusTick,
  emptyHint = '运行工作流以显示图像和矢量覆盖层',
  emptyAction
}: ImageViewerProps) {
  // Imported workflows can contain malformed legacy ROI JSON. Ignore it in the canvas so
  // the parameter editor can explain and clear it without crashing the whole configuration UI.
  const roi = useMemo(() => inputRoi && !roiConfigurationIssue(inputRoi, 'ROI', 1024) ? inputRoi : undefined, [inputRoi]);
  const { lang } = useI18n();
  const text = (zh: string, en: string) => lang === 'en' ? en : zh;
  const hostRef = useRef<HTMLDivElement>(null);
  const stageRef = useRef<Konva.Stage | null>(null);
  const [showOverlay, setShowOverlay] = useState(true);
  const [overlayFilter, setOverlayFilter] = useState<string[]>([]);
  const compare = useImageViewerCompare({ previewUrl, comparisonUrl, comparisonWidth, comparisonHeight, imageWidth, imageHeight });
  const comparisonActive = compare.holding;
  const editingBlocked = compare.holding || compare.splitActive;
  const displayedUrl = comparisonActive ? comparisonUrl : previewUrl;
  // 像素化（最近邻）默认开：放大即真实像素方块；开关可切回平滑插值
  const [pixelated, setPixelated] = useState(readPixelated);
  useEffect(() => { persistPixelated(pixelated); }, [pixelated]);
  useEffect(() => { setOverlayFilter([]); }, [previewUrl]);
  const { image, failed } = useHtmlImage(displayedUrl);
  const { image: compareImage } = useHtmlImage(compare.splitActive ? comparisonUrl : undefined);
  const actualWidth = (comparisonActive ? comparisonWidth : imageWidth) || image?.naturalWidth || 0;
  const actualHeight = (comparisonActive ? comparisonHeight : imageHeight) || image?.naturalHeight || 0;
  // 视口（缩放/平移/适配目标）由独立 hook 持有：它需要跨渲染保住"适配意图"，
  // 混在手势状态机里最容易在改交互时被无意重置。
  const { size, view, setView, fit, oneToOne, zoomBy, focusSearchLine } = useViewerViewport({
    hostRef, actualWidth, actualHeight, roi, focusTick, measurementGeometry
  });
  const canDrawMeasurementGeometry = Boolean(!editingBlocked && measurementGeometryEditable && measurementGeometry && (measurementGeometry.type === 'line'
    || measurementGeometry.centerEditable !== false && measurementGeometry.radiusEditable !== false));
  const {
    tool, cursorScreen, cursor, setCursor, brushWidth, setBrushWidth,
    draft, measurementDraft, geometryDrawMode, circleDrawMode, isThreePointDrawing,
    circleConstructionPoints, circleConstructionIssue, roiDragOffset, brushPreview,
    isPanning, isDragging, roiUndoAvailable, measurementUndoAvailable,
    changeTool, toggleGeometryDrawMode, changeCircleDrawMode, undoConstructionPoint,
    undoRoiEdit, undoMeasurementEdit, clearRoi,
    onWheel, onPointerDown, onPointerMove, onPointerUp,
    onStageTouchStart, onStageTouchMove, onStageTouchEnd, onClick, commitPolygon
  } = useImageViewerInteractions({
    hostRef,
    stageRef,
    previewUrl: displayedUrl,
    actualWidth,
    actualHeight,
    view,
    setView,
    roi: editingBlocked ? undefined : roi,
    roiEnabled: !editingBlocked && roiEnabled,
    roiPointLimit,
    onRoiChange,
    measurementGeometry: editingBlocked ? undefined : measurementGeometry,
    measurementGeometryEditable: !editingBlocked && measurementGeometryEditable,
    canDrawMeasurementGeometry,
    onMeasurementGeometryChange,
    caliperDiagnosticSelection: editingBlocked ? undefined : caliperDiagnosticSelection
  });
  const { pixel, pixelUnavailable } = useImagePixelSampler(image, cursor, actualWidth, actualHeight);

  const cursorStyle = useViewerCursorStyle({
    caliperDiagnosticSelection,
    geometryDrawMode,
    isPanning,
    isDragging,
    cursorScreen,
    measurementGeometry,
    measurementGeometryEditable,
    roi,
    roiEnabled,
    tool,
    view,
    imageWidth: actualWidth,
    imageHeight: actualHeight
  });

  const { overlayNodeIds, visibleOverlays } = useImageViewerOverlays(overlays, overlayFilter);

  const showDrawingHint = Boolean(geometryDrawMode && (measurementGeometry?.type === 'line' || measurementGeometry?.type === 'circle'));
  return (
    <div className={'vision-viewer' + (showDrawingHint ? ' is-drawing' : '')}
      role="group" aria-label={text('图像查看器', 'Image viewer')} tabIndex={0}
      aria-keyshortcuts="+ - 0 1"
      onKeyDown={(event) => handleViewerKeyDown(event, { zoomBy, fit, oneToOne })}>
      <ImageViewerToolbar
        showRoiTools={showRoiTools}
        roiEnabled={roiEnabled}
        roiPointLimit={roiPointLimit}
        roiClearable={roiClearable}
        roi={roi}
        tool={tool}
        onToolChange={changeTool}
        roiUndoAvailable={roiUndoAvailable}
        onUndoRoiEdit={undoRoiEdit}
        brushWidth={brushWidth}
        onBrushWidthChange={setBrushWidth}
        canDrawMeasurementGeometry={canDrawMeasurementGeometry}
        geometryDrawMode={geometryDrawMode}
        measurementGeometry={measurementGeometry}
        onToggleGeometryDrawMode={toggleGeometryDrawMode}
        circleDrawMode={circleDrawMode}
        onCircleDrawModeChange={changeCircleDrawMode}
        measurementUndoAvailable={measurementUndoAvailable}
        onUndoMeasurementEdit={undoMeasurementEdit}
        focusSearchLineDisabled={!measurementGeometry || measurementGeometry.type !== 'line'
          || !clipSegmentToImage(measurementGeometry.start, measurementGeometry.end, actualWidth, actualHeight)}
        onFocusSearchLine={focusSearchLine}
        onFit={fit}
        onOneToOne={oneToOne}
        onZoomIn={() => zoomBy(1.2)}
        onZoomOut={() => zoomBy(1 / 1.2)}
        zoomDisabled={!actualWidth || !actualHeight}
        onClearRoi={clearRoi}
        pixelated={pixelated}
        onPixelatedChange={setPixelated}
        showOverlay={showOverlay}
        onShowOverlayChange={setShowOverlay}
        overlayNodeIds={overlayNodeIds}
        overlayFilter={overlayFilter}
        onOverlayFilterChange={setOverlayFilter}
        nodeLabels={nodeLabels}
        comparisonAvailable={compare.available}
        comparisonLabel={comparisonLabel}
        comparing={compare.holding}
        onCompareStart={compare.startHold}
        onCompareEnd={compare.endHold}
        splitAvailable={compare.splitAvailable}
        splitActive={compare.splitActive}
        splitPercent={compare.splitPercent}
        onToggleSplit={compare.toggleSplit}
        onSplitPercentChange={compare.setSplitPercent}
      />
      {showDrawingHint && measurementGeometry && <ImageViewerDrawingHint
          kind={measurementGeometry.type}
          threePoint={isThreePointDrawing}
          circleDrawMode={circleDrawMode}
          constructionPoints={circleConstructionPoints}
          constructionIssue={circleConstructionIssue}
          measurementDraft={measurementDraft}
          onUndoConstructionPoint={undoConstructionPoint}
        />}

      <ImageViewerStage
        hostRef={hostRef}
        stageRef={stageRef}
        size={size}
        view={view}
        image={image}
        compareImage={compare.splitActive ? compareImage : undefined}
        compareSplit={compare.splitActive ? compare.splitPercent : undefined}
        imageWidth={actualWidth}
        imageHeight={actualHeight}
        pixelated={pixelated}
        cursorStyle={cursorStyle}
        loading={Boolean(loading)}
        previewUrl={displayedUrl}
        failed={failed}
        emptyHint={emptyHint}
        emptyAction={editingBlocked ? undefined : emptyAction}
        showOverlay={showOverlay && !editingBlocked}
        cropGuide={editingBlocked ? undefined : cropGuide}
        validMaskOverlay={editingBlocked ? undefined : validMaskOverlay}
        visibleOverlays={visibleOverlays}
        measurementGeometry={editingBlocked ? undefined : measurementGeometry}
        measurementDraft={measurementDraft}
        measurementGeometryEditable={!editingBlocked && measurementGeometryEditable}
        geometryDrawMode={geometryDrawMode}
        circleConstructionPoints={circleConstructionPoints}
        circleDrawMode={circleDrawMode}
        cursor={cursor}
        measurementMarkers={editingBlocked ? [] : measurementMarkers}
        caliperDiagnosticSelection={editingBlocked ? undefined : caliperDiagnosticSelection}
        roi={editingBlocked ? undefined : roi}
        roiEnabled={!editingBlocked && roiEnabled}
        tool={tool}
        draft={draft}
        brushPreview={brushPreview}
        roiDragOffset={roiDragOffset}
        onWheel={onWheel}
        onPointerDown={onPointerDown}
        onStageTouchStart={onStageTouchStart}
        onPointerMove={onPointerMove}
        onStageTouchMove={onStageTouchMove}
        onPointerUp={onPointerUp}
        onStageTouchEnd={onStageTouchEnd}
        onClick={onClick}
        onDblClick={commitPolygon}
        onMouseLeave={() => { setCursor(undefined); }}
      />
      <ImageViewerReadout
        imageWidth={actualWidth}
        imageHeight={actualHeight}
        scale={view.scale}
        cursor={cursor}
        image={image}
        pixel={pixel}
        pixelUnavailable={pixelUnavailable}
        roiEnabled={roiEnabled}
        roiTargetLabel={roiTargetLabel}
      />
    </div>
  );
}
