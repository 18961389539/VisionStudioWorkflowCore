using System.Collections.Concurrent;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace VisionStudio.Engine.Device;

/// <summary>TCP 请求节点的连接目标与 TLS 选项（值相等即共享池项）。</summary>
public sealed record TcpRequestEndpoint(
    string Host,
    int Port,
    bool UseTls = false,
    string TlsServerName = "",
    bool AllowUntrustedCertificate = false);

/// <summary>一条可复用的 TCP 连接；持有底层客户端与（可选 TLS）流。</summary>
public sealed class TcpRequestConnection : IDisposable
{
    private readonly TcpClient _client;
    private readonly SslStream? _tls;
    private bool _disposed;

    private TcpRequestConnection(TcpClient client, Stream stream, SslStream? tls)
    {
        _client = client;
        Stream = stream;
        _tls = tls;
    }

    public Stream Stream { get; }

    public bool IsTls => _tls is not null;

    /// <summary>
    /// 复用前探活：对端已关闭（可读且 0 字节）或连接上有未读残留数据时都不复用。
    /// 残留数据若被带入下一次请求会污染应答，宁可重连。
    /// </summary>
    public bool IsReusable()
    {
        if (_disposed) return false;
        try
        {
            var socket = _client.Client;
            if (socket is null || !_client.Connected) return false;
            // 可读意味着要么对端已关闭（Available == 0），要么有未读残留字节（Available > 0）；
            // 两种情况都不能直接复用这条连接。
            return !socket.Poll(0, SelectMode.SelectRead);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    public static async Task<TcpRequestConnection> ConnectAsync(TcpRequestEndpoint endpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port, cancellationToken).ConfigureAwait(false);
            var network = client.GetStream();
            if (!endpoint.UseTls) return new TcpRequestConnection(client, network, null);

            var targetHost = string.IsNullOrWhiteSpace(endpoint.TlsServerName) ? endpoint.Host : endpoint.TlsServerName.Trim();
            var ssl = new SslStream(network, leaveInnerStreamOpen: false);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = targetHost,
                EnabledSslProtocols = SslProtocols.None,
                CertificateRevocationCheckMode = endpoint.AllowUntrustedCertificate ? X509RevocationMode.NoCheck : X509RevocationMode.Online
            };
            if (endpoint.AllowUntrustedCertificate)
                options.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
            await ssl.AuthenticateAsClientAsync(options, cancellationToken).ConfigureAwait(false);
            return new TcpRequestConnection(client, ssl, ssl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { client.Dispose(); } catch (Exception cleanup) when (cleanup is IOException or ObjectDisposedException) { }
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Stream.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        if (_tls is not null) { try { _tls.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { } }
        try { _client.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
}

/// <summary>
/// 长连接池：按 endpoint 复用一条请求-响应连接，并在连接失效或残留脏数据时自动重连。
/// 请求-响应协议天然串行，槽位用 SemaphoreSlim 独占；同一端点同一时刻只有一个请求在途。
/// </summary>
public interface ITcpRequestConnectionPool : IDisposable
{
    Task<TcpRequestLease> AcquireAsync(TcpRequestEndpoint endpoint, CancellationToken cancellationToken = default);
}

public sealed class TcpRequestLease : IDisposable
{
    private readonly TcpRequestConnectionPool.Slot _slot;
    private readonly TcpRequestConnection _connection;
    private readonly bool _reused;
    private readonly int _reconnectCount;
    private bool _disposed;
    private bool _broken;

    internal TcpRequestLease(TcpRequestConnectionPool.Slot slot, TcpRequestConnection connection,
        bool reused, int reconnectCount)
    {
        _slot = slot;
        _connection = connection;
        _reused = reused;
        _reconnectCount = reconnectCount;
    }

    public Stream Stream => _connection.Stream;
    public bool ConnectionReused => _reused;
    public int ReconnectCount => _reconnectCount;
    public bool Tls => _connection.IsTls;

    /// <summary>协议错乱/超时后标记连接不可复用，释放时丢弃并让下一次请求重连。</summary>
    public void MarkBroken() => _broken = true;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _slot.Release(_connection, _broken);
    }
}

public sealed class TcpRequestConnectionPool : ITcpRequestConnectionPool
{
    internal sealed class Slot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public TcpRequestConnection? Connection;
        public int ReconnectCount;

        internal void Release(TcpRequestConnection connection, bool broken)
        {
            if (broken)
            {
                connection.Dispose();
                if (ReferenceEquals(Connection, connection)) Connection = null;
            }
            Gate.Release();
        }
    }

    private readonly ConcurrentDictionary<TcpRequestEndpoint, Slot> _slots = new();
    private int _disposed;

    public async Task<TcpRequestLease> AcquireAsync(TcpRequestEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var slot = _slots.GetOrAdd(endpoint, static _ => new Slot());
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = slot.Connection;
            if (existing is not null && existing.IsReusable())
                return new TcpRequestLease(slot, existing, reused: true, slot.ReconnectCount);

            var hadPrevious = existing is not null;
            if (existing is not null)
            {
                existing.Dispose();
                slot.Connection = null;
            }

            var connection = await TcpRequestConnection.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            if (hadPrevious) slot.ReconnectCount++;
            slot.Connection = connection;
            return new TcpRequestLease(slot, connection, reused: false, slot.ReconnectCount);
        }
        catch
        {
            slot.Gate.Release();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var entry in _slots)
        {
            var slot = entry.Value;
            slot.Connection?.Dispose();
            slot.Connection = null;
        }
        _slots.Clear();
    }
}
