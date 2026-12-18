using VisionStudio.Abstractions;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;
using VisionStudio.Engine;

namespace VisionStudio.Api.Endpoints;

public static class UpgradeCompatibilityEndpoints
{
    public static IEndpointRouteBuilder MapUpgradeCompatibilityEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/catalog/contracts", (VisionNodeRegistry registry) =>
        {
            var contracts = registry.Catalog
                .Select(NodeContractCatalog.Resolve)
                .OrderBy(c => c.NodeType, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return Results.Ok(contracts);
        }).Produces<IReadOnlyList<NodeContractMetadata>>();

        app.MapGet("/api/catalog/contracts/{nodeType}", (string nodeType, VisionNodeRegistry registry) =>
        {
            var canonical = NodeTypeMigration.CanonicalType(nodeType);
            var item = registry.Catalog.FirstOrDefault(x => x.Type.Equals(nodeType, StringComparison.OrdinalIgnoreCase))
                ?? (canonical is not null
                    ? registry.Catalog.FirstOrDefault(x => x.Type.Equals(canonical, StringComparison.OrdinalIgnoreCase))
                    : null);
            if (item is null) throw new ApiNotFoundException($"Node contract for '{nodeType}' was not found.");
            return Results.Ok(NodeContractCatalog.Resolve(item));
        }).Produces<NodeContractMetadata>();

        app.MapPost("/api/upgrade/preflight", async (
            UpgradePreflightRequest? request,
            UpgradeCompatibilityService service,
            CancellationToken ct) =>
            Results.Ok(await service.GeneratePreflightAsync(request ?? new UpgradePreflightRequest(), ct)))
            .Produces<UpgradePreflightBundle>()
            .RequireAdministrator("upgrade.preflight", "upgrade");

        app.MapGet("/api/upgrade/reports", async (UpgradeCompatibilityService service, CancellationToken ct) =>
            Results.Ok(await service.ListReportsAsync(ct)))
            .Produces<IReadOnlyList<UpgradePreflightSummary>>()
            .RequireAdministrator("upgrade.reports.list", "upgrade");

        app.MapGet("/api/upgrade/reports/{bundleId}", async (string bundleId, UpgradeCompatibilityService service, CancellationToken ct) =>
        {
            var report = await service.GetReportAsync(bundleId, ct);
            return report is null ? Results.NotFound() : Results.Ok(report);
        })
        .Produces<UpgradePreflightBundle>()
        .RequireAdministrator("upgrade.reports.read", "upgrade");

        app.MapPost("/api/workflows/migrate-contracts", async (
            ContractMigrationExecutionRequest? request,
            UpgradeCompatibilityService service,
            CancellationToken ct) =>
            Results.Ok(await service.ExecuteWorkflowContractMigrationAsync(request ?? new ContractMigrationExecutionRequest(), ct)))
            .Produces<ContractMigrationExecutionResult>()
            .RequireAdministrator("workflow.contracts.migrate", "workflow");

        return app;
    }
}
