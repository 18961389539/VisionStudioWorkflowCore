using Microsoft.AspNetCore.Authorization;
using VisionStudio.Api.Security;

namespace VisionStudio.Api.Modules;

/// <summary>
/// 强类型审计定义：每个业务边界在 &lt;Boundary&gt;Audit.cs 中集中声明自己的 Action / Resource，
/// 避免硬编码字符串散落在 Endpoint 文件中。
/// </summary>
public sealed record ApiAuditDefinition(string Action, string Resource);

/// <summary>
/// API 业务边界模块契约：统一每个宿主边界的 DI 注册、授权策略注册与端点映射入口。
/// </summary>
public interface IApiModule
{
    static abstract string ModuleName { get; }
    static abstract void ConfigureServices(IServiceCollection services, IConfiguration configuration, IWebHostEnvironment environment, string dataRoot);
    static abstract void ConfigureAuthorization(AuthorizationBuilder authorization);
    static abstract void MapEndpoints(IEndpointRouteBuilder endpoints);
}

public static class ApiModuleEndpointExtensions
{
    public static TBuilder WithAudit<TBuilder>(this TBuilder builder, ApiAuditDefinition definition)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithAudit(definition.Action, definition.Resource);

    public static TBuilder WithServiceUsageAudit<TBuilder>(this TBuilder builder, ApiAuditDefinition definition)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithServiceUsageAudit(definition.Action, definition.Resource);

    public static TBuilder RequireEngineer<TBuilder>(this TBuilder builder, ApiAuditDefinition definition)
        where TBuilder : IEndpointConventionBuilder
        => builder.RequireEngineer(definition.Action, definition.Resource);

    public static TBuilder RequireOperator<TBuilder>(this TBuilder builder, ApiAuditDefinition definition)
        where TBuilder : IEndpointConventionBuilder
        => builder.RequireOperator(definition.Action, definition.Resource);

    public static TBuilder RequireAdministrator<TBuilder>(this TBuilder builder, ApiAuditDefinition definition)
        where TBuilder : IEndpointConventionBuilder
        => builder.RequireAdministrator(definition.Action, definition.Resource);

    public static TBuilder RequireResultsRead<TBuilder>(this TBuilder builder, ApiAuditDefinition definition)
        where TBuilder : IEndpointConventionBuilder
        => builder.RequireResultsRead(definition.Action, definition.Resource);

    public static TBuilder RequireDeviceEdit<TBuilder>(this TBuilder builder, ApiAuditDefinition definition)
        where TBuilder : IEndpointConventionBuilder
        => builder.RequireDeviceEdit(definition.Action, definition.Resource);
}
