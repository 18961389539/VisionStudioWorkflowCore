/**
 * 编辑器中央画布区（巨型组件拆分，2026-11-13）：画布工具栏（查找 / 撤销 / 对齐 / 布局）、
 * React Flow 画布、草稿恢复提示、端口连接选点与节点右键菜单、图像预览。
 * 纯展示：状态与回调由 4 个域 Context 注入（见 ../editorContexts），行为与拆分前一致。
 */
import { lazy, memo, Suspense, useCallback, useEffect, useRef, useState, type KeyboardEvent } from 'react';
import { Button, Dropdown, Tag } from 'antd';
import { Background, Controls, ReactFlow, useReactFlow } from '@xyflow/react';
import Toolbox from './Toolbox';
import CanvasMiniMap from './CanvasMiniMap';
import CanvasLayoutToolbar from './CanvasLayoutToolbar';
import CanvasEditingToolbar from './CanvasEditingToolbar';
import CanvasDraftRecovery from './CanvasDraftRecovery';
import { useEditorGraph, useEditorLayout, useEditorRun, useEditorSelection } from '../editor/editorContexts';
import { useI18n } from '../i18n/provider';
import { isCanvasAnnotation } from '../domain/canvasAnnotations';

// 首次引导只在未关闭时出现一次，不占首屏体积（主包 JS 预算已接近上限）
const OnboardingCard = lazy(() => import('./OnboardingCard'));
const PracticeCard = lazy(() => import('./PracticeCard'));
import WorkflowImagePreview from './WorkflowImagePreview';
import BatchReplaceDialog from './BatchReplaceDialog';
import { CANVAS_FIT_PADDING, nodeTypes } from '../editor/appEditorShared';
import { DURATION_HEAT_LEGEND } from '../domain/nodeDurationHeatmap';


