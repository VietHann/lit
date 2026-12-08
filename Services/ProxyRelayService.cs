using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LiteLogin.Models;

namespace LiteLogin.Services;

public sealed class ProxyCheckResult
{
    public bool Success { get; init; }
    public string IpAddress { get; init; } = string.Empty;
    public string CountryCode { get; init; } = string.Empty;
    public string CountryName { get; init; } = string.Empty;
    public string City { get; init; } = string.Empty;
    public string Timezone { get; init; } = string.Empty;
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public string IspName { get; init; } = string.Empty;
    public bool IsDatacenterHosting { get; init; }
    public int LatencyMs { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;

    public void ApplyTo(ProxyConfig proxy)
    {
        if (!Success)
        {
            proxy.LastCheckError = string.IsNullOrWhiteSpace(ErrorMessage) ? "Lỗi kết nối" : ErrorMessage;
            proxy.LastCheckedAt = DateTime.Now;
            return;
        }
        proxy.LastCheckError = string.Empty;
        proxy.LastKnownIp = IpAddress;
        proxy.LastKnownCountry = CountryCode;
        proxy.LastKnownCountryName = GeoLocaleHelper.GetCountryDisplayName(CountryCode, CountryName);
        proxy.LastKnownCity = City;
        proxy.LastKnownTimezone = Timezone;
        proxy.LastKnownLat = Latitude;
        proxy.LastKnownLon = Longitude;
        proxy.LastKnownIsp = IspName;
        proxy.IsDatacenterHosting = IsDatacenterHosting;
        proxy.LastLatencyMs = LatencyMs;
        proxy.LastCheckedAt = DateTime.Now;
    }
}

public sealed class LocalProxyBridge : IAsyncDisposable, IDisposable
{
    private const int MaxIdlePoolSize = 4;
    private const long MaxIdleAgeMs = 10_000;
    private const long ActiveReplenishWindowMs = 30_000;

    private sealed class PooledUpstream(TcpClient client, NetworkStream stream, long createdTickMs) : IDisposable
    {
        public TcpClient Client { get; } = client;
        public NetworkStream Stream { get; } = stream;
        public long CreatedTickMs { get; } = createdTickMs;

        public void Dispose()
        {
            try { Stream.Dispose(); } catch { }
            try { Client.Dispose(); } catch { }
        }
    }

    private readonly ProxyConfig _upstream;
    private readonly IPAddress? _cachedUpstreamIp;
    private readonly string? _cachedProxyAuthHeaderLine;
    private readonly byte[] _socksGreetingPacket;
    private readonly byte[]? _socksAuthPacket;
    private readonly ConcurrentQueue<PooledUpstream> _idlePool = new();
    private readonly System.Threading.Timer _pruneTimer;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private IPAddress[]? _cachedDnsAddrs;
    private long _cachedDnsTickMs;
    private int _inflightWarmups;
    private long _lastActivityTickMs;
    private readonly bool _enableWarmPool;
    private Task? _acceptLoopTask;
    private bool _disposed;

    public int LocalPort { get; }

    public LocalProxyBridge(ProxyConfig upstream, bool prewarmOnStart = false)
    {
        _upstream = upstream.Clone();
        _enableWarmPool = prewarmOnStart;
        if (IPAddress.TryParse(_upstream.Host, out var parsedIp))
            _cachedUpstreamIp = parsedIp;

        if (_upstream.HasAuth)
        {
            var rawCred = $"{_upstream.Username}:{_upstream.Password}";
            _cachedProxyAuthHeaderLine = "Proxy-Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(rawCred));

            var uBytes = Encoding.UTF8.GetBytes(_upstream.Username);
            var pBytes = Encoding.UTF8.GetBytes(_upstream.Password);
            if (uBytes.Length <= 255 && pBytes.Length <= 255)
            {
                var authBuf = new byte[3 + uBytes.Length + pBytes.Length];
                authBuf[0] = 0x01;
                authBuf[1] = (byte)uBytes.Length;
                Buffer.BlockCopy(uBytes, 0, authBuf, 2, uBytes.Length);
                authBuf[2 + uBytes.Length] = (byte)pBytes.Length;
                Buffer.BlockCopy(pBytes, 0, authBuf, 3 + uBytes.Length, pBytes.Length);
                _socksAuthPacket = authBuf;
            }
            _socksGreetingPacket = [0x05, 0x02, 0x00, 0x02];
        }
        else
        {
            _socksGreetingPacket = [0x05, 0x01, 0x00];
        }

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(512);
        LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _pruneTimer = new System.Threading.Timer(_ => PruneAndReplenishPool(), null, 3000, 3000);
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));

