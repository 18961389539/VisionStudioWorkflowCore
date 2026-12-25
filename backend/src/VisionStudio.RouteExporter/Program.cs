using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VisionStudio.Api.Infrastructure;

internal static class RouteExporterApp
{
    public static async Task<int> Main(string[] args)
    {
        var checkMode = args.Any(a => string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase));
        var writeMode = args.Any(a => string.Equals(a, "--write", StringComparison.OrdinalIgnoreCase));
        if (checkMode == writeMode)
        {
            Console.Error.WriteLine("Usage: VisionStudio.RouteExporter (--write | --check) [<repo-root>]");
            return 2;
        }

        var explicitRoot = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        var repoRoot = ResolveRepoRoot(explicitRoot);
        if (repoRoot is null)
        {
            Console.Error.WriteLine("Could not locate repository root (expected contracts/api-route-inventory.json or backend/VisionStudio.slnx).");
            return 2;
        }

        var tempDataRoot = Path.Combine(Path.GetTempPath(), "visionstudio-route-exporter", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDataRoot);

        try
        {
            using var factory = new RouteExporterApiFactory(tempDataRoot, Path.Combine(repoRoot, "backend", "src", "VisionStudio.Api"));
            using var client = factory.CreateClient();

            var dataSources = factory.Services.GetRequiredService<IEnumerable<EndpointDataSource>>();
            var routes = RouteInventoryExtractor.Extract(dataSources);
            var routeMetadatas = routes.Select(r => r.ToRouteMetadata()).ToArray();

            var validationErrors = ValidateRoutes(routeMetadatas);
            if (validationErrors.Count > 0)
            {
                Console.Error.WriteLine("Route metadata validation failed:");
                foreach (var err in validationErrors)
                    Console.Error.WriteLine($"  - {err}");
                return 1;
            }

            var openApiResponse = await client.GetAsync("/openapi/v1.json");
            openApiResponse.EnsureSuccessStatusCode();
            var rawOpenApi = await openApiResponse.Content.ReadAsStringAsync();
            var normalizedOpenApi = NormalizeOpenApi(rawOpenApi);

            var outputs = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["contracts/api-route-inventory.json"] = RenderRouteInventoryJson(routes),
                ["docs/generated/api-reference.md"] = RenderApiReferenceMarkdown(routes),
                ["docs/generated/api-permission-matrix.md"] = RenderPermissionMatrixMarkdown(routeMetadatas),
                ["docs/generated/api-audit-requirements.md"] = RenderAuditRequirementsMarkdown(routes),
                ["docs/generated/api-idempotency-requirements.md"] = RenderIdempotencyRequirementsMarkdown(routes),
                ["frontend/src/generated/openapi.json"] = normalizedOpenApi,
            };

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            if (writeMode)
            {
                foreach (var (relPath, content) in outputs)
                {
                    var fullPath = Path.Combine(repoRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    await File.WriteAllTextAsync(fullPath, content, utf8NoBom);
                }

                Console.WriteLine($"Exported {routes.Count} routes and {outputs.Count} generated artifacts.");
                return 0;
            }

            var drifted = new List<string>();
            foreach (var (relPath, expectedContent) in outputs)
            {
                var fullPath = Path.Combine(repoRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(fullPath))
                {
                    drifted.Add($"{relPath} (missing)");
                    continue;
                }

                var actualContent = (await File.ReadAllTextAsync(fullPath, utf8NoBom)).Replace("\r\n", "\n");
                if (!string.Equals(actualContent, expectedContent, StringComparison.Ordinal))
                    drifted.Add(relPath);
            }

            if (drifted.Count > 0)
            {
                Console.Error.WriteLine("API route inventory / contract artifacts are out of sync:");
                foreach (var item in drifted)
                    Console.Error.WriteLine($"  - {item}");
                Console.Error.WriteLine();
                Console.Error.WriteLine("Run the following commands to regenerate:");
                Console.Error.WriteLine("  dotnet run --project backend/src/VisionStudio.RouteExporter/VisionStudio.RouteExporter.csproj -- --write");
                Console.Error.WriteLine("  npm --prefix frontend run generate:contracts");
                return 1;
            }

            Console.WriteLine($"Route artifacts OK: {routes.Count} routes in sync across {outputs.Count} files.");
            return 0;
        }
        finally
        {
            try { Directory.Delete(tempDataRoot, recursive: true); }
            catch { /* best-effort temp cleanup */ }
        }
    }

static string? ResolveRepoRoot(string? explicitRoot)
{
    var start = string.IsNullOrWhiteSpace(explicitRoot)
        ? Directory.GetCurrentDirectory()
        : Path.GetFullPath(explicitRoot);

    var current = new DirectoryInfo(start);
    while (current is not null)
    {
        if (File.Exists(Path.Combine(current.FullName, "backend", "VisionStudio.slnx")))
            return current.FullName;
        current = current.Parent;
    }

    return null;
}

