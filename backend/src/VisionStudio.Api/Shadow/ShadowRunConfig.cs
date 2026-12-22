using VisionStudio.Engine;

namespace VisionStudio.Api.Shadow;

public sealed record ShadowRunConfig(
    string ShadowSessionId,
    string StationId,
    string? PrimaryJobId,
    int? PrimaryJobVersion,
    string? CandidateJobId,
    int? CandidateJobVersion,
    WorkflowDefinition CandidateWorkflow,
    int MaxConcurrentShadowRuns = 1,
    int MaxQueueDepth = 64,
    int ShadowBudgetMs = 500,
    double MinAvailableMemoryMb = 256.0,
    bool AutoPauseOnResourcePressure = true);

public sealed record StartShadowRunRequest(
    string? StationId,
    string? PrimaryJobId,
    int? PrimaryJobVersion,
    string? CandidateJobId,
    int? CandidateJobVersion,
    WorkflowDefinition CandidateWorkflow,
    int MaxConcurrentShadowRuns = 1,
    int MaxQueueDepth = 64,
    int ShadowBudgetMs = 500,
    double MinAvailableMemoryMb = 256.0);
