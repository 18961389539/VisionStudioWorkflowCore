using System.Text.Json.Serialization;

namespace VisionStudio.Abstractions;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DeploymentCheckStatus
{
    Pass,
    Warn,
    Fail,
    Skip
}

public sealed record DeploymentCheckItem(
    string Id,
    string Name,
    string Category,
    DeploymentCheckStatus Status,
    bool Blocking,
    string Summary,
    string? Detail = null,
    string? Remediation = null,
    IReadOnlyDictionary<string, string>? Metrics = null);

public sealed record DeploymentPreflightSummary(
    int Total,
    int Passed,
    int Warned,
    int Failed,
    int Skipped);

public sealed record DeploymentPreflightReport(
    DateTimeOffset CheckedAt,
    string Mode,
    string MachineName,
    string OsDescription,
    DeploymentCheckStatus OverallStatus,
    bool Ready,
    DeploymentPreflightSummary Summary,
    IReadOnlyList<DeploymentCheckItem> Checks)
{
    public static DeploymentPreflightReport Build(string mode, IReadOnlyList<DeploymentCheckItem> checks)
    {
        var passed = checks.Count(c => c.Status == DeploymentCheckStatus.Pass);
        var warned = checks.Count(c => c.Status == DeploymentCheckStatus.Warn);
        var failed = checks.Count(c => c.Status == DeploymentCheckStatus.Fail);
        var skipped = checks.Count(c => c.Status == DeploymentCheckStatus.Skip);

        var overall = failed > 0
            ? DeploymentCheckStatus.Fail
            : warned > 0
                ? DeploymentCheckStatus.Warn
                : DeploymentCheckStatus.Pass;

        var ready = !checks.Any(c => c.Blocking && c.Status == DeploymentCheckStatus.Fail);

        return new DeploymentPreflightReport(
            CheckedAt: DateTimeOffset.UtcNow,
            Mode: mode,
            MachineName: Environment.MachineName,
            OsDescription: System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            OverallStatus: overall,
            Ready: ready,
            Summary: new DeploymentPreflightSummary(checks.Count, passed, warned, failed, skipped),
            Checks: checks);
    }
}
