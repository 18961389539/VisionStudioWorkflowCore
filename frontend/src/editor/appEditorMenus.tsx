/**
 * 编辑器顶栏 / 右键菜单 / 命令面板的菜单装配（巨型组件拆分，2026-11-13）。
 *
 * 纯函数：输入当前状态与动作集合，输出 antd MenuProps。菜单项文案、键位、禁用条件
 * 与拆分前逐条一致；不持有 React 状态。
 */
import { Checkbox } from 'antd';
import type { MenuProps } from 'antd';
import type { Node } from '@xyflow/react';
import type { PaletteCommand } from '../components/CommandPalette';
import type { LayoutPreset } from './layout';
import type { NodeConfigurationTab } from '../components/NodeConfigurationDialog';
import type { Lang } from '../i18n/lang';

const txt = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

/** 面板/弹窗开关：菜单项与命令面板共用。 */
export type PanelOpeners = {
  setCalibrationOpen: (value: boolean) => void;
  setTracesOpen: (value: boolean) => void;
  setJobsOpen: (value: boolean) => void;
  setValidationOpen: (value: boolean) => void;
  setTuningOpen: (value: boolean) => void;
  setOpticalTuningOpen?: (value: boolean) => void;
  setFailureAnalysisOpen?: (value: boolean) => void;
  setAcceptanceReportOpen?: (value: boolean) => void;
  setAlgorithmGovernanceOpen?: (value: boolean) => void;
  setAiOpen: (value: boolean) => void;
  setModulesOpen: (value: boolean) => void;
  setCamerasOpen: (value: boolean) => void;
  setRobotsOpen: (value: boolean) => void;
  setDevicesOpen: (value: boolean) => void;
  setProductionOpen: (value: boolean) => void;
  setSpcOpen: (value: boolean) => void;
  setDiagnosticsOpen: (value: boolean) => void;
  setStorageOpen: (value: boolean) => void;
  setSecurityOpen: (value: boolean) => void;
  setPluginsOpen: (value: boolean) => void;
  setModelPackagesOpen: (value: boolean) => void;
  setModelAssetsOpen: (value: boolean) => void;
  setFramesOpen: (value: boolean) => void;
  setHardwareProvenanceOpen: (value: boolean) => void;
  setShortcutsOpen: (value: boolean) => void;
  setAboutOpen: (value: boolean) => void;
};

export type EditorCommands = {
  run: () => void;
  validate: () => void;
  save: () => void;
  newBlank?: () => void;
  saveAs?: () => void;
  importJson?: () => void;
  exportJson?: () => void;
  autoLayout?: () => void;
  fitView: () => void;
  toggleFocusMode: () => void;
  toggleTheme: () => void;
  toggleLang: () => void;
  setEditorPersona?: (persona: 'engineer' | 'operator') => void;
  setReadOnlyRun?: (value: boolean) => void;
  requestBatchReplace?: () => void;
  readOnlyRun?: boolean;
};

export type PaletteContext = PanelOpeners & EditorCommands & { focusMode: boolean };