function EditorCanvasArea() {
  const { lang } = useI18n();
  const text = (zh: string, en: string) => (lang === 'en' ? en : zh);
  const {
    nodes, edges, displayEdges, isValidConnection, handleNodesChange, handleEdgesChange, onConnect, onReconnect,
    onReconnectStart, onReconnectEnd, onConnectEnd,
    setDragging, pushHistory, history, undo, redo, addNode, deleteElements, updateNodeParameter, updateNodeParameters, addCanvasNote, createGroup, alignSelection, autoLayout, fitView,
    flowAreaRef, onDrop, cancelLongPress, longPressRef, catalog, recentNodeTypes, nodeLabels, replaceNodes
  } = useEditorGraph();
  const {
    selectedNodeLabel, selectedNodeConfigurable, selectedId, setSelectedId, selectedNodeIds, selectedEdgeIds, openNodeConfiguration, focusNode,
    searchInputRef, searchQuery, setSearchQuery, searchOpen, setSearchOpen, searchMatches,
    connectionPicker, setConnectionPicker, connectionPickerRef, nodeContextMenu, setNodeContextMenu,
    nodeContextMenuItems, openNodeMenuAt
  } = useEditorSelection();
  const {
    focusMode, exitFocusMode, compactNodes, setCompactNodes,
    imagePreviewOpen, setImagePreviewOpen, themeMode,
    canvasLocked = false, editorPersona = 'engineer', batchReplaceTick = 0
  } = useEditorLayout();
  const [replaceOpen, setReplaceOpen] = useState(false);
  const [showHeatmap, setShowHeatmap] = useState(false);
  const toggleHeatmap = useCallback(() => setShowHeatmap((value) => !value), []);
  const heatmapAvailable = nodes.some((node) => Number(node.data.heatLevel ?? 0) > 0);
  const seenReplaceTick = useRef(batchReplaceTick);
  useEffect(() => {
    if (batchReplaceTick !== seenReplaceTick.current) {
      seenReplaceTick.current = batchReplaceTick;
      if (batchReplaceTick > 0) setReplaceOpen(true);
    }
  }, [batchReplaceTick]);
  const {
    result, resultStale, running, debugBusy, anyBusy,
    showTemplates, openWorkflowPicker, importWorkflowJson, designerWorkflowId, onboarding, practice, onApplyQuickTemplate,
    debugSession, onContinueDebugSession, onRunSelectedNodeInSession, onEndDebugSession
  } = useEditorRun();
  // 缩放分级（far/mid/near）：直接写画布容器 dataset，不经 React 状态——拖画布不会触发整树重渲；
  // CSS 按级别显隐端口文字/类型/摘要（Handle 恒在，连线落点不受影响）
  const { getViewport } = useReactFlow();
  const groupableSelectionCount = nodes.filter((node) => selectedNodeIds.includes(node.id) && !node.parentId && !isCanvasAnnotation(node)).length;
  const syncZoomLevel = useCallback((viewport: { zoom: number }) => {
    const area = flowAreaRef.current;
    if (!area) return;
    const level = viewport.zoom >= 1.05 ? 'near' : viewport.zoom >= 0.6 ? 'mid' : 'far';
    if (area.dataset.zoomLevel !== level) area.dataset.zoomLevel = level;
  }, [flowAreaRef]);
  useEffect(() => {
    syncZoomLevel(getViewport());
  }, [getViewport, syncZoomLevel]);

  // 键盘可达性：React Flow 已支持 Tab 聚焦节点和方向键移动；这里补 Enter 打开配置。
  // 焦点在节点内按钮/输入控件时让位给控件自身，避免 Enter 既触发按钮又打开弹窗。
  const handleCanvasKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key !== 'Enter' || event.altKey || event.ctrlKey || event.metaKey) return;
    const target = event.target as HTMLElement | null;
    if (target?.closest('button, a, input, textarea, select, [contenteditable="true"], [role="button"], [role="slider"]')) return;
    const nodeElement = target?.closest('.react-flow__node') as HTMLElement | null;
    const nodeId = nodeElement?.getAttribute('data-id');
    if (!nodeId) return;
    const node = nodes.find((candidate) => candidate.id === nodeId);
    if (!node || isCanvasAnnotation(node)) return;
    event.preventDefault();
    event.stopPropagation();
    setSelectedId(nodeId);
    openNodeConfiguration(nodeId);
  };

  return (
    <section className="center-panel">
      <div className="workspace-toolbar">
        <CanvasEditingToolbar nodeCount={nodes.length} selectedId={selectedId} configurableSelected={selectedNodeConfigurable}
          selectedCount={selectedNodeIds.length} groupableSelectionCount={groupableSelectionCount} selectedEdgeIds={selectedEdgeIds}
          anyBusy={anyBusy} canUndo={history.canUndo} canRedo={history.canRedo} undoLabel={history.undoLabel} redoLabel={history.redoLabel}
          undo={undo} redo={redo} deleteElements={deleteElements} compactNodes={compactNodes} setCompactNodes={setCompactNodes}
          openNodeConfiguration={openNodeConfiguration} imagePreviewOpen={imagePreviewOpen} focusMode={focusMode}
          exitFocusMode={exitFocusMode} setImagePreviewOpen={setImagePreviewOpen} addCanvasNote={addCanvasNote}
          createGroup={createGroup} alignSelection={alignSelection} searchInputRef={searchInputRef} searchQuery={searchQuery}
          setSearchQuery={setSearchQuery} searchOpen={searchOpen} setSearchOpen={setSearchOpen} searchMatches={searchMatches} focusNode={focusNode}
          heatmapAvailable={heatmapAvailable} showHeatmap={showHeatmap} onToggleHeatmap={toggleHeatmap}
          canvasLocked={canvasLocked} onReplaceNodes={() => setReplaceOpen(true)}
          undoEntries={history.undoEntries()} redoEntries={history.redoEntries()} />
        <CanvasLayoutToolbar hasNodes={nodes.length > 0} anyBusy={anyBusy} autoLayout={autoLayout} fitView={fitView} />
      </div>
      {canvasLocked && <div className="canvas-readonly-banner" role="status">{editorPersona === 'operator'
        ? text('操作员模式：可以运行和查看，不能修改流程。', 'Operator mode: run and inspect, without editing the workflow.')
        : text('只读运行：可以运行和查看，不能修改流程。', 'Read-only run: inspect and run, without editing the workflow.')}</div>}
      <div className={`editor-content${imagePreviewOpen && !focusMode ? ' has-preview' : ''}`}>
        {/* 触屏长按等价右键（2026-10-25）：React Flow 没有 onNodePointerDown，
            用容器上的指针事件做委托；移动超过 10px 或抬起即取消，避免与拖拽/平移打架。 */}
        <div className={`flow-area${compactNodes ? ' compact-nodes' : ''}${showHeatmap ? ' show-heatmap' : ''}`} style={{ position: 'relative' }} ref={flowAreaRef}
          onKeyDown={handleCanvasKeyDown}
          onDrop={(event) => {
            flowAreaRef.current?.querySelectorAll('.edge-drop-target').forEach((edge) => edge.classList.remove('edge-drop-target'));
            onDrop(event);
          }}
          onDragOver={(event) => {
            event.preventDefault();
            event.dataTransfer.dropEffect = 'copy';
            const target = event.target instanceof Element ? event.target.closest('.react-flow__edge') : null;
            flowAreaRef.current?.querySelectorAll('.edge-drop-target').forEach((edge) => {
              if (edge !== target) edge.classList.remove('edge-drop-target');
            });
            target?.classList.add('edge-drop-target');
          }}
          onDragLeave={(event) => {
            if (!event.currentTarget.contains(event.relatedTarget as Node | null))
              flowAreaRef.current?.querySelectorAll('.edge-drop-target').forEach((edge) => edge.classList.remove('edge-drop-target'));
          }}
          onPointerDown={(event) => {
            if (event.pointerType !== 'touch') return;
            const nodeElement = (event.target as HTMLElement).closest('.react-flow__node') as HTMLElement | null;
            const nodeId = nodeElement?.getAttribute('data-id');
            if (!nodeId) return;
            cancelLongPress();
            const { clientX, clientY } = event;
            const timer = window.setTimeout(() => { longPressRef.current = undefined; openNodeMenuAt(nodeId, clientX, clientY); }, 500);
            longPressRef.current = { timer, startX: clientX, startY: clientY };
          }}
          onPointerMove={(event) => {
            const pending = longPressRef.current;
            if (!pending) return;
            if (Math.hypot(event.clientX - pending.startX, event.clientY - pending.startY) > 10) cancelLongPress();
          }}
          onPointerUp={cancelLongPress} onPointerCancel={cancelLongPress} onPointerLeave={cancelLongPress}>
          <CanvasDraftRecovery />

          {/* 空画布引导（P1）：首屏/新流程时给出下一步动作 */}
          {nodes.length === 0 && (
            <div className="canvas-empty-state">
              <div className="canvas-empty-title">{text('从左侧工具箱拖入节点，搭建你的第一条视觉流程', 'Drag nodes from the left toolbox to build your vision workflow')}</div>
              <div className="canvas-empty-actions">
                {onboarding?.onStartPractice && <Button size="small" type="primary" onClick={onboarding.onStartPractice}>{text('体验一次检测（无需硬件）', 'Try an inspection (no hardware)')}</Button>}
                <Button size="small" type={onboarding?.onStartPractice ? 'default' : 'primary'} onClick={showTemplates}>{text('从模板新建', 'New from template')}</Button>
                <Button size="small" onClick={() => void openWorkflowPicker()}>{text('打开已有流程', 'Open workflow')}</Button>
                {importWorkflowJson && <Button size="small" onClick={importWorkflowJson}>{text('导入 JSON…', 'Import JSON…')}</Button>}
              </div>
              {onApplyQuickTemplate && <div className="canvas-empty-quick">
                <span>{text('最常用：', 'Most used:')}</span>
                <Button size="small" type="link" style={{ padding: 0, height: 'auto' }} onClick={() => onApplyQuickTemplate('linear')}>{text('线性示例', 'Linear')}</Button>
                <Button size="small" type="link" style={{ padding: 0, height: 'auto' }} onClick={() => onApplyQuickTemplate('roi')}>{text('ROI 检测', 'ROI inspection')}</Button>
                <Button size="small" type="link" style={{ padding: 0, height: 'auto' }} onClick={() => onApplyQuickTemplate('inspection')}>{text('完整检测', 'Full inspection')}</Button>
              </div>}
            </div>
          )}

          {showHeatmap && heatmapAvailable && <div className="canvas-heat-legend" role="status" aria-label={text('节点耗时热力图图例', 'Node duration heatmap legend')}>
            <strong>{text('节点耗时热力', 'Duration heat')}</strong>
            {DURATION_HEAT_LEGEND.map((item) => <span key={item.level} className={`heat-swatch heat-${item.level}`}>{text({ low: '低', mid: '中', high: '较高', slowest: '最慢' }[item.label], { low: 'Low', mid: 'Mid', high: 'High', slowest: 'Slowest' }[item.label])}</span>)}
          </div>}
          {debugSession && <div className="debug-session-toolbar" role="toolbar" aria-label={text('断点调试控制', 'Breakpoint debugging controls')}>
            <Tag color={debugSession.status === 'faulted' ? 'red' : debugSession.status === 'halted' ? 'gold' : 'green'}>
              {debugSession.status === 'halted' ? text('已暂停', 'Paused')
                : debugSession.status === 'faulted' ? text('会话中断', 'Session faulted') : text('会话完成', 'Session completed')}
            </Tag>
            {debugSession.haltNodeId && <Button size="small" type="link" onClick={() => focusNode(debugSession.haltNodeId!)}>
              {text('暂停于', 'Paused at')} {nodeLabels[debugSession.haltNodeId] ?? debugSession.haltNodeId}
            </Button>}
            <Button size="small" disabled={debugBusy || debugSession.status !== 'halted'}
              aria-keyshortcuts="F5" onClick={onContinueDebugSession}>{text('继续', 'Continue')} <kbd>F5</kbd></Button>
            <Button size="small" disabled={debugBusy || debugSession.status === 'faulted' || !selectedNodeConfigurable}
              aria-keyshortcuts="F10" title={selectedNodeConfigurable ? `${text('使用缓存输入运行', 'Run with cached inputs')}: ${selectedNodeLabel}` : text('先选择要运行的节点', 'Select a node to run')}
              onClick={onRunSelectedNodeInSession}>{text('运行选中节点', 'Run selected')} <kbd>F10</kbd></Button>
            <Button size="small" danger disabled={debugBusy} aria-keyshortcuts="Shift+F5"
              onClick={onEndDebugSession}>{text('结束会话', 'End session')} <kbd>Shift+F5</kbd></Button>
          </div>}

          <ReactFlow
            nodes={nodes}
            edges={displayEdges}
            nodeTypes={nodeTypes}
            colorMode={themeMode}
            deleteKeyCode={null}
            selectionKeyCode="Shift"
            multiSelectionKeyCode={['Control', 'Meta', 'Shift']}
            zoomOnDoubleClick={false}
            isValidConnection={isValidConnection}
            onNodesChange={handleNodesChange}
            onEdgesChange={handleEdgesChange}
            onConnect={onConnect}
            onReconnect={onReconnect}
            onReconnectStart={onReconnectStart}
            onReconnectEnd={onReconnectEnd}
            // 连线进行中：临时恢复端口名（远缩放下也能确认落点）。写 dataset 而不是 className，避免与 React 的 className 互相覆盖
            onConnectStart={() => {
              setConnectionPicker(undefined);
              if (flowAreaRef.current) flowAreaRef.current.dataset.connecting = 'true';
            }}
            onConnectEnd={(event, state) => {
              if (flowAreaRef.current) delete flowAreaRef.current.dataset.connecting;
              onConnectEnd(event, state);
            }}
            onMoveStart={() => { setConnectionPicker(undefined); cancelLongPress(); }}
            onNodeDragStart={() => { cancelLongPress(); setDragging(true); pushHistory('移动节点'); }}
            onNodeDragStop={() => setDragging(false)}
            onSelectionDragStart={() => setDragging(true)}
            onSelectionDragStop={() => setDragging(false)}
            onNodeClick={(_, node) => setSelectedId(node.id)}
            onNodeDoubleClick={(_, node) => { if (!isCanvasAnnotation(node)) openNodeConfiguration(node.id); }}
            onMove={(_, viewport) => syncZoomLevel(viewport)}
            // 右键即选中：菜单里的“运行/断点”动作与用户所见目标一致
            onNodeContextMenu={(event, node) => {
              event.preventDefault();
              cancelLongPress();
              if (!isCanvasAnnotation(node)) openNodeMenuAt(node.id, event.clientX, event.clientY);
            }}
            fitView
            fitViewOptions={{ padding: CANVAS_FIT_PADDING }}
            // P2：右下角是画布唯一“空白处”——隐藏 React Flow 水印，避免与小地图按钮叠压
            //（@xyflow/react v12 免费支持 proOptions.hideAttribution）
            proOptions={{ hideAttribution: true }}
            // 性能（2026-10-26）：只渲染视口内的节点与连线。大流程（100+ 节点）平移到局部时，
            // 不再为视口外的节点维护 DOM 与 Konva/React 更新。
            onlyRenderVisibleElements
            nodesDraggable={!canvasLocked}
            nodesConnectable={!canvasLocked}
            edgesReconnectable={!canvasLocked}
          >
            <Background gap={18} size={1} />
            <Controls />
            <CanvasMiniMap nodeCount={nodes.length} />
          </ReactFlow>

          {/* 首次上手：练习卡优先于投用引导；空画布交给更聚焦的空态引导 */}
          {practice?.open ? <Suspense fallback={null}>
            <PracticeCard
              stage={practice.stage}
              steps={practice.steps}
              running={practice.running}
              threshold={practice.threshold}
              resultCount={practice.resultCount}
              resultStale={practice.resultStale}
              hasResult={practice.hasResult}
              issueCount={practice.issueCount}
              sawLowCount={practice.sawLowCount}
              onRun={practice.onRun}
              onOpenThreshold={practice.onOpenThreshold}
              onBreakEdge={practice.onBreakEdge}
              onValidate={practice.onValidate}
              onLocateInput={practice.onLocateInput}
              onViewNode={practice.onViewNode}
              onReset={practice.onReset}
              onExit={practice.onExit} />
          </Suspense> : onboarding?.open && nodes.length > 0 && <Suspense fallback={null}>
            <OnboardingCard
              progress={onboarding.progress}
              onClose={onboarding.onClose}
              onOpenTemplates={onboarding.onOpenTemplates}
              onOpenCameras={onboarding.onOpenCameras}
              onOpenCommand={onboarding.onOpenCommand}
              onOpenValidation={onboarding.onOpenValidation}
              onOpenJobs={onboarding.onOpenJobs}
              onStartPractice={onboarding.onStartPractice} />
          </Suspense>}

          {/* 节点右键菜单：锚点为不可见占位，Dropdown 受控打开；点击菜单项或菜单外自动关闭 */}
          {connectionPicker && (
            <div className="connection-node-picker" ref={connectionPickerRef} style={{ left: connectionPicker.x, top: connectionPicker.y }} role="dialog" aria-modal="true" aria-label="添加兼容节点">
              <Toolbox catalog={catalog} recentTypes={recentNodeTypes} connection={connectionPicker} persona={editorPersona} readOnly={canvasLocked}
                onClose={() => setConnectionPicker(undefined)}
                onAddNode={(type, port, preset) => { if (port) addNode(type, connectionPicker.position, { ...connectionPicker, newPort: port }, preset); }} />
            </div>
          )}
          {nodeContextMenu && (
            <Dropdown
              open
              trigger={['contextMenu']}
              menu={{ items: nodeContextMenuItems, onClick: () => setNodeContextMenu(undefined) }}
              onOpenChange={(open) => { if (!open) setNodeContextMenu(undefined); }}
            >
              <div style={{ position: 'absolute', top: nodeContextMenu.y, left: nodeContextMenu.x, width: 1, height: 1 }} />
            </Dropdown>
          )}
        </div>

        {imagePreviewOpen && !focusMode && <WorkflowImagePreview key={designerWorkflowId} nodes={nodes} edges={edges} selectedId={selectedId}
          nodeLabels={nodeLabels} catalog={catalog} result={result} stale={resultStale} running={running || debugBusy}
          onParameterChange={updateNodeParameter} onParameterPatch={updateNodeParameters} onOpenConfiguration={openNodeConfiguration}
          onClose={() => setImagePreviewOpen(false)} />}
      </div>
      <BatchReplaceDialog open={replaceOpen} nodes={nodes} edges={edges} nodeIds={selectedNodeIds} catalog={catalog} locked={canvasLocked}
        onClose={() => setReplaceOpen(false)}
        onApply={(ids, targetType) => { replaceNodes?.(ids, targetType); setReplaceOpen(false); }} />
    </section>
  );
}

export default memo(EditorCanvasArea);
