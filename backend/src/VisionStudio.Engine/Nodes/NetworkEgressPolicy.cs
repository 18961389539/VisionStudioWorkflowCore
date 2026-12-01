using System.Net;
using System.Net.Sockets;

namespace VisionStudio.Engine.Nodes;

/// <summary>
/// Default-deny egress guard shared by outbound HTTP nodes. Loopback, link-local, private,
/// CGNAT and metadata ranges are blocked unless the recipe explicitly opts into an audited
/// isolated network. Every redirect hop must pass the same check.
/// </summary>
internal static class NetworkEgressPolicy
{
    // 测试钩子：回归用例模拟 DNS rebinding（校验后 DNS 答案翻转），生产路径始终走系统 DNS。
    private static readonly AsyncLocal<Func<string, CancellationToken, Task<IPAddress[]>>?> ResolutionOverride = new();

    public static async Task EnsureAllowedAsync(Uri uri, bool allowPrivateNetwork, string nodeType, CancellationToken cancellationToken)
    {
        if (allowPrivateNetwork) return;
        if (uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"{nodeType} URL must use http or https.");
        await EnsureHostAllowedAsync(uri.DnsSafeHost, allowPrivateNetwork: false, nodeType, cancellationToken).ConfigureAwait(false);
    }

    public static async Task EnsureHostAllowedAsync(string host, bool allowPrivateNetwork, string nodeType, CancellationToken cancellationToken)
    {
        if (allowPrivateNetwork) return;
        await ResolveAllowedHostAddressesAsync(host, allowPrivateNetwork: false, nodeType, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 校验并返回本跳允许建连的地址集合。连接层只允许连接这些 IP（见 <see cref="HttpConnectionPinning"/>）：
    /// 校验与建连共用同一份解析结果，中间不再解析 DNS，消除 rebinding TOCTOU 窗口。
    /// </summary>
    public static Task<IPAddress[]> ResolveAllowedAddressesAsync(Uri uri, bool allowPrivateNetwork, string nodeType, CancellationToken cancellationToken)
    {
        if (uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"{nodeType} URL must use http or https.");
        return ResolveAllowedHostAddressesAsync(uri.DnsSafeHost, allowPrivateNetwork, nodeType, cancellationToken);
    }

    private static async Task<IPAddress[]> ResolveAllowedHostAddressesAsync(string host, bool allowPrivateNetwork, string nodeType, CancellationToken cancellationToken)
    {
        var addresses = await ResolveHostAddressesAsync(host, nodeType, cancellationToken).ConfigureAwait(false);
        if (allowPrivateNetwork) return addresses;
        var blocked = addresses.FirstOrDefault(IsBlockedAddress);
        if (blocked is not null)
            throw new InvalidOperationException(
                $"{nodeType}.egressDenied: '{host}' resolves to non-public address {blocked}. Loopback, link-local, private, CGNAT and metadata endpoints are blocked by default; set allowPrivateNetwork=true only for an audited isolated network.");
        return addresses;
    }

    private static async Task<IPAddress[]> ResolveHostAddressesAsync(string host, string nodeType, CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
            addresses = [literal];
        else if (ResolutionOverride.Value is { } resolve)
            addresses = await resolve(host, cancellationToken).ConfigureAwait(false);
        else
        {
            try { addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                throw new InvalidOperationException($"{nodeType}.egressResolveFailed: host '{host}' could not be resolved; {ex.Message}", ex);
            }
        }
        if (addresses.Length == 0)
            throw new InvalidOperationException($"{nodeType}.egressResolveFailed: host '{host}' resolved to no addresses.");
        return addresses;
    }

    internal static IDisposable OverrideResolution(Func<string, CancellationToken, Task<IPAddress[]>> resolver)
    {
        var previous = ResolutionOverride.Value;
        ResolutionOverride.Value = resolver;
        return new Scope(() => ResolutionOverride.Value = previous);
    }

    public static bool IsBlockedAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] is 0 or 10 or 127
                || b[0] == 169 && b[1] == 254
                || b[0] == 172 && b[1] is >= 16 and <= 31
                || b[0] == 192 && b[1] == 168
                || b[0] == 100 && b[1] is >= 64 and <= 127
                || b[0] >= 224;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0xff || (b[0] & 0xfe) == 0xfc;
        }
        return true;
    }

    private sealed class Scope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