export function buildPaletteTargets(focusMode: boolean, lang: Lang = 'zh'): PaletteCommand[] {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { key: 'run', title: text('运行流程', 'Run workflow'), group: 'command', hint: 'Ctrl+Shift+Enter', keywords: 'run execute' },
    { key: 'validate', title: text('校验流程', 'Validate workflow'), group: 'command', hint: 'Validate', keywords: 'validate check' },
    { key: 'save', title: text('保存工作流', 'Save workflow'), group: 'command', hint: 'Ctrl+S', keywords: 'save' },
    { key: 'save-as', title: text('另存为新工作流…', 'Save workflow as…'), group: 'command', keywords: 'save as copy duplicate 另存为' },
    { key: 'new-blank', title: text('新建空白流程', 'New blank workflow'), group: 'command', keywords: 'new blank empty 新建 空白' },
    { key: 'import-json', title: text('导入工作流 JSON…', 'Import workflow JSON…'), group: 'command', keywords: 'import json file 导入' },
    { key: 'export-json', title: text('导出工作流 JSON', 'Export workflow JSON'), group: 'command', keywords: 'export json download 导出' },
    { key: 'auto-layout', title: text('自动整理画布布局', 'Auto-layout canvas'), group: 'command', keywords: 'auto layout arrange tidy 整理 排布' },
    { key: 'batch-replace', title: text('批量替换选中节点', 'Replace selected nodes'), group: 'command', keywords: 'replace batch 替换 批量' },
    { key: 'mode-engineer', title: text('切换到工程师模式', 'Switch to engineer mode'), group: 'command', keywords: 'engineer 工程师 编辑' },
    { key: 'mode-operator', title: text('切换到操作员模式', 'Switch to operator mode'), group: 'command', keywords: 'operator 操作员 只读' },
    { key: 'mode-readonly', title: text('切换只读运行', 'Toggle read-only run'), group: 'command', keywords: 'readonly 只读 运行' },
    { key: 'fit', title: text('适应画布', 'Fit view'), group: 'command', hint: 'Ctrl+0', keywords: 'fit zoom 缩放' },
    { key: 'focus', title: focusMode ? text('退出专注画布', 'Exit focus mode') : text('专注画布', 'Focus canvas'), group: 'command', keywords: 'focus fullscreen 专注' },
    { key: 'theme', title: text('切换深浅主题', 'Toggle light/dark theme'), group: 'command', keywords: 'theme dark light 主题' },
    { key: 'lang', title: text('切换界面语言 / Switch language', 'Switch language'), group: 'command', keywords: 'language lang 语言 english' },
    { key: 'shortcuts', title: text('键盘快捷键', 'Keyboard shortcuts'), group: 'command', keywords: 'shortcut keyboard 快捷键 help' },
    { key: 'about', title: text('关于 VisionStudio', 'About VisionStudio'), group: 'command', keywords: 'about version 版本 关于' },
    { key: 'panel:calibration', title: text('标定', 'Calibration'), group: 'panel', keywords: 'calibration' },
    { key: 'panel:traces', title: text('运行追溯', 'Traceability'), group: 'panel', keywords: 'trace' },
    { key: 'panel:jobs', title: text('配方管理', 'Recipes & jobs'), group: 'panel', keywords: 'job recipe' },
    { key: 'panel:validation', title: text('数据集 / 批量验证', 'Dataset validation'), group: 'panel', keywords: 'dataset validation' },
    { key: 'panel:tuning', title: text('参数调优', 'Parameter tuning'), group: 'panel', keywords: 'tuning' },
    { key: 'panel:optical-tuning', title: text('多光源自动调试', 'Optical tuning workspace'), group: 'panel', keywords: 'optical light exposure focus polarization 光学 光源 曝光 对焦 偏振' },
    { key: 'panel:failure-analysis', title: text('检测失败分析中心', 'Failure analysis center'), group: 'panel', keywords: 'failure false positive miss 误检 漏检 分析' },
    { key: 'panel:acceptance-report', title: text('客户验收报告', 'Customer acceptance report'), group: 'panel', keywords: 'acceptance report pdf excel 验收 报告 交付' },
    { key: 'panel:algorithm-governance', title: text('算法治理与版本中心', 'Algorithm governance'), group: 'panel', keywords: 'defect threshold ocr template onnx rollback shadow 3d 阈值 模板 模型 治理' },
    { key: 'panel:ai', title: text('AI 视觉调试助手', 'AI vision debug assistant'), group: 'panel', keywords: 'ai diagnose workflow optimization' },
    { key: 'panel:modules', title: text('可复用模块', 'Reusable modules'), group: 'panel', keywords: 'module' },
    { key: 'panel:cameras', title: text('相机采集', 'Cameras'), group: 'panel', keywords: 'camera' },
    { key: 'panel:robots', title: text('机器人', 'Robots'), group: 'panel', keywords: 'robot' },
    { key: 'panel:devices', title: text('设备运行时', 'Devices / PLC'), group: 'panel', keywords: 'device plc' },
    { key: 'panel:production', title: text('生产运行', 'Production'), group: 'panel', keywords: 'production' },
    { key: 'panel:spc', title: text('SPC 看板', 'SPC dashboard'), group: 'panel', keywords: 'spc control chart 控制图 过程能力' },
    { key: 'panel:diagnostics', title: text('诊断中心', 'Diagnostics'), group: 'panel', keywords: 'diagnostics' },
    { key: 'panel:storage', title: text('存储维护与备份', 'Storage & backups'), group: 'panel', keywords: 'storage backup restore 备份 还原' },
    { key: 'panel:security', title: text('安全与运维管理', 'Security & admin'), group: 'panel', keywords: 'security user token audit 用户 令牌 审计' },
    { key: 'panel:plugins', title: text('插件包管理', 'Plugin packages'), group: 'panel', keywords: 'plugin' },
    { key: 'panel:models', title: text('外部训练包', 'Model packages'), group: 'panel', keywords: 'model package' },
    { key: 'panel:model-assets', title: text('模型资产', 'Model assets'), group: 'panel', keywords: 'model asset shape 资产' },
    { key: 'panel:frames', title: text('坐标系树', 'Coordinate frames'), group: 'panel', keywords: 'frame 坐标' },
    { key: 'panel:provenance', title: text('硬件溯源', 'Hardware provenance'), group: 'panel', keywords: 'provenance' }
  ];
}

