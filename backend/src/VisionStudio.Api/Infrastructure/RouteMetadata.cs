using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Primitives;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Infrastructure;

public sealed record RouteMetadata(
    string Method,
    string Path,
    string Module,
    string AuthorizationPolicy,
    bool Idempotent,
    bool RequiresAudit,
    bool RequiresApproval);

public sealed record RouteModuleMetadata(string Module);

public sealed record RouteInventoryEntry(
    string Method,
    string Path,
    string Module,
    string AuthPolicy,
    bool RuntimeOnlyAllowed,
    bool Idempotent,
    bool OfflineAllowed,
    bool RequiresAudit,
    bool RequiresApproval,
    string? AuditAction,
    string? AuditResource,
    string? InputModel,
    string? OutputModel)
{
    public RouteMetadata ToRouteMetadata() => new(
        Method.ToUpperInvariant(),
        Path,
        Module,
        AuthPolicy,
        Idempotent,
        RequiresAudit,
        RequiresApproval);
}

internal sealed class ModuleScopedEndpointRouteBuilder(IEndpointRouteBuilder inner, string module) : IEndpointRouteBuilder
{
    private readonly List<EndpointDataSource> _localSources = [];

    public IServiceProvider ServiceProvider => inner.ServiceProvider;
    public ICollection<EndpointDataSource> DataSources => _localSources;

    public IApplicationBuilder CreateApplicationBuilder() => inner.CreateApplicationBuilder();

    public void Commit()
    {
        foreach (var source in _localSources)
            inner.DataSources.Add(new ModuleTaggedEndpointDataSource(source, module));
    }
}

internal sealed class ModuleTaggedEndpointDataSource(EndpointDataSource inner, string module) : EndpointDataSource
{
    private readonly RouteModuleMetadata _moduleMetadata = new(module);

    public override IReadOnlyList<Endpoint> Endpoints => inner.Endpoints.Select(AttachModule).ToArray();

    public override IChangeToken GetChangeToken() => inner.GetChangeToken();

    private Endpoint AttachModule(Endpoint endpoint)
    {
        if (endpoint is not RouteEndpoint routeEndpoint)
            return endpoint;

        if (routeEndpoint.Metadata.GetMetadata<RouteModuleMetadata>() is not null)
            return routeEndpoint;

        var items = new List<object>(routeEndpoint.Metadata.Count + 1);
        items.AddRange(routeEndpoint.Metadata);
        items.Add(_moduleMetadata);

        return new RouteEndpoint(
            routeEndpoint.RequestDelegate!,
            routeEndpoint.RoutePattern,
            routeEndpoint.Order,
            new EndpointMetadataCollection(items),
            routeEndpoint.DisplayName);
    }
}

public static class RouteInventoryExtractor
{
    private static readonly HashSet<string> CloudOnlyAiPaths = new(StringComparer.OrdinalIgnoreCase)
    {
        "/api/ai/investigate",
        "/api/ai/workflows/refactor",
        "/api/ai/solutions/propose"
    };

    private static readonly Dictionary<string, string> PolicyAliasMap = new(StringComparer.Ordinal)
    {
        [SecurityPolicies.Operator] = "Operator",
        [SecurityPolicies.Engineer] = "Engineer",
        [SecurityPolicies.Administrator] = "Administrator",
        [SecurityPolicies.ProcessEdit] = "ProcessEdit",
        [SecurityPolicies.VisionEdit] = "VisionEdit",
        [SecurityPolicies.DeviceEdit] = "DeviceEdit",
        [SecurityPolicies.AuditRead] = "AuditRead",
        [SecurityPolicies.ResultsRead] = "ResultsRead",
        [SecurityPolicies.RunTrigger] = "RunTrigger",
        [SecurityPolicies.StationRead] = "StationRead",
        [SecurityPolicies.StationDelivery] = "StationDelivery",
        [SecurityPolicies.StationControl] = "StationControl",
    };

