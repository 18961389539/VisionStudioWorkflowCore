/**
 * 生产/调试/编辑/离线回放运行模式能力矩阵（前端镜像，2026-12）。
 * 与后端 WorkflowModePolicy 保持一致，供模式横幅/权限提示渲染，避免前后端口径漂移。
 */
import { getInitialLang, type Lang } from '../i18n';

const text = (lang: Lang, zh: string, en: string) => (lang === 'en' ? en : zh);

export type OperatingMode = 'Edit' | 'Debug' | 'Production' | 'OfflineReplay';

export type WorkflowOperation =
  | 'EditParameters'
  | 'EditConnections'
  | 'ExecuteNode'
  | 'PlcWrite'
  | 'RobotAction';

export type ModeDecision = 'Allowed' | 'RequiresAuthorization' | 'Denied';

export type ImageCachePolicy = 'OnDemand' | 'Full' | 'ByPolicy';
export type RecipeVersionLockPolicy = 'NotRequired' | 'Optional' | 'Required';
export type AutoRecoveryPolicy = 'Optional' | 'ByPolicy';

export interface ModeProfile {
  mode: OperatingMode;
  decisions: Record<WorkflowOperation, ModeDecision>;
  imageCache: ImageCachePolicy;
  recipeVersionLock: RecipeVersionLockPolicy;
  autoRecovery: AutoRecoveryPolicy;
}

export const OPERATIONS: readonly WorkflowOperation[] = [
  'EditParameters',
  'EditConnections',
  'ExecuteNode',
  'PlcWrite',
  'RobotAction',
];

export const ALL_MODES: readonly OperatingMode[] = ['Edit', 'Debug', 'Production', 'OfflineReplay'];

export const MODE_PROFILES: Record<OperatingMode, ModeProfile> = {
  Edit: {
    mode: 'Edit',
    decisions: {
      EditParameters: 'Allowed',
      EditConnections: 'Allowed',
      ExecuteNode: 'Allowed',
      PlcWrite: 'Denied',
      RobotAction: 'Denied',
    },
    imageCache: 'OnDemand',
    recipeVersionLock: 'NotRequired',
    autoRecovery: 'Optional',
  },
  Debug: {
    mode: 'Debug',
    decisions: {
      EditParameters: 'Allowed',
      EditConnections: 'RequiresAuthorization',
      ExecuteNode: 'Allowed',
      PlcWrite: 'RequiresAuthorization',
      RobotAction: 'RequiresAuthorization',
    },
    imageCache: 'Full',
    recipeVersionLock: 'Optional',
    autoRecovery: 'Optional',
  },
  Production: {
    mode: 'Production',
    decisions: {
      EditParameters: 'RequiresAuthorization',
      EditConnections: 'Denied',
      ExecuteNode: 'Denied',
      PlcWrite: 'Allowed',
      RobotAction: 'Allowed',
    },
    imageCache: 'ByPolicy',
    recipeVersionLock: 'Required',
    autoRecovery: 'ByPolicy',
  },
  OfflineReplay: {
    mode: 'OfflineReplay',
    decisions: {
      EditParameters: 'Allowed',
      EditConnections: 'Allowed',
      ExecuteNode: 'Allowed',
      PlcWrite: 'Denied',
      RobotAction: 'Denied',
    },
    imageCache: 'Full',
    recipeVersionLock: 'Required',
    autoRecovery: 'Optional',
  },
};

export const operationLabel: Record<WorkflowOperation, string> = {
  get EditParameters() { return text(getInitialLang(), '修改参数', 'Edit parameters'); },
  get EditConnections() { return text(getInitialLang(), '修改连线', 'Edit connections'); },
  get ExecuteNode() { return text(getInitialLang(), '单节点执行', 'Execute node'); },
  get PlcWrite() { return text(getInitialLang(), 'PLC 真实写入', 'PLC write'); },
  get RobotAction() { return text(getInitialLang(), '机器人动作', 'Robot action'); },
};

export const modeLabel: Record<OperatingMode, string> = {
  get Edit() { return text(getInitialLang(), '编辑模式', 'Edit mode'); },
  get Debug() { return text(getInitialLang(), '调试模式', 'Debug mode'); },
  get Production() { return text(getInitialLang(), '生产模式', 'Production mode'); },
  get OfflineReplay() { return text(getInitialLang(), '离线回放', 'Offline replay'); },
};

export const decisionColor: Record<ModeDecision, string> = {
  Allowed: 'green',
  RequiresAuthorization: 'orange',
  Denied: 'red',
};

export const decisionLabel: Record<ModeDecision, string> = {
  get Allowed() { return text(getInitialLang(), '允许', 'Allowed'); },
  get RequiresAuthorization() { return text(getInitialLang(), '受控/授权', 'Authorization required'); },
  get Denied() { return text(getInitialLang(), '禁止', 'Denied'); },
};

export function operationDecision(mode: OperatingMode, operation: WorkflowOperation): ModeDecision {
  return MODE_PROFILES[mode].decisions[operation];
}

export function isOperationAllowed(mode: OperatingMode, operation: WorkflowOperation): boolean {
  return operationDecision(mode, operation) === 'Allowed';
}

export function requiresAuthorization(mode: OperatingMode, operation: WorkflowOperation): boolean {
  return operationDecision(mode, operation) === 'RequiresAuthorization';
}

/** 设备安全模式：PLC 写入与机器人动作都被**禁止**（不含"需授权"），即绝不可能触碰真实设备。 */
export function isDeviceSafeMode(mode: OperatingMode): boolean {
  return operationDecision(mode, 'PlcWrite') === 'Denied' && operationDecision(mode, 'RobotAction') === 'Denied';
}