export function runPaletteCommand(key: string, context: PaletteContext): void {
  switch (key) {
    case 'run': context.run(); return;
    case 'validate': context.validate(); return;
    case 'save': context.save(); return;
    case 'save-as': context.saveAs?.(); return;
    case 'new-blank': context.newBlank?.(); return;
    case 'import-json': context.importJson?.(); return;
    case 'export-json': context.exportJson?.(); return;
    case 'auto-layout': context.autoLayout?.(); return;
    case 'batch-replace': context.requestBatchReplace?.(); return;
    case 'mode-engineer': context.setEditorPersona?.('engineer'); return;
    case 'mode-operator': context.setEditorPersona?.('operator'); return;
    case 'mode-readonly': context.setReadOnlyRun?.(!context.readOnlyRun); return;
    case 'fit': context.fitView(); return;
    case 'focus': context.toggleFocusMode(); return;
    case 'theme': context.toggleTheme(); return;
    case 'lang': context.toggleLang(); return;
    case 'shortcuts': context.setShortcutsOpen(true); return;
    case 'about': context.setAboutOpen(true); return;
    case 'panel:calibration': context.setCalibrationOpen(true); return;
    case 'panel:traces': context.setTracesOpen(true); return;
    case 'panel:jobs': context.setJobsOpen(true); return;
    case 'panel:validation': context.setValidationOpen(true); return;
    case 'panel:tuning': context.setTuningOpen(true); return;
    case 'panel:optical-tuning': context.setOpticalTuningOpen?.(true); return;
    case 'panel:failure-analysis': context.setFailureAnalysisOpen?.(true); return;
    case 'panel:acceptance-report': context.setAcceptanceReportOpen?.(true); return;
    case 'panel:algorithm-governance': context.setAlgorithmGovernanceOpen?.(true); return;
    case 'panel:ai': context.setAiOpen(true); return;
    case 'panel:modules': context.setModulesOpen(true); return;
    case 'panel:cameras': context.setCamerasOpen(true); return;
    case 'panel:robots': context.setRobotsOpen(true); return;
    case 'panel:devices': context.setDevicesOpen(true); return;
    case 'panel:production': context.setProductionOpen(true); return;
    case 'panel:spc': context.setSpcOpen(true); return;
    case 'panel:diagnostics': context.setDiagnosticsOpen(true); return;
    case 'panel:storage': context.setStorageOpen(true); return;
    case 'panel:security': context.setSecurityOpen(true); return;
    case 'panel:plugins': context.setPluginsOpen(true); return;
    case 'panel:models': context.setModelPackagesOpen(true); return;
    case 'panel:model-assets': context.setModelAssetsOpen(true); return;
    case 'panel:frames': context.setFramesOpen(true); return;
    case 'panel:provenance': context.setHardwareProvenanceOpen(true); return;
    default: return;
  }
}

export type DebugMenuState = {
  debugSession: { status: string } | undefined;
  statusText: string;
  anyBusy: boolean;
  selectedId: string;
  /** 选中节点的类型标识（替代整个 Node 对象：菜单只判断 module.call，传对象会让菜单每帧重建）。 */
  selectedTypeKey: string;
  targetSuffix: string;
  allowSideEffects: boolean;
  breakOnNg: boolean;
  hasSideEffectNodes: boolean;
  hasModuleCalls: boolean;
  breakpointCount: number;
  conditionalBreakpointCount?: number;
  compileBusy: boolean;
  lang?: Lang;
};