    public static IReadOnlyList<RouteInventoryEntry> Extract(IEnumerable<EndpointDataSource> dataSources)
    {
        var entries = new Dictionary<(string Method, string Path), RouteInventoryEntry>();

        foreach (var source in dataSources)
        {
            if (source is VersionedApiEndpointDataSource)
                continue;

            foreach (var endpoint in source.Endpoints)
            {
                if (endpoint is not RouteEndpoint routeEndpoint)
                    continue;

                var rawPath = routeEndpoint.RoutePattern.RawText;
                if (string.IsNullOrWhiteSpace(rawPath))
                    continue;

                if (!rawPath.StartsWith('/'))
                    rawPath = "/" + rawPath;

                // Include all API routes and /healthz, /health/* (exclude SignalR hubs, OpenAPI document, static fallbacks)
                if (!rawPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(rawPath, "/api", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(rawPath, "/healthz", StringComparison.OrdinalIgnoreCase) &&
                    !rawPath.StartsWith("/health/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Exclude /api/v1/ mirrors if any leaked outside VersionedApiEndpointDataSource
                if (rawPath.StartsWith("/api/v1/", StringComparison.OrdinalIgnoreCase))
                    continue;

                var httpMethods = routeEndpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
                if (httpMethods is null || httpMethods.Count == 0)
                    continue;

                var module = routeEndpoint.Metadata.GetMetadata<RouteModuleMetadata>()?.Module ?? "General";
                var authPolicy = ResolveAuthPolicy(routeEndpoint.Metadata);

                var auditMeta = routeEndpoint.Metadata.GetMetadata<AuditActionMetadata>();
                var serviceAuditMeta = routeEndpoint.Metadata.GetMetadata<ServiceUsageAuditMetadata>();
                var requiresAudit = auditMeta is not null || serviceAuditMeta is not null;
                var auditAction = auditMeta?.Action ?? serviceAuditMeta?.Action;
                var auditResource = auditMeta?.Resource ?? serviceAuditMeta?.Resource;

                var criticalMeta = routeEndpoint.Metadata.GetMetadata<CriticalActionMetadata>();
                var requiresApproval = criticalMeta is not null
                    && CriticalActionCatalog.Find(criticalMeta.ActionId)?.Mode == CriticalActionMode.Approve;

                var idempotencyMeta = routeEndpoint.Metadata.GetMetadata<IdempotencyMetadata>();
                var inputModel = ResolveInputModel(routeEndpoint.Metadata);
                var outputModel = ResolveOutputModel(routeEndpoint.Metadata);

                foreach (var rawMethod in httpMethods)
                {
                    var method = rawMethod.ToLowerInvariant();
                    if (method is not ("get" or "post" or "put" or "delete" or "patch"))
                        continue;

                    var idempotent = method is "get" or "put" or "delete" || idempotencyMeta is not null;
                    var runtimeOnlyAllowed = method is "get" or "head" or "options"
                        || RuntimeOnlyPolicy.IsMutationAllowed(rawPath, rawMethod);
                    var offlineAllowed = !CloudOnlyAiPaths.Contains(rawPath);

                    var entry = new RouteInventoryEntry(
                        method,
                        rawPath,
                        module,
                        authPolicy,
                        runtimeOnlyAllowed,
                        idempotent,
                        offlineAllowed,
                        requiresAudit,
                        requiresApproval,
                        auditAction,
                        auditResource,
                        inputModel,
                        outputModel);

                    entries.TryAdd((method, rawPath), entry);
                }
            }
        }

        return entries.Values
            .OrderBy(e => e.Method, StringComparer.Ordinal)
            .ThenBy(e => e.Path, StringComparer.Ordinal)
            .ToArray();
    }

    private static string ResolveAuthPolicy(EndpointMetadataCollection metadata)
    {
        if (metadata.GetMetadata<IAllowAnonymous>() is not null)
            return "Anonymous";

        var authorizeData = metadata.GetOrderedMetadata<IAuthorizeData>();
        if (authorizeData.Count == 0)
            return "Authenticated";

        // Endpoint-level policies appear after group-level policies; pick the last explicit policy.
        string? explicitPolicy = null;
        foreach (var item in authorizeData)
        {
            if (!string.IsNullOrWhiteSpace(item.Policy))
                explicitPolicy = item.Policy;
        }

        if (explicitPolicy is null)
            return "Authenticated";

        return PolicyAliasMap.TryGetValue(explicitPolicy, out var alias)
            ? alias
            : explicitPolicy;
    }

    private static string? ResolveInputModel(EndpointMetadataCollection metadata)
    {
        var accepts = metadata.GetOrderedMetadata<IAcceptsMetadata>();
        foreach (var item in accepts)
        {
            if (item.RequestType is not null && !IsInfraType(item.RequestType))
                return FormatTypeName(item.RequestType);
        }

        return null;
    }

    private static string? ResolveOutputModel(EndpointMetadataCollection metadata)
    {
        var produces = metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>();
        foreach (var item in produces)
        {
            if (item.StatusCode is >= 200 and < 300 && item.Type is not null && item.Type != typeof(void))
                return FormatTypeName(item.Type);
        }

        return null;
    }

    private static bool IsInfraType(Type type)
    {
        return type == typeof(string)
            || type == typeof(IFormFile)
            || type == typeof(IFormFileCollection)
            || type == typeof(Stream)
            || type.IsPrimitive;
    }

    internal static string FormatTypeName(Type type)
    {
        if (!type.IsGenericType)
            return type.Name;

        var name = type.Name;
        var tickIndex = name.IndexOf('`');
        if (tickIndex >= 0)
            name = name[..tickIndex];

        var args = string.Join(", ", type.GetGenericArguments().Select(FormatTypeName));
        return $"{name}<{args}>";
    }
}