        if (_enableWarmPool)
        {
            Interlocked.Exchange(ref _lastActivityTickMs, Environment.TickCount64);
            ReplenishWarmPool();
        }
    }

    private static void ConfigureSocketKeepAlive(Socket socket)
    {
        try
        {
            // CRITICAL: NEVER set Socket.ReceiveBufferSize / SendBufferSize explicitly!
            // On Windows (tcpip.sys), explicit SO_RCVBUF / SO_SNDBUF disables TCP Window Auto-Tuning
            // and clamps high-RTT (JP/KR/US) throughput to 256KB / RTT (~24 Mbps instead of 65+ Mbps).
            socket.NoDelay = true;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch { }
    }

    private async ValueTask ConnectUpstreamAsync(TcpClient upstreamClient, CancellationToken ct)
    {
        if (_cachedUpstreamIp != null)
        {
            await upstreamClient.ConnectAsync(_cachedUpstreamIp, _upstream.Port, ct).ConfigureAwait(false);
            return;
        }

        long now = Environment.TickCount64;
        var addrs = _cachedDnsAddrs;
        if (addrs == null || addrs.Length == 0 || now - Interlocked.Read(ref _cachedDnsTickMs) > 30_000)
        {
            addrs = await Dns.GetHostAddressesAsync(_upstream.Host, ct).ConfigureAwait(false);
            if (addrs.Length > 0)
            {
                _cachedDnsAddrs = addrs;
                Interlocked.Exchange(ref _cachedDnsTickMs, now);
            }
        }

        if (addrs is { Length: > 0 })
            await upstreamClient.ConnectAsync(addrs, _upstream.Port, ct).ConfigureAwait(false);
        else
            await upstreamClient.ConnectAsync(_upstream.Host, _upstream.Port, ct).ConfigureAwait(false);
    }

    private static bool IsPooledSocketHealthy(PooledUpstream entry)
    {
        try
        {
            if (Environment.TickCount64 - entry.CreatedTickMs > MaxIdleAgeMs)
                return false;
            var sock = entry.Client.Client;
            if (sock == null || !sock.Connected || sock.Poll(0, SelectMode.SelectError))
                return false;
            // Idle pre-authenticated SOCKS5 / pre-connected HTTP socket must have 0 unread bytes and no remote FIN/RST
            if (sock.Poll(0, SelectMode.SelectRead))
                return false;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private PooledUpstream? TryCheckoutWarmUpstream()
    {
        if (!_enableWarmPool) return null;
        Interlocked.Exchange(ref _lastActivityTickMs, Environment.TickCount64);
        while (_idlePool.TryDequeue(out var entry))
        {
            if (IsPooledSocketHealthy(entry))
            {
                ReplenishWarmPool();
                return entry;
            }
            entry.Dispose();
        }
        ReplenishWarmPool();
        return null;
    }

    private void PruneAndReplenishPool()
    {
        if (_disposed || !_enableWarmPool) return;
        int count = _idlePool.Count;
        for (int i = 0; i < count; i++)
        {
            if (!_idlePool.TryDequeue(out var entry)) break;
            if (!_disposed && IsPooledSocketHealthy(entry))
                _idlePool.Enqueue(entry);
            else
                entry.Dispose();
        }
        if (Environment.TickCount64 - Interlocked.Read(ref _lastActivityTickMs) <= ActiveReplenishWindowMs)
            ReplenishWarmPool();
    }

    private void ReplenishWarmPool()
    {
        if (_disposed || !_enableWarmPool) return;
        while (!_disposed && (_idlePool.Count + Volatile.Read(ref _inflightWarmups)) < MaxIdlePoolSize)
        {
            int cur = Interlocked.Increment(ref _inflightWarmups);
            if (_idlePool.Count + cur > MaxIdlePoolSize)
            {
                Interlocked.Decrement(ref _inflightWarmups);
                break;
            }
            _ = Task.Run(WarmSingleUpstreamAsync);
        }
    }

    private async Task WarmSingleUpstreamAsync()
    {
        TcpClient? client = null;
        try
        {
            if (_disposed || _cts.IsCancellationRequested) return;
            client = new TcpClient { NoDelay = true };
            ConfigureSocketKeepAlive(client.Client);
            using var warmCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            warmCts.CancelAfter(TimeSpan.FromSeconds(8));
            await ConnectUpstreamAsync(client, warmCts.Token).ConfigureAwait(false);
            var stream = client.GetStream();

            if (_upstream.Protocol == ProxyProtocol.Socks5)
            {
                // Complete SOCKS5 Greeting + RFC1929 User/Pass Auth in advance (saves 2 extra international RTTs!)
                bool authOk = await AuthenticateSocks5Async(stream, warmCts.Token).ConfigureAwait(false);
                if (!authOk)
                {
                    client.Dispose();
                    client = null;
                    return;
                }
            }

            if (_disposed || _cts.IsCancellationRequested || _idlePool.Count >= MaxIdlePoolSize)
            {
                client.Dispose();
                client = null;
                return;
            }

            _idlePool.Enqueue(new PooledUpstream(client, stream, Environment.TickCount64));
            client = null;
        }
        catch
        {
            try { client?.Dispose(); } catch { }
        }
        finally
        {
            Interlocked.Decrement(ref _inflightWarmups);
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                ConfigureSocketKeepAlive(client.Client);
                _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient localClient, CancellationToken ct)
    {
        using (localClient)
        {
            try
            {
                var localStream = localClient.GetStream();
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(10));
                var (headerBytes, leftoverBytes) = await ReadHttpHeaderAsync(localStream, headerCts.Token).ConfigureAwait(false);
                if (headerBytes.Length == 0) return;

                var headerStr = Encoding.ASCII.GetString(headerBytes);
                var firstLineEnd = headerStr.IndexOf("\r\n", StringComparison.Ordinal);
                if (firstLineEnd <= 0) return;

                var requestLine = headerStr[..firstLineEnd];
                var parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3) return;

                var method = parts[0];
                var targetRaw = parts[1];
                var httpVersion = parts[2];

                // Direct 1Gbps Anycast bypass ONLY for stateless TikTok TOS upload storage (tos-*-up.tiktokcdn*.com:443);
                // 100% of tiktok.com / tiktokv.com / bytevcloudapi.com account & post traffic stays strictly on the proxy!
                if (method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase) && IsStatelessTosUploadHost(targetRaw, out var tosHost, out var tosPort))
                {
                    await ForwardDirectTosTunnelAsync(localClient, localStream, tosHost, tosPort, leftoverBytes, ct).ConfigureAwait(false);
                    return;
                }

                if (_upstream.Protocol == ProxyProtocol.Http)
                {
                    await ForwardViaHttpProxyAsync(localClient, localStream, method, headerStr, leftoverBytes, ct).ConfigureAwait(false);
                }
                else if (_upstream.Protocol == ProxyProtocol.Socks5)
                {
                    await ForwardViaSocks5ProxyAsync(localClient, localStream, method, targetRaw, httpVersion, headerStr, firstLineEnd, leftoverBytes, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                // Connection closed or upstream failed; per-request failure is isolated
            }
        }
    }

    private static bool IsStatelessTosUploadHost(string targetRaw, out string host, out int port)
    {
        host = string.Empty;
        port = 443;
        var hp = targetRaw.Split(':', 2);
        if (hp.Length == 0 || string.IsNullOrWhiteSpace(hp[0])) return false;
        host = hp[0].Trim();
        if (hp.Length > 1 && int.TryParse(hp[1], out var parsedPort)) port = parsedPort;
        if (port != 443) return false;
        if (host.StartsWith("tos-", StringComparison.OrdinalIgnoreCase))
        {
            return host.EndsWith(".tiktokcdn.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".tiktokcdn-us.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".tiktokcdn-eu.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".tiktokcdn-kr.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".byteoversea.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".ibyteimg.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".tiktokv.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".tiktokv-us.com", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".tiktokv-eu.com", StringComparison.OrdinalIgnoreCase);
        }
        return host.EndsWith("-up.tiktokcdn.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("-up.tiktokcdn-us.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("-up.tiktokcdn-eu.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("-tos.tiktokcdn.com", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ForwardDirectTosTunnelAsync(TcpClient localClient, NetworkStream localStream, string destHost, int destPort, byte[] leftoverBytes, CancellationToken ct)
    {
        using var directClient = new TcpClient { NoDelay = true };
        ConfigureSocketKeepAlive(directClient.Client);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(6));
        await directClient.ConnectAsync(destHost, destPort, connectCts.Token).ConfigureAwait(false);
        var directStream = directClient.GetStream();

        var established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
        await localStream.WriteAsync(established, ct).ConfigureAwait(false);
        await localStream.FlushAsync(ct).ConfigureAwait(false);
        if (leftoverBytes.Length > 0)
        {
            await directStream.WriteAsync(leftoverBytes, ct).ConfigureAwait(false);
            await directStream.FlushAsync(ct).ConfigureAwait(false);
        }
        await PumpBidirectionalAsync(localClient, localStream, directClient, directStream, ct).ConfigureAwait(false);
    }

    private async Task ForwardViaHttpProxyAsync(TcpClient localClient, NetworkStream localStream, string method, string headerStr, byte[] leftoverBytes, CancellationToken ct)
    {
        bool isConnect = method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase);
        var modifiedHeader = InjectProxyAuth(headerStr, forceClosePlainHttp: !isConnect);
        var outBytes = Encoding.ASCII.GetBytes(modifiedHeader);

        if (isConnect)
        {
            var pooled = TryCheckoutWarmUpstream();
            if (pooled != null)
            {
                try
                {
                    using (pooled)
                    {
                        await pooled.Stream.WriteAsync(outBytes, ct).ConfigureAwait(false);
                        await pooled.Stream.FlushAsync(ct).ConfigureAwait(false);

                        using var respCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        respCts.CancelAfter(TimeSpan.FromSeconds(12));
                        var (respHdr, respLeftover) = await ReadHttpHeaderAsync(pooled.Stream, respCts.Token).ConfigureAwait(false);
                        if (respHdr.Length > 0)
                        {
                            await localStream.WriteAsync(respHdr, ct).ConfigureAwait(false);
                            if (respLeftover.Length > 0)
                                await localStream.WriteAsync(respLeftover, ct).ConfigureAwait(false);
                            await localStream.FlushAsync(ct).ConfigureAwait(false);
                            if (leftoverBytes.Length > 0)
                            {
                                await pooled.Stream.WriteAsync(leftoverBytes, ct).ConfigureAwait(false);
                                await pooled.Stream.FlushAsync(ct).ConfigureAwait(false);
                            }
                            await PumpBidirectionalAsync(localClient, localStream, pooled.Client, pooled.Stream, ct).ConfigureAwait(false);
                            return;
                        }
                    }
                }
                catch
                {
                    // Pooled idle socket closed mid-flight; fall through transparently to fresh socket!
                }
            }
        }

        using var upstreamClient = new TcpClient { NoDelay = true };
        ConfigureSocketKeepAlive(upstreamClient.Client);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));

        await ConnectUpstreamAsync(upstreamClient, connectCts.Token).ConfigureAwait(false);
        var upstreamStream = upstreamClient.GetStream();

        await upstreamStream.WriteAsync(outBytes, ct).ConfigureAwait(false);
        if (leftoverBytes.Length > 0)
            await upstreamStream.WriteAsync(leftoverBytes, ct).ConfigureAwait(false);
        await upstreamStream.FlushAsync(ct).ConfigureAwait(false);

        await PumpBidirectionalAsync(localClient, localStream, upstreamClient, upstreamStream, ct).ConfigureAwait(false);
    }

    private string InjectProxyAuth(string rawHeaders, bool forceClosePlainHttp = false)
    {
        var endIdx = rawHeaders.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (endIdx < 0) return rawHeaders;

        var filtered = rawHeaders[..endIdx].Split("\r\n")
            .Where(l =>
                !(_upstream.HasAuth && l.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase)) &&
                !(forceClosePlainHttp && (l.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase) || l.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase))));

        var sb = new StringBuilder(rawHeaders.Length + 128);
        sb.Append(string.Join("\r\n", filtered)).Append("\r\n");
        if (_cachedProxyAuthHeaderLine != null)
        {
            sb.Append(_cachedProxyAuthHeaderLine).Append("\r\n");
        }
        if (forceClosePlainHttp)
        {
            sb.Append("Proxy-Connection: close\r\nConnection: close\r\n");
        }
        sb.Append("\r\n");
        return sb.ToString();
    }

    private async Task ForwardViaSocks5ProxyAsync(
        TcpClient localClient,
        NetworkStream localStream,
        string method,
        string targetRaw,
        string httpVersion,
        string fullHeaderStr,
        int firstLineEnd,
        byte[] leftoverBytes,
        CancellationToken ct)
    {
        var isConnect = method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase);
        string destHost;
        int destPort;
        string relativePathAndQuery = "/";

        if (isConnect)
        {
            var hp = targetRaw.Split(':', 2);
            destHost = hp[0];
            destPort = hp.Length > 1 && int.TryParse(hp[1], out var p) ? p : 443;
        }
        else if (Uri.TryCreate(targetRaw, UriKind.Absolute, out var uri))
        {
            destHost = uri.Host;
            destPort = uri.Port > 0 ? uri.Port : 80;
            relativePathAndQuery = uri.PathAndQuery;
        }
        else
        {
            return;
        }

        // Fast path: 0-RTT Pre-Authenticated SOCKS5 socket from warm pool (saves 3 full international RTTs ~250-360ms!)
        var pooled = TryCheckoutWarmUpstream();
        if (pooled != null)
        {
            bool connectedFromPool = false;
            try
            {
                using (pooled)
                {
                    using var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cmdCts.CancelAfter(TimeSpan.FromSeconds(12));
                    connectedFromPool = await SendSocks5ConnectCommandAsync(pooled.Stream, destHost, destPort, cmdCts.Token).ConfigureAwait(false);
                    if (connectedFromPool)
                    {
                        await CompleteSocks5RelayAsync(localClient, localStream, pooled.Client, pooled.Stream, isConnect, method, relativePathAndQuery, httpVersion, fullHeaderStr, firstLineEnd, leftoverBytes, ct).ConfigureAwait(false);
                        return;
                    }
                }
            }
            catch
            {
                if (connectedFromPool) return;
                // Half-open idle socket expired before CONNECT completed; fall through transparently to fresh socket!
            }
        }

        using var upstreamClient = new TcpClient { NoDelay = true };
        ConfigureSocketKeepAlive(upstreamClient.Client);
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(15));

        await ConnectUpstreamAsync(upstreamClient, connectCts.Token).ConfigureAwait(false);
        var upstreamStream = upstreamClient.GetStream();

        var handshakeOk = await NegotiateSocks5Async(upstreamStream, destHost, destPort, connectCts.Token).ConfigureAwait(false);
        if (!handshakeOk)
        {
            var failBytes = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n");
            await localStream.WriteAsync(failBytes, ct).ConfigureAwait(false);
            return;
        }

        await CompleteSocks5RelayAsync(localClient, localStream, upstreamClient, upstreamStream, isConnect, method, relativePathAndQuery, httpVersion, fullHeaderStr, firstLineEnd, leftoverBytes, ct).ConfigureAwait(false);
    }

    private static async Task CompleteSocks5RelayAsync(
        TcpClient localClient,
        NetworkStream localStream,
        TcpClient upstreamClient,
        NetworkStream upstreamStream,
        bool isConnect,
        string method,
        string relativePathAndQuery,
        string httpVersion,
        string fullHeaderStr,
        int firstLineEnd,
        byte[] leftoverBytes,
        CancellationToken ct)
    {
        if (isConnect)
        {
            var established = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
            await localStream.WriteAsync(established, ct).ConfigureAwait(false);
            await localStream.FlushAsync(ct).ConfigureAwait(false);
            if (leftoverBytes.Length > 0)
            {
                await upstreamStream.WriteAsync(leftoverBytes, ct).ConfigureAwait(false);
                await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        else
        {
            var restHeaders = fullHeaderStr[(firstLineEnd + 2)..]
                .Replace("Proxy-Connection:", "Connection:", StringComparison.OrdinalIgnoreCase);
            var rewritten = $"{method} {relativePathAndQuery} {httpVersion}\r\n{restHeaders}";
            var reqBytes = Encoding.ASCII.GetBytes(rewritten);
            await upstreamStream.WriteAsync(reqBytes, ct).ConfigureAwait(false);
            if (leftoverBytes.Length > 0)
                await upstreamStream.WriteAsync(leftoverBytes, ct).ConfigureAwait(false);
            await upstreamStream.FlushAsync(ct).ConfigureAwait(false);
        }

        await PumpBidirectionalAsync(localClient, localStream, upstreamClient, upstreamStream, ct).ConfigureAwait(false);
    }

    private async Task<bool> AuthenticateSocks5Async(NetworkStream stream, CancellationToken ct)
    {
        await stream.WriteAsync(_socksGreetingPacket, ct).ConfigureAwait(false);

        var methodResp = new byte[2];
        await ReadExactAsync(stream, methodResp, ct).ConfigureAwait(false);
        if (methodResp[0] != 0x05) return false;

        if (methodResp[1] == 0x02)
        {
            if (_socksAuthPacket == null) return false;
            await stream.WriteAsync(_socksAuthPacket, ct).ConfigureAwait(false);
            var authResp = new byte[2];
            await ReadExactAsync(stream, authResp, ct).ConfigureAwait(false);
            if (authResp[1] != 0x00) return false;
        }
        else if (methodResp[1] != 0x00)
        {
            return false;
        }

        return true;
    }

    private static async Task<bool> SendSocks5ConnectCommandAsync(NetworkStream stream, string destHost, int destPort, CancellationToken ct)
    {
        // CONNECT command (0x01) using domain name (0x03) so DNS resolves remotely on proxy (prevents DNS leak!)
        var hostBytes = Encoding.ASCII.GetBytes(destHost);
        if (hostBytes.Length > 255) return false;

        var req = new byte[7 + hostBytes.Length];
        req[0] = 0x05;
        req[1] = 0x01; // CONNECT
        req[2] = 0x00; // RSV
        req[3] = 0x03; // Domain name
        req[4] = (byte)hostBytes.Length;
        Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
        req[5 + hostBytes.Length] = (byte)((destPort >> 8) & 0xFF);
        req[6 + hostBytes.Length] = (byte)(destPort & 0xFF);

        await stream.WriteAsync(req, ct).ConfigureAwait(false);

        var replyHead = new byte[4];
        await ReadExactAsync(stream, replyHead, ct).ConfigureAwait(false);
        if (replyHead[1] != 0x00) return false;

        int addrRemainder = replyHead[3] switch
        {
            0x01 => 4 + 2, // IPv4 + Port
            0x04 => 16 + 2, // IPv6 + Port
            0x03 => await ReadDomainLengthPlusPortAsync(stream, ct).ConfigureAwait(false),
            _ => -1
        };

        if (addrRemainder < 0) return false;
        if (addrRemainder > 0)
        {
            var discard = new byte[addrRemainder];
            await ReadExactAsync(stream, discard, ct).ConfigureAwait(false);
        }

        return true;
    }

    private async Task<bool> NegotiateSocks5Async(NetworkStream stream, string destHost, int destPort, CancellationToken ct)
    {
        if (!await AuthenticateSocks5Async(stream, ct).ConfigureAwait(false))
            return false;
        return await SendSocks5ConnectCommandAsync(stream, destHost, destPort, ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadDomainLengthPlusPortAsync(NetworkStream stream, CancellationToken ct)
    {
        var lenBuf = new byte[1];
        await ReadExactAsync(stream, lenBuf, ct).ConfigureAwait(false);
        return lenBuf[0] + 2;
    }

    private static async Task ReadExactAsync(NetworkStream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
        }
    }

    private static async Task<(byte[] Header, byte[] Leftover)> ReadHttpHeaderAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] rentBuf = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var ms = new MemoryStream(1024);
            while (ms.Length < 32768)
            {
                int r = await stream.ReadAsync(rentBuf.AsMemory(0, 8192), ct).ConfigureAwait(false);
                if (r <= 0) break;
                ms.Write(rentBuf, 0, r);

                var buf = ms.GetBuffer();
                int len = (int)ms.Length;
                for (int i = Math.Max(0, len - r - 3); i <= len - 4; i++)
                {
                    if (buf[i] == (byte)'\r' && buf[i + 1] == (byte)'\n' &&
                        buf[i + 2] == (byte)'\r' && buf[i + 3] == (byte)'\n')
                    {
                        int headerLen = i + 4;
                        var header = new byte[headerLen];
                        Buffer.BlockCopy(buf, 0, header, 0, headerLen);
                        int remLen = len - headerLen;
                        if (remLen <= 0)
                            return (header, []);
                        var leftover = new byte[remLen];
                        Buffer.BlockCopy(buf, headerLen, leftover, 0, remLen);
                        return (header, leftover);
                    }
                }
            }
            return ([], []);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentBuf);
        }
    }

    private static async Task<bool> PumpHalfAsync(NetworkStream src, NetworkStream dst, Socket dstSocket, CancellationToken ct)
    {
        try
        {
            await src.CopyToAsync(dst, 262144, ct).ConfigureAwait(false);
            await dst.FlushAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { dstSocket.Shutdown(SocketShutdown.Send); } catch { }
        }
    }

    private static async Task PumpBidirectionalAsync(
        TcpClient localClient,
        NetworkStream localStream,
        TcpClient upstreamClient,
        NetworkStream upstreamStream,
        CancellationToken ct)
    {
        using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var t1 = PumpHalfAsync(localStream, upstreamStream, upstreamClient.Client, tunnelCts.Token);
        var t2 = PumpHalfAsync(upstreamStream, localStream, localClient.Client, tunnelCts.Token);
        var first = await Task.WhenAny(t1, t2).ConfigureAwait(false);
        bool cleanHalfClose = first.IsCompletedSuccessfully && first.Result;
        var other = first == t1 ? t2 : t1;
        if (!other.IsCompleted)
        {
            // When Chromium aborts a HEAD warmup or socket resets, tear down paired upstream proxy socket instead of leaking a half-open zombie tunnel!
            int drainMs = cleanHalfClose ? 3000 : 150;
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(tunnelCts.Token);
            var finished = await Task.WhenAny(other, Task.Delay(drainMs, drainCts.Token)).ConfigureAwait(false);
            drainCts.Cancel();
            if (finished != other)
            {
                try { tunnelCts.Cancel(); } catch { }
                try { localClient.Close(); } catch { }
                try { upstreamClient.Close(); } catch { }
            }
        }
        try { await Task.WhenAll(t1, t2).ConfigureAwait(false); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _pruneTimer.Dispose(); } catch { }
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        while (_idlePool.TryDequeue(out var item))
        {
            item.Dispose();
        }
        _cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        Dispose();
        if (_acceptLoopTask != null)
        {
            try { await _acceptLoopTask.ConfigureAwait(false); } catch { }
        }
    }
}

