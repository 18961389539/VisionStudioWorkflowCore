using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Tests;

public sealed class RouteMetadataTests : IClassFixture<VisionStudioApiFactory>
{
    private readonly VisionStudioApiFactory _factory;

    public RouteMetadataTests(VisionStudioApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void RegisteredEndpoints_MatchCommittedRouteInventory_WithStableOrdering()
    {
        var dataSources = _factory.Services.GetRequiredService<IEnumerable<EndpointDataSource>>();
        var extracted = RouteInventoryExtractor.Extract(dataSources);

        Assert.True(extracted.Count > 500, $"Expected > 500 routes, got {extracted.Count}");

        var sortedKeys = extracted
            .Select(r => (r.Method, r.Path))
            .OrderBy(k => k.Method, StringComparer.Ordinal)
            .ThenBy(k => k.Path, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(sortedKeys, extracted.Select(r => (r.Method, r.Path)).ToArray());

        var repoRoot = FindRepoRoot();
        var inventoryPath = Path.Combine(repoRoot, "contracts", "api-route-inventory.json");
        Assert.True(File.Exists(inventoryPath), $"Missing {inventoryPath}");

        using var doc = JsonDocument.Parse(File.ReadAllText(inventoryPath));
        var committedKeys = doc.RootElement
            .GetProperty("routes")
            .EnumerateArray()
            .Select(r => (
                Method: r.GetProperty("method").GetString() ?? string.Empty,
                Path: r.GetProperty("path").GetString() ?? string.Empty))
            .ToHashSet();

        var extractedKeys = extracted.Select(r => (r.Method, r.Path)).ToHashSet();
        var missing = extractedKeys.Except(committedKeys).OrderBy(k => k.Method).ThenBy(k => k.Path).ToArray();
        var extra = committedKeys.Except(extractedKeys).OrderBy(k => k.Method).ThenBy(k => k.Path).ToArray();

        Assert.True(
            missing.Length == 0 && extra.Length == 0,
            $"Route inventory drift! Missing=[{string.Join(", ", missing.Select(x => $"{x.Method.ToUpperInvariant()} {x.Path}"))}], " +
            $"Extra=[{string.Join(", ", extra.Select(x => $"{x.Method.ToUpperInvariant()} {x.Path}"))}]. " +
            "Run: dotnet run --project backend/src/VisionStudio.RouteExporter/VisionStudio.RouteExporter.csproj -- --write");
    }

    [Fact]
    public void ProductionWriteRoutes_RequireAuthorizationAndAudit()
    {
        var dataSources = _factory.Services.GetRequiredService<IEnumerable<EndpointDataSource>>();
        var routes = RouteInventoryExtractor.Extract(dataSources).Select(r => r.ToRouteMetadata()).ToArray();

        var productionWrites = routes.Where(r =>
            r.Method is "POST" or "PUT" or "DELETE" or "PATCH"
            && (r.Path.StartsWith("/api/production", StringComparison.OrdinalIgnoreCase)
                || r.Path.StartsWith("/api/station-handshake", StringComparison.OrdinalIgnoreCase)
                || r.Path.StartsWith("/api/defect", StringComparison.OrdinalIgnoreCase)
                || r.Path.StartsWith("/api/model-packages", StringComparison.OrdinalIgnoreCase)
                || r.Path.StartsWith("/api/ocr/templates", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.NotEmpty(productionWrites);
        foreach (var route in productionWrites)
        {
            Assert.False(
                string.Equals(route.AuthorizationPolicy, "Anonymous", StringComparison.OrdinalIgnoreCase),
                $"Production write route must not be Anonymous: {route.Method} {route.Path}");
            Assert.True(
                route.RequiresAudit,
                $"Production write route must require audit: {route.Method} {route.Path}");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "backend", "VisionStudio.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root.");
    }
}
