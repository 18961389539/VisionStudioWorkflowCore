using Microsoft.Extensions.Options;

namespace VisionStudio.Api.Infrastructure;

/// <summary>
/// 固定值的 <see cref="IOptionsMonitor{TOptions}"/>（2026-12-01）。
///
/// 用途只有一个：让"不需要配置系统的场景"（单元测试、CLI 工具、便利构造函数）也能满足
/// 需要 monitor 的构造签名，而不必为这些场景额外搭一套 IConfiguration。
/// 它明确不实现变更通知——<see cref="OnChange"/> 返回 null，因为值本来就是常量。
/// </summary>
public sealed class FixedOptionsMonitor<T>(T value) : IOptionsMonitor<T> where T : class
{
    public T CurrentValue => value;

    public T Get(string? name) => value;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