public static class ProxyChecker
{
    public static async Task<ProxyCheckResult> CheckAsync(ProxyConfig proxy, CancellationToken ct = default)
    {
        if (!proxy.IsEnabled)
        {
            return new ProxyCheckResult { Success = false, ErrorMessage = "Proxy chưa được cấu hình." };
        }

        var scheme = proxy.Protocol == ProxyProtocol.Socks5 ? "socks5" : "http";
        var webProxy = new WebProxy($"{scheme}://{proxy.Host}:{proxy.Port}");
        if (proxy.HasAuth)
        {
            webProxy.Credentials = new NetworkCredential(proxy.Username, proxy.Password);
        }

        using var handler = new SocketsHttpHandler
        {
            Proxy = webProxy,
            UseProxy = true,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(12)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0");

        var sw = Stopwatch.StartNew();
        try
        {
            var resp = await client.GetStringAsync("http://ip-api.com/json/?fields=status,message,query,country,countryCode,city,timezone,lat,lon,isp,org,hosting", ct).ConfigureAwait(false);
            sw.Stop();
            using var doc = JsonDocument.Parse(resp);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var st) && st.GetString() == "success")
            {
                var ip = root.TryGetProperty("query", out var q) ? q.GetString() ?? "" : "";
                var country = root.TryGetProperty("country", out var cn) ? cn.GetString() ?? "" : "";
                var cc = root.TryGetProperty("countryCode", out var c) ? c.GetString() ?? "" : "";
                var city = root.TryGetProperty("city", out var ci) ? ci.GetString() ?? "" : "";
                var tz = root.TryGetProperty("timezone", out var tzp) ? tzp.GetString() ?? "" : "";
                var isp = root.TryGetProperty("isp", out var ispp) ? ispp.GetString() ?? "" : "";
                var org = root.TryGetProperty("org", out var orgp) ? orgp.GetString() ?? "" : "";
                bool hosting = root.TryGetProperty("hosting", out var hp) && hp.ValueKind == JsonValueKind.True;
                if (!hosting && IsKnownDatacenterIsp($"{isp} {org}"))
                    hosting = true;
                double? lat = root.TryGetProperty("lat", out var latp) && latp.ValueKind == JsonValueKind.Number ? latp.GetDouble() : null;
                double? lon = root.TryGetProperty("lon", out var lonp) && lonp.ValueKind == JsonValueKind.Number ? lonp.GetDouble() : null;
                return new ProxyCheckResult
                {
                    Success = true,
                    IpAddress = ip,
                    CountryCode = cc,
                    CountryName = GeoLocaleHelper.GetCountryDisplayName(cc, country),
                    City = city,
                    Timezone = tz,
                    Latitude = lat,
                    Longitude = lon,
                    IspName = !string.IsNullOrWhiteSpace(isp) ? isp : org,
                    IsDatacenterHosting = hosting,
                    LatencyMs = (int)sw.ElapsedMilliseconds
                };
            }
        }
        catch
        {
            // Fallback to HTTPS ipinfo.io if HTTP endpoint is filtered
        }

