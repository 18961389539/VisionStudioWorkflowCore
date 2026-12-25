/**
 * 编辑器外壳动作（巨型组件拆分）：练习会话、文件导入/导出/另存为、运行前预检、
 * 命令面板与顶栏/右键菜单装配。
 * 逐行搬运自 EditorShell；ref 镜像、回调依赖与菜单元数据保持不变。
 */
import { useCallback, useEffect, useMemo, useRef, useState, type ChangeEvent, type Dispatch, type SetStateAction } from 'react';
import type { Edge, FitViewOptions, Node } from '@xyflow/react';
import { message, Modal } from 'antd';
import type { DemoKey } from '../demos';
import { PRACTICE_THRESHOLD_NODE_ID, PRACTICE_WORKFLOW_ID, practiceStepDone } from '../editor/practice';
import { PRACTICE_DRAFT_STORAGE_KEY } from '../editor/draft';
import type { GraphHistory } from '../editor/history';
import type { LayoutPreset, LayoutState } from '../editor/layout';
import type { Lang } from '../i18n/lang';
import { CANVAS_FIT_PADDING } from '../editor/appEditorShared';
import {
  buildDebugMenuItems, buildDeviceMenuItems, buildFileMenuItems, buildMoreMenu, buildNodeContextMenuItems,
  buildPaletteTargets, buildProductionMenuItems, buildToolMenuItems, runPaletteCommand, type PanelOpeners
} from '../editor/appEditorMenus';
import { downloadWorkflowJson, parseWorkflowImportJson } from '../domain/workflowDocument';
import { blockingRunIssues, type WorkflowIssue } from '../domain/validation';
import type { DocumentBaseline } from '../domain/documentSync';
import type { NodeCatalogItem, PluginLoadInfo, WorkflowPayload } from '../domain/types';
import type { PaletteCommand } from '../components/CommandPalette';
import type { NodeConfigurationTab } from '../components/NodeConfigurationDialog';
import type { BottomTab, DebugSessionView, useRunController } from './useRunController';
import type { useEditorGraphOperations } from './useEditorGraphOperations';
import type { useWorkflowChanges } from './useWorkflowChanges';
import type { useWorkflowInspection } from './useWorkflowInspection';
import type { PracticeSessionController } from './usePracticeSession';

type MessageApi = ReturnType<typeof message.useMessage>[0];

export type EditorShellActionMessages = {
  newBlankLabel: string;
  newBlankSuccess: string;
  importFailed: string;
  importLabel: string;
  importSuccess: (name: string) => string;
  readFileFailed: string;
  exportSuccess: (id: string) => string;
};

