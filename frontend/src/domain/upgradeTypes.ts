import type { ContractDto } from './types';

export type NodeContractMetadata = ContractDto<'NodeContractMetadata'>;
export type UpgradePreflightBundle = ContractDto<'UpgradePreflightBundle'>;
export type UpgradePreflightSummary = ContractDto<'UpgradePreflightSummary'>;
export type RecipeCompatibilityReport = ContractDto<'RecipeCompatibilityReport'>;
export type RecipeCompatibilityItem = ContractDto<'RecipeCompatibilityItem'>;
export type NodeMigrationReport = ContractDto<'NodeMigrationReport'>;
export type WorkflowNodeMigrationRecord = ContractDto<'WorkflowNodeMigrationRecord'>;
export type NodeConfigSnapshot = ContractDto<'NodeConfigSnapshot'>;
export type MigrationBlockingReason = ContractDto<'MigrationBlockingReason'>;
export type ConfigDiffReport = ContractDto<'ConfigDiffReport'>;
export type NodeContractDiffEntry = ContractDto<'NodeContractDiffEntry'>;
export type UpgradeRollbackPoint = ContractDto<'UpgradeRollbackPoint'>;
export type FieldDataProtectionEntry = ContractDto<'FieldDataProtectionEntry'>;
export type SiteVerificationChecklist = ContractDto<'SiteVerificationChecklist'>;
export type SiteVerificationChecklistItem = ContractDto<'SiteVerificationChecklistItem'>;
export type ContractMigrationExecutionResult = ContractDto<'ContractMigrationExecutionResult'>;