        try
        {
            sw.Restart();
            var resp2 = await client.GetStringAsync("https://ipinfo.io/json", ct).ConfigureAwait(false);
            sw.Stop();
            using var doc2 = JsonDocument.Parse(resp2);
            var r2 = doc2.RootElement;
            var ip = r2.TryGetProperty("ip", out var ipProp) ? ipProp.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(ip))
            {
                var cc = r2.TryGetProperty("country", out var cProp) ? cProp.GetString() ?? "" : "";
                var city = r2.TryGetProperty("city", out var ciProp) ? ciProp.GetString() ?? "" : "";
                var tz = r2.TryGetProperty("timezone", out var tzProp) ? tzProp.GetString() ?? "" : "";
                var org2 = r2.TryGetProperty("org", out var orgProp) ? orgProp.GetString() ?? "" : "";
                double? lat = null, lon = null;
                if (r2.TryGetProperty("loc", out var locProp) && locProp.GetString() is string locStr)
                {
                    var sp = locStr.Split(',');
                    if (sp.Length == 2 &&
                        double.TryParse(sp[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var la) &&
                        double.TryParse(sp[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lo))
                    {
                        lat = la;
                        lon = lo;
                    }
                }
                return new ProxyCheckResult
                {
                    Success = true,
                    IpAddress = ip,
                    CountryCode = cc,
                    CountryName = GeoLocaleHelper.GetCountryDisplayName(cc),
                    City = city,
                    Timezone = tz,
                    Latitude = lat,
                    Longitude = lon,
                    IspName = org2,
                    IsDatacenterHosting = IsKnownDatacenterIsp(org2),
                    LatencyMs = (int)sw.ElapsedMilliseconds
                };
            }
        }
        catch (Exception ex)
        {
            return new ProxyCheckResult
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }

        return new ProxyCheckResult
        {
            Success = false,
            ErrorMessage = "Không nhận được phản hồi hợp lệ qua Proxy."
        };
    }

    private static bool IsKnownDatacenterIsp(string? rawIsp)
    {
        if (string.IsNullOrWhiteSpace(rawIsp)) return false;
        string[] dcKeywords =
        [
            "Constant Company", "Vultr", "Choopa", "DigitalOcean", "Amazon", "AWS", "Google Cloud",
            "Microsoft Corporation", "Azure", "Linode", "Akamai Connected Cloud", "Hetzner", "OVH",
            "Contabo", "Hostinger", "Alibaba", "Tencent Cloud", "Oracle", "M247", "Datacamp",
            "LeaseWeb", "Kamatera", "UpCloud", "Scaleway", "Cogent", "Zenlayer"
        ];
        foreach (var kw in dcKeywords)
        {
            if (rawIsp.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
