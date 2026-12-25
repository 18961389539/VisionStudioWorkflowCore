using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using VisionStudio.Api.Infrastructure;

namespace VisionStudio.Api.Tests;

public sealed class ProblemDetailsAndCorrelationTests
{
    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "VisionStudio.Api";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static (DefaultHttpContext Context, MemoryStream Body) CreateProblemContext(string? correlationHeader = null)
    {
        var services = new ServiceCollection();
        services.AddProblemDetails(options => options.CustomizeProblemDetails = ApiExceptionHandler.CustomizeProblemDetails);
        services.AddLogging();
        var provider = services.BuildServiceProvider();

        var context = new DefaultHttpContext
        {
            RequestServices = provider
        };
        context.Request.Path = "/api/test/error";
        if (correlationHeader is not null)
            context.Request.Headers[RequestCorrelation.HeaderName] = correlationHeader;

        var body = new MemoryStream();
        context.Response.Body = body;
        return (context, body);
    }

    [Theory]
    [InlineData("validation", typeof(ArgumentException), 400, "https://visionstudio/errors/validation")]
    [InlineData("forbidden", typeof(UnauthorizedAccessException), 403, "https://visionstudio/errors/forbidden")]
    [InlineData("not-found", typeof(KeyNotFoundException), 404, "https://visionstudio/errors/not-found")]
    [InlineData("timeout", typeof(TimeoutException), 503, "https://visionstudio/errors/timeout")]
    public async Task ExceptionHandler_MapsStandardErrorTypes_AndIncludesCorrelationId(
        string _, Type exceptionType, int expectedStatus, string expectedType)
    {
        var (context, body) = CreateProblemContext("corr-map-123");
        var services = context.RequestServices.GetRequiredService<IProblemDetailsService>();
        var handler = new ApiExceptionHandler(
            services,
            new StubHostEnvironment(Environments.Production),
            NullLogger<ApiExceptionHandler>.Instance);

        var exception = (Exception)Activator.CreateInstance(exceptionType, "sensitive-detail-check")!;
        var handled = await handler.TryHandleAsync(context, exception, CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(expectedStatus, context.Response.StatusCode);
        Assert.Equal("corr-map-123", context.Response.Headers[RequestCorrelation.HeaderName].ToString());

        body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(body);
        var root = doc.RootElement;
        Assert.Equal(expectedType, root.GetProperty("type").GetString());
        Assert.Equal(expectedStatus, root.GetProperty("status").GetInt32());
        Assert.Equal("corr-map-123", root.GetProperty("correlationId").GetString());
        Assert.False(root.TryGetProperty("diagnostics", out JsonElement _));
    }

    [Fact]
    public async Task InternalServerError_HidesDetailsInProduction_AndExposesDiagnosticsInDevelopment()
    {
        var (prodCtx, prodBody) = CreateProblemContext("corr-prod-1");
        var prodHandler = new ApiExceptionHandler(
            prodCtx.RequestServices.GetRequiredService<IProblemDetailsService>(),
            new StubHostEnvironment(Environments.Production),
            NullLogger<ApiExceptionHandler>.Instance);

        await prodHandler.TryHandleAsync(prodCtx, new Exception("secret-sql-error"), CancellationToken.None);
        prodBody.Position = 0;
        using (var prodDoc = await JsonDocument.ParseAsync(prodBody))
        {
            var root = prodDoc.RootElement;
            Assert.Equal(500, root.GetProperty("status").GetInt32());
            Assert.Equal("https://visionstudio/errors/internal", root.GetProperty("type").GetString());
            Assert.Equal("An unexpected server error occurred.", root.GetProperty("detail").GetString());
            Assert.Equal("corr-prod-1", root.GetProperty("correlationId").GetString());
            Assert.False(root.TryGetProperty("diagnostics", out _));
        }

        var (devCtx, devBody) = CreateProblemContext("corr-dev-1");
        var devHandler = new ApiExceptionHandler(
            devCtx.RequestServices.GetRequiredService<IProblemDetailsService>(),
            new StubHostEnvironment(Environments.Development),
            NullLogger<ApiExceptionHandler>.Instance);

        await devHandler.TryHandleAsync(devCtx, new Exception("secret-sql-error"), CancellationToken.None);
        devBody.Position = 0;
        using (var devDoc = await JsonDocument.ParseAsync(devBody))
        {
            var root = devDoc.RootElement;
            Assert.Equal(500, root.GetProperty("status").GetInt32());
            Assert.Equal("secret-sql-error", root.GetProperty("detail").GetString());
            Assert.Equal("corr-dev-1", root.GetProperty("correlationId").GetString());
            Assert.True(root.TryGetProperty("diagnostics", out var diagnostics));
            Assert.Equal("System.Exception", diagnostics.GetProperty("exceptionType").GetString());
        }
    }

    [Fact]
    public async Task HttpPipeline_EchoesCorrelationIdHeader_AndIncludesItInProblemDetails()
    {
        using var factory = new SecureVisionStudioApiFactory();
        using var client = factory.CreateFreshClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/catalog");
        request.Headers.Add(RequestCorrelation.HeaderName, "trace-ui-999");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("trace-ui-999", response.Headers.GetValues(RequestCorrelation.HeaderName).Single());

        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        var root = doc.RootElement;
        Assert.Equal("https://visionstudio/errors/unauthorized", root.GetProperty("type").GetString());
        Assert.Equal("trace-ui-999", root.GetProperty("correlationId").GetString());
    }
}
