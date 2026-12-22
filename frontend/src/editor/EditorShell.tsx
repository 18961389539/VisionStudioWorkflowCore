import { lazy, Suspense, useCallback, useEffect, useMemo, useRef, useState, type CSSProperties } from 'react';
import {
  ReactFlowProvider, useEdgesState, useNodesState, useNodesInitialized, useReactFlow, type Edge, type Node
} from '@xyflow/react';
import { Button, message, Modal, type InputRef } from 'antd';
import '@xyflow/react/dist/style.css';
import Toolbox from '../components/Toolbox';
import type { NodeConfigurationTab } from '../components/NodeConfigurationDialog';
import SplitHandle from '../components/SplitHandle';
import EditorHeader from '../components/EditorHeader';
import EditorBottomDock from '../components/EditorBottomDock';
import EditorCanvasArea from '../components/EditorCanvasArea';
import {
  EditorProviders, type EditorGraphValue, type EditorLayoutValue, type EditorRunValue, type EditorSelectionValue
} from './editorContexts';
import EditorPanels, { type EditorPanelsProps } from '../components/EditorPanels';
import EditorOverlays, { type EditorOverlaysProps } from '../components/EditorOverlays';
import type { PaletteCommand } from '../components/CommandPalette';
import { HEADER_HEIGHT, LAYOUT_LIMITS } from './layout';
import { useI18n } from '../i18n/provider';
import { useThemeMode } from './theme';
import { demos, type DemoKey } from '../demos';
import { GraphHistory, captureGraph, restoreGraph, type GraphSnapshot } from './history';
import { clearDraft, readDraft, PRACTICE_DRAFT_STORAGE_KEY, type WorkflowDraft } from './draft';
import { blockingRunIssues, type WorkflowIssue } from '../domain/validation';
import type { DocumentBaseline } from '../domain/documentSync';
import { useWorkflowChanges } from '../hooks/useWorkflowChanges';
import { useWorkflowSave } from '../hooks/useWorkflowSave';
import { useWorkflowDraft } from '../hooks/useWorkflowDraft';
import { useWorkflowInspection } from '../hooks/useWorkflowInspection';
import { useWorkflowPicker } from '../hooks/useWorkflowPicker';
import { useEditorShortcuts } from '../hooks/useEditorShortcuts';
import { useEditorGraphOperations } from '../hooks/useEditorGraphOperations';
import { useEditorPanels } from '../hooks/useEditorPanels';
import { useEditorWorkspaceLayout } from '../hooks/useEditorWorkspaceLayout';
import { useEditorWorkflowDocument } from '../hooks/useEditorWorkflowDocument';
import { useCatalogState } from '../hooks/useCatalogState';
import { onConfigureNode, onShowNodeDetails } from '../services/uiBridge';
import { useRunController, type BottomTab } from '../hooks/useRunController';
import { cloneParameters, type NodeParameters } from './nodeConfigurationState';
import { applyReferenceParameters } from '../domain/roiReference';
import { removeSwitchBranchEdges, withSwitchPorts } from '../domain/switchPorts';
import type { PluginLoadInfo, WorkflowPayload } from '../domain/types';
import {
  CANVAS_FIT_PADDING, buildWorkflowPayload, createInitial, moduleCatalogFromNode,
  persistNodeCompact, readNodeCompact, readRecentNodeTypes, type ConnectionPicker
} from './appEditorShared';
import {
  buildDebugMenuItems, buildDeviceMenuItems, buildFileMenuItems, buildMoreMenu, buildNodeContextMenuItems, buildPaletteTargets,
  buildProductionMenuItems, buildToolMenuItems, runPaletteCommand
} from './appEditorMenus';
import { downloadWorkflowJson, parseWorkflowImportJson } from '../domain/workflowDocument';
import { isCanvasAnnotation, restoreCanvasAnnotations } from '../domain/canvasAnnotations';
import { summarizeWorkflowChanges } from '../domain/workflowChangeSummary';
import { useCanvasAnnotationsPersistence } from '../hooks/useCanvasAnnotationsPersistence';
import { useEditorProviderValues } from '../hooks/useEditorProviderValues';
import { useStableArray } from '../hooks/useStableArray';
import { useOnboardingProgress } from '../hooks/useOnboardingProgress';
import { usePracticeSession } from '../hooks/usePracticeSession';
import { useVersionNotice } from '../hooks/useVersionNotice';
import { APP_VERSION } from '../domain/version';
import { STORAGE_KEYS, readStored, writeStored } from '../services/storage';
import {
  PRACTICE_BASELINE_THRESHOLD, PRACTICE_THRESHOLD_NODE_ID, PRACTICE_WORKFLOW_ID,
  hasPracticeImageEdge, practiceStepDone, readPracticeBlobCount
} from './practice';

const NodeConfigurationDialog = lazy(() => import('../components/NodeConfigurationDialog'));

