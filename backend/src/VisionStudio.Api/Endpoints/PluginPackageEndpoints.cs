using System.Security.Claims;
using VisionStudio.Api.Infrastructure;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Endpoints;

public static class PluginPackageEndpoints
{
    public static IEndpointRouteBuilder MapPluginPackageEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plugin-packages", (PluginPackageService packages) => Results.Ok(packages.ListPackages()))
            .Produces<IReadOnlyList<PluginPackageVersionInfo>>();
        app.MapGet("/api/plugin-publishers", (PluginPackageService packages) => Results.Ok(packages.ListTrustedPublishers()))
            .Produces<IReadOnlyList<TrustedPluginPublisher>>();

        app.MapPost("/api/plugin-packages/preflight", async (HttpRequest request, PluginPackageService packages, CancellationToken ct) =>
        {
            var (bytes, fileName) = await ReadSingleFileAsync(request, packages, ct);
            return Results.Ok(await packages.PreflightAsync(bytes, fileName, ct));
        }).Produces<PluginPackagePreflightResult>().RequireEngineer("plugin.package.preflight", "plugin-package");

        app.MapPost("/api/plugin-packages/install", async (HttpRequest request, HttpContext http, ClaimsPrincipal user, TaskStatusService tasks, PluginPackageService packages, PluginManager plugins, ProductionRuntimeService production, CancellationToken ct) =>
        {
            var installer = user.Identity?.Name;
            if (string.IsNullOrWhiteSpace(installer))
                return Results.Problem("Installer identity is required.", statusCode: StatusCodes.Status401Unauthorized);
            if (production.AnyStationProductionLocked)
                throw new ApiConflictException("Stop Production Runtime before installing or activating plugin packages.");
            var (bytes, fileName) = await ReadSingleFileAsync(request, packages, ct);
            var result = await tasks.TrackAsync("plugin.install", http, fileName, async () =>
            {
                var installResult = await packages.InstallAsync(bytes, fileName, installer, ct);
                if (installResult.ActivatedImmediately) plugins.Rescan();
                return installResult;
            }, ct);
            return Results.Ok(result);
        }).Produces<PluginPackageInstallResult>().RequireAdministrator("plugin.package.install", "plugin-package")
          .WithAudit("plugin.package.install", "plugin-package")
          .WithCriticalAction(CriticalActionCatalog.PluginInstall)
          .WithIdempotency();

        app.MapPost("/api/plugin-packages/{id}/versions/{version}/select", (string id, string version, PluginPackageService packages, PluginManager plugins, ProductionRuntimeService production) =>
        {
            if (production.AnyStationProductionLocked)
                throw new ApiConflictException("Stop Production Runtime before selecting a plugin package version.");
            var result = packages.SelectVersion(id, version);
            if (!result.RestartRequired) plugins.Rescan();
            return Results.Ok(result);
        }).Produces<PluginPackageSelectionResult>().RequireAdministrator("plugin.package.select-version", "plugin-package")
          .WithCriticalAction(CriticalActionCatalog.PluginInstall)
          .WithIdempotency();

        app.MapPost("/api/plugin-packages/{id}/rollback", (string id, PluginRollbackRequest request, PluginPackageService packages, ProductionRuntimeService production) =>
        {
            if (production.AnyStationProductionLocked)
                throw new ApiConflictException("Stop Production Runtime before staging a plugin rollback.");
            return Results.Ok(packages.Rollback(id, request.TargetVersion));
        }).Produces<PluginPackageSelectionResult>().RequireAdministrator("plugin.package.rollback", "plugin-package")
          .WithCriticalAction(CriticalActionCatalog.PluginInstall)
          .WithIdempotency();

        app.MapDelete("/api/plugin-packages/{id}/versions/{version}", (string id, string version, PluginPackageService packages, ProductionRuntimeService production) =>
        {
            if (production.AnyStationProductionLocked)
                throw new ApiConflictException("Stop Production Runtime before removing an installed plugin version.");
            packages.RemoveVersion(id, version);
            return Results.NoContent();
        }).RequireAdministrator("plugin.package.remove-version", "plugin-package")
          .WithCriticalAction(CriticalActionCatalog.PluginInstall);

