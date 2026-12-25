namespace VisionStudio.Api.Modules.Production;

public static class ProductionAudit
{
    public static readonly ApiAuditDefinition StatusRead = new("production.status.read", "production");
    public static readonly ApiAuditDefinition ConfigUpdate = new("production.config.update", "production");
    public static readonly ApiAuditDefinition MaturityPolicyUpdate = new("production.maturity-policy.update", "production");
    public static readonly ApiAuditDefinition Start = new("production.start", "production");
    public static readonly ApiAuditDefinition Stop = new("production.stop", "production");
    public static readonly ApiAuditDefinition Recover = new("production.recover", "production");
    public static readonly ApiAuditDefinition NgStreakReset = new("production.ng-streak.reset", "production");
    public static readonly ApiAuditDefinition DeviceActionsRead = new("production.device-actions.read", "production");
    public static readonly ApiAuditDefinition DeviceActionsResolve = new("production.device-actions.resolve", "production");
    public static readonly ApiAuditDefinition FrameDropsRead = new("production.frame-drops.read", "production");
    public static readonly ApiAuditDefinition FrameStatsRead = new("production.frame-stats.read", "production");
    public static readonly ApiAuditDefinition Trigger = new("production.trigger", "production");
    public static readonly ApiAuditDefinition TraceRead = new("trace.read", "trace");

    public static readonly ApiAuditDefinition AlarmRead = new("alarm.read", "alarm");
    public static readonly ApiAuditDefinition AlarmAck = new("alarm.ack", "alarm");
    public static readonly ApiAuditDefinition AlarmUnack = new("alarm.unack", "alarm");
    public static readonly ApiAuditDefinition AlarmOperatorCall = new("alarm.operator-call", "alarm");
    public static readonly ApiAuditDefinition AlarmOperatorCallResolve = new("alarm.operator-call.resolve", "alarm");

    public static readonly ApiAuditDefinition HandoffRead = new("handoff.read", "production");
    public static readonly ApiAuditDefinition HandoffCreate = new("handoff.create", "production");

    public static readonly ApiAuditDefinition OperatorLayoutUpdate = new("production.operator-layout.update", "production");
    public static readonly ApiAuditDefinition StationBatchControl = new("production.station-batch-control", "production");
    public static readonly ApiAuditDefinition OperatorConsoleRead = new("production.operator-console.read", "production");
    public static readonly ApiAuditDefinition RecipePreflight = new("production.recipe.preflight", "production");
    public static readonly ApiAuditDefinition RecipeSwitch = new("production.recipe.switch", "production");

    public static readonly ApiAuditDefinition JobCreate = new("job.create", "job");
    public static readonly ApiAuditDefinition JobVersionCreate = new("job.version.create", "job");
    public static readonly ApiAuditDefinition JobPublish = new("job.publish", "job");
    public static readonly ApiAuditDefinition JobRollback = new("job.rollback", "job");
    public static readonly ApiAuditDefinition JobRun = new("job.run", "job");

    public static readonly ApiAuditDefinition RecipeCreate = new("recipe.create", "recipe");
    public static readonly ApiAuditDefinition RecipeClone = new("recipe.clone", "recipe");
    public static readonly ApiAuditDefinition RecipeValidationLink = new("recipe.validation.link", "recipe");
    public static readonly ApiAuditDefinition RecipeParametersUpdate = new("recipe.parameters.update", "recipe");
    public static readonly ApiAuditDefinition RecipeParameterizationResolve = new("recipe.parameterization.resolve", "recipe");

    public static readonly ApiAuditDefinition RecipeRolloutSend = new("production.recipe-rollout.send", "production");
    public static readonly ApiAuditDefinition RecipeDeliveryReceive = new("production.recipe-delivery.receive", "production");
    public static readonly ApiAuditDefinition RecipeDeliveryPublish = new("production.recipe-delivery.publish", "production");
}