export type DebugMenuHandlers = {
  toggleBreakpoint: () => void;
  continueDebugSession: () => void;
  runSelectedNodeInSession: () => void;
  endDebugSession: () => void;
  runNode: () => void;
  runFromHere: () => void;
  setAllowSideEffects: (value: boolean) => void;
  setBreakOnNg: (value: boolean) => void;
  openConditionalBreakpoints?: () => void;
  startDebugSession: () => void;
  inspectDsl: () => void;
};

export function buildDebugMenuItems(state: DebugMenuState, handlers: DebugMenuHandlers): NonNullable<MenuProps['items']> {
  const { debugSession, statusText, anyBusy, selectedId, selectedTypeKey, targetSuffix, allowSideEffects, breakOnNg,
    hasSideEffectNodes, hasModuleCalls, breakpointCount, conditionalBreakpointCount = 0, compileBusy, lang = 'zh' } = state;
  const text = (zh: string, en: string) => txt(lang, zh, en);
  const totalBreakpoints = breakpointCount + conditionalBreakpointCount;
  return [
    ...(debugSession ? [
      { key: 'debug-state', label: text(`当前会话：${statusText}`, `Session: ${statusText}`), disabled: true },
      { key: 'debug-continue', label: text('继续调试', 'Resume debugging'), disabled: anyBusy || debugSession.status !== 'halted', onClick: () => handlers.continueDebugSession() },
      { key: 'debug-cached-node', label: text(`用缓存输入运行节点${targetSuffix}`, `Run node with cached inputs${targetSuffix}`), disabled: anyBusy || debugSession.status === 'faulted' || !selectedId, onClick: () => handlers.runSelectedNodeInSession() },
      { key: 'debug-end', label: text('结束调试会话', 'End debug session'), danger: true, disabled: anyBusy, onClick: () => handlers.endDebugSession() },
      { type: 'divider' as const }
    ] : []),
    { key: 'breakpoint', label: text(`切换断点${targetSuffix}`, `Toggle breakpoint${targetSuffix}`), disabled: !selectedId, onClick: handlers.toggleBreakpoint },
    ...(handlers.openConditionalBreakpoints ? [{
      key: 'conditional-breakpoints',
      label: text(`条件断点${conditionalBreakpointCount ? `（${conditionalBreakpointCount}）` : ''}…`, `Conditional breakpoints${conditionalBreakpointCount ? ` (${conditionalBreakpointCount})` : ''}…`),
      disabled: anyBusy || Boolean(debugSession),
      onClick: handlers.openConditionalBreakpoints
    }] : []),
    { key: 'run-node', label: text(`运行节点${targetSuffix}`, `Run node${targetSuffix}`), disabled: anyBusy || Boolean(debugSession) || !selectedId || selectedTypeKey === 'module.call', onClick: handlers.runNode },
    { key: 'run-from-here', label: text(`从此处运行${targetSuffix}`, `Run from here${targetSuffix}`), disabled: anyBusy || Boolean(debugSession) || !selectedId || selectedTypeKey === 'module.call', onClick: handlers.runFromHere },
    { type: 'divider' },
    ...(hasSideEffectNodes ? [{ key: 'debug-side-effects', label: <Checkbox checked={allowSideEffects} disabled={anyBusy || Boolean(debugSession)} onChange={(event) => handlers.setAllowSideEffects(event.target.checked)}>{text('允许真实设备写入', 'Allow real device writes')}</Checkbox> }] : []),
    { key: 'debug-ng-breakpoint', label: <Checkbox checked={breakOnNg} disabled={anyBusy || Boolean(debugSession)} onChange={(event) => handlers.setBreakOnNg(event.target.checked)}>{text('NG 判定时中断（NG 断点）', 'Break when disposition is NG')}</Checkbox> },
    { key: 'debug-breakpoints', label: text(`开始断点调试${totalBreakpoints ? `（${totalBreakpoints}）` : ''}`, `Start breakpoint debugging${totalBreakpoints ? ` (${totalBreakpoints})` : ''}`), disabled: anyBusy || hasModuleCalls || Boolean(debugSession) || (totalBreakpoints === 0 && !breakOnNg), onClick: () => handlers.startDebugSession() },
    { key: 'core-dsl', label: text('查看核心 DSL', 'Inspect core DSL'), disabled: compileBusy, onClick: handlers.inspectDsl }
  ];
}