export type EditorShellActionsOptions = {
  text: (zh: string, en: string) => string;
  lang: Lang;
  messageApi: MessageApi;
  messages: EditorShellActionMessages;
  save: () => Promise<boolean>;
  saving: boolean;
  workflowChanges: ReturnType<typeof useWorkflowChanges>;
  designerWorkflowId: string;
  designerWorkflowName: string;
  workflowSnapshot: string;
  workflowPayload: WorkflowPayload;
  createBlankWorkflow: () => void;
  resultRunId?: string;
  setBottomTab: Dispatch<SetStateAction<BottomTab>>;
  updateLayout: (patch: Partial<LayoutState>) => void;
  markCleanOnNextChange: { current: boolean };
  setSavedSnapshot: Dispatch<SetStateAction<string | undefined>>;
  applyDemo: (key: DemoKey) => void;
  setDesignerWorkflowId: (value: string) => void;
  setDesignerWorkflowName: (value: string) => void;
  clearDraft: (storageKey?: string) => void;
  practice: PracticeSessionController;
  closeOnboarding: () => void;
  history: GraphHistory;
  demoKey: DemoKey;
  run: ReturnType<typeof useRunController>['run'];
  anyBusy: boolean;
  debugSession: DebugSessionView | undefined;
  openNodeConfiguration: (nodeId: string, tab?: NodeConfigurationTab, focusParameter?: string, focusPort?: string) => void;
  pushHistory: (label: string, coalesceKey?: string) => void;
  setEdges: Dispatch<SetStateAction<Edge[]>>;
  setHighlightedEdgeId: (value: string | undefined) => void;
  documentGenerationRef: { current: number };
  workflowRevisionRef: { current: DocumentBaseline };
  setLastSavedAt: (value: Date | undefined) => void;
  restoreWorkflow: (workflow: WorkflowPayload, options?: { markClean?: boolean; preserveDocument?: boolean; editLabel?: string }) => void;
  locateIssue: (issue: WorkflowIssue) => void;
  openers: PanelOpeners;
  validate: ReturnType<typeof useWorkflowInspection>['validate'];
  graph: ReturnType<typeof useEditorGraphOperations>;
  edges: Edge[];
  catalog: NodeCatalogItem[];
  focusMode: boolean;
  fitView: (options?: FitViewOptions) => Promise<boolean>;
  toggleFocusMode: () => void;
  toggleTheme: () => void;
  toggleLang: () => void;
  setEditorPersona: (persona: 'engineer' | 'operator') => void;
  setReadOnlyRun: (value: boolean) => void;
  requestBatchReplace: () => void;
  readOnlyRun: boolean;
  debugStatusText: string;
  selectedId: string;
  selectedNode: Node | undefined;
  allowSideEffects: boolean;
  setAllowSideEffects: ReturnType<typeof useRunController>['setAllowSideEffects'];
  breakOnNg: boolean;
  setBreakOnNg: ReturnType<typeof useRunController>['setBreakOnNg'];
  hasSideEffectNodes: boolean;
  hasModuleCalls: boolean;
  breakpoints: string[];
  conditionalBreakpointCount?: number;
  openConditionalBreakpoints?: () => void;
  compileBusy: boolean;
  continueDebugSession: ReturnType<typeof useRunController>['continueDebugSession'];
  runSelectedNodeInSession: ReturnType<typeof useRunController>['runSelectedNodeInSession'];
  endDebugSession: ReturnType<typeof useRunController>['endDebugSession'];
  runNode: ReturnType<typeof useRunController>['runNode'];
  runFromHere: ReturnType<typeof useRunController>['runFromHere'];
  startDebugSession: ReturnType<typeof useRunController>['startDebugSession'];
  inspectDsl: ReturnType<typeof useWorkflowInspection>['inspectDsl'];
  nodeContextMenu?: { x: number; y: number; nodeId: string };
  nodes: Node[];
  nodeLabels: Record<string, string>;
  canvasLocked: boolean;
  requestRenameNode: (nodeId: string) => void;
  catalogSource: 'runtime' | 'fallback';
  catalogLength: number;
  catalogSchemaVersion: number;
  plugins: PluginLoadInfo[];
  themeMode: 'light' | 'dark';
  undo: () => void;
  redo: () => void;
  openWorkflowPicker: () => void;
  reopenOnboarding: () => void;
  onboardingCompleted: number;
  showTemplates: () => void;
  applyLayoutPreset: (preset: LayoutPreset) => void;
  layoutPreset: LayoutState['preset'];
};

