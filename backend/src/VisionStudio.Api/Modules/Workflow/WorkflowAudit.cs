namespace VisionStudio.Api.Modules.Workflow;

public static class WorkflowAudit
{
    public static readonly ApiAuditDefinition RunAdhoc = new("workflow.run.adhoc", "workflow");
    public static readonly ApiAuditDefinition RunDebug = new("workflow.run.debug", "workflow");

    public static readonly ApiAuditDefinition ModuleExtract = new("module.extract", "workflow-module");
    public static readonly ApiAuditDefinition ModuleVersionCreate = new("module.version.create", "workflow-module");

    public static readonly ApiAuditDefinition LegacyNodesRead = new("workflow.legacy-nodes.read", "workflow");
    public static readonly ApiAuditDefinition LegacyNodesMigrate = new("workflow.legacy-nodes.migrate", "workflow");
    public static readonly ApiAuditDefinition WorkflowSave = new("workflow.save", "workflow");
    public static readonly ApiAuditDefinition WorkflowForceOverwrite = new("workflow.force-overwrite", "workflow");
    public static readonly ApiAuditDefinition WorkflowDelete = new("workflow.delete", "workflow");
    public static readonly ApiAuditDefinition WorkflowVersionRestore = new("workflow.version.restore", "workflow");

    public static readonly ApiAuditDefinition TemplateCreate = new("template.create", "engineering-template");
    public static readonly ApiAuditDefinition TemplateVersionCreate = new("template.version.create", "engineering-template");
    public static readonly ApiAuditDefinition TemplateInstantiate = new("template.instantiate", "engineering-template");
    public static readonly ApiAuditDefinition TemplateProjectRollback = new("template.project.rollback", "engineering-template");

    public static readonly ApiAuditDefinition UpgradePreflight = new("upgrade.preflight", "upgrade");
    public static readonly ApiAuditDefinition UpgradeReportsList = new("upgrade.reports.list", "upgrade");
    public static readonly ApiAuditDefinition UpgradeReportsRead = new("upgrade.reports.read", "upgrade");
    public static readonly ApiAuditDefinition WorkflowContractsMigrate = new("workflow.contracts.migrate", "workflow");

    public static readonly ApiAuditDefinition DebugSessionCreate = new("workflow.debug.session.create", "workflow");
    public static readonly ApiAuditDefinition DebugSessionContinue = new("workflow.debug.session.continue", "workflow");
    public static readonly ApiAuditDefinition DebugSessionRunNode = new("workflow.debug.session.run-node", "workflow");
    public static readonly ApiAuditDefinition DebugSessionRead = new("workflow.debug.session.read", "workflow");
    public static readonly ApiAuditDefinition DebugSessionDelete = new("workflow.debug.session.delete", "workflow");

    public static readonly ApiAuditDefinition ScriptValidate = new("script.validate", "script");
    public static readonly ApiAuditDefinition ScriptComplete = new("script.complete", "script");
    public static readonly ApiAuditDefinition ScriptFormat = new("script.format", "script");
    public static readonly ApiAuditDefinition ScriptApprovalsRead = new("script.approvals.read", "script");
    public static readonly ApiAuditDefinition ScriptApprove = new("script.approve", "script");
    public static readonly ApiAuditDefinition ScriptRevoke = new("script.revoke", "script");

    public static readonly ApiAuditDefinition TuningPreview = new("tuning.preview", "parameter-tuning");
}
