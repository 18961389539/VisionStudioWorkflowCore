using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using VisionStudio.Engine;
using VisionStudio.Engine.Diagnostics;

namespace VisionStudio.Api.Hosting;

public sealed class OpenTelemetryExportOptions
{
    public string ServiceName { get; set; } = "VisionStudio";

    public bool OtlpEnabled { get; set; }

    public string OtlpEndpoint { get; set; } = "http://127.0.0.1:4317";

    /// <summary>grpc 或 http。http 使用 OTLP/HTTP protobuf。</summary>
    public string OtlpProtocol { get; set; } = "grpc";

    public int SampleIntervalMs { get; set; } = 1000;
}

internal static class OpenTelemetryRegistration
{
    public static IServiceCollection AddVisionObservability(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("OpenTelemetry").Get<OpenTelemetryExportOptions>() ?? new OpenTelemetryExportOptions();
        services.Configure<OpenTelemetryExportOptions>(configuration.GetSection("OpenTelemetry"));
        Uri? endpoint = null;
        if (options.OtlpEnabled)
        {
            if (!Uri.TryCreate(options.OtlpEndpoint, UriKind.Absolute, out endpoint))
                throw new InvalidOperationException("OpenTelemetry:OtlpEndpoint must be an absolute URI when OtlpEnabled is true.");
        }

        var protocol = options.OtlpProtocol.Equals("http", StringComparison.OrdinalIgnoreCase)
            ? OtlpExportProtocol.HttpProtobuf
            : OtlpExportProtocol.Grpc;
        var serviceName = string.IsNullOrWhiteSpace(options.ServiceName) ? "VisionStudio" : options.ServiceName.Trim();

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName, serviceVersion: NodeContractCatalog.CurrentRuntimeVersion))
            .WithTracing(tracing =>
            {
                tracing.AddSource(EngineTelemetry.SourceName);
                tracing.AddAspNetCoreInstrumentation(instrumentation =>
                {
                    instrumentation.Filter = context => !IsObservabilityPath(context.Request.Path);
                });
                if (endpoint is not null)
                    tracing.AddOtlpExporter(exporter =>
                    {
                        exporter.Endpoint = endpoint;
                        exporter.Protocol = protocol;
                    });
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(ObservabilitySignals.MeterName);
                metrics.AddRuntimeInstrumentation();
                metrics.AddAspNetCoreInstrumentation();
                if (endpoint is not null)
                    metrics.AddOtlpExporter(exporter =>
                    {
                        exporter.Endpoint = endpoint;
                        exporter.Protocol = protocol;
                    });
            });
        return services;
    }

    private static bool IsObservabilityPath(PathString path)
    {
        var value = path.Value ?? string.Empty;
        return value.StartsWith("/api/diagnostics/metrics", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/api/observability", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("/openapi", StringComparison.OrdinalIgnoreCase);
    }
}