export function useEditorShellActions(options: EditorShellActionsOptions) {
  const {
    text, lang, messageApi, messages, save, saving, workflowChanges, designerWorkflowId, designerWorkflowName,
    workflowSnapshot, workflowPayload, createBlankWorkflow, resultRunId, setBottomTab, updateLayout,
    markCleanOnNextChange, setSavedSnapshot, applyDemo, setDesignerWorkflowId, setDesignerWorkflowName, clearDraft,
    practice, closeOnboarding, history, demoKey, run, anyBusy, debugSession, openNodeConfiguration, pushHistory,
    setEdges, setHighlightedEdgeId, documentGenerationRef, workflowRevisionRef, setLastSavedAt, restoreWorkflow,
    locateIssue, openers, validate, graph, edges, catalog, focusMode, fitView, toggleFocusMode, toggleTheme,
    toggleLang, setEditorPersona, setReadOnlyRun, requestBatchReplace, readOnlyRun, debugStatusText, selectedId,
    selectedNode, allowSideEffects, setAllowSideEffects, breakOnNg, setBreakOnNg, hasSideEffectNodes, hasModuleCalls, breakpoints,
    conditionalBreakpointCount, openConditionalBreakpoints, compileBusy,
    continueDebugSession, runSelectedNodeInSession, endDebugSession, runNode, runFromHere, startDebugSession,
    inspectDsl, nodeContextMenu, nodes, nodeLabels, canvasLocked, requestRenameNode, catalogSource, catalogLength,
    catalogSchemaVersion, plugins, themeMode, undo, redo, openWorkflowPicker, reopenOnboarding, onboardingCompleted,
    showTemplates, applyLayoutPreset, layoutPreset
  } = options;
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
    const runId = resultRunId;
    if (!runId || lastExpandedRunRef.current === runId) return;
    lastExpandedRunRef.current = runId;
    setBottomTab('result');
    updateLayout({ bottomCollapsed: false, bottomMaximized: false });
  }, [resultRunId, setBottomTab, updateLayout]);

  useEffect(() => {
    if (markCleanOnNextChange.current) {
      markCleanOnNextChange.current = false;
      setSavedSnapshot(workflowSnapshot);
      return;
    }
    setSavedSnapshot((current) => current ?? workflowSnapshot);
  }, [markCleanOnNextChange, setSavedSnapshot, workflowSnapshot]);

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
  }, [applyDemo, clearDraft, closeOnboarding, demoKey, designerWorkflowId, history, messageApi, practice, setBottomTab,
    setDesignerWorkflowId, setDesignerWorkflowName, text, updateLayout]);
  const resetPractice = useCallback(() => {
    applyDemo('linear');
    setDesignerWorkflowId(PRACTICE_WORKFLOW_ID);
    setDesignerWorkflowName(text('VisionStudio · 练习：线性检测', 'VisionStudio · Practice: linear inspection'));
    clearDraft(PRACTICE_DRAFT_STORAGE_KEY);
    practice.reset();
    setBottomTab('result');
    updateLayout({ bottomCollapsed: false, bottomMaximized: false });
  }, [applyDemo, clearDraft, practice, setBottomTab, setDesignerWorkflowId, setDesignerWorkflowName, text, updateLayout]);
  const exitPractice = useCallback(() => {
    practice.exit();
    clearDraft(PRACTICE_DRAFT_STORAGE_KEY);
    // 退出即恢复线性示例：练习内容不写入正式文档，也不会残留到主草稿键。
    applyDemo('linear');
    void messageApi.info(text('已退出练习；画布恢复为线性示例。', 'Practice exited. The canvas is back to the linear sample.'));
  }, [applyDemo, clearDraft, messageApi, practice, text]);
  const breakPracticeEdge = useCallback(() => {
    pushHistory(text('练习：断开图像线', 'Practice: break image line'));
    setEdges((current) => current.filter((edge) => !(edge.source === 'source-1' && edge.target === PRACTICE_THRESHOLD_NODE_ID
      && edge.sourceHandle === 'image' && edge.targetHandle === 'image')));
    setHighlightedEdgeId(undefined);
    void messageApi.info(text('已断开「合成图 → 阈值」的图像线，控制线仍在。点击「重新校验」查看问题。',
      'The image line is removed while the control line remains. Validate to see the issue.'));
  }, [messageApi, pushHistory, setEdges, setHighlightedEdgeId, text]);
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

  const newBlankWorkflow = useCallback(() => guardUnsavedRef.current(messages.newBlankLabel, () => {
    createBlankWorkflowRef.current();
    void messageApi.success(messages.newBlankSuccess);
  }), [messageApi, messages]);
  const triggerImportJson = useCallback(() => {
    if (anyBusyRef.current) return;
    importInputRef.current?.click();
  }, []);
  const handleImportJsonFile = async (event: ChangeEvent<HTMLInputElement>) => {
    const file = event.target.files?.[0];
    event.target.value = '';
    if (!file) return;
    try {
      const raw = await file.text();
      const parsed = parseWorkflowImportJson(raw);
      if (!parsed.workflow) {
        void messageApi.error(parsed.error ?? messages.importFailed);
        return;
      }
      const imported = parsed.workflow;
      guardUnsaved(messages.importLabel, () => {
        restoreWorkflow(imported, { markClean: false });
        void messageApi.success(messages.importSuccess(imported.name));
      });
    } catch {
      void messageApi.error(messages.readFileFailed);
    }
  };
  const exportWorkflowJson = useCallback(() => {
    const payload = workflowPayloadRef.current;
    downloadWorkflowJson(payload);
    void messageApi.success(messages.exportSuccess(payload.id));
  }, [messageApi, messages]);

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
  }, [designerWorkflowId, designerWorkflowName, documentGenerationRef, save, setDesignerWorkflowId, setDesignerWorkflowName,
    setLastSavedAt, setSaveAsOpen, workflowRevisionRef]);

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
    debugSession, statusText: debugStatusText, anyBusy, selectedId, selectedTypeKey, targetSuffix,
    allowSideEffects, breakOnNg, hasSideEffectNodes, hasModuleCalls, breakpointCount: breakpoints.length,
    conditionalBreakpointCount, compileBusy, lang
  }, {
    toggleBreakpoint: graph.toggleBreakpoint, continueDebugSession, runSelectedNodeInSession, endDebugSession,
    runNode, runFromHere, setAllowSideEffects, setBreakOnNg, openConditionalBreakpoints,
    startDebugSession, inspectDsl
  }), [debugSession, debugStatusText, anyBusy, selectedId, selectedTypeKey, targetSuffix, allowSideEffects, breakOnNg,
    hasSideEffectNodes, hasModuleCalls, breakpoints.length, conditionalBreakpointCount, openConditionalBreakpoints,
    compileBusy, graph, continueDebugSession, runSelectedNodeInSession, endDebugSession, runNode, runFromHere,
    setAllowSideEffects, setBreakOnNg, startDebugSession, inspectDsl, lang]);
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
    catalogSource, catalogCount: catalogLength, catalogSchemaVersion, loadedPluginCount,
    history, themeMode, undo, redo, toggleTheme, openWorkflowPicker, reopenOnboarding,
    onboardingProgress: { completed: onboardingCompleted, total: 5 }
  }, openers, lang), [catalogSource, catalogLength, catalogSchemaVersion, loadedPluginCount,
    history, themeMode, undo, redo, toggleTheme, openWorkflowPicker, reopenOnboarding, onboardingCompleted, openers, lang]);
  const moreMenu = useMemo(() => buildMoreMenu(
    {
      showTemplates, openWorkflowPicker, newBlank: newBlankWorkflow, saveAs: openSaveAs,
      importJson: triggerImportJson, exportJson: exportWorkflowJson, applyLayoutPreset, layoutPreset
    },
    debugMenuItems, deviceMenuItems, productionMenuItems, toolMenuItems, lang
  ), [showTemplates, openWorkflowPicker, newBlankWorkflow, openSaveAs, triggerImportJson, exportWorkflowJson,
    applyLayoutPreset, layoutPreset, debugMenuItems, deviceMenuItems, productionMenuItems, toolMenuItems, lang]);

  return {
    saveAsOpen, setSaveAsOpen, importInputRef, guardingSave, handleImportJsonFile,
    newBlankWorkflow, triggerImportJson, exportWorkflowJson, openSaveAs, confirmSaveAs,
    openPractice, resetPractice, exitPractice, breakPracticeEdge, locatePracticeInput,
    applyQuickTemplate, practiceRun, practiceSteps, runWithPrecheck,
    paletteTargets, runCommand, fileMenuItems, debugMenuItems, deviceMenuItems,
    productionMenuItems, toolMenuItems, moreMenu, nodeContextMenuItems, selectedTypeKey, guardUnsaved
  };
}