export type ContextMenuHandlers = {
  openNodeConfiguration: (nodeId: string, tab?: NodeConfigurationTab) => void;
  requestRenameNode: (nodeId: string) => void;
  runNode: () => void;
  runFromHere: () => void;
  toggleBreakpoint: () => void;
  copySelection: () => boolean;
  deleteElements: (nodeIds: string[], edgeIds: string[], bridge?: boolean) => void;
};

export type ContextMenuState = {
  contextNode: Node | undefined;
  contextTargetSuffix: string;
  anyBusy: boolean;
  debugSession: { status: string } | undefined;
  nodeContextMenu: { nodeId: string } | undefined;
  lang?: Lang;
  editsLocked?: boolean;
};

export function buildNodeContextMenuItems(state: ContextMenuState, handlers: ContextMenuHandlers): NonNullable<MenuProps['items']> {
  const { contextNode, contextTargetSuffix, anyBusy, debugSession, nodeContextMenu, lang = 'zh', editsLocked = false } = state;
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { key: 'configure', label: text(`配置节点${contextTargetSuffix}`, `Configure node${contextTargetSuffix}`), disabled: !contextNode, onClick: () => { if (contextNode) handlers.openNodeConfiguration(contextNode.id); } },
    { key: 'rename', label: text('重命名节点…', 'Rename node…'), disabled: !contextNode || anyBusy || editsLocked,
      onClick: () => { if (contextNode) handlers.requestRenameNode(contextNode.id); } },
    { key: 'view-image', label: text(`查看图像${contextTargetSuffix}`, `View image${contextTargetSuffix}`), disabled: !contextNode, onClick: () => { if (contextNode) handlers.openNodeConfiguration(contextNode.id, 'image'); } },
    { key: 'run-node', label: text(`运行此节点${contextTargetSuffix}`, `Run this node${contextTargetSuffix}`), disabled: anyBusy || Boolean(debugSession) || !contextNode || contextNode.data.typeKey === 'module.call', onClick: handlers.runNode },
    { key: 'run-from-here', label: text(`从此处运行${contextTargetSuffix}`, `Run from here${contextTargetSuffix}`), disabled: anyBusy || Boolean(debugSession) || !contextNode || contextNode.data.typeKey === 'module.call', onClick: handlers.runFromHere },
    { key: 'breakpoint', label: text(`切换断点${contextTargetSuffix}`, `Toggle breakpoint${contextTargetSuffix}`), disabled: !contextNode, onClick: handlers.toggleBreakpoint },
    { type: 'divider' },
    { key: 'copy', label: text(`复制节点${contextTargetSuffix}`, `Copy node${contextTargetSuffix}`), extra: 'Ctrl+C', onClick: handlers.copySelection },
    { key: 'delete', label: text(`删除节点${contextTargetSuffix}`, `Delete node${contextTargetSuffix}`), extra: 'Del', danger: true, disabled: !contextNode || editsLocked, onClick: () => { if (nodeContextMenu) handlers.deleteElements([nodeContextMenu.nodeId], []); } }
  ];
}

export function buildDeviceMenuItems(openers: PanelOpeners, lang: Lang = 'zh'): NonNullable<MenuProps['items']> {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { key: 'cameras', label: text('相机', 'Cameras'), onClick: () => openers.setCamerasOpen(true) },
    { key: 'robots', label: text('机器人', 'Robots'), onClick: () => openers.setRobotsOpen(true) },
    { key: 'devices', label: text('设备 / PLC', 'Devices / PLC'), onClick: () => openers.setDevicesOpen(true) },
    { type: 'divider' },
    { key: 'calibration', label: text('标定', 'Calibration'), onClick: () => openers.setCalibrationOpen(true) },
    { key: 'frames', label: text('坐标系', 'Frames'), onClick: () => openers.setFramesOpen(true) },
    { type: 'divider' },
    { key: 'hardware', label: text('硬件信息', 'Hardware provenance'), onClick: () => openers.setHardwareProvenanceOpen(true) },
    { key: 'diagnostics', label: text('诊断中心', 'Diagnostics'), onClick: () => openers.setDiagnosticsOpen(true) }
  ];
}