/// <summary>
/// 连接级 IP 固定：建连只允许连接 egress 校验解析出的地址（ConnectCallback 不再二次解析 DNS），
/// 消除校验与 SendAsync 之间的 DNS rebinding TOCTOU 窗口。未经校验固定的连接一律失败关闭。
/// </summary>
internal static class HttpConnectionPinning
{
    private static readonly AsyncLocal<Pin?> Current = new();
    // 测试钩子：记录或替代真实 socket 建连（验证"连接目标 IP == 校验 IP"），生产路径始终用真实连接。
    private static readonly AsyncLocal<Func<string, int, IPAddress, CancellationToken, ValueTask<Stream>>?> ConnectOverride = new();

    /// <summary>生产共享客户端与回归测试使用同一套 ConnectCallback 接线。</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        // 出网校验的语义是"直接连接已校验的那个 IP"（2026-12-01）。SocketsHttpHandler 默认跟随
        // 系统代理（HTTP_PROXY / HTTPS_PROXY / WinHTTP），此时 ConnectCallback 拿到的是**代理**的
        // 地址而不是目标地址：校验会把它判为越界并失败关闭，表现为"配了代理的机器上该节点完全不可用"
        // （回归测试里体现为 connection to '127.0.0.1:<proxy-port>' was rejected）。
        // 这里显式禁用代理。需要走代理的部署应在网络层做透明转发，而不是让节点内混用
        // "IP 固定"与"代理转发"两种互相矛盾的连接语义。
        UseProxy = false,
        ConnectCallback = (context, cancellationToken) =>
            ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, cancellationToken)
    };

    public static IDisposable Begin(string host, IReadOnlyList<IPAddress> addresses)
    {
        var previous = Current.Value;
        Current.Value = new Pin(host, addresses);
        return new Scope(() => Current.Value = previous);
    }

    public static async ValueTask<Stream> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        var pin = Current.Value ?? throw new HttpRequestException(
            $"output.httpRequest.connectWithoutEgressValidation: refused to connect to '{host}:{port}' because no egress check pinned the destination address.");
        // 允许两种合法形态（2026-12-01 修正）：
        //   1) host 与校验时的 host 同名（域名原样传到 ConnectCallback）；
        //   2) host 本身就是校验通过的 IP 字面量。
        // 第 2 种不是放松校验——它恰恰是"只连已校验地址"的本意。SocketsHttpHandler 在某些
        // 连接路径上把已解析的 IP 作为 DnsEndPoint.Host 传进来（而不是原始域名），
        // 旧实现只做 SameHost(host, pin.Host)，于是把一次已校验的合法连接判成越界并失败关闭。
        if (!IsAllowedDestination(host, pin))
            throw new HttpRequestException(
                $"output.httpRequest.connectOutsideValidatedAddresses: connection to '{host}:{port}' was rejected; only '{pin.Host}' passed the egress check.");
        Exception? last = null;
        foreach (var address in pin.Addresses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (ConnectOverride.Value is { } connect)
                    return await connect(host, port, address, cancellationToken).ConfigureAwait(false);
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { last = ex; }
        }
        throw new HttpRequestException($"output.httpRequest.connectFailed: could not reach any address validated for '{host}:{port}'.", last);
    }

    /// <summary>目标是否落在本次校验的范围内：同名 host，或该校验通过的具体 IP。</summary>
    private static bool IsAllowedDestination(string host, Pin pin)
    {
        if (SameHost(host, pin.Host)) return true;
        var normalized = host.Trim('[', ']');
        return IPAddress.TryParse(normalized, out var hostAddress)
            && pin.Addresses.Any(candidate => candidate.Equals(hostAddress));
    }

    internal static IDisposable OverrideConnect(Func<string, int, IPAddress, CancellationToken, ValueTask<Stream>> connect)
    {
        var previous = ConnectOverride.Value;
        ConnectOverride.Value = connect;
        return new Scope(() => ConnectOverride.Value = previous);
    }

    private static bool SameHost(string left, string right)
    {
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return true;
        var normalizedLeft = left.Trim('[', ']');
        var normalizedRight = right.Trim('[', ']');
        if (string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(normalizedLeft, out var leftAddress)
            && IPAddress.TryParse(normalizedRight, out var rightAddress)
            && leftAddress.Equals(rightAddress);
    }

    private sealed record Pin(string Host, IReadOnlyList<IPAddress> Addresses);

    private sealed class Scope(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}