static List<string> ValidateRoutes(IReadOnlyList<RouteMetadata> routes)
{
    var errors = new List<string>();
    foreach (var r in routes)
    {
        if (string.IsNullOrWhiteSpace(r.Method))
            errors.Add($"Route missing HTTP method: {r.Path}");
        if (string.IsNullOrWhiteSpace(r.Path))
            errors.Add($"Route missing path for method {r.Method}");
        if (string.IsNullOrWhiteSpace(r.Module))
            errors.Add($"Route missing module: {r.Method} {r.Path}");
        if (string.IsNullOrWhiteSpace(r.AuthorizationPolicy))
            errors.Add($"Route missing authorization policy: {r.Method} {r.Path}");

        var isWrite = r.Method is "POST" or "PUT" or "DELETE" or "PATCH";
        var isProductionWrite = isWrite && (
            r.Path.StartsWith("/api/production", StringComparison.OrdinalIgnoreCase)
            || r.Path.StartsWith("/api/station-handshake", StringComparison.OrdinalIgnoreCase)
            || r.Path.StartsWith("/api/defect", StringComparison.OrdinalIgnoreCase)
            || r.Path.StartsWith("/api/model-packages", StringComparison.OrdinalIgnoreCase)
            || r.Path.StartsWith("/api/ocr/templates", StringComparison.OrdinalIgnoreCase));

        if (isProductionWrite)
        {
            if (string.Equals(r.AuthorizationPolicy, "Anonymous", StringComparison.OrdinalIgnoreCase))
                errors.Add($"Production write route must not be Anonymous: {r.Method} {r.Path}");
            if (!r.RequiresAudit)
                errors.Add($"Production write route must require audit: {r.Method} {r.Path}");
        }
    }

    return errors;
}

static string NormalizeOpenApi(string rawOpenApi)
{
    var lf = rawOpenApi.Replace("\r\n", "\n");
    // Strip ephemeral host/port from TestServer or localhost
    lf = Regex.Replace(lf, @"http://(127\.0\.0\.1|localhost)(:\d+)?/?", "http://127.0.0.1");
    return lf.EndsWith('\n') ? lf : lf + "\n";
}

static string RenderRouteInventoryJson(IReadOnlyList<RouteInventoryEntry> routes)
{
    var payload = new
    {
        version = "v0.63",
        routeCount = routes.Count,
        routes = routes.Select(r => new
        {
            method = r.Method,
            path = r.Path,
            module = r.Module,
            authPolicy = r.AuthPolicy,
            runtimeOnlyAllowed = r.RuntimeOnlyAllowed,
            idempotent = r.Idempotent,
            offlineAllowed = r.OfflineAllowed,
            requiresAudit = r.RequiresAudit,
            requiresApproval = r.RequiresApproval,
            auditAction = r.AuditAction,
            auditResource = r.AuditResource,
            inputModel = r.InputModel,
            outputModel = r.OutputModel,
        })
    };

    var options = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    var json = JsonSerializer.Serialize(payload, options).Replace("\r\n", "\n");
    return json + "\n";
}