export function buildProductionMenuItems(openers: PanelOpeners, lang: Lang = 'zh'): NonNullable<MenuProps['items']> {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { key: 'jobs', label: text('配方管理', 'Recipes'), onClick: () => openers.setJobsOpen(true) },
    { key: 'traces', label: text('运行追溯', 'Traceability'), onClick: () => openers.setTracesOpen(true) },
    { key: 'production', label: text('生产运行', 'Production'), onClick: () => openers.setProductionOpen(true) },
    { key: 'spc', label: text('SPC 看板', 'SPC dashboard'), onClick: () => openers.setSpcOpen(true) }
  ];
}

export type ToolMenuContext = {
  catalogSource: 'runtime' | 'fallback';
  catalogCount: number;
  catalogSchemaVersion: number;
  loadedPluginCount: number;
  history: { canUndo: boolean; canRedo: boolean; undoLabel?: string; redoLabel?: string };
  themeMode: 'light' | 'dark';
  undo: () => void;
  redo: () => void;
  toggleTheme: () => void;
  openWorkflowPicker: () => void;
  reopenOnboarding: () => void;
  onboardingProgress?: { completed: number; total: number };
};

export function buildToolMenuItems(context: ToolMenuContext, openers: PanelOpeners, lang: Lang = 'zh'): NonNullable<MenuProps['items']> {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    // 目录/插件规模从顶栏收进菜单，降低顶栏视觉权重
    { type: 'group', label: `${text('节点目录', 'Catalog')} · ${context.catalogSource === 'runtime' ? text('运行时', 'runtime') : text('本地', 'local')} ${context.catalogCount}（schema ${context.catalogSchemaVersion}）` },
    { type: 'group', label: text(`插件 ${context.loadedPluginCount} 个已加载`, `${context.loadedPluginCount} plugins loaded`) },
    { type: 'divider' },
    { key: 'undo', label: `${text('撤销', 'Undo')}${context.history.undoLabel ? ` · ${context.history.undoLabel}` : ''}（Ctrl+Z）`, disabled: !context.history.canUndo, onClick: context.undo },
    { key: 'redo', label: `${text('重做', 'Redo')}${context.history.redoLabel ? ` · ${context.history.redoLabel}` : ''}（Ctrl+Shift+Z）`, disabled: !context.history.canRedo, onClick: context.redo },
    { key: 'shortcuts', label: text('键盘快捷键…', 'Keyboard shortcuts…'), onClick: () => openers.setShortcutsOpen(true) },
    { key: 'onboarding', label: context.onboardingProgress
      ? text(`重新打开上手引导（${context.onboardingProgress.completed}/${context.onboardingProgress.total}）`, `Reopen onboarding guide (${context.onboardingProgress.completed}/${context.onboardingProgress.total})`)
      : text('重新打开上手引导', 'Reopen onboarding guide'), onClick: context.reopenOnboarding },
    { type: 'divider' },
    { key: 'plugins', label: text('插件', 'Plugins'), onClick: () => openers.setPluginsOpen(true) },
    { key: 'modules', label: text('可复用模块', 'Reusable modules'), onClick: () => openers.setModulesOpen(true) },
    { key: 'tuning', label: text('参数调优', 'Parameter tuning'), onClick: () => openers.setTuningOpen(true) },
    { key: 'optical-tuning', label: text('多光源自动调试', 'Optical tuning workspace'), onClick: () => openers.setOpticalTuningOpen?.(true) },
    { key: 'failure-analysis', label: text('检测失败分析中心', 'Failure analysis center'), onClick: () => openers.setFailureAnalysisOpen?.(true) },
    { key: 'acceptance-report', label: text('客户验收报告', 'Customer acceptance report'), onClick: () => openers.setAcceptanceReportOpen?.(true) },
    { key: 'algorithm-governance', label: text('算法治理与版本中心', 'Algorithm governance'), onClick: () => openers.setAlgorithmGovernanceOpen?.(true) },
    { key: 'ai', label: text('AI 视觉调试助手', 'AI vision debug assistant'), onClick: () => openers.setAiOpen(true) },
    { key: 'model-packages', label: text('外部训练包', 'Model packages'), onClick: () => openers.setModelPackagesOpen(true) },
    { key: 'model-assets', label: text('模型资产', 'Model assets'), onClick: () => openers.setModelAssetsOpen(true) },
    { key: 'validation', label: text('数据集验证', 'Dataset validation'), onClick: () => openers.setValidationOpen(true) },
    { key: 'storage', label: text('存储维护与备份', 'Storage & backups'), onClick: () => openers.setStorageOpen(true) },
    { key: 'security', label: text('安全与运维管理', 'Security & admin'), onClick: () => openers.setSecurityOpen(true) },
    { type: 'divider' },
    { key: 'layout-edit', label: text('布局：标准布局', 'Layout: Standard') },
    { key: 'layout-image', label: text('布局：宽画布', 'Layout: Wide') },
    { key: 'layout-reset', label: text('布局：复位为预设尺寸', 'Layout: Reset sizes') },
    { type: 'divider' },
    { key: 'load', label: text('加载已保存工作流', 'Open saved workflow'), onClick: () => context.openWorkflowPicker() },
    { key: 'theme', label: context.themeMode === 'dark' ? text('切换到浅色主题', 'Switch to light theme') : text('切换到深色主题', 'Switch to dark theme'), onClick: context.toggleTheme },
    { key: 'about', label: text('关于 VisionStudio', 'About VisionStudio'), onClick: () => openers.setAboutOpen(true) }
  ];
}

