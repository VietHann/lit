using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using LiteLogin.Models;

namespace LiteLogin.Services;

/// <summary>
/// Zero-UAC Loopback HTTP API Server compatible 100% with GenLogin / Tool_FastUpload endpoints:
/// - Always binds http://127.0.0.1:55555/backend/profiles (LiteLogin dedicated port)
/// - Automatically binds http://127.0.0.1:55550/backend/profiles whenever GenLogin is closed!
/// </summary>
public sealed class LocalAutomationApiServer : IDisposable
{
    public const int PrimaryPort = 55555;
    public const int GenLoginCompatPort = 55550;

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(3) };
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = null
    };

    private readonly StorageService _storage;
    private readonly BrowserRunnerService _runner;
    private readonly Func<Func<Task>, Task>? _uiInvoker;
    private readonly int _primaryPort;
    private readonly bool _enableCompatPort;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _profileLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _cts = new();

    private TcpListener? _primaryListener;
    private TcpListener? _compatListener;
    private bool _disposed;

    public bool IsPrimaryListening { get; private set; }
    public bool IsCompatPortListening { get; private set; }

    public LocalAutomationApiServer(
        StorageService storage,
        BrowserRunnerService runner,
        Func<Func<Task>, Task>? uiInvoker = null,
        int primaryPort = PrimaryPort,
        bool enableCompatPort = true)
    {
        _storage = storage;
        _runner = runner;
        _uiInvoker = uiInvoker;
        _primaryPort = primaryPort;
        _enableCompatPort = enableCompatPort;
    }

    public void Start()
    {
        _primaryListener = TryStartListener(_primaryPort);
        if (_primaryListener != null)
        {
            IsPrimaryListening = true;
            _ = Task.Run(() => AcceptLoopAsync(_primaryListener, _cts.Token));
        }

        if (_enableCompatPort)
        {
            _ = Task.Run(() => MaintainCompatPortLoopAsync(_cts.Token));
        }
    }

    private static TcpListener? TryStartListener(int port)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return listener;
        }
        catch
        {
            return null;
        }
    }

    private async Task MaintainCompatPortLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            if (_compatListener == null)
            {
                _compatListener = TryStartListener(GenLoginCompatPort);
                if (_compatListener != null)
                {
                    IsCompatPortListening = true;
                    _ = Task.Run(() => AcceptLoopAsync(_compatListener, ct), ct);
                    return;
                }
            }

            try { await Task.Delay(4000, ct).ConfigureAwait(false); } catch { break; }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { await Task.Delay(50, ct).ConfigureAwait(false); }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var buf = new byte[8192];
                using var ms = new MemoryStream();
                int headerEnd = -1;

                while (ms.Length < 32768)
                {
                    int r = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (r <= 0) return;
                    ms.Write(buf, 0, r);
                    var raw = ms.GetBuffer();
                    int len = (int)ms.Length;
                    for (int i = Math.Max(0, len - r - 3); i <= len - 4; i++)
                    {
                        if (raw[i] == (byte)'\r' && raw[i + 1] == (byte)'\n' &&
                            raw[i + 2] == (byte)'\r' && raw[i + 3] == (byte)'\n')
                        {
                            headerEnd = i + 4;
                            break;
                        }
                    }
                    if (headerEnd > 0) break;
                }

                if (headerEnd <= 0) return;

                var headerText = Encoding.UTF8.GetString(ms.GetBuffer(), 0, headerEnd);
                var firstLineEnd = headerText.IndexOf("\r\n", StringComparison.Ordinal);
                if (firstLineEnd <= 0) return;

                var parts = headerText[..firstLineEnd].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) return;

                var method = parts[0].ToUpperInvariant();
                var rawTarget = parts[1];

                int contentLen = 0;
                foreach (var hLine in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    if (hLine.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(hLine["Content-Length:".Length..].Trim(), out int parsedLen) &&
                        parsedLen is > 0 and <= 262144)
                    {
                        contentLen = parsedLen;
                        break;
                    }
                }

                while (contentLen > 0 && (ms.Length - headerEnd) < contentLen)
                {
                    int r = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                    if (r <= 0) break;
                    ms.Write(buf, 0, r);
                }

                string reqBody = contentLen > 0 && ms.Length > headerEnd
                    ? Encoding.UTF8.GetString(ms.GetBuffer(), headerEnd, (int)Math.Min(contentLen, ms.Length - headerEnd))
                    : string.Empty;

                var (statusCode, jsonBody) = await RouteRequestAsync(method, rawTarget, reqBody, ct).ConfigureAwait(false);
                var bodyBytes = Encoding.UTF8.GetBytes(jsonBody);
                var statusText = statusCode == 200 ? "OK" : statusCode == 404 ? "Not Found" : "Internal Server Error";
                var respHeader =
                    $"HTTP/1.1 {statusCode} {statusText}\r\n" +
                    "Content-Type: application/json; charset=utf-8\r\n" +
                    $"Content-Length: {bodyBytes.Length}\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    "Connection: close\r\n\r\n";

                var headBytes = Encoding.ASCII.GetBytes(respHeader);
                await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
                await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Client disconnected
            }
        }
    }

    private async Task<(int StatusCode, string JsonBody)> RouteRequestAsync(string method, string rawTarget, string reqBody, CancellationToken ct)
    {
        string path = rawTarget;
        string query = string.Empty;
        int qIdx = rawTarget.IndexOf('?');
        if (qIdx >= 0)
        {
            path = rawTarget[..qIdx];
            query = rawTarget[(qIdx + 1)..];
        }
        path = path.TrimEnd('/');
        if (string.IsNullOrEmpty(path)) path = "/";

        // 1. Health endpoint
        if (path.Equals("/backend/health", StringComparison.OrdinalIgnoreCase) || path == "/")
        {
            return (200, JsonSerializer.Serialize(new
            {
                success = true,
                engine = "LiteLogin",
                version = "1.3.0",
                running = _runner.RunningCount,
                total = _storage.Db.Profiles.Count
            }, JsonOpts));
        }

        // 2. List all profiles: GET /backend/profiles
        if (path.Equals("/backend/profiles", StringComparison.OrdinalIgnoreCase))
        {
            int offset = ParseQueryInt(query, "offset", 0);
            int limit = ParseQueryInt(query, "limit", 100);
            if (limit <= 0) limit = 100;

            var all = _storage.Db.Profiles.ToList();
            var slice = all.Skip(offset).Take(limit).ToList();
            var items = new List<object>(slice.Count);

            foreach (var p in slice)
            {
                bool isRunning = _runner.GetStatus(p.Id) is ProfileRunStatus.Running or ProfileRunStatus.Starting;
                string browserName = p.BrowserType == BrowserEngineType.Edge ? "Edge" : p.BrowserType == BrowserEngineType.Custom ? "Custom" : "Chrome";
                items.Add(new
                {
                    id = p.ApiId,
                    litelogin_id = p.Id,
                    user_id = 1L,
                    created_at = p.CreatedAt.ToString("O"),
                    updated_at = (p.LastOpenedAt ?? p.CreatedAt).ToString("O"),
                    last_start = (p.LastOpenedAt ?? p.CreatedAt).ToString("O"),
                    status = isRunning ? 1 : 0,
                    profile_data = new
                    {
                        name = p.Name,
                        browser = browserName,
                        browser_version = "155",
                        proxy = new
                        {
                            type = p.Proxy.IsEnabled ? (p.Proxy.Protocol == ProxyProtocol.Socks5 ? "socks5" : "http") : "none",
                            host = p.Proxy.Host,
                            port = p.Proxy.Port > 0 ? p.Proxy.Port.ToString() : "",
                            login = p.Proxy.Username,
                            password = p.Proxy.Password
                        }
                    }
                });
            }

            int? nextOffset = (offset + slice.Count < all.Count) ? offset + slice.Count : null;
            return (200, JsonSerializer.Serialize(new
            {
                success = true,
                code = "SUCCESS",
                message = "OK",
                data = new
                {
                    items,
                    pagination = new
                    {
                        offset,
                        limit,
                        next_offset = nextOffset,
                        total_items = all.Count
                    }
                }
            }, JsonOpts));
        }

        // 3. Running profiles: GET /backend/profiles/running
        if (path.Equals("/backend/profiles/running", StringComparison.OrdinalIgnoreCase))
        {
            var runningSessions = _runner.GetAllRunningSessions();
            var list = new List<object>(runningSessions.Count);
            int idx = 1;

            foreach (var s in runningSessions)
            {
                var prof = _storage.Db.Profiles.FirstOrDefault(x => x.Id == s.ProfileId);
                if (prof == null) continue;
                var (wsEndpoint, browserVer) = await QueryDebuggerMetadataAsync(s.DebugPort, ct).ConfigureAwait(false);
                int pid = 0;
                try { if (!s.BrowserProcess.HasExited) pid = s.BrowserProcess.Id; } catch { }

                list.Add(new
                {
                    created_at = prof.CreatedAt.ToString("O"),
                    started_at = s.StartedAt.ToUniversalTime().ToString("O"),
                    id = prof.ApiId,
                    litelogin_id = prof.Id,
                    index = idx++,
                    name = prof.Name,
                    port = s.DebugPort.ToString(),
                    proxyPid = (int?)null,
                    pid,
                    wsEndpoint,
                    filename = (string?)null,
                    remotePortUrl = $"http://127.0.0.1:{s.DebugPort}/json/version",
                    browser_version = browserVer
                });
            }

            return (200, JsonSerializer.Serialize(new { success = true, data = list }, JsonOpts));
        }

        // 4. Single running profile: GET /backend/profiles/running/{id}
        var mRunningOne = Regex.Match(path, @"^/backend/profiles/running/(?<id>[^/]+)$", RegexOptions.IgnoreCase);
        if (mRunningOne.Success)
        {
            var prof = _storage.FindByApiIdOrId(mRunningOne.Groups["id"].Value);
            if (prof == null)
                return (404, JsonSerializer.Serialize(new { success = false, message = "Profile not found" }, JsonOpts));

            var s = _runner.GetRunningSession(prof.Id);
            if (s == null)
                return (200, JsonSerializer.Serialize(new { success = false, message = "Profile not running", data = new { } }, JsonOpts));

            var (wsEndpoint, browserVer) = await QueryDebuggerMetadataAsync(s.DebugPort, ct).ConfigureAwait(false);
            int pid = 0;
            try { if (!s.BrowserProcess.HasExited) pid = s.BrowserProcess.Id; } catch { }

            return (200, JsonSerializer.Serialize(new
            {
                success = true,
                data = new
                {
                    id = prof.ApiId,
                    name = prof.Name,
                    port = s.DebugPort.ToString(),
                    pid,
                    wsEndpoint,
                    wsEndpointAlt = wsEndpoint,
                    remotePortUrl = $"http://127.0.0.1:{s.DebugPort}/json/version",
                    browser_version = browserVer
                }
            }, JsonOpts));
        }

        // 5. Start profile: PUT|POST|GET /backend/profiles/{id}/start
        var mStart = Regex.Match(path, @"^/backend/profiles/(?<id>[^/]+)/start$", RegexOptions.IgnoreCase);
        if (mStart.Success)
        {
            var prof = _storage.FindByApiIdOrId(mStart.Groups["id"].Value);
            if (prof == null)
                return (404, JsonSerializer.Serialize(new { success = false, code = "NOT_FOUND", message = "Không tìm thấy Profile trong LiteLogin." }, JsonOpts));

            var gate = _profileLocks.GetOrAdd(prof.Id, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var session = _runner.GetRunningSession(prof.Id);
                if (session == null)
                {
                    if (_uiInvoker != null)
                        await _uiInvoker(() => _runner.StartProfileAsync(prof, ct: ct)).ConfigureAwait(false);
                    else
                        await _runner.StartProfileAsync(prof, ct: ct).ConfigureAwait(false);

                    session = _runner.GetRunningSession(prof.Id);
                }

                if (session == null)
                {
                    return (500, JsonSerializer.Serialize(new { success = false, code = "START_FAILED", message = "Không thể mở Profile." }, JsonOpts));
                }

                var (wsEndpoint, browserVer) = await QueryDebuggerMetadataAsync(session.DebugPort, ct).ConfigureAwait(false);
                int pid = 0;
                try { if (!session.BrowserProcess.HasExited) pid = session.BrowserProcess.Id; } catch { }

                return (200, JsonSerializer.Serialize(new
                {
                    success = true,
                    code = "SUCCESS",
                    message = "OK",
                    data = new
                    {
                        id = prof.ApiId,
                        wsEndpoint,
                        wsEndpointAlt = wsEndpoint,
                        ws_endpoint = wsEndpoint,
                        port = session.DebugPort,
                        pid,
                        browser_version = browserVer
                    }
                }, JsonOpts));
            }
            catch (Exception ex)
            {
                return (200, JsonSerializer.Serialize(new
                {
                    success = false,
                    code = "START_ERROR",
                    message = ex.Message
                }, JsonOpts));
            }
            finally
            {
                gate.Release();
            }
        }

        // 6. Stop profile: PUT|POST|GET /backend/profiles/{id}/stop OR /backend/profiles/stop/{id}
        var mStop = Regex.Match(path, @"^/backend/profiles/(?:stop/(?<id>[^/]+)|(?<id>[^/]+)/stop)$", RegexOptions.IgnoreCase);
        if (mStop.Success)
        {
            var prof = _storage.FindByApiIdOrId(mStop.Groups["id"].Value);
            if (prof == null)
                return (404, JsonSerializer.Serialize(new { success = false, message = "Profile not found" }, JsonOpts));

            var gate = _profileLocks.GetOrAdd(prof.Id, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _runner.StopProfileAsync(prof.Id, ct).ConfigureAwait(false);
                return (200, JsonSerializer.Serialize(new { success = true, code = "SUCCESS", message = "Stopped" }, JsonOpts));
            }
            finally
            {
                gate.Release();
            }
        }

        // 7. Update proxy via API (GenLogin compatible): PUT|POST /backend/profiles/{id}/proxy OR /backend/profiles/{id}/update-proxy
        var mProxy = Regex.Match(path, @"^/backend/profiles/(?<id>[^/]+)/(?:proxy|update-proxy)$", RegexOptions.IgnoreCase);
        if (mProxy.Success && method is "PUT" or "POST")
        {
            var prof = _storage.FindByApiIdOrId(mProxy.Groups["id"].Value);
            if (prof == null)
                return (404, JsonSerializer.Serialize(new { success = false, message = "Profile not found" }, JsonOpts));

            var newProxy = new ProxyConfig { Protocol = ProxyProtocol.None };
            if (!string.IsNullOrWhiteSpace(reqBody))
            {
                try
                {
                    using var doc = JsonDocument.Parse(reqBody);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("proxy", out var prProp) && prProp.ValueKind == JsonValueKind.String)
                    {
                        var raw = prProp.GetString()?.Trim() ?? "";
                        if (!string.IsNullOrEmpty(raw) && !raw.Equals("none", StringComparison.OrdinalIgnoreCase) && !raw.Equals("direct", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!ProxyConfig.TryParse(raw, ProxyProtocol.Http, out newProxy))
                                return (400, JsonSerializer.Serialize(new { success = false, message = "Invalid proxy string" }, JsonOpts));
                        }
                    }
                    else
                    {
                        var pNode = root.TryGetProperty("proxy", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : root;
                        var pType = pNode.TryGetProperty("type", out var tp) ? tp.GetString()?.Trim() ?? "http" : "http";
                        var host = pNode.TryGetProperty("host", out var hp) ? hp.GetString()?.Trim() ?? "" : "";
                        var portStr = pNode.TryGetProperty("port", out var ptp)
                            ? (ptp.ValueKind == JsonValueKind.Number ? ptp.GetInt32().ToString() : ptp.GetString()?.Trim() ?? "")
                            : "";
                        var login = pNode.TryGetProperty("login", out var lp) ? lp.GetString()?.Trim() ?? ""
                            : (pNode.TryGetProperty("username", out var up) ? up.GetString()?.Trim() ?? "" : "");
                        var pass = pNode.TryGetProperty("password", out var pwp) ? pwp.GetString() ?? "" : "";

                        if (!pType.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                            !pType.Equals("without_proxy", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrEmpty(host) &&
                            int.TryParse(portStr, out int portNum) && portNum is > 0 and <= 65535)
                        {
                            newProxy = new ProxyConfig
                            {
                                Protocol = pType.Contains("socks", StringComparison.OrdinalIgnoreCase) ? ProxyProtocol.Socks5 : ProxyProtocol.Http,
                                Host = host,
                                Port = portNum,
                                Username = login,
                                Password = pass
                            };
                        }
                    }
                }
                catch
                {
                    return (400, JsonSerializer.Serialize(new { success = false, message = "Invalid JSON payload" }, JsonOpts));
                }
            }

            prof.Proxy = newProxy;
            prof.ProxyRotationPoolIds.Clear();
            _storage.Save();
            if (_uiInvoker != null)
            {
                try { await _uiInvoker(() => Task.CompletedTask).ConfigureAwait(false); } catch { }
            }

            return (200, JsonSerializer.Serialize(new
            {
                success = true,
                code = "SUCCESS",
                message = "Proxy updated",
                data = new
                {
                    id = prof.ApiId,
                    proxy = prof.Proxy.ToDisplayString()
                }
            }, JsonOpts));
        }

        return (404, JsonSerializer.Serialize(new { success = false, message = $"Unknown route: {method} {path}" }, JsonOpts));
    }

    private static async Task<(string WsEndpoint, string BrowserVersion)> QueryDebuggerMetadataAsync(int debugPort, CancellationToken ct)
    {
        if (debugPort <= 0) return (string.Empty, "155");
        for (int attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                var verJson = await SharedHttp.GetStringAsync($"http://127.0.0.1:{debugPort}/json/version", ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(verJson);
                var ws = doc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var wp) ? wp.GetString() ?? "" : "";
                var br = doc.RootElement.TryGetProperty("Browser", out var bp) ? bp.GetString() ?? "Chrome/155" : "Chrome/155";
                var m = Regex.Match(br, @"(?<maj>\d+)");
                var maj = m.Success ? m.Groups["maj"].Value : "155";
                if (!string.IsNullOrEmpty(ws))
                    return (ws, maj);
            }
            catch { }
            await Task.Delay(80, ct).ConfigureAwait(false);
        }
        return (string.Empty, "155");
    }

    private static int ParseQueryInt(string query, string key, int fallback)
    {
        if (string.IsNullOrWhiteSpace(query)) return fallback;
        foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var sp = kv.Split('=', 2);
            if (sp.Length == 2 && sp[0].Equals(key, StringComparison.OrdinalIgnoreCase) && int.TryParse(sp[1], out int v))
                return v;
        }
        return fallback;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch { }
        try { _primaryListener?.Stop(); } catch { }
        try { _compatListener?.Stop(); } catch { }
        _cts.Dispose();
    }
}
