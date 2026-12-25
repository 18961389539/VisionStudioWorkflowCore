import type { ParameterDescriptor, WorkflowPayload } from './types';

/** UI 视图：dataType 保留宽 string（模块端口允许任意数据类型）。 */
export type WorkflowModulePort = {
  name: string;
  dataType: string;
  required: boolean;
  internalNodeId: string;
  internalPort: string;
};

/** UI 视图：交叉 ParameterDescriptor 以复用节点参数渲染字段（type 为封闭联合）。 */
export type WorkflowModuleParameter = ParameterDescriptor & {
  defaultValue: unknown;
  internalNodeId: string;
  internalParameter: string;
};

/** UI 视图：workflow/parameters 复用 WorkflowPayload 与模块参数视图。 */
export type WorkflowModuleVersion = {
  moduleId: string;
  version: number;
  moduleHash: string;
  createdAt: string;
  note: string;
  workflow: WorkflowPayload;
  inputs: WorkflowModulePort[];
  outputs: WorkflowModulePort[];
  parameters: WorkflowModuleParameter[];
};

/** UI 视图：versions 复用上面的模块版本视图。 */
export type WorkflowModuleDescriptor = {
  id: string;
  name: string;
  description: string;
  createdAt: string;
  updatedAt: string;
  latestVersion: number;
  versions: WorkflowModuleVersion[];
};

/** UI 视图：module/version/replacementWorkflow 均复用前端视图。 */
export type ExtractWorkflowModuleResult = {
  module: WorkflowModuleDescriptor;
  version: WorkflowModuleVersion;
  replacementWorkflow: WorkflowPayload;
};