export type FileMenuHandlers = {
  newBlank: () => void;
  saveAs: () => void;
  importJson: () => void;
  exportJson: () => void;
};

export function buildFileMenuItems(handlers: FileMenuHandlers, lang: Lang = 'zh'): NonNullable<MenuProps['items']> {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return [
    { key: 'file-new-blank', label: text('新建空白流程', 'New blank workflow'), onClick: handlers.newBlank },
    { key: 'file-save-as', label: text('另存为…', 'Save as…'), onClick: handlers.saveAs },
    { type: 'divider' },
    { key: 'file-import-json', label: text('导入工作流 JSON…', 'Import workflow JSON…'), onClick: handlers.importJson },
    { key: 'file-export-json', label: text('导出工作流 JSON', 'Export workflow JSON'), onClick: handlers.exportJson },
  ];
}

export type MoreMenuContext = {
  showTemplates: () => void;
  openWorkflowPicker: () => void;
  newBlank?: () => void;
  saveAs?: () => void;
  importJson?: () => void;
  exportJson?: () => void;
  applyLayoutPreset: (preset: LayoutPreset) => void;
  layoutPreset: LayoutPreset | 'custom';
};

export function buildMoreMenu(
  context: MoreMenuContext, debugMenuItems: NonNullable<MenuProps['items']>, deviceMenuItems: NonNullable<MenuProps['items']>,
  productionMenuItems: NonNullable<MenuProps['items']>, toolMenuItems: NonNullable<MenuProps['items']>, lang: Lang = 'zh'
): MenuProps {
  const text = (zh: string, en: string) => txt(lang, zh, en);
  return {
    items: [
      { key: 'more-template', label: text('从模板新建', 'New from template'), onClick: context.showTemplates },
      { key: 'more-open', label: text('打开已有流程', 'Open workflow'), onClick: () => context.openWorkflowPicker() },
      ...(context.newBlank ? [{ key: 'more-new-blank', label: text('新建空白流程', 'New blank workflow'), onClick: context.newBlank }] : []),
      ...(context.saveAs ? [{ key: 'more-save-as', label: text('另存为…', 'Save as…'), onClick: context.saveAs }] : []),
      ...(context.importJson ? [{ key: 'more-import-json', label: text('导入工作流 JSON…', 'Import workflow JSON…'), onClick: context.importJson }] : []),
      ...(context.exportJson ? [{ key: 'more-export-json', label: text('导出工作流 JSON', 'Export workflow JSON'), onClick: context.exportJson }] : []),
      { type: 'divider' },
      ...debugMenuItems,
      ...deviceMenuItems,
      ...productionMenuItems,
      ...toolMenuItems
    ],
    selectable: true,
    selectedKeys: context.layoutPreset === 'custom' ? [] : [context.layoutPreset],
    onClick: ({ key }) => {
      if (key === 'layout-edit') context.applyLayoutPreset('edit');
      else if (key === 'layout-image') context.applyLayoutPreset('image');
      else if (key === 'layout-reset') context.applyLayoutPreset(context.layoutPreset === 'custom' ? 'edit' : context.layoutPreset);
    }
  };
}
