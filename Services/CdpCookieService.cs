using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LiteLogin.Models;

namespace LiteLogin.Services;

public static class CdpCookieService
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<bool> IsDebugPortAliveAsync(int port, CancellationToken ct = default)
    {
        if (port <= 0) return false;
        try
        {
            using var resp = await SharedHttp.GetAsync($"http://127.0.0.1:{port}/json/version", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> TryGracefulCloseBrowserAsync(int debugPort, CancellationToken ct = default)
    {
        if (debugPort <= 0) return false;
        try
        {
            var wsUrl = await GetBrowserWebSocketUrlAsync(debugPort, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(wsUrl)) return false;

            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
            // Touch CookieMonster before graceful Browser.close so newly logged-in session cookies flush to SQLite cleanly
            try { using var _ = await SendCdpCommandAsync(ws, 1, "Storage.getCookies", null, ct).ConfigureAwait(false); } catch { }
            await SendCdpCommandAsync(ws, 2, "Browser.close", null, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<List<CookieEntry>> ExportCookiesAsync(
        BrowserProfile profile,
        StorageService storage,
        int activeDebugPort,
        CancellationToken ct = default)
    {
        if (activeDebugPort > 0 && await IsDebugPortAliveAsync(activeDebugPort, ct).ConfigureAwait(false))
        {
            return await ReadCookiesFromPortAsync(activeDebugPort, ct).ConfigureAwait(false);
        }

        // Run short-lived headless instance against the profile directory to read encrypted cookies cleanly via Chromium itself
        return await WithHeadlessSessionAsync(profile, storage, port => ReadCookiesFromPortAsync(port, ct), ct).ConfigureAwait(false);
    }

    public static async Task<int> ImportCookiesAsync(
        BrowserProfile profile,
        StorageService storage,
        int activeDebugPort,
        IReadOnlyList<CookieEntry> cookies,
        CancellationToken ct = default)
    {
        if (cookies.Count == 0) return 0;

        if (activeDebugPort > 0 && await IsDebugPortAliveAsync(activeDebugPort, ct).ConfigureAwait(false))
        {
            return await WriteCookiesToPortAsync(activeDebugPort, cookies, ct).ConfigureAwait(false);
        }

        return await WithHeadlessSessionAsync(profile, storage, port => WriteCookiesToPortAsync(port, cookies, ct), ct).ConfigureAwait(false);
    }

    private static async Task<T> WithHeadlessSessionAsync<T>(
        BrowserProfile profile,
        StorageService storage,
        Func<int, Task<T>> work,
        CancellationToken ct)
    {
        var exe = BrowserDetector.ResolveExecutable(profile, storage.Db.Settings);
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            throw new InvalidOperationException("Không tìm thấy trình duyệt Chrome hoặc Edge trên máy để xử lý Cookie.");

        var profileDir = storage.GetProfileDirectory(profile.Id);
        Directory.CreateDirectory(profileDir);

        int port = AllocateFreePort();
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        psi.ArgumentList.Add($"--user-data-dir={profileDir}");
        psi.ArgumentList.Add($"--remote-debugging-port={port}");
        psi.ArgumentList.Add("--headless=new");
        psi.ArgumentList.Add("--disable-gpu");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        psi.ArgumentList.Add("about:blank");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Không thể khởi chạy tiến trình xử lý Cookie.");
        try
        {
            var ready = false;
            for (int i = 0; i < 40; i++)
            {
                if (await IsDebugPortAliveAsync(port, ct).ConfigureAwait(false))
                {
                    ready = true;
                    break;
                }
                await Task.Delay(120, ct).ConfigureAwait(false);
            }

            if (!ready)
                throw new TimeoutException("Quá thời gian kết nối CDP tới nhân trình duyệt.");

            var result = await work(port).ConfigureAwait(false);
            // Allow Chromium NetworkService time to flush SQLite cookies before graceful close
            await TryGracefulCloseBrowserAsync(port, ct).ConfigureAwait(false);
            using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            exitCts.CancelAfter(TimeSpan.FromSeconds(4));
            try { await proc.WaitForExitAsync(exitCts.Token).ConfigureAwait(false); } catch { }
            return result;
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    private static async Task<List<CookieEntry>> ReadCookiesFromPortAsync(int port, CancellationToken ct)
    {
        var wsUrl = await GetBrowserWebSocketUrlAsync(port, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Không đọc được WebSocket CDP endpoint.");

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);

        using var doc = await SendCdpCommandAsync(ws, 1, "Storage.getCookies", null, ct).ConfigureAwait(false);
        var list = new List<CookieEntry>();
        if (doc.RootElement.TryGetProperty("result", out var res) &&
            res.TryGetProperty("cookies", out var cookiesElem) &&
            cookiesElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in cookiesElem.EnumerateArray())
            {
                var exp = item.TryGetProperty("expires", out var expProp) && expProp.ValueKind == JsonValueKind.Number
                    ? expProp.GetDouble()
                    : -1;

                list.Add(new CookieEntry
                {
                    Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    Value = item.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "",
                    Domain = item.TryGetProperty("domain", out var d) ? d.GetString() ?? "" : "",
                    Path = item.TryGetProperty("path", out var p) ? p.GetString() ?? "/" : "/",
                    Secure = item.TryGetProperty("secure", out var s) && s.ValueKind == JsonValueKind.True,
                    HttpOnly = item.TryGetProperty("httpOnly", out var h) && h.ValueKind == JsonValueKind.True,
                    SameSite = item.TryGetProperty("sameSite", out var ss) ? ss.GetString() : null,
                    ExpirationDate = exp > 0 ? exp : null
                });
            }
        }

        return list;
    }

    private static async Task<int> WriteCookiesToPortAsync(int port, IReadOnlyList<CookieEntry> cookies, CancellationToken ct)
    {
        var wsUrl = await GetBrowserWebSocketUrlAsync(port, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Không đọc được WebSocket CDP endpoint.");

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);

        var cdpCookies = new List<Dictionary<string, object?>>();
        foreach (var c in cookies)
        {
            if (string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Domain))
                continue;

            var cleanDomain = c.Domain.Trim();
            var cleanPath = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path.Trim();
            if (!cleanPath.StartsWith('/')) cleanPath = "/" + cleanPath;
            var hostForUrl = cleanDomain.TrimStart('.');
            var cookieUrl = $"{(c.Secure ? "https" : "http")}://{hostForUrl}{cleanPath}";

            double expiresUnix = c.ExpirationDate is > 0
                ? c.ExpirationDate.Value
                : DateTimeOffset.UtcNow.AddDays(365).ToUnixTimeSeconds();

            var dict = new Dictionary<string, object?>
            {
                ["url"] = cookieUrl,
                ["name"] = c.Name.Trim(),
                ["value"] = c.Value ?? string.Empty,
                ["domain"] = cleanDomain,
                ["path"] = cleanPath,
                ["secure"] = c.Secure,
                ["httpOnly"] = c.HttpOnly,
                ["expires"] = expiresUnix
            };

            var normalizedSameSite = NormalizeSameSite(c.SameSite);
            if (normalizedSameSite != null)
            {
                dict["sameSite"] = normalizedSameSite;
            }

            cdpCookies.Add(dict);
        }

        if (cdpCookies.Count == 0) return 0;

        await SendCdpCommandAsync(ws, 2, "Storage.setCookies", new { cookies = cdpCookies }, ct).ConfigureAwait(false);
        return cdpCookies.Count;
    }

    private static string? NormalizeSameSite(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "strict" => "Strict",
            "lax" => "Lax",
            "none" or "no_restriction" => "None",
            _ => null
        };
    }

    private static async Task<string?> GetBrowserWebSocketUrlAsync(int port, CancellationToken ct)
    {
        var json = await SharedHttp.GetStringAsync($"http://127.0.0.1:{port}/json/version", ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var prop)
            ? prop.GetString()
            : null;
    }

    private static async Task<JsonDocument> SendCdpCommandAsync(ClientWebSocket ws, int id, string method, object? parameters, CancellationToken ct)
    {
        var payload = parameters == null
            ? JsonSerializer.Serialize(new { id, method })
            : JsonSerializer.Serialize(new { id, method, @params = parameters });

        var sendBytes = Encoding.UTF8.GetBytes(payload);
        await ws.SendAsync(sendBytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);

        using var ms = new MemoryStream();
        var buf = new byte[16384];
        while (ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close)
                    throw new EndOfStreamException("CDP socket closed.");
                ms.Write(buf, 0, res.Count);
            } while (!res.EndOfMessage);

            var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var respId) && respId.GetInt32() == id)
            {
                if (doc.RootElement.TryGetProperty("error", out var errElem))
                {
                    var errText = errElem.GetRawText();
                    doc.Dispose();
                    throw new InvalidOperationException($"CDP error ({method}): {errText}");
                }
                return doc;
            }
            doc.Dispose();
        }

        throw new IOException("Không nhận được phản hồi CDP.");
    }

    public static string SerializeCookiesJson(IReadOnlyList<CookieEntry> cookies)
    {
        return JsonSerializer.Serialize(cookies, PrettyJson);
    }

    public static List<CookieEntry> ParseFlexibleCookies(string rawInput, string fallbackDomain = ".facebook.com")
    {
        var result = new List<CookieEntry>();
        if (string.IsNullOrWhiteSpace(rawInput)) return result;

        var trimmed = rawInput.Trim();

        // 1. JSON array or J2Team JSON object { "url": "...", "cookies": [...] }
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                JsonElement arr = default;
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    arr = doc.RootElement;
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                         doc.RootElement.TryGetProperty("cookies", out var cProp) &&
                         cProp.ValueKind == JsonValueKind.Array)
                {
                    arr = cProp;
                }

                if (arr.ValueKind == JsonValueKind.Array)
                {
                    var parsed = JsonSerializer.Deserialize<List<CookieEntry>>(arr.GetRawText(), PrettyJson);
                    if (parsed != null)
                    {
                        return parsed.Where(c => !string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Domain)).ToList();
                    }
                }
            }
            catch
            {
                // Fall through to text parsers
            }
        }

        // 2. Netscape Cookie Format (7 tab-separated columns)
        var lines = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        bool looksLikeNetscape = lines.Any(l => !l.StartsWith('#') && l.Count(ch => ch == '\t') >= 6);
        if (looksLikeNetscape)
        {
            foreach (var line in lines)
            {
                var l = line.Trim();
                if (string.IsNullOrEmpty(l) || (l.StartsWith('#') && !l.StartsWith("#HttpOnly_", StringComparison.OrdinalIgnoreCase)))
                    continue;

                bool httpOnly = false;
                if (l.StartsWith("#HttpOnly_", StringComparison.OrdinalIgnoreCase))
                {
                    httpOnly = true;
                    l = l["#HttpOnly_".Length..];
                }

                var cols = l.Split('\t');
                if (cols.Length < 7) continue;

                double? exp = double.TryParse(cols[4], out var expVal) && expVal > 0 ? expVal : null;
                result.Add(new CookieEntry
                {
                    Domain = cols[0],
                    Path = cols[2],
                    Secure = cols[3].Equals("TRUE", StringComparison.OrdinalIgnoreCase),
                    ExpirationDate = exp,
                    HttpOnly = httpOnly,
                    Name = cols[5],
                    Value = cols[6]
                });
            }
            return result;
        }

        // 3. Raw header string: key1=val1; key2=val2
        var dom = string.IsNullOrWhiteSpace(fallbackDomain) ? ".example.com" : fallbackDomain.Trim();
        var pairs = trimmed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var pair in pairs)
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var k = pair[..eq].Trim();
            var v = pair[(eq + 1)..].Trim();
            if (string.IsNullOrEmpty(k)) continue;
            result.Add(new CookieEntry
            {
                Name = k,
                Value = v,
                Domain = dom,
                Path = "/",
                Secure = true
            });
        }

        return result;
    }

    public static int AllocateFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
