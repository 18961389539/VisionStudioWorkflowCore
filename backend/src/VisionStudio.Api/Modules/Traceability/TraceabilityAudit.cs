namespace VisionStudio.Api.Modules.Traceability;

public static class TraceabilityAudit
{
    public static readonly ApiAuditDefinition TraceRead = new("trace.read", "trace");
    public static readonly ApiAuditDefinition UpdateDisposition = new("trace.disposition.update", "trace");
    public static readonly ApiAuditDefinition ArchiveTraces = new("trace.archive", "trace");
    public static readonly ApiAuditDefinition RebuildIndex = new("trace.index.rebuild", "trace");
    public static readonly ApiAuditDefinition ReplayExecute = new("trace.replay.execute", "trace");
    public static readonly ApiAuditDefinition ReproPackage = new("trace.repro_package", "trace");

    public static readonly ApiAuditDefinition TrackInvestigation = new("investigation.track", "investigation");
    public static readonly ApiAuditDefinition UpdateInvestigation = new("investigation.update", "investigation");
    public static readonly ApiAuditDefinition EvaluateVerification = new("investigation.verification.evaluate", "investigation");

    public static readonly ApiAuditDefinition AnalyzeFailure = new("failureAnalysis.analyze", "failure-analysis");
    public static readonly ApiAuditDefinition VerifyFailure = new("failureAnalysis.verify", "failure-analysis");
    public static readonly ApiAuditDefinition PromoteFailure = new("failureAnalysis.promote", "failure-analysis");

    public static readonly ApiAuditDefinition GenerateAcceptance = new("acceptance.generate", "acceptance-report");

    public static readonly ApiAuditDefinition ShadowStart = new("shadow.start", "shadow");
    public static readonly ApiAuditDefinition ShadowStop = new("shadow.stop", "shadow");
    public static readonly ApiAuditDefinition ShadowReportRead = new("shadow.report.read", "shadow");
    public static readonly ApiAuditDefinition ShadowReportExport = new("shadow.report.export", "shadow");
    public static readonly ApiAuditDefinition ShadowDisagreementsRead = new("shadow.disagreements.read", "shadow");
    public static readonly ApiAuditDefinition ShadowDisagreementsReview = new("shadow.disagreements.review", "shadow");
    public static readonly ApiAuditDefinition ShadowDisagreementsDataset = new("shadow.disagreements.dataset", "shadow");
}