        app.MapPost("/api/plugin-publishers/trust", async (HttpRequest request, PluginPackageService packages, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) throw new ApiValidationException("Publisher trust import requires multipart/form-data.");
            var form = await request.ReadFormAsync(ct);
            if (form.Files.Count != 1) throw new ApiValidationException("Exactly one X.509 certificate file is required.");
            var file = form.Files[0];
            if (file.Length <= 0 || file.Length > 1024 * 1024) throw new ApiValidationException("Publisher certificate must be between 1 byte and 1 MiB.");
            await using var stream = file.OpenReadStream();
            using var output = new MemoryStream();
            await stream.CopyToAsync(output, ct);
            return Results.Ok(packages.TrustPublisher(output.ToArray(), form["displayName"].ToString()));
        }).Produces<TrustedPluginPublisher>().RequireAdministrator("plugin.publisher.trust", "plugin-publisher")
          .WithCriticalAction(CriticalActionCatalog.SecurityConfig);

        app.MapDelete("/api/plugin-publishers/{thumbprint}", (string thumbprint, PluginPackageService packages) =>
        {
            packages.RemoveTrustedPublisher(thumbprint);
            return Results.NoContent();
        }).RequireAdministrator("plugin.publisher.untrust", "plugin-publisher").WithAudit("plugin.publisher.untrust", "plugin-publisher")
          .WithCriticalAction(CriticalActionCatalog.SecurityConfig);

        app.MapGet("/api/plugin-assembly-allowlist", (PluginAssemblyAllowlist allowlist) => Results.Ok(allowlist.List()))
            .Produces<IReadOnlyList<PluginAssemblyAllowEntry>>().RequireAdministrator("plugin.allowlist.read", "plugin-package");

        app.MapPost("/api/plugin-assembly-allowlist", (PluginAssemblyAllowRequest request, ClaimsPrincipal user, PluginAssemblyAllowlist allowlist) =>
        {
            var actor = user.Identity?.Name;
            if (string.IsNullOrWhiteSpace(actor))
                return Results.Problem("Operator identity is required.", statusCode: StatusCodes.Status401Unauthorized);
            try { return Results.Ok(allowlist.Allow(request.PluginId, request.Version, request.AssemblySha256, actor, request.Source ?? "api")); }
            catch (InvalidOperationException ex) { return Results.BadRequest(ex.Message); }
        }).Produces<PluginAssemblyAllowEntry>().Produces(StatusCodes.Status400BadRequest)
          .RequireAdministrator("plugin.allowlist.allow", "plugin-package").WithAudit("plugin.allowlist.allow", "plugin-package")
          .WithCriticalAction(CriticalActionCatalog.SecurityConfig);

        app.MapDelete("/api/plugin-assembly-allowlist/{pluginId}/{assemblySha256}", (string pluginId, string assemblySha256, string? version, PluginAssemblyAllowlist allowlist) =>
            allowlist.Revoke(pluginId, version, assemblySha256) ? Results.NoContent() : Results.NotFound())
            .RequireAdministrator("plugin.allowlist.revoke", "plugin-package").WithAudit("plugin.allowlist.revoke", "plugin-package")
          .WithCriticalAction(CriticalActionCatalog.SecurityConfig);

        return app;
    }

    private static async Task<(byte[] Bytes, string FileName)> ReadSingleFileAsync(HttpRequest request, PluginPackageService packages, CancellationToken ct)
    {
        if (!request.HasFormContentType) throw new ApiValidationException("Plugin package request requires multipart/form-data.");
        var form = await request.ReadFormAsync(ct);
        if (form.Files.Count != 1) throw new ApiValidationException("Exactly one .vspkg file is required.");
        var file = form.Files[0];
        if (!file.FileName.EndsWith(".vspkg", StringComparison.OrdinalIgnoreCase) && !file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ApiValidationException("Plugin package must use .vspkg (ZIP-compatible) format.");
        if (file.Length <= 0) throw new ApiValidationException("Plugin package is empty.");
        await using var stream = file.OpenReadStream();
        using var output = new MemoryStream();
        await stream.CopyToAsync(output, ct);
        return (output.ToArray(), file.FileName);
    }
}

public sealed record PluginRollbackRequest(string? TargetVersion);

public sealed record PluginAssemblyAllowRequest(
    string PluginId,
    string? Version,
    string AssemblySha256,
    string? Source);
