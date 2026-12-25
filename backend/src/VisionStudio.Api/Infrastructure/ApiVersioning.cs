using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.Primitives;

namespace VisionStudio.Api.Infrastructure;

public static class ApiVersionConstants
{
    public const string CurrentVersion = VisionStudio.Abstractions.VisionStudioVersionInfo.ApiMajorVersion;
    public const string PathPrefix = "/api/v1";
    public const string LegacyPrefix = "/api";
    public const string VersionHeaderName = "X-API-Version";
    public const string SupportedVersionsHeaderName = "api-supported-versions";
    public const string DeprecatedAliasHeaderName = "X-API-Deprecated-Alias";
    private const string ItemKey = "VisionStudio.ApiVersion";

    public static string? Get(HttpContext context)
        => context.Items.TryGetValue(ItemKey, out var value) ? value as string : null;

    internal static void Set(HttpContext context, string version)
        => context.Items[ItemKey] = version;

    public static bool IsSupportedVersionToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return true;
        var normalized = token.Trim();
        return string.Equals(normalized, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "1.0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "v1", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// API 版本协商与响应头中间件：
/// 1. 识别 /api/v1/... 与兼容别名 /api/...；
/// 2. 校验可选的 X-API-Version 请求头或 api-version 查询参数；
/// 3. 统一输出 X-API-Version、api-supported-versions，以及对旧 /api/... 别名输出 X-API-Deprecated-Alias。
/// </summary>
public sealed class ApiVersionMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        var isV1Path = path.StartsWithSegments(ApiVersionConstants.PathPrefix, StringComparison.OrdinalIgnoreCase);
        var isLegacyApiPath = !isV1Path && path.StartsWithSegments(ApiVersionConstants.LegacyPrefix, StringComparison.OrdinalIgnoreCase);

        if (!isV1Path && !isLegacyApiPath)
            return next(context);

        var requestedHeader = context.Request.Headers[ApiVersionConstants.VersionHeaderName].FirstOrDefault();
        var requestedQuery = context.Request.Query["api-version"].FirstOrDefault();
        var requested = !string.IsNullOrWhiteSpace(requestedHeader) ? requestedHeader : requestedQuery;

        if (!ApiVersionConstants.IsSupportedVersionToken(requested))
        {
            throw new ApiUnsupportedApiVersionException(
                $"API version '{requested}' is not supported. Supported versions: {ApiVersionConstants.CurrentVersion}.");
        }

        ApiVersionConstants.Set(context, ApiVersionConstants.CurrentVersion);
        if (context.Request.Headers.ContainsKey(IdempotencyContext.HeaderName))
            context.Request.EnableBuffering();

        context.Response.OnStarting(() =>
        {
            context.Response.Headers[ApiVersionConstants.VersionHeaderName] = ApiVersionConstants.CurrentVersion;
            context.Response.Headers[ApiVersionConstants.SupportedVersionsHeaderName] = ApiVersionConstants.CurrentVersion;
            if (isLegacyApiPath)
                context.Response.Headers[ApiVersionConstants.DeprecatedAliasHeaderName] = "true";
            return Task.CompletedTask;
        });

        return next(context);
    }
}

/// <summary>
/// 收集所有 /api/... 端点并自动镜像生成 /api/v1/... 双路径端点，保持原有路由、认证、审计、关键操作元数据与 OpenAPI 契约完全一致。
/// </summary>
internal sealed class VersionedEndpointRouteBuilder(IEndpointRouteBuilder inner) : IEndpointRouteBuilder
{
    private readonly List<EndpointDataSource> _capturedSources = [];

    public IServiceProvider ServiceProvider => inner.ServiceProvider;
    public ICollection<EndpointDataSource> DataSources => _capturedSources;

    public IApplicationBuilder CreateApplicationBuilder() => inner.CreateApplicationBuilder();

    public void Commit()
    {
        foreach (var source in _capturedSources)
            inner.DataSources.Add(source);

        inner.DataSources.Add(new VersionedApiEndpointDataSource(_capturedSources));
    }
}

internal sealed class VersionedApiEndpointDataSource(IReadOnlyList<EndpointDataSource> sources) : EndpointDataSource
{
    public override IReadOnlyList<Endpoint> Endpoints
    {
        get
        {
            var result = new List<Endpoint>();
            foreach (var source in sources)
            {
                foreach (var endpoint in source.Endpoints)
                {
                    if (endpoint is not RouteEndpoint routeEndpoint)
                        continue;

                    var rawText = routeEndpoint.RoutePattern.RawText;
                    if (string.IsNullOrEmpty(rawText)
                        || !rawText.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                        || rawText.StartsWith("/api/v1/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var v1Raw = "/api/v1/" + rawText[5..];
                    var v1Pattern = RoutePatternFactory.Parse(v1Raw);

                    var metadataItems = new List<object>(routeEndpoint.Metadata.Count);
                    foreach (var item in routeEndpoint.Metadata)
                    {
                        if (item is IEndpointNameMetadata endpointName)
                        {
                            metadataItems.Add(new EndpointNameMetadata($"v1:{endpointName.EndpointName}"));
                            continue;
                        }
                        if (item is IRouteNameMetadata routeName && !string.IsNullOrEmpty(routeName.RouteName))
                        {
                            metadataItems.Add(new RouteNameMetadata($"v1:{routeName.RouteName}"));
                            continue;
                        }
                        metadataItems.Add(item);
                    }

                    var cloned = new RouteEndpoint(
                        routeEndpoint.RequestDelegate!,
                        v1Pattern,
                        routeEndpoint.Order,
                        new EndpointMetadataCollection(metadataItems),
                        $"v1: {routeEndpoint.DisplayName}");

                    result.Add(cloned);
                }
            }
            return result;
        }
    }

    public override IChangeToken GetChangeToken()
        => sources.Count == 1
            ? sources[0].GetChangeToken()
            : new CompositeChangeToken(sources.Select(s => s.GetChangeToken()).ToList());
}