function Editor() {
  // 语言（2026-10-25 接线）：catalog 保存后端英文原文，显示用的本地化目录按语言派生——
  // 切换语言不再需要重新请求，也不会改写画布上已有节点的名称（节点名属于文档内容）。
  const { lang, t, toggleLang, dateLocale: locale } = useI18n();
  const text = useCallback((zh: string, en: string) => (lang === 'en' ? en : zh), [lang]);
  const langRef = useRef(lang);
  langRef.current = lang;

  const [messageApi, contextHolder] = message.useMessage();
  // A04：远端已存在同名文档时，覆盖必须由用户显式确认（绝不静默覆盖他人修改）。
  const [modalApi, modalContextHolder] = Modal.useModal();
  const [initialEditorState] = useState(() => {
    const initial = createInitial(lang);
    return { ...initial, nodes: restoreCanvasAnnotations('demo-linear', initial.nodes) };
  });
  const [nodes, setNodes, onNodesChange] = useNodesState(initialEditorState.nodes);
  const [edges, setEdges, onEdgesChange] = useEdgesState(initialEditorState.edges);
  const [plugins, setPlugins] = useState<PluginLoadInfo[]>([]);
  const { catalog, catalogSource, catalogSchemaVersion, catalogError, refreshCatalog } = useCatalogState({
    lang, langRef, messageApi, setNodes, setPlugins
  });
  useEffect(() => { refreshCatalog(); }, [refreshCatalog]);
  const [selectedId, setSelectedId] = useState<string>('threshold-1');
  const [nodeConfigurationId, setNodeConfigurationId] = useState<string>();
  const [configurationTab, setConfigurationTab] = useState<NodeConfigurationTab>('parameters');
  const [configurationFocus, setConfigurationFocus] = useState<{ name: string; tick: number }>();
  const [configurationFocusPort, setConfigurationFocusPort] = useState<{ name: string; tick: number }>();
  const configurationFocusTick = useRef(0);
  const configurationPortTick = useRef(0);
  const openNodeConfiguration = useCallback((nodeId: string, tab: NodeConfigurationTab = 'parameters', focusParameter?: string, focusPort?: string) => {
    setSelectedId(nodeId);
    setConfigurationTab(tab);
    setConfigurationFocus(focusParameter ? { name: focusParameter, tick: ++configurationFocusTick.current } : undefined);
    setConfigurationFocusPort(focusPort ? { name: focusPort, tick: ++configurationPortTick.current } : undefined);
    setNodeConfigurationId(nodeId);
  }, []);
  const [recentNodeTypes, setRecentNodeTypes] = useState<string[]>(readRecentNodeTypes);
  const [editorPersona, setEditorPersonaState] = useState<'engineer' | 'operator'>(() => readStored(STORAGE_KEYS.editorPersona) === 'operator' ? 'operator' : 'engineer');
  const [readOnlyRun, setReadOnlyRunState] = useState(() => readStored(STORAGE_KEYS.readOnlyRun) === 'true');
  const setEditorPersona = useCallback((persona: 'engineer' | 'operator') => {
    setEditorPersonaState(persona);
    writeStored(STORAGE_KEYS.editorPersona, persona);
  }, []);
  const setReadOnlyRun = useCallback((value: boolean) => {
    setReadOnlyRunState(value);
    writeStored(STORAGE_KEYS.readOnlyRun, value ? 'true' : 'false');
  }, []);
  const canvasLocked = editorPersona === 'operator' || readOnlyRun;
  const canvasLockedRef = useRef(canvasLocked);
  canvasLockedRef.current = canvasLocked;
  const [batchReplaceTick, setBatchReplaceTick] = useState(0);
  const requestBatchReplace = useCallback(() => setBatchReplaceTick((tick) => tick + 1), []);
  const flowAreaRef = useRef<HTMLDivElement>(null);
  const [compactNodes, setCompactNodes] = useState(readNodeCompact);
  const [searchQuery, setSearchQuery] = useState('');
  const [searchOpen, setSearchOpen] = useState(false);
  const searchInputRef = useRef<InputRef>(null);
  // 画布剪贴板：保存选中集合与集合内部连线；粘贴时生成新 id、整体偏移，并回填选中
  const clipboardRef = useRef<{ nodes: Node[]; edges: Edge[] } | null>(null);
  const pasteIndexRef = useRef(0);
  const [demoKey, setDemoKey] = useState<DemoKey>('linear');
  // 模板入口 P0：顶栏下拉改为“从模板新建”弹窗——替换当前流程属于破坏性动作，必须显式确认。
  // 查询/分类/选中状态内聚于 TemplateGalleryModal（打开时重置），此处只保留开关。
  const [templateOpen, setTemplateOpen] = useState(false);
  const showTemplates = useCallback(() => { setTemplateOpen(true); }, []);
  const {
    shellRef, layout, updateLayout, applyLayoutPreset, focusMode, toggleFocusMode, exitFocusMode,
    imagePreviewOpen, setImagePreviewOpen, onboardingOpen, closeOnboarding, reopenOnboarding,
    previewVar, leftMax, bottomMax, shownLeft, shownBottomBase, shownBottom, presetSizes
  } = useEditorWorkspaceLayout();
  // R07（2026-10-12 复审）/F05（2026-10-12 复核）：并发基线修订**必须绑定它所属的文档**——
  // 单一字符串在切换文档（模板/Job/模块/草稿）后会携带错误修订产生误报 409。
  // undefined = 未知基线（保存前先探测后端）；revision='' = 后端尚无修订记录。
  const workflowRevisionRef = useRef<DocumentBaseline>(undefined);
  const [designerWorkflowId, setDesignerWorkflowId] = useState('demo-linear');
  // 保存基线绑定文档生命周期，整块替换才换代（A→B→A 也不接受迟到响应）。
  const documentGenerationRef = useRef(0);
  const [designerWorkflowName, setDesignerWorkflowName] = useState('VisionStudio · 线性流程示例');

  useEffect(() => { persistNodeCompact(compactNodes); }, [compactNodes]);
  const {
    pluginsOpen, setPluginsOpen, camerasOpen, setCamerasOpen, robotsOpen, setRobotsOpen, devicesOpen, setDevicesOpen,
    jobsOpen, setJobsOpen, tracesOpen, setTracesOpen, traceRunId, setTraceRunId, commandOpen, setCommandOpen,
    validationOpen, setValidationOpen, modelPackagesOpen, setModelPackagesOpen, modelAssetsOpen, setModelAssetsOpen,
    tuningOpen, setTuningOpen, aiOpen, setAiOpen, modulesOpen, setModulesOpen, calibrationOpen, setCalibrationOpen, framesOpen, setFramesOpen,
    productionOpen, setProductionOpen, spcOpen, setSpcOpen, diagnosticsOpen, setDiagnosticsOpen, storageOpen, setStorageOpen, securityOpen, setSecurityOpen, hardwareProvenanceOpen, setHardwareProvenanceOpen,
    aboutOpen, setAboutOpen, shortcutsOpen, setShortcutsOpen, anyOpen, openers
  } = useEditorPanels();
  const [validationWorkflow, setValidationWorkflow] = useState<WorkflowPayload>();
  const [validationRecipeTarget, setValidationRecipeTarget] = useState<{ jobId: string; version: number }>();
  const [productionInitialJobId, setProductionInitialJobId] = useState<string>();
  const [productionInitialView, setProductionInitialView] = useState<'operator' | 'stations' | 'deliveries'>();
  // 这四个开关只碰 setState，用 useCallback 恒定引用（它们是 EditorPanels 的 prop）。
  const openValidation = useCallback((candidate?: WorkflowPayload, target?: { jobId: string; version: number }) => {
    setValidationWorkflow(candidate);
    setValidationRecipeTarget(target);
    setJobsOpen(false);
    setValidationOpen(true);
  }, [setJobsOpen, setValidationOpen]);
  const closeValidation = useCallback(() => {
    setValidationOpen(false);
    setValidationWorkflow(undefined);
    setValidationRecipeTarget(undefined);
  }, [setValidationOpen]);
  const openProductionForRecipe = useCallback((jobId: string, view: 'operator' | 'stations' | 'deliveries') => {
    setJobsOpen(false);
    setProductionInitialJobId(view === 'operator' ? jobId : undefined);
    setProductionInitialView(view);
    setProductionOpen(true);
  }, [setJobsOpen, setProductionInitialJobId, setProductionInitialView, setProductionOpen]);
  const closeProduction = useCallback(() => {
    setProductionOpen(false);
    setProductionInitialJobId(undefined);
    setProductionInitialView(undefined);
  }, [setProductionInitialJobId, setProductionInitialView, setProductionOpen]);
  const [cameraInitialTab, setCameraInitialTab] = useState<'acquisition' | 'media'>('acquisition');
  const { mode: themeMode, toggle: toggleTheme } = useThemeMode();
  const versionNotice = useVersionNotice();
  const { screenToFlowPosition, getZoom, setCenter, fitView } = useReactFlow();
  const nodesInitialized = useNodesInitialized();
  const initialFitDone = useRef(false);
  useEffect(() => {
    if (!nodesInitialized || initialFitDone.current) return;
    // 节点测量完成后再适配首屏，避免初次布局尚未稳定时放大到 200%。
    const frame = requestAnimationFrame(() => {
      initialFitDone.current = true;
      void fitView({ padding: CANVAS_FIT_PADDING });
    });
    return () => cancelAnimationFrame(frame);
  }, [nodesInitialized, fitView]);
  useEffect(() => {
    if (!imagePreviewOpen || focusMode) return;
    // 打开预览会压缩画布；仅在此显式布局操作时重新适配，日常选节点不改变视角。
    const frame = requestAnimationFrame(() => { void fitView({ padding: CANVAS_FIT_PADDING, duration: 180 }); });
    return () => cancelAnimationFrame(frame);
  }, [imagePreviewOpen, focusMode, fitView]);
  const [connectionPicker, setConnectionPicker] = useState<ConnectionPicker>();
  const connectionPickerRef = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!connectionPicker) return;
    const dismiss = (event: PointerEvent) => {
      const target = event.target as Element;
      if (!connectionPickerRef.current?.contains(target) && !target.closest('.ant-select-dropdown')) setConnectionPicker(undefined);
    };
    const escape = (event: KeyboardEvent) => {
      if (event.key === 'Escape' && !event.defaultPrevented && !(event.target as Element).closest('.ant-select-dropdown')) setConnectionPicker(undefined);
    };
    // 浮层声明了 role="dialog"，就必须把焦点收进来并困在里面：否则键盘用户按 Tab
    // 会一路走到画布背后的节点上，按 Delete 还会删掉画布上选中的节点（快捷键此时并未让位）。
    const trapTab = (event: KeyboardEvent) => {
      if (event.key !== 'Tab' || !connectionPickerRef.current) return;
      const focusable = [...connectionPickerRef.current.querySelectorAll<HTMLElement>('button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])')]
        .filter((element) => !element.hasAttribute('disabled') && element.offsetParent !== null);
      if (focusable.length === 0) return;
      const first = focusable[0];
      const last = focusable[focusable.length - 1];
      const active = document.activeElement;
      if (!event.shiftKey && active === last) { event.preventDefault(); first.focus(); }
      else if (event.shiftKey && (active === first || !connectionPickerRef.current.contains(active))) { event.preventDefault(); last.focus(); }
    };
    const focusFrame = requestAnimationFrame(() => {
      connectionPickerRef.current?.querySelector<HTMLElement>('button, input, [tabindex]:not([tabindex="-1"])')?.focus();
    });
    const resize = () => setConnectionPicker(undefined);
    document.addEventListener('pointerdown', dismiss);
    document.addEventListener('keydown', escape);
    document.addEventListener('keydown', trapTab);
    window.addEventListener('resize', resize);
    return () => {
      cancelAnimationFrame(focusFrame);
      document.removeEventListener('pointerdown', dismiss);
      document.removeEventListener('keydown', escape);
      document.removeEventListener('keydown', trapTab);
      window.removeEventListener('resize', resize);
    };
  }, [connectionPicker]);

  // —— 运行/调试/图像域的输入：集中派生，供下方抽出的控制模块使用（useRunController / useRunImages）——
  const [bottomTab, setBottomTab] = useState<BottomTab>('result');
  const breakpoints = useMemo(
    () => nodes.filter((n) => Boolean(n.data.breakpoint)).map((n) => n.id),
    [nodes]
  );
  // 性能（2026-10-26）：拖拽时每个 pointermove 都会重建负载，原来每条边都 nodes.find + 端口 find，
  // 复杂度 O(E×N×P)。改成先建 Map，整体 O(N+E)。200 节点 / 300 边的实测见 docs 性能记录。
  const workflowPayload = useMemo<WorkflowPayload>(
    () => buildWorkflowPayload(designerWorkflowId, designerWorkflowName, nodes, edges),
    [designerWorkflowId, designerWorkflowName, nodes, edges]);

  // 性能（2026-10-26）：整份文档 JSON.stringify 实测 3.6ms / 268 KB（200 节点）。拖拽时每个
  // pointermove 都会改 position → 负载变化 → 每帧再序列化一次，16ms 的帧预算被吃掉近四分之一。
  // 位置变化不影响执行语义，只有落点才需要重新判定 dirty / 版本，所以拖拽期间冻结快照源，
  // 松手后再算一次（onNodeDragStop / onSelectionDragStop）。
  const [dragging, setDragging] = useState(false);
  const restoreAnnotations = useCanvasAnnotationsPersistence({
    workflowId: designerWorkflowId, nodes, dragging,
    onFailure: () => { void messageApi.warning(t('app.annotationSaveFailed')); },
  });
  const [snapshotSource, setSnapshotSource] = useState<WorkflowPayload>(workflowPayload);
  useEffect(() => {
    if (!dragging) setSnapshotSource(workflowPayload);
  }, [workflowPayload, dragging]);
  const workflowSnapshot = useMemo(() => JSON.stringify(snapshotSource), [snapshotSource]);
  // 浮层用的节点数组同样在拖拽期间冻结（与 snapshotSource 同思路）：EditorOverlays 的 memo
  // 依赖它恒定，否则拖拽期每帧变化的 nodes 会让整块浮层装配重渲染。
  const [overlayNodes, setOverlayNodes] = useState<Node[]>(nodes);
  useEffect(() => {
    if (!dragging) setOverlayNodes(nodes);
  }, [nodes, dragging]);
  // 拖拽时节点名不会变，从冻结快照派生可避免每帧重建 + 让 RunPanel 的 memo 生效
  const nodeLabels = useMemo(
    () => Object.fromEntries(snapshotSource.nodes.map((node) => [node.id, String(node.name ?? node.id)])),
    [snapshotSource]);

  // 底部结果区要按类型显示中文名：此前每次渲染都 Object.fromEntries 一遍 171 条目录。
  const nodeTypeLabels = useMemo(
    () => Object.fromEntries(catalog.map((item) => [item.type, item.displayName])),
    [catalog]
  );

  // 运行 / 调试控制 + 图像资源管理（独立模块）：anyBusy 是全局唯一执行闸门；
  // 结果与图像以 result.runId 为代际统一管理（详见 useRunController.ts / useRunImages.ts）
  const {
    running, runStartedAt, runProgress, result, resultReceivedAt, clearResult, applyResult, resultStale,
    run, abortRun, runNode, runFromHere, previewNode,
    debugSession, debugBusy, allowSideEffects, setAllowSideEffects, anyBusy,
    hasSideEffectNodes, hasModuleCalls,
    startDebugSession, continueDebugSession, runSelectedNodeInSession, endDebugSession, debugStatus
  } = useRunController({
    workflowPayload, workflowFingerprint: workflowSnapshot, nodes, catalog, selectedId, nodeLabels, breakpoints,
    setNodes, setEdges, setBottomTab, messageApi
  });

  // 校验问题列表 + 问题连线高亮（点击问题项定位节点或连线）
  const [highlightedEdgeId, setHighlightedEdgeId] = useState<string>();
  const { validationIssues, validationState, needsRevalidate, compiledDsl, validationBusy, compileBusy,
    validate, inspectDsl, resetInspection, closeDsl } = useWorkflowInspection({
    workflow: workflowPayload, nodes, edges, catalog, generationRef: documentGenerationRef, messages: messageApi,
    onValidated: () => {
      setBottomTab('issues');
      updateLayout({ bottomCollapsed: false });
      setHighlightedEdgeId(undefined);
    },
  });
  const liveStatus = [
    running ? text('流程开始运行', 'Workflow started')
      : result ? (result.success ? text('运行成功', 'Run succeeded') : text('运行失败', 'Run failed')) : '',
    validationState.status === 'ok' && !needsRevalidate
      ? text('校验通过', 'Validation passed')
      : validationState.status === 'issues'
        ? text(`校验发现 ${validationIssues.length} 个问题`, `Validation found ${validationIssues.length} issues`)
        : ''
  ].filter(Boolean).join(' · ');
  // 首次检测练习：只跟随练习副本，不拿全局设备/配方探测当进度。
  const practiceThreshold = useMemo(() => {
    const raw = (nodes.find((node) => node.id === PRACTICE_THRESHOLD_NODE_ID)?.data.parameters as Record<string, unknown> | undefined)?.threshold;
    const value = Number(raw);
    return Number.isFinite(value) ? value : PRACTICE_BASELINE_THRESHOLD;
  }, [nodes]);
  const practiceImageEdge = useMemo(() => hasPracticeImageEdge(edges), [edges]);
  const practice = usePracticeSession({
    workflowId: designerWorkflowId,
    threshold: practiceThreshold,
    imageEdgePresent: practiceImageEdge,
    runId: result?.runId,
    runSucceeded: Boolean(result?.success),
    runCount: readPracticeBlobCount(result),
    resultViewed: bottomTab === 'result',
    validationPassed: validationState.status === 'ok' && !needsRevalidate
  });
  // 节点右键菜单：记录锚点（相对画布区）与目标节点，菜单动作就地实现可达
  const [nodeContextMenu, setNodeContextMenu] = useState<{ x: number; y: number; nodeId: string }>();
  // 触屏没有右键：长按 500ms 等价于 contextmenu（2026-10-25）。手指移动/抬起即取消，避免与拖拽冲突。
  const longPressRef = useRef<{ timer: number; startX: number; startY: number } | undefined>(undefined);
  const cancelLongPress = useCallback(() => {
    if (!longPressRef.current) return;
    window.clearTimeout(longPressRef.current.timer);
    longPressRef.current = undefined;
  }, []);
  const openNodeMenuAt = useCallback((nodeId: string, clientX: number, clientY: number) => {
    setSelectedId(nodeId);
    const bounds = flowAreaRef.current?.getBoundingClientRect();
    setNodeContextMenu({ x: clientX - (bounds?.left ?? 0), y: clientY - (bounds?.top ?? 0), nodeId });
  }, []);
  useEffect(() => cancelLongPress, [cancelLongPress]);
  const displayEdges = useMemo(() => highlightedEdgeId
    ? edges.map((edge) => edge.id === highlightedEdgeId
      ? { ...edge, animated: false, style: { ...edge.style, stroke: '#ff4d4f', strokeWidth: 2.5 } }
      : edge)
    : edges, [edges, highlightedEdgeId]);

  // 撤销/重做：整图快照栈，覆盖删除 / 连线 / 参数 / ROI / 移动；连续编辑（滑杆、输入、拖拽）在时间窗内合并为一步。
  // 引用镜像保证 pushHistory 总能取到最新图，回调无需依赖 nodes/edges。
  const history = useRef(new GraphHistory()).current;
  const [historyVersion, setHistoryVersion] = useState(0);
  const nodesRef = useRef(nodes); nodesRef.current = nodes;
  const edgesRef = useRef(edges); edgesRef.current = edges;
  const selectedRef = useRef(selectedId); selectedRef.current = selectedId;
  const pushHistory = useCallback((label: string, coalesceKey?: string) => {
    history.push(label, captureGraph(nodesRef.current, edgesRef.current, selectedRef.current), coalesceKey);
    setHistoryVersion((version) => version + 1);
  }, [history]);

  const applySnapshot = useCallback((snapshot: GraphSnapshot) => {
    const restored = restoreGraph(snapshot);
    const nextSelected = restored.nodes.some((node) => node.id === restored.selectedId)
      ? restored.selectedId
      : (restored.nodes[0]?.id ?? '');
    setNodes(restored.nodes.map((node) => ({ ...node, selected: node.id === nextSelected })));
    setEdges(restored.edges);
    setSelectedId(nextSelected);
  }, [setEdges, setNodes]);

  const undo = useCallback(() => {
    if (anyBusy || canvasLockedRef.current) return;
    const previous = history.undo(captureGraph(nodesRef.current, edgesRef.current, selectedRef.current));
    if (!previous) return;
    applySnapshot(previous);
    setHistoryVersion((version) => version + 1);
  }, [anyBusy, applySnapshot, history]);

  const redo = useCallback(() => {
    if (anyBusy || canvasLockedRef.current) return;
    const next = history.redo(captureGraph(nodesRef.current, edgesRef.current, selectedRef.current));
    if (!next) return;
    applySnapshot(next);
    setHistoryVersion((version) => version + 1);
  }, [anyBusy, applySnapshot, history]);

  // 本地草稿：启动时读取一次作为恢复入口；恢复/丢弃前冻结草稿存储，避免覆盖待恢复内容
  const [draftNotice, setDraftNotice] = useState<WorkflowDraft | undefined>(readDraft);


  const selectedNode = nodes.find((n) => n.id === selectedId);
  const [renameTarget, setRenameTarget] = useState<{ id: string; label: string }>();
  const [renameDraft, setRenameDraft] = useState('');
  const requestRenameNode = useCallback((nodeId: string) => {
    if (anyBusy) return;
    const node = nodesRef.current.find((item) => item.id === nodeId);
    if (!node) return;
    const label = String(node.data.label ?? catalog.find((item) => item.type === node.data.typeKey)?.displayName ?? node.id);
    setRenameTarget({ id: nodeId, label });
    setRenameDraft(label);
  }, [anyBusy, catalog]);
  const cancelRenameNode = useCallback(() => setRenameTarget(undefined), []);
  const confirmRenameNode = useCallback(() => {
    const target = renameTarget;
    const label = renameDraft.trim();
    if (!target || !label || anyBusy || canvasLockedRef.current) return;
    const node = nodesRef.current.find((item) => item.id === target.id);
    if (!node) { setRenameTarget(undefined); return; }
    const currentLabel = String(node.data.label ?? catalog.find((item) => item.type === node.data.typeKey)?.displayName ?? node.id);
    if (label !== currentLabel) {
      pushHistory('重命名节点');
      setNodes((current) => current.map((item) => item.id === target.id
        ? { ...item, data: { ...item.data, label } }
        : item));
    }
    setRenameTarget(undefined);
  }, [anyBusy, catalog, pushHistory, renameDraft, renameTarget, setNodes]);
  const configurationNode = nodes.find((node) => node.id === nodeConfigurationId);
  const configurationCatalog = catalog.find((item) => item.type === configurationNode?.data.typeKey) ?? moduleCatalogFromNode(configurationNode);
  const configurationPreviewBlockedReason = debugSession ? '请先结束当前调试会话，再测试暂存参数。'
    : configurationNode?.data.typeKey === 'module.call' ? '复用模块暂不支持单节点测试。'
    : configurationCatalog?.capabilities?.supportsRunNode === false ? '此节点不支持单节点测试，请应用后通过流程运行入口执行。' : undefined;









  // 运行结果点行定位：选中该节点并把画布居中过去
  // 性能（2026-10-26）：focusNode 原来依赖 nodes，拖拽每个 pointermove 都换引用，
  // 导致下游 memo 化组件（RunPanel）每帧失效。改用 nodesRef，引用保持稳定。

  // 校验问题定位的实现放在 graph 定义之后：它依赖 graph.focusNode，而 useCallback 的依赖数组
  // 在渲染期立即求值，写在 graph 之前会命中 const 的 TDZ。

  // 当前选中集合：优先取 React Flow 维护的 selected 标记（框选 / Ctrl 加选），兼容仅设置 selectedId 的情况
  const selectedNodeIds = useStableArray(useMemo(() => {
    const flagged = nodes.filter((node) => node.selected).map((node) => node.id);
    if (flagged.length > 0) return flagged;
    return selectedId && nodes.some((node) => node.id === selectedId) ? [selectedId] : [];
  }, [nodes, selectedId]), Object.is);
  const selectedEdgeIds = useStableArray(useMemo(() => edges.filter((edge) => edge.selected).map((edge) => edge.id), [edges]), Object.is);

  // 画布图操作（连线 / 添加 / 删除 / 复制 / 对齐 / 定位）见 ./useEditorGraphOperations。
  const graph = useEditorGraphOperations({
    nodes, nodesRef, edgesRef, selectedRef, selectedId, selectedNode, selectedNodeIds, catalog,
    setNodes, setEdges, setSelectedId, setRecentNodeTypes, setConnectionPicker, setNodeContextMenu,
    messageApi, pushHistory, onNodesChange, onEdgesChange, flowAreaRef, getZoom,
    screenToFlowPosition, setCenter, fitView, clipboardRef, pasteIndexRef, canvasLockedRef
  });

  // 校验问题定位：节点直接选中并居中；连线高亮并居中到两端中点。
  // 用 nodesRef/edgesRef 而不是 nodes/edges：它是 EditorBottomDock 的 prop，
  // 若依赖每帧都变的 nodes，底部停靠区的 memo 会恒定失效（拖拽时整块重渲染）。
  const locateIssue = useCallback((issue: WorkflowIssue) => {
    const currentEdges = edgesRef.current;
    const currentNodes = nodesRef.current;
    if (issue.edgeId) {
      const edge = currentEdges.find((item) => item.id === issue.edgeId);
      const source = edge && currentNodes.find((node) => node.id === edge.source);
      const target = edge && currentNodes.find((node) => node.id === edge.target);
      if (edge && source && target) {
        setHighlightedEdgeId(edge.id);
        const sourceWidth = source.measured?.width ?? 200;
        const sourceHeight = source.measured?.height ?? 120;
        const targetWidth = target.measured?.width ?? 200;
        const targetHeight = target.measured?.height ?? 120;
        setCenter(
          (source.position.x + sourceWidth / 2 + target.position.x + targetWidth / 2) / 2,
          (source.position.y + sourceHeight / 2 + target.position.y + targetHeight / 2) / 2,
          { zoom: 1.1, duration: 300 }
        );
        return;
      }
    }
    if (issue.nodeId && currentNodes.some((node) => node.id === issue.nodeId)) {
      graph.focusNode(issue.nodeId);
      setHighlightedEdgeId(undefined);
      // 参数类问题直接打开节点配置并定位到字段；端口类问题打开"详细说明"并高亮输入端口。
      if (issue.parameter) openNodeConfiguration(issue.nodeId, 'parameters', issue.parameter);
      else if (issue.port) openNodeConfiguration(issue.nodeId, 'details', undefined, issue.port);
    }
  }, [graph, openNodeConfiguration, setCenter]);

  // 白名单修复：只处理"同一数据输入接了多条线"这一确定性问题；保留第一条，其余删除，可撤销。
  const repairIssue = useCallback((issue: WorkflowIssue) => {
    if (!issue.id.startsWith('port-dup-') || !issue.nodeId || !issue.port) return;
    const matching = edgesRef.current.filter((edge) => edge.target === issue.nodeId
      && edge.targetHandle === issue.port && edge.data?.kind !== 'control');
    if (matching.length <= 1) return;
    const drop = new Set(matching.slice(1).map((edge) => edge.id));
    pushHistory(text('删除多余数据线', 'Remove extra data edge'));
    setEdges((current) => current.filter((edge) => !drop.has(edge.id)));
    void messageApi.success(text(`已删除 ${drop.size} 条多余连线，可撤销。`, `Removed ${drop.size} extra edge(s); undo is available.`));
  }, [messageApi, pushHistory, setEdges, text]);

  // 节点查找：按显示名 / 类型 / id 匹配；高亮直接切 DOM 类名，避免大流程里每次输入都重建节点状态
  const searchMatches = useStableArray(useMemo(() => {
    const query = searchQuery.trim().toLowerCase();
    if (!query) return [];
    return nodes.filter((node) => {
      const label = String(node.data.label ?? '');
      const typeKey = String(node.data.typeKey ?? '');
      return label.toLowerCase().includes(query) || typeKey.toLowerCase().includes(query) || node.id.toLowerCase().includes(query);
    }).map((node) => ({ id: node.id, label: String(node.data.label ?? node.id) }));
  }, [nodes, searchQuery]), (left, right) => left.id === right.id && left.label === right.label);
  const searchMatchIds = useMemo(() => searchMatches.map((node) => node.id), [searchMatches]);

  useEffect(() => {
    const root = flowAreaRef.current;
    if (!root) return;
    root.querySelectorAll('.react-flow__node.search-hit').forEach((element) => element.classList.remove('search-hit'));
    if (!searchQuery.trim()) return;
    for (const id of searchMatchIds) {
      root.querySelector(`.react-flow__node[data-id="${CSS.escape(id)}"]`)?.classList.add('search-hit');
    }
  }, [searchMatchIds, searchQuery]);


  const applyNodeParameters = (parameters: NodeParameters) => {
    const target = nodesRef.current.find((node) => node.id === nodeConfigurationId);
    if (!target || anyBusy || canvasLockedRef.current) return false;
    pushHistory('应用节点参数');
    setParameterEditGeneration(documentGenerationRef.current);
    const committed = cloneParameters(parameters);
    const catalogItem = catalog.find((item) => item.type === target.data.typeKey);
    const nextCatalogItem = catalogItem && withSwitchPorts(catalogItem, committed);
    const currentEdges = edgesRef.current;
    const nextEdges = catalogItem?.type === 'flow.switch' && nextCatalogItem
      ? removeSwitchBranchEdges(target.id, nodesRef.current, currentEdges,
        withSwitchPorts(catalogItem, target.data.parameters as NodeParameters | undefined).outputs, nextCatalogItem.outputs)
      : currentEdges;
    if (nextEdges !== currentEdges) setEdges(nextEdges);
    setNodes((current) => applyReferenceParameters(current, nextEdges, target.id, committed).map((node) =>
      node.id === target.id && nextCatalogItem
        ? { ...node, data: { ...node.data, outputs: nextCatalogItem.outputs } }
        : node));
    return true;
  };

  const applyParametersToNodes = (parameters: NodeParameters, nodeIds: string[]) => {
    if (anyBusy || canvasLockedRef.current || nodeIds.length === 0) return false;
    pushHistory(text('批量应用参数', 'Apply parameters to similar nodes'));
    setParameterEditGeneration(documentGenerationRef.current);
    let next = nodesRef.current;
    for (const id of nodeIds) next = applyReferenceParameters(next, edgesRef.current, id, cloneParameters(parameters));
    setNodes(next);
    void messageApi.success(text(`已应用到 ${nodeIds.length} 个同类节点`, `Applied to ${nodeIds.length} similar nodes`));
    return true;
  };

  // 已保存 / 未保存：用「当前负载快照 vs 上次保存/加载快照」比对，避免在每个改动入口手动打脏标记
  const [savedSnapshot, setSavedSnapshot] = useState<string>();
  // 最近一次保存到后端的时间（仅保存成功时记录；批量加载/恢复草稿会清空）
  const [lastSavedAt, setLastSavedAt] = useState<Date>();
  // "调参"只认本次文档代次内真正应用过参数，不把"保存一次"当成调参。
  const [parameterEditGeneration, setParameterEditGeneration] = useState<number>();
  const { save, saving } = useWorkflowSave({
    workflowId: designerWorkflowId, snapshot: workflowSnapshot,
    generationRef: documentGenerationRef, baselineRef: workflowRevisionRef, messages: messageApi,
    onSaved: (snapshot) => { setSavedSnapshot(snapshot); setLastSavedAt(new Date()); },
    confirmOverwrite: (id) => new Promise<boolean>((resolve) => {
      modalApi.confirm({
        title: '后端已存在该工作流',
        content: `后端已保存工作流 '${id}'，而当前编辑器内容不是从该版本加载的。继续保存将覆盖后端版本；也可取消并“打开已有流程”加载核对后再保存。`,
        okText: '确认覆盖', cancelText: '取消保存',
        onOk: () => resolve(true), onCancel: () => resolve(false),
      });
    }),
  });
  // 上手引导进度：只取当前工作流引用到的设备与同名配方，接口失败标"状态未知"。
  const referencedDevices = useMemo(() => {
    const cameras = new Set<string>();
    const devices = new Set<string>();
    const robots = new Set<string>();
    for (const node of nodes) {
      const parameters = (node.data.parameters ?? {}) as Record<string, unknown>;
      const cameraId = parameters.cameraId;
      const deviceId = parameters.deviceId;
      const robotId = parameters.robotId;
      if (typeof cameraId === 'string' && cameraId.trim()) cameras.add(cameraId);
      if (typeof deviceId === 'string' && deviceId.trim()) devices.add(deviceId);
      if (typeof robotId === 'string' && robotId.trim()) robots.add(robotId);
    }
    return { cameras: [...cameras], devices: [...devices], robots: [...robots] };
  }, [nodes]);
  const onboardingBackend = useOnboardingProgress(onboardingOpen, designerWorkflowName, referencedDevices);
  const parametersTuned = parameterEditGeneration === documentGenerationRef.current;
  const onboardingStepDone = [
    nodes.length > 0,
    onboardingBackend.devicesReady,
    parametersTuned,
    validationState.status === 'ok' && !needsRevalidate,
    onboardingBackend.published
  ] as const;
  const onboardingCompleted = onboardingStepDone.filter((value) => value === true).length;
  const onboardingProgress = {
    started: onboardingStepDone[0],
    devicesReady: onboardingStepDone[1],
    parametersTuned,
    validated: onboardingStepDone[3],
    published: onboardingStepDone[4],
    loading: onboardingBackend.loading,
    retry: onboardingBackend.retry
  };
  // 节点详情打开配置弹窗并定位到统一结果区。
  useEffect(() => onShowNodeDetails((nodeId) => openNodeConfiguration(nodeId, 'result')), [openNodeConfiguration]);
  useEffect(() => onConfigureNode((nodeId) => openNodeConfiguration(nodeId)), [openNodeConfiguration]);
  useEffect(() => {
    if (nodeConfigurationId && (selectedId !== nodeConfigurationId || !nodes.some((node) => node.id === nodeConfigurationId))) {
      setNodeConfigurationId(undefined);
    }
  }, [nodeConfigurationId, selectedId, nodes]);
  const markCleanOnNextChange = useRef(false);
  const dirty = savedSnapshot !== undefined && workflowSnapshot !== savedSnapshot;
  const changeSummary = useMemo(() => {
    if (!savedSnapshot) return undefined;
    try { return summarizeWorkflowChanges(JSON.parse(savedSnapshot) as WorkflowPayload, workflowPayload); }
    catch { return undefined; }
  }, [savedSnapshot, workflowPayload]);
  const workflowChanges = useWorkflowChanges({
    snapshot: workflowSnapshot, dirty, generationRef: documentGenerationRef, save,
    warning: (text) => { void messageApi.warning(text); },
    apply: (workflow, options) => {
      restoreWorkflow(workflow, { markClean: options.mode === 'edit' ? false : options.markClean === true, preserveDocument: options.mode === 'edit', editLabel: options.label });
      if (options.revision !== undefined) workflowRevisionRef.current = { id: workflow.id, revision: options.revision };
    },
  });
  const pendingGuard = workflowChanges.pending;
  // 示例应用 / 整篇恢复 / 模块插入与升级见 ./useEditorWorkflowDocument。
  const { applyDemo, createBlankWorkflow, restoreWorkflow, insertModule, upgradeSelectedModule } = useEditorWorkflowDocument({
    catalog, nodesRef, selectedRef, selectedId, documentGenerationRef, workflowRevisionRef, markCleanOnNextChange, history,
    setNodes, setEdges, setSelectedId, setHistoryVersion, setDesignerWorkflowId, setDesignerWorkflowName,
    setDemoKey, setLastSavedAt, setHighlightedEdgeId, restoreAnnotations, pushHistory, resetInspection, clearResult,
    fitView, screenToFlowPosition, messageApi
  });
  const {
    workflowPickerOpen, setWorkflowPickerOpen, savedWorkflows, workflowToLoad, setWorkflowToLoad,
    workflowListLoading, workflowListError, workflowDeletingId, workflowImport, openWorkflowPicker,
    loadSelectedSavedWorkflow, loadSavedWorkflowById, deleteSavedWorkflow
  } = useWorkflowPicker({
    designerWorkflowId,
    messageApi,
    prepare: workflowChanges.prepare,
    onDeleted: (deletedId) => {
      if (deletedId === designerWorkflowId) {
        workflowRevisionRef.current = undefined;
        setLastSavedAt(undefined);
        setSavedSnapshot('');
      }
    }
  });
  const [saveAsOpen, setSaveAsOpen] = useState(false);
  const pendingSaveAsRef = useRef<string | undefined>(undefined);
  const importInputRef = useRef<HTMLInputElement>(null);
  const saveRef = useRef(save);
  saveRef.current = save;
  useEffect(() => {
    if (!pendingSaveAsRef.current || pendingSaveAsRef.current !== designerWorkflowId) return;
    pendingSaveAsRef.current = undefined;
    void saveRef.current();
  }, [designerWorkflowId, designerWorkflowName, workflowSnapshot]);
  const guardingSave = saving || workflowChanges.busy;


  // 模板真实图数据只构建一次；目录变化时同步更新预览中的显示名。
  // 模板卡片/预览的派生数据内聚于 TemplateGalleryModal（巨型组件拆分，2026-10-23）。

  // P0-1：每次新的运行/调试结果落地时自动展开底部结果区（首次使用默认收起，结果出现即回位）
  const lastExpandedRunRef = useRef<string | undefined>(undefined);
  useEffect(() => {
    const runId = result?.runId;
    if (!runId || lastExpandedRunRef.current === runId) return;
    lastExpandedRunRef.current = runId;
    setBottomTab('result');
    updateLayout({ bottomCollapsed: false, bottomMaximized: false });
  }, [result?.runId, setBottomTab, updateLayout]);

  useEffect(() => {
    if (markCleanOnNextChange.current) {
      markCleanOnNextChange.current = false;
      setSavedSnapshot(workflowSnapshot);
      return;
    }
    setSavedSnapshot((current) => current ?? workflowSnapshot);
  }, [workflowSnapshot]);

  // 文件菜单的四个动作：内部要读工作流快照、忙碌标志等每帧都会变的值，用 ref 取最新，
  // 让回调保持恒定引用（否则 EditorHeader 的 menus 每次都换，顶栏 memo 恒失效）。
  // guardUnsaved 提前到这里定义：下面的 ref 包装在渲染期立即求值，留在原处会命中 TDZ。
  const guardUnsaved = useCallback((label: string, run: () => void) => { void workflowChanges.request(label, run); }, [workflowChanges]);
  const guardUnsavedRef = useRef(guardUnsaved);
  guardUnsavedRef.current = guardUnsaved;
  const createBlankWorkflowRef = useRef(createBlankWorkflow);
  createBlankWorkflowRef.current = createBlankWorkflow;
  const anyBusyRef = useRef(anyBusy);
  anyBusyRef.current = anyBusy;
  const savingRef = useRef(saving);
  savingRef.current = saving;
  const workflowPayloadRef = useRef(workflowPayload);
  workflowPayloadRef.current = workflowPayload;

  // 首次检测练习：入口、重置、退出与断线动作都限定在练习副本内；不自动保存、不发布。
  const openPractice = useCallback(() => {
    const enter = () => {
      applyDemo('linear');
      setDesignerWorkflowId(PRACTICE_WORKFLOW_ID);
      setDesignerWorkflowName(text('VisionStudio · 练习：线性检测', 'VisionStudio · Practice: linear inspection'));
      clearDraft(PRACTICE_DRAFT_STORAGE_KEY);
      practice.start(PRACTICE_WORKFLOW_ID);
      closeOnboarding();
      setBottomTab('result');
      updateLayout({ bottomCollapsed: false, bottomMaximized: false });
      void messageApi.info(text('已进入练习：只改本次副本，不会保存到后端。', 'Practice started. Only this copy changes; nothing is saved to the server.'));
    };
    // 未动过的默认线性示例直接进入练习：目录 hydrate 会让 demo 显示"未保存"，但那不是用户修改。
    if (designerWorkflowId === 'demo-linear' && demoKey === 'linear' && !history.canUndo) enter();
    else guardUnsavedRef.current(text('进入练习', 'Enter practice'), enter);
  }, [applyDemo, closeOnboarding, demoKey, designerWorkflowId, history, messageApi, practice, setBottomTab, text, updateLayout]);
  const resetPractice = useCallback(() => {
    applyDemo('linear');
    setDesignerWorkflowId(PRACTICE_WORKFLOW_ID);
    setDesignerWorkflowName(text('VisionStudio · 练习：线性检测', 'VisionStudio · Practice: linear inspection'));
    clearDraft(PRACTICE_DRAFT_STORAGE_KEY);
    practice.reset();
    setBottomTab('result');
    updateLayout({ bottomCollapsed: false, bottomMaximized: false });
  }, [applyDemo, practice, setBottomTab, text, updateLayout]);
  const exitPractice = useCallback(() => {
    practice.exit();
    clearDraft(PRACTICE_DRAFT_STORAGE_KEY);
    // 退出即恢复线性示例：练习内容不写入正式文档，也不会残留到主草稿键。
    applyDemo('linear');
    void messageApi.info(text('已退出练习；画布恢复为线性示例。', 'Practice exited. The canvas is back to the linear sample.'));
  }, [applyDemo, messageApi, practice, text]);
  const breakPracticeEdge = useCallback(() => {
    pushHistory(text('练习：断开图像线', 'Practice: break image line'));
    setEdges((current) => current.filter((edge) => !(edge.source === 'source-1' && edge.target === PRACTICE_THRESHOLD_NODE_ID
      && edge.sourceHandle === 'image' && edge.targetHandle === 'image')));
    setHighlightedEdgeId(undefined);
    void messageApi.info(text('已断开「合成图 → 阈值」的图像线，控制线仍在。点击「重新校验」查看问题。',
      'The image line is removed while the control line remains. Validate to see the issue.'));
  }, [messageApi, pushHistory, setEdges, text]);
  const locatePracticeInput = useCallback(() => {
    openNodeConfiguration(PRACTICE_THRESHOLD_NODE_ID, 'details', undefined, 'image');
  }, [openNodeConfiguration]);
  const applyQuickTemplate = useCallback((key: DemoKey) => {
    guardUnsavedRef.current(text('应用示例模板', 'Apply template'), () => applyDemo(key));
  }, [applyDemo, text]);
  const practiceRun = useCallback(() => {
    if (anyBusy || debugSession) return;
    void run();
  }, [anyBusy, debugSession, run]);
  const practiceSteps = practiceStepDone(practice.session);

  const newBlankWorkflow = useCallback(() => guardUnsavedRef.current('新建空白流程', () => {
    createBlankWorkflowRef.current();
    void messageApi.success('已新建空白流程');
  }), [messageApi]);
  const triggerImportJson = useCallback(() => {
    if (anyBusyRef.current) return;
    importInputRef.current?.click();
  }, []);
  const handleImportJsonFile = async (event: React.ChangeEvent<HTMLInputElement>) => {
    const file = event.target.files?.[0];
    event.target.value = '';
    if (!file) return;
    try {
      const raw = await file.text();
      const parsed = parseWorkflowImportJson(raw);
      if (!parsed.workflow) {
        void messageApi.error(parsed.error ?? '导入工作流失败');
        return;
      }
      const imported = parsed.workflow;
      guardUnsaved('导入工作流 JSON', () => {
        restoreWorkflow(imported, { markClean: false });
        void messageApi.success(`已导入工作流「${imported.name}」（尚未保存到后端，Ctrl+S 保存）`);
      });
    } catch {
      void messageApi.error('读取工作流文件失败');
    }
  };
  const exportWorkflowJson = useCallback(() => {
    const payload = workflowPayloadRef.current;
    downloadWorkflowJson(payload);
    void messageApi.success(`已导出 ${payload.id}.json`);
  }, [messageApi]);
  const openSaveAs = useCallback(() => {
    if (savingRef.current || anyBusyRef.current) return;
    setSaveAsOpen(true);
  }, []);
  const confirmSaveAs = useCallback((nextId: string, nextName: string) => {
    setSaveAsOpen(false);
    if (nextId === designerWorkflowId && nextName === designerWorkflowName) {
      void save();
      return;
    }
    documentGenerationRef.current += 1;
    workflowRevisionRef.current = undefined;
    setLastSavedAt(undefined);
    setDesignerWorkflowId(nextId);
    setDesignerWorkflowName(nextName);
    pendingSaveAsRef.current = nextId;
  }, [designerWorkflowId, designerWorkflowName, save, setDesignerWorkflowId, setDesignerWorkflowName, setLastSavedAt, setSaveAsOpen]);

  // 运行前本地预检（2026-12-11）：缺少输入、必填参数等问题不必等后端编译返回。
  // 非阻断：用户可“先修复”定位问题，也可“仍然运行”交给后端做最终裁决。
  // 数据走 ref，保证回调引用稳定——顶栏与快捷键都依赖它，不能随画布拖拽每帧重建。
  const runPrecheckDataRef = useRef({ nodes, edges, catalog });
  runPrecheckDataRef.current = { nodes, edges, catalog };
  const runGateRef = useRef({ busy: false, debug: false });
  runGateRef.current = { busy: anyBusy, debug: Boolean(debugSession) };
  const locateIssueRef = useRef(locateIssue);
  locateIssueRef.current = locateIssue;
  const runWithPrecheck = useCallback(() => {
    if (runGateRef.current.busy || runGateRef.current.debug) return;
    let errors: WorkflowIssue[] = [];
    try {
      const { nodes: currentNodes, edges: currentEdges, catalog: currentCatalog } = runPrecheckDataRef.current;
      // 画布便签/分组不是可执行节点，不能因为它们弹“阻断问题”。
      errors = blockingRunIssues(currentNodes, currentCatalog, currentEdges);
    } catch {
      // 预检自身异常不能阻断运行；后端仍会编译并给出结论。
      errors = [];
    }
    if (errors.length === 0) { void run(); return; }
    Modal.confirm({
      title: text(`运行前发现 ${errors.length} 个阻断问题`, `${errors.length} blocking issue(s) before running`),
      content: <div>
        <p style={{ marginTop: 0 }}>{text('这些来自本地预检；后端仍会再次编译。可以先定位修复，也可以仍然运行。',
          'These come from the local precheck; the backend will compile again. Fix them first or run anyway.')}</p>
        <ul style={{ margin: '6px 0 0', paddingLeft: 18 }}>
          {errors.slice(0, 3).map((issue) => <li key={issue.id}>{issue.message}</li>)}
        </ul>
        {errors.length > 3 && <p style={{ marginBottom: 0 }}>{text(`还有 ${errors.length - 3} 项，可在校验问题面板查看。`,
          `${errors.length - 3} more in the validation issues panel.`)}</p>}
      </div>,
      okText: text('仍然运行', 'Run anyway'),
      cancelText: text('先修复', 'Fix first'),
      onOk: () => { void run(); },
      onCancel: () => {
        setBottomTab('issues');
        updateLayout({ bottomCollapsed: false });
        locateIssueRef.current(errors[0]);
      }
    });
  }, [run, setBottomTab, updateLayout, text]);

  // 命令面板（Ctrl/Cmd+K，2026-10-25）：把散在顶栏菜单、工具箱和按钮上的入口收成一个键盘入口。
  const paletteTargets = useMemo<PaletteCommand[]>(() => buildPaletteTargets(focusMode, lang), [focusMode, lang]);
  const runCommand = useCallback((key: string) => runPaletteCommand(key, {
    ...openers, run: runWithPrecheck, validate, save,
    newBlank: newBlankWorkflow, saveAs: openSaveAs, importJson: triggerImportJson, exportJson: exportWorkflowJson,
    autoLayout: graph.autoLayout,
    focusMode,
    fitView: () => void fitView({ padding: CANVAS_FIT_PADDING, duration: 180 }),
    toggleFocusMode, toggleTheme, toggleLang,
    setEditorPersona, setReadOnlyRun, requestBatchReplace, readOnlyRun
  }), [openers, runWithPrecheck, validate, save, newBlankWorkflow, openSaveAs, triggerImportJson, exportWorkflowJson,
    graph.autoLayout, focusMode, fitView, toggleFocusMode, toggleTheme, toggleLang,
    setEditorPersona, setReadOnlyRun, requestBatchReplace, readOnlyRun]);
  // 顶栏二级入口：高频动作（校验 / 保存 / 运行）常驻，其余按领域归入四个下拉菜单。
  // 动作名带上目标节点，让用户始终清楚“当前操作作用于谁”。
  const selectedLabel = selectedId ? (nodeLabels[selectedId] ?? selectedId) : '';
  const targetSuffix = selectedLabel ? `${lang === 'en' ? ': ' : '：'}${selectedLabel}` : '';
  const selectedTypeKey = String(selectedNode?.data.typeKey ?? '');
  // 六组菜单全部 memo：它们既是 EditorHeader 的 menus prop，构造本身也是纯函数开销。
  // 输入都取自稳定值（含 selectedTypeKey 这种标量替代整对象），拖拽画布时不再重建。
  const fileMenuItems = useMemo(() => buildFileMenuItems({
    newBlank: newBlankWorkflow, saveAs: openSaveAs, importJson: triggerImportJson, exportJson: exportWorkflowJson
  }, lang), [newBlankWorkflow, openSaveAs, triggerImportJson, exportWorkflowJson, lang]);
  const debugMenuItems = useMemo(() => buildDebugMenuItems({
    debugSession, statusText: debugStatus.text, anyBusy, selectedId, selectedTypeKey, targetSuffix,
    allowSideEffects, hasSideEffectNodes, hasModuleCalls, breakpointCount: breakpoints.length, compileBusy, lang
  }, {
    toggleBreakpoint: graph.toggleBreakpoint, continueDebugSession, runSelectedNodeInSession, endDebugSession,
    runNode, runFromHere, setAllowSideEffects, startDebugSession, inspectDsl
  }), [debugSession, debugStatus.text, anyBusy, selectedId, selectedTypeKey, targetSuffix, allowSideEffects,
    hasSideEffectNodes, hasModuleCalls, breakpoints.length, compileBusy, graph, continueDebugSession,
    runSelectedNodeInSession, endDebugSession, runNode, runFromHere, setAllowSideEffects, startDebugSession, inspectDsl, lang]);
  const contextNode = nodeContextMenu ? nodes.find((node) => node.id === nodeContextMenu.nodeId) : undefined;
  const contextNodeLabel = contextNode ? (nodeLabels[contextNode.id] ?? contextNode.id) : '';
  const contextTargetSuffix = contextNodeLabel ? `${lang === 'en' ? ': ' : '：'}${contextNodeLabel}` : '';
  const nodeContextMenuItems = nodeContextMenu && buildNodeContextMenuItems(
    { contextNode, contextTargetSuffix, anyBusy, debugSession, nodeContextMenu, lang, editsLocked: canvasLocked },
    { openNodeConfiguration, requestRenameNode, runNode, runFromHere, toggleBreakpoint: graph.toggleBreakpoint, copySelection: graph.copySelection, deleteElements: graph.deleteElements }
  );
  const deviceMenuItems = useMemo(() => buildDeviceMenuItems(openers, lang), [openers, lang]);
  const productionMenuItems = useMemo(() => buildProductionMenuItems(openers, lang), [openers, lang]);
  const loadedPluginCount = plugins.filter((p) => p?.loaded).length;
  const toolMenuItems = useMemo(() => buildToolMenuItems({
    catalogSource, catalogCount: catalog.length, catalogSchemaVersion, loadedPluginCount,
    history, themeMode, undo, redo, toggleTheme, openWorkflowPicker, reopenOnboarding,
    onboardingProgress: { completed: onboardingCompleted, total: 5 }
  }, openers, lang), [catalogSource, catalog.length, catalogSchemaVersion, loadedPluginCount,
    history, themeMode, undo, redo, toggleTheme, openWorkflowPicker, reopenOnboarding, onboardingCompleted, openers, lang]);
  const moreMenu = useMemo(() => buildMoreMenu(
    {
      showTemplates, openWorkflowPicker, newBlank: newBlankWorkflow, saveAs: openSaveAs,
      importJson: triggerImportJson, exportJson: exportWorkflowJson, applyLayoutPreset, layoutPreset: layout.preset
    },
    debugMenuItems, deviceMenuItems, productionMenuItems, toolMenuItems, lang
  ), [showTemplates, openWorkflowPicker, newBlankWorkflow, openSaveAs, triggerImportJson, exportWorkflowJson,
    applyLayoutPreset, layout.preset, debugMenuItems, deviceMenuItems, productionMenuItems, toolMenuItems, lang]);


  // Ctrl/Cmd+K 是全局入口：面板打开、输入框聚焦时也要能用，所以不放进画布快捷键（那里会被 overlayOpen 挡住）。
  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (!(event.ctrlKey || event.metaKey) || event.altKey) return;
      if (event.key.toLowerCase() !== 'k') return;
      event.preventDefault();
      setCommandOpen((open) => !open);
    };
    window.addEventListener('keydown', onKeyDown, true);
    return () => window.removeEventListener('keydown', onKeyDown, true);
  }, [setCommandOpen]);

  // 切换示例 / 加载会整块替换流程图，存在未保存修改时先让用户选择（定义已上移到菜单回调之前）。


  // 结果应用（applyResult）、运行/调试执行（run / runNode / runFromHere / 调试会话）
  // 与图像资产加载已迁至独立模块 useRunController / useRunImages；本组件只保留装配与输入派生。





  // 快捷键处理器见 ./useEditorShortcuts（巨型组件拆分，2026-10-23）：
  // Ctrl/Cmd+S 保存、Ctrl/Cmd+F 查找、Ctrl/Cmd+Z 撤销、Ctrl/Cmd+Shift+Z（或 Ctrl+Y）重做、
  // Ctrl/Cmd+C / V 复制粘贴选中集合、Delete/Backspace 删除选中的节点或连线。
  //
  // 2026-10-25：任一功能面板/弹窗打开时，画布快捷键整体让位——此前在追溯/配方面板里按 Delete
  // 会删掉画布上选中的节点。打开状态在这里显式汇总：antd 关闭弹窗后 DOM 仍残留，
  // 用 document.querySelector 判断会让快捷键在第一次打开过面板之后永久失效。
  // 连线后弹出的"添加兼容节点"浮层也算遮罩：它是手写 dialog，没有 antd Modal 的焦点管理，
  // 若不算进 overlayOpen，画布快捷键（Delete/方向键）会穿透到背后的节点。
  const overlayOpen = Boolean(pendingGuard || templateOpen || saveAsOpen || imagePreviewOpen || workflowPickerOpen || renameTarget || anyOpen || connectionPicker);
  const openShortcuts = useCallback(() => setShortcutsOpen(true), [setShortcutsOpen]);
  useEditorShortcuts({
    nodeConfigurationId, overlayOpen, save, openShortcuts, undo, redo, copySelection: graph.copySelection,
    requestRenameNode, debugSessionActive: Boolean(debugSession), debugBusy,
    continueDebugSession, runSelectedNodeInSession, endDebugSession,
    selectAllNodes: graph.selectAllNodes, duplicateSelection: graph.duplicateSelection,
    fitView: () => void fitView({ padding: CANVAS_FIT_PADDING, duration: 180 }),
    runWorkflow: runWithPrecheck,
    deleteElements: graph.deleteElements, pushHistory,
    setNodes, setEdges, setSelectedId, messageApi, nodes, selectedNodeIds, selectedEdgeIds,
    searchInputRef, clipboardRef, pasteIndexRef, editsLocked: canvasLocked
  });

  useWorkflowDraft({
    snapshot: workflowSnapshot, demoKey, dirty, recoveryPending: Boolean(draftNotice),
    storageKey: practice.active ? PRACTICE_DRAFT_STORAGE_KEY : undefined,
    onFailure: () => { void messageApi.warning('本地草稿保存失败（浏览器存储已满或被禁用），无法热恢复；请尽快 Ctrl+S 保存到后端'); },
  });

  const restoreDraft = () => guardUnsaved('恢复本地草稿', () => {
    const notice = draftNotice;
    if (!notice) return;
    try {
      restoreWorkflow({
        ...notice.payload,
        id: notice.workflowId || notice.payload.id,
        name: notice.workflowName || notice.payload.name,
      }, { markClean: false });
      if (notice.demoKey && notice.demoKey in demos) setDemoKey(notice.demoKey as DemoKey);
      setDraftNotice(undefined);
      messageApi.success('已恢复本地草稿（尚未保存到后端，Ctrl+S 保存）');
    } catch {
      clearDraft();
      setDraftNotice(undefined);
      messageApi.error('本地草稿数据无效，已丢弃');
    }
  });

  const discardDraft = () => {
    clearDraft();
    setDraftNotice(undefined);
    messageApi.info('已丢弃本地草稿');
  };



  // 画布状态按域拆成 4 组（2026-11-25）：此前是 67 个平铺 props 一次性传下去。
  // 分组依据是刷新频率——图数据/选择态高频，布局/运行结果低频。
  const editorGraph: EditorGraphValue = {
    nodes, edges, displayEdges, isValidConnection: graph.isValidConnection,
    handleNodesChange: graph.handleNodesChange, handleEdgesChange: graph.handleEdgesChange,
    onConnect: graph.onConnect, onReconnect: graph.onReconnect, onReconnectStart: graph.onReconnectStart,
    onReconnectEnd: graph.onReconnectEnd, onConnectEnd: graph.onConnectEnd,
    setDragging, pushHistory, history, historyVersion, undo, redo,
    addNode: graph.addNode, deleteElements: graph.deleteElements, updateNodeParameter: graph.updateNodeParameter,
    updateNodeParameters: graph.updateNodeParameters,
    updateCanvasAnnotation: graph.updateCanvasAnnotation, addCanvasNote: graph.addCanvasNote, createGroup: graph.createGroup,
    alignSelection: graph.alignSelection, autoLayout: graph.autoLayout, replaceNodes: graph.replaceNodes,
    fitView, flowAreaRef, onDrop: graph.onDrop, cancelLongPress, longPressRef,
    catalog, recentNodeTypes, nodeLabels
  };

  const editorSelection: EditorSelectionValue = {
    selectedNodeLabel: selectedNode ? String(selectedNode.data.label ?? selectedNode.id) : undefined,
    selectedNodeConfigurable: Boolean(selectedNode && !isCanvasAnnotation(selectedNode)),
    selectedId, setSelectedId, selectedNodeIds, selectedEdgeIds,
    openNodeConfiguration, focusNode: graph.focusNode,
    searchInputRef, searchQuery, setSearchQuery, searchOpen, setSearchOpen, searchMatches,
    connectionPicker, setConnectionPicker, connectionPickerRef,
    nodeContextMenu, setNodeContextMenu, nodeContextMenuItems, openNodeMenuAt
  };

  const editorLayout: EditorLayoutValue = {
    layout, applyLayoutPreset, focusMode, toggleFocusMode, exitFocusMode,
    compactNodes, setCompactNodes, imagePreviewOpen, setImagePreviewOpen, themeMode, locale,
    editorPersona, readOnlyRun, canvasLocked, batchReplaceTick
  };

  const editorRun: EditorRunValue = {
    result, resultStale, running, debugBusy, anyBusy,
    debugSession, onContinueDebugSession: continueDebugSession,
    onRunSelectedNodeInSession: runSelectedNodeInSession, onEndDebugSession: endDebugSession,
    draftNotice, restoreDraft, discardDraft, showTemplates, openWorkflowPicker, importWorkflowJson: triggerImportJson, designerWorkflowId,
    onApplyQuickTemplate: applyQuickTemplate,
    onboarding: {
      open: onboardingOpen,
      progress: onboardingProgress,
      onClose: closeOnboarding,
      onOpenTemplates: showTemplates,
      onOpenCameras: () => setCamerasOpen(true),
      onOpenCommand: () => setCommandOpen(true),
      onOpenValidation: () => setValidationOpen(true),
      onOpenJobs: () => setJobsOpen(true),
      onStartPractice: openPractice,
    },
    practice: practice.session ? {
      open: true,
      stage: practice.session.stage,
      steps: practiceSteps,
      running,
      threshold: practiceThreshold,
      resultCount: readPracticeBlobCount(result),
      resultStale,
      hasResult: Boolean(result),
      issueCount: validationIssues.length,
      sawLowCount: practice.session.sawLowCount,
      onRun: practiceRun,
      onOpenThreshold: () => openNodeConfiguration(PRACTICE_THRESHOLD_NODE_ID, 'parameters', 'threshold'),
      onBreakEdge: breakPracticeEdge,
      onValidate: () => void validate(),
      onLocateInput: locatePracticeInput,
      onViewNode: (nodeId, tab) => openNodeConfiguration(nodeId, tab),
      onReset: resetPractice,
      onExit: exitPractice,
    } : undefined
  };
  const providerValues = useEditorProviderValues({ graph: editorGraph, selection: editorSelection, layout: editorLayout, run: editorRun });

  const onLocateParameter = useCallback((nodeId: string, parameter: string) => {
    graph.focusNode(nodeId);
    openNodeConfiguration(nodeId, 'parameters', parameter);
  }, [graph, openNodeConfiguration]);

  // 浮层装配对象 memo 化：EditorOverlays 的 memo 依赖它整体恒定。
  // nodes 用 snapshotSource.nodes（拖拽期间冻结）：否则每帧变化的节点数组会让这块 memo 恒失效。
  const overlays: EditorOverlaysProps = useMemo(() => ({
    compiledDsl, closeDsl, workflowChanges, pendingGuard, changeSummary, guardingSave, commandOpen, setCommandOpen, catalog,
    nodes: overlayNodes, onLocateNode: graph.focusNode, onLocateParameter,
    paletteTargets, runPaletteCommand: runCommand, addNode: graph.addNode, templateOpen, setTemplateOpen,
    demoKey, guardUnsaved, applyDemo, newBlankWorkflow, importWorkflowJson: triggerImportJson, openWorkflowPicker, workflowPickerOpen, setWorkflowPickerOpen,
    savedWorkflows, workflowListLoading, workflowListError, workflowToLoad, setWorkflowToLoad,
    loadSelectedSavedWorkflow, loadSavedWorkflowById, deleteSavedWorkflow, workflowDeletingId, workflowImport,
    saveAsOpen, setSaveAsOpen, designerWorkflowId, designerWorkflowName, saveBusy: saving, onConfirmSaveAs: confirmSaveAs,
    shortcutsOpen, setShortcutsOpen, renameTarget, renameDraft, setRenameDraft,
    onConfirmRenameNode: confirmRenameNode, onCancelRenameNode: cancelRenameNode
  }), [compiledDsl, closeDsl, workflowChanges, pendingGuard, changeSummary, guardingSave, commandOpen, setCommandOpen, catalog,
    overlayNodes, graph.focusNode, onLocateParameter, paletteTargets, runCommand, graph.addNode, templateOpen, setTemplateOpen,
    demoKey, guardUnsaved, applyDemo, newBlankWorkflow, triggerImportJson, openWorkflowPicker, workflowPickerOpen, setWorkflowPickerOpen,
    savedWorkflows, workflowListLoading, workflowListError, workflowToLoad, setWorkflowToLoad,
    loadSelectedSavedWorkflow, loadSavedWorkflowById, deleteSavedWorkflow, workflowDeletingId, workflowImport,
    saveAsOpen, setSaveAsOpen, designerWorkflowId, designerWorkflowName, saving, confirmSaveAs,
    shortcutsOpen, setShortcutsOpen, renameTarget, renameDraft, setRenameDraft,
    confirmRenameNode, cancelRenameNode]);

  // 底部停靠区的两个内联回调提到外面：它们是 EditorBottomDock 的 prop，
  // 每次渲染新建箭头函数会让 memo 恒定失效（拖拽期整块结果区重渲染）。
  const onPreviewBottomHeight = useCallback((value: number) => previewVar('--vs-bottom-height', `${value}px`), [previewVar]);
  const onOpenTrace = useCallback((runId: string) => { setTraceRunId(runId); setTracesOpen(true); }, [setTraceRunId, setTracesOpen]);
  const openCommand = useCallback(() => setCommandOpen(true), [setCommandOpen]);

  // 顶栏的分组 props 全部 memo 化：其中每一项都是 EditorHeader 的 memo 比较依据，
  // 任何一个每次新建都会让整块顶栏（含 6 组菜单构造结果）跟着重渲染。
  const headerMenus = useMemo(
    () => ({ file: fileMenuItems, debug: debugMenuItems, device: deviceMenuItems, production: productionMenuItems, tools: toolMenuItems, more: moreMenu }),
    [fileMenuItems, debugMenuItems, deviceMenuItems, productionMenuItems, toolMenuItems, moreMenu]);
  const headerTemplates = useMemo(() => ({ show: showTemplates, openSaved: openWorkflowPicker }), [showTemplates, openWorkflowPicker]);
  const headerDebug = useMemo(() => ({ inSession: Boolean(debugSession), statusText: debugStatus.text }), [debugSession, debugStatus.text]);
  const headerRun = useMemo(
    () => ({ running, debugBusy, onRun: runWithPrecheck, onAbort: abortRun, startedAt: runStartedAt, progress: runProgress }),
    [running, debugBusy, runWithPrecheck, abortRun, runStartedAt, runProgress]);
  const headerWorkflow = useMemo(
    () => ({ name: designerWorkflowName, id: designerWorkflowId, onRename: setDesignerWorkflowName, dirty, lastSavedAt }),
    [designerWorkflowName, designerWorkflowId, setDesignerWorkflowName, dirty, lastSavedAt]);
  const headerValidation = useMemo(
    () => ({ status: validationState.status, summary: validationState.summary, needsRevalidate, issueCount: validationIssues.length, busy: validationBusy, onValidate: validate }),
    [validationState.status, validationState.summary, needsRevalidate, validationIssues.length, validationBusy, validate]);
  const headerSave = useMemo(() => ({ busy: saving, onSave: save }), [saving, save]);
  const headerScale = useMemo(() => ({
    persona: editorPersona, readOnly: readOnlyRun, setPersona: setEditorPersona, setReadOnly: setReadOnlyRun
  }), [editorPersona, readOnlyRun, setEditorPersona, setReadOnlyRun]);

  // 面板装配对象 memo 化：EditorPanels 的 memo 依赖它整体恒定。
  // workflowPayload 用 snapshotSource（拖拽期间冻结的文档快照）——面板不需要拖拽中的实时坐标，
  // 否则每帧变化的 payload 会让这块 memo 恒失效。
  const panels: EditorPanelsProps = useMemo(() => ({
    camerasOpen, setCamerasOpen, cameraInitialTab, robotsOpen, setRobotsOpen, devicesOpen, setDevicesOpen,
    framesOpen, setFramesOpen, calibrationOpen, setCalibrationOpen, selectedTypeKey, applyCalibrationParameters: graph.applyCalibrationParameters,
    jobsOpen, setJobsOpen, workflowPayload: snapshotSource, prepareWorkflowChange: workflowChanges.prepare, applyResult,
    tracesOpen, setTracesOpen, traceRunId, setTraceRunId, onSelectNode: graph.focusNode, modelPackagesOpen, setModelPackagesOpen,
    modelAssetsOpen, setModelAssetsOpen, validationOpen, setValidationOpen, validationWorkflow, validationRecipeTarget,
    onOpenValidation: openValidation, onCloseValidation: closeValidation, onOpenTrace, tuningOpen, setTuningOpen,
    aiOpen, setAiOpen,
    catalog, selectedId, messageApi, modulesOpen, setModulesOpen, insertModule, upgradeSelectedModule,
    productionOpen, setProductionOpen, productionInitialJobId, productionInitialView, onOpenProduction: openProductionForRecipe,
    onCloseProduction: closeProduction, spcOpen, setSpcOpen, diagnosticsOpen, setDiagnosticsOpen, storageOpen, setStorageOpen, securityOpen, setSecurityOpen, aboutOpen, setAboutOpen,
    hardwareProvenanceOpen, setHardwareProvenanceOpen, pluginsOpen, setPluginsOpen, refreshCatalog
  }), [
    camerasOpen, setCamerasOpen, cameraInitialTab, robotsOpen, setRobotsOpen, devicesOpen, setDevicesOpen,
    framesOpen, setFramesOpen, calibrationOpen, setCalibrationOpen, selectedTypeKey, graph.applyCalibrationParameters,
    jobsOpen, setJobsOpen, snapshotSource, workflowChanges.prepare, applyResult,
    tracesOpen, setTracesOpen, traceRunId, setTraceRunId, graph.focusNode, modelPackagesOpen, setModelPackagesOpen,
    modelAssetsOpen, setModelAssetsOpen, validationOpen, setValidationOpen, validationWorkflow, validationRecipeTarget,
    openValidation, closeValidation, onOpenTrace, tuningOpen, setTuningOpen, aiOpen, setAiOpen,
    catalog, selectedId, messageApi, modulesOpen, setModulesOpen, insertModule, upgradeSelectedModule,
    productionOpen, setProductionOpen, productionInitialJobId, productionInitialView, openProductionForRecipe,
    closeProduction, spcOpen, setSpcOpen, diagnosticsOpen, setDiagnosticsOpen, storageOpen, setStorageOpen, securityOpen, setSecurityOpen, aboutOpen, setAboutOpen,
    hardwareProvenanceOpen, setHardwareProvenanceOpen, pluginsOpen, setPluginsOpen, refreshCatalog
  ]);

  return (
    <div
      className="app-shell"
      ref={shellRef}
      style={{
        '--vs-header-height': `${HEADER_HEIGHT}px`,
        '--vs-left-width': `${shownLeft}px`,
        '--vs-bottom-height': `${shownBottom}px`
      } as CSSProperties}
    >
      {contextHolder}{modalContextHolder}
      {/* 画布键盘/运行状态播报：React Flow 自带节点移动播报，这里补运行与校验结论。 */}
      <div role="status" aria-live="polite" aria-atomic="true" style={{
        position: 'absolute', width: 1, height: 1, padding: 0, margin: -1, overflow: 'hidden',
        clip: 'rect(0, 0, 0, 0)', whiteSpace: 'nowrap', border: 0
      }}>{liveStatus}</div>
      <input
        ref={importInputRef}
        type="file"
        accept=".json,application/json"
        aria-label="导入工作流 JSON 文件"
        style={{ display: 'none' }}
        onChange={(event) => void handleImportJsonFile(event)}
      />
      <EditorHeader
        menus={headerMenus}
        layoutPreset={layout.preset}
        onApplyLayoutPreset={applyLayoutPreset}
        onOpenCommand={openCommand}
        onOpenShortcuts={openShortcuts}
        templates={headerTemplates}
        debug={headerDebug}
        run={headerRun}
        workflow={headerWorkflow}
        validation={headerValidation}
        catalogError={catalogError}
        save={headerSave}
        scale={headerScale}
      />
      {versionNotice.previousVersion && <div className="version-notice" role="status">
        <span>{text(`应用已从 V${versionNotice.previousVersion} 升级到 V${APP_VERSION}；界面和帮助已更新。`,
          `App upgraded from V${versionNotice.previousVersion} to V${APP_VERSION}; UI and help were updated.`)}</span>
        <Button size="small" type="link" onClick={() => { setShortcutsOpen(true); versionNotice.dismiss(); }}>
          {text('查看帮助', 'View help')}
        </Button>
        <Button size="small" type="text" onClick={versionNotice.dismiss}>{text('知道了', 'Dismiss')}</Button>
      </div>}

      <main className="workspace">
        <aside className="left-panel"><Toolbox catalog={catalog} recentTypes={recentNodeTypes} persona={editorPersona} readOnly={canvasLocked} onAddNode={(type, _port, preset) => graph.addNode(type, undefined, undefined, preset)} /></aside>
        <SplitHandle
          axis="x"
          label="调整工具箱宽度"
          value={layout.left}
          min={LAYOUT_LIMITS.left.min}
          max={leftMax}
          collapsed={layout.leftCollapsed}
          collapseGlyph="‹"
          expandGlyph="›"
          preview={(value) => previewVar('--vs-left-width', `${value}px`)}
          commit={(value) => updateLayout({ left: value, leftCollapsed: false, preset: 'custom' })}
          reset={() => updateLayout({ left: presetSizes.left, leftCollapsed: false })}
          onToggleCollapse={() => updateLayout({ leftCollapsed: !layout.leftCollapsed })}
        />

        <EditorProviders {...providerValues}>
          <EditorCanvasArea />
        </EditorProviders>
      </main>

      {nodeConfigurationId && configurationNode && configurationCatalog && (
        <Suspense fallback={null}>
          <NodeConfigurationDialog key={nodeConfigurationId} initialTab={configurationTab} open focusParameter={configurationFocus} focusPort={configurationFocusPort}
            node={configurationNode} catalogItem={configurationCatalog} catalogItems={catalog} nodes={nodes} edges={edges} disabled={anyBusy || canvasLocked}
            result={result} resultReceivedAt={resultReceivedAt} resultStale={resultStale}
            onClose={() => setNodeConfigurationId(undefined)} onRequestRename={requestRenameNode} onApply={applyNodeParameters}
            onApplyToNodes={applyParametersToNodes}
            onOpenResourcePanel={(kind) => {
              if (kind === 'camera' || kind === 'media') {
                setCameraInitialTab(kind === 'media' ? 'media' : 'acquisition');
                setCamerasOpen(true);
              }
              else if (kind === 'device') setDevicesOpen(true);
              else setRobotsOpen(true);
            }}
            onConnectCropRoi={(sourceNodeId, targetNodeId) => graph.onConnect({
              source: sourceNodeId, sourceHandle: 'croppedRoi', target: targetNodeId, targetHandle: 'roi'
            })}
            onPreview={(parameters) => previewNode(nodeConfigurationId, parameters)} previewBlockedReason={configurationPreviewBlockedReason} />
        </Suspense>
      )}

      <EditorBottomDock
        layout={layout}
        updateLayout={updateLayout}
        bottomMax={bottomMax}
        presetBottom={presetSizes.bottom}
        shownBottomBase={shownBottomBase}
        bottomTab={bottomTab}
        onBottomTabChange={setBottomTab}
        onPreviewHeight={onPreviewBottomHeight}
        validationIssues={validationIssues}
        locateIssue={locateIssue}
        repairIssue={repairIssue}
        result={result}
        resultStale={resultStale}
        focusNode={graph.focusNode}
        onOpenTrace={onOpenTrace}
        nodeLabels={nodeLabels}
        nodeTypeLabels={nodeTypeLabels}
      />

      <EditorOverlays {...overlays} />
      <EditorPanels {...panels} />
    </div>
  );
}

export default function EditorShell() {
  return <ReactFlowProvider><Editor /></ReactFlowProvider>;
}