static string RenderApiReferenceMarkdown(IReadOnlyList<RouteInventoryEntry> routes)
{
    var sb = new StringBuilder();
    sb.Append("# API Reference (Generated)\n\n");
    sb.Append($"Total routes: **{routes.Count}**\n\n");

    foreach (var group in routes.GroupBy(r => r.Module, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
    {
        sb.Append($"## {group.Key} ({group.Count()})\n\n");
        sb.Append("| Method | Path | Auth Policy | Audit | Idempotent | Approval | Input | Output |\n");
        sb.Append("|---|---|---|---|---|---|---|---|\n");
        foreach (var r in group.OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Method, StringComparer.Ordinal))
        {
            sb.Append($"| `{r.Method.ToUpperInvariant()}` | `{r.Path}` | `{r.AuthPolicy}` | {(r.RequiresAudit ? "Yes" : "No")} | {(r.Idempotent ? "Yes" : "No")} | {(r.RequiresApproval ? "Yes" : "No")} | {FormatCodeOrDash(r.InputModel)} | {FormatCodeOrDash(r.OutputModel)} |\n");
        }
        sb.Append('\n');
    }

    return sb.ToString();
}

static string RenderPermissionMatrixMarkdown(IReadOnlyList<RouteMetadata> routes)
{
    var sb = new StringBuilder();
    sb.Append("# API Permission Matrix (Generated)\n\n");
    sb.Append($"Total routes: **{routes.Count}**\n\n");
    sb.Append("## Summary by Authorization Policy\n\n");
    sb.Append("| Authorization Policy | Total | GET | POST | PUT | DELETE | PATCH | Audited | Requires Approval |\n");
    sb.Append("|---|---:|---:|---:|---:|---:|---:|---:|---:|\n");

    foreach (var group in routes.GroupBy(r => r.AuthorizationPolicy, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
    {
        var list = group.ToArray();
        sb.Append($"| `{group.Key}` | {list.Length} | {list.Count(x => x.Method == "GET")} | {list.Count(x => x.Method == "POST")} | {list.Count(x => x.Method == "PUT")} | {list.Count(x => x.Method == "DELETE")} | {list.Count(x => x.Method == "PATCH")} | {list.Count(x => x.RequiresAudit)} | {list.Count(x => x.RequiresApproval)} |\n");
    }

    sb.Append('\n');
    sb.Append("## Route Matrix\n\n");
    sb.Append("| Authorization Policy | Method | Path | Module | Audit | Approval |\n");
    sb.Append("|---|---|---|---|---|---|\n");
    foreach (var r in routes.OrderBy(x => x.AuthorizationPolicy, StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Method, StringComparer.Ordinal))
    {
        sb.Append($"| `{r.AuthorizationPolicy}` | `{r.Method}` | `{r.Path}` | {r.Module} | {(r.RequiresAudit ? "Yes" : "No")} | {(r.RequiresApproval ? "Yes" : "No")} |\n");
    }

    return sb.ToString();
}

static string RenderAuditRequirementsMarkdown(IReadOnlyList<RouteInventoryEntry> routes)
{
    var audited = routes.Where(r => r.RequiresAudit).ToArray();
    var unauditedWrites = routes.Where(r => !r.RequiresAudit && r.Method is "post" or "put" or "delete" or "patch").ToArray();

    var sb = new StringBuilder();
    sb.Append("# API Audit Requirements (Generated)\n\n");
    sb.Append($"- Total routes: **{routes.Count}**\n");
    sb.Append($"- Audited routes: **{audited.Length}**\n");
    sb.Append($"- Unaudited write routes: **{unauditedWrites.Length}**\n\n");

    sb.Append("## Audited Routes\n\n");
    sb.Append("| Method | Path | Module | Auth Policy | Audit Action | Audit Resource | Approval |\n");
    sb.Append("|---|---|---|---|---|---|---|\n");
    foreach (var r in audited.OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Method, StringComparer.Ordinal))
    {
        sb.Append($"| `{r.Method.ToUpperInvariant()}` | `{r.Path}` | {r.Module} | `{r.AuthPolicy}` | {FormatCodeOrDash(r.AuditAction)} | {FormatCodeOrDash(r.AuditResource)} | {(r.RequiresApproval ? "Yes" : "No")} |\n");
    }

    sb.Append('\n');
    sb.Append("## Unaudited Write Routes\n\n");
    if (unauditedWrites.Length == 0)
    {
        sb.Append("None.\n");
    }
    else
    {
        sb.Append("| Method | Path | Module | Auth Policy |\n");
        sb.Append("|---|---|---|---|\n");
        foreach (var r in unauditedWrites.OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Method, StringComparer.Ordinal))
        {
            sb.Append($"| `{r.Method.ToUpperInvariant()}` | `{r.Path}` | {r.Module} | `{r.AuthPolicy}` |\n");
        }
    }

    return sb.ToString();
}

static string RenderIdempotencyRequirementsMarkdown(IReadOnlyList<RouteInventoryEntry> routes)
{
    var idempotent = routes.Where(r => r.Idempotent).ToArray();
    var explicitKey = idempotent.Where(r => r.Method is "post" or "patch").ToArray();
    var implicitSafe = idempotent.Where(r => r.Method is "get" or "put" or "delete").ToArray();

    var sb = new StringBuilder();
    sb.Append("# API Idempotency Requirements (Generated)\n\n");
    sb.Append($"- Total idempotent routes: **{idempotent.Length}**\n");
    sb.Append($"- Explicit `Idempotency-Key` (`POST`/`PATCH`): **{explicitKey.Length}**\n");
    sb.Append($"- Implicitly idempotent (`GET`/`PUT`/`DELETE`): **{implicitSafe.Length}**\n\n");

    sb.Append("## Explicit Idempotency-Key Routes\n\n");
    sb.Append("| Method | Path | Module | Auth Policy | Audit |\n");
    sb.Append("|---|---|---|---|---|\n");
    foreach (var r in explicitKey.OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Method, StringComparer.Ordinal))
    {
        sb.Append($"| `{r.Method.ToUpperInvariant()}` | `{r.Path}` | {r.Module} | `{r.AuthPolicy}` | {(r.RequiresAudit ? "Yes" : "No")} |\n");
    }

    sb.Append('\n');
    sb.Append("## Implicitly Idempotent Routes (`GET` / `PUT` / `DELETE`)\n\n");
    sb.Append("| Method | Path | Module | Auth Policy |\n");
    sb.Append("|---|---|---|---|\n");
    foreach (var r in implicitSafe.OrderBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.Method, StringComparer.Ordinal))
    {
        sb.Append($"| `{r.Method.ToUpperInvariant()}` | `{r.Path}` | {r.Module} | `{r.AuthPolicy}` |\n");
    }

    return sb.ToString();
}

static string FormatCodeOrDash(string? value) => string.IsNullOrWhiteSpace(value) ? "-" : $"`{value}`";
}

internal sealed class RouteExporterApiFactory(string dataRoot, string contentRoot) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseContentRoot(contentRoot);
        builder.UseEnvironment(Environments.Development);
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Development);
        builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                [VisionStudioDataRoot.ConfigurationKey] = dataRoot,
                ["RobotTcpSimulator:Enabled"] = "false"
            }));
        return base.CreateHost(builder);
    }
}
