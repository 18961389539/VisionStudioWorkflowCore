/**
 * 生产/调试/编辑/离线回放运行模式能力矩阵（前端镜像，2026-12）。
 * 与后端 WorkflowModePolicy 保持一致，供模式横幅/权限提示渲染，避免前后端口径漂移。
 */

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
  EditParameters: '修改参数',
  EditConnections: '修改连线',
  ExecuteNode: '单节点执行',
  PlcWrite: 'PLC 真实写入',
  RobotAction: '机器人动作',
};

export const modeLabel: Record<OperatingMode, string> = {
  Edit: '编辑模式',
  Debug: '调试模式',
  Production: '生产模式',
  OfflineReplay: '离线回放',
};

export const decisionColor: Record<ModeDecision, string> = {
  Allowed: 'green',
  RequiresAuthorization: 'orange',
  Denied: 'red',
};

export const decisionLabel: Record<ModeDecision, string> = {
  Allowed: '允许',
  RequiresAuthorization: '受控/授权',
  Denied: '禁止',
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