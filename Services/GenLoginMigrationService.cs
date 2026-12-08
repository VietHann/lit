using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LiteLogin.Models;

namespace LiteLogin.Services;

public sealed record GenLoginImportResult(
    int ProfilesImported,
    int ProfilesUpdated,
    int CookieSessionsTransferred,
    int DatacenterProxiesDetected,
    List<string> Details);

/// <summary>
/// One-click migration helper: imports GenLogin profiles (preserving exact integer ApiId for Tool_FastUpload profiles.json!)
/// AND transfers live logged-in TikTok cookies directly from open GenLogin CDP ports into isolated LiteLogin Chrome/Edge profiles.
/// </summary>
public static class GenLoginMigrationService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    public static async Task<GenLoginImportResult> ImportFromGenLoginAsync(
        StorageService storage,
        BrowserRunnerService runner,
        CancellationToken ct = default)
    {
        int imported = 0;
        int updated = 0;
        int cookiesMoved = 0;
        int dcWarnings = 0;
        var details = new List<string>();

        // 1. Discover running GenLogin ports (for zero-friction live Cookie extraction)
        var runningPorts = new Dictionary<int, int>();
        try
        {
            var runRaw = await Http.GetStringAsync("http://127.0.0.1:55550/backend/profiles/running", ct).ConfigureAwait(false);
            using var runDoc = JsonDocument.Parse(runRaw);
            if (runDoc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in dataArr.EnumerateArray())
                {
                    int id = el.TryGetProperty("id", out var idp) && idp.ValueKind == JsonValueKind.Number ? idp.GetInt32() : 0;
                    int port = 0;
                    if (el.TryGetProperty("port", out var pp))
                    {
                        if (pp.ValueKind == JsonValueKind.Number) port = pp.GetInt32();
                        else if (pp.ValueKind == JsonValueKind.String) int.TryParse(pp.GetString(), out port);
                    }
                    if (id > 0 && port > 0)
                        runningPorts[id] = port;
                }
            }
        }
        catch
        {
            // GenLogin may not be running; fallback to Tool_FastUpload/profiles.json if available
        }

        // 2. Fetch full GenLogin profile list via API, or fallback to Tool_FastUpload\profiles.json
        var discovered = new List<(int ApiId, string Name, ProxyConfig Proxy)>();
        try
        {
            var listRaw = await Http.GetStringAsync("http://127.0.0.1:55550/backend/profiles?offset=0&limit=100", ct).ConfigureAwait(false);
            using var listDoc = JsonDocument.Parse(listRaw);
            if (listDoc.RootElement.TryGetProperty("data", out var dataObj) &&
                dataObj.TryGetProperty("items", out var items) &&
                items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    int id = item.TryGetProperty("id", out var idp) && idp.ValueKind == JsonValueKind.Number ? idp.GetInt32() : 0;
                    if (id <= 0) continue;

                    string name = $"Profile {id}";
                    var proxy = new ProxyConfig();

                    if (item.TryGetProperty("profile_data", out var pd) && pd.ValueKind == JsonValueKind.Object)
                    {
                        if (pd.TryGetProperty("name", out var np) && !string.IsNullOrWhiteSpace(np.GetString()))
                            name = np.GetString()!.Trim();

                        if (pd.TryGetProperty("proxy", out var pr) && pr.ValueKind == JsonValueKind.Object)
                        {
                            string host = pr.TryGetProperty("host", out var hp) ? hp.GetString()?.Trim() ?? "" : "";
                            string portStr = pr.TryGetProperty("port", out var ptp)
                                ? (ptp.ValueKind == JsonValueKind.Number ? ptp.GetInt32().ToString() : ptp.GetString()?.Trim() ?? "")
                                : "";
                            string user = pr.TryGetProperty("login", out var lp) ? lp.GetString()?.Trim() ?? "" : "";
                            string pass = pr.TryGetProperty("password", out var pwp) ? pwp.GetString() ?? "" : "";
                            string pType = pr.TryGetProperty("type", out var tp) ? tp.GetString() ?? "http" : "http";

                            if (!string.IsNullOrEmpty(host) && int.TryParse(portStr, out int pNum) && pNum > 0)
                            {
                                proxy = new ProxyConfig
                                {
                                    Protocol = pType.Contains("socks", StringComparison.OrdinalIgnoreCase) ? ProxyProtocol.Socks5 : ProxyProtocol.Http,
                                    Host = host,
                                    Port = pNum,
                                    Username = user,
                                    Password = pass
                                };
                            }
                        }
                    }

                    discovered.Add((id, name, proxy));
                }
            }
        }
        catch { }

        // Fallback to Tool_FastUpload\profiles.json if GenLogin API is offline
        if (discovered.Count == 0)
        {
            string fastProfilesPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Tool_FastUpload", "profiles.json");
            if (File.Exists(fastProfilesPath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(fastProfilesPath));
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in doc.RootElement.EnumerateArray())
                        {
                            int id = item.TryGetProperty("Id", out var idp) ? idp.GetInt32() :
                                     (item.TryGetProperty("id", out var idp2) ? idp2.GetInt32() : 0);
                            string name = item.TryGetProperty("Name", out var np) ? np.GetString() ?? $"Profile {id}" : $"Profile {id}";
                            if (id > 0)
                                discovered.Add((id, name, new ProxyConfig()));
                        }
                    }
                }
                catch { }
            }
        }

        if (discovered.Count == 0)
        {
            return new GenLoginImportResult(0, 0, 0, 0, ["Không tìm thấy GenLogin đang mở (cổng 55550) hoặc file Tool_FastUpload\\profiles.json."]);
        }

        // Ensure "TikTok Reup" group exists
        const string reupGroupId = "tiktok-reup";
        if (storage.Db.Groups.All(g => g.Id != reupGroupId))
        {
            storage.Db.Groups.Add(new ProfileGroup
            {
                Id = reupGroupId,
                Name = "TikTok Reup",
                Description = "Đồng bộ ID trực tiếp với Tool_FastUpload"
            });
        }

        string fpChromePath = BrowserDetector.FindFingerprintChromium();
        bool hasFpChrome = !string.IsNullOrWhiteSpace(fpChromePath) && File.Exists(fpChromePath);
        var (_, edgeExe) = BrowserDetector.DetectInstalledBrowsers();
        bool hasEdge = !string.IsNullOrWhiteSpace(edgeExe) && File.Exists(edgeExe);
        int engineToggle = 0;

        foreach (var (apiId, name, proxy) in discovered)
        {
            // Check proxy ISP/Datacenter status automatically
            if (proxy.IsEnabled)
            {
                try
                {
                    var check = await ProxyChecker.CheckAsync(proxy, ct).ConfigureAwait(false);
                    if (check.Success)
                    {
                        check.ApplyTo(proxy);
                        if (check.IsDatacenterHosting) dcWarnings++;
                    }
                }
                catch { }
            }

            var existing = storage.Db.Profiles.FirstOrDefault(p => p.ApiId == apiId);
            BrowserProfile targetProfile;

            if (existing == null)
            {
                var engine = hasFpChrome
                    ? BrowserEngineType.FingerprintChromium
                    : ((hasEdge && (engineToggle++ % 2 == 1)) ? BrowserEngineType.Edge : BrowserEngineType.Chrome);
                targetProfile = new BrowserProfile
                {
                    ApiId = apiId,
                    Name = name,
                    GroupId = reupGroupId,
                    Tags = ["tiktok", $"id:{apiId}"],
                    Notes = $"ID gốc Tool_FastUpload: {apiId}",
                    BrowserType = engine,
                    WindowWidth = 1280,
                    WindowHeight = 840,
                    ScreenWidth = 1920,
                    ScreenHeight = 1080,
                    AutoGeoMatchProxy = true,
                    DisableWebRtcUdpLeak = true,
                    SpoofFingerprint = true,
                    StartupUrl = "https://www.tiktok.com/tiktokstudio/upload?from=upload",
                    RestoreLastSession = false,
                    Proxy = proxy
                };
                targetProfile.FingerprintSeed = StorageService.ComputeDeterministicSeed(targetProfile.Id);
                storage.AddProfile(targetProfile);
                imported++;
            }
            else
            {
                targetProfile = existing;
                if (!targetProfile.Proxy.IsEnabled && proxy.IsEnabled)
                    targetProfile.Proxy = proxy;
                if (string.IsNullOrWhiteSpace(targetProfile.StartupUrl))
                    targetProfile.StartupUrl = "https://www.tiktok.com/tiktokstudio/upload?from=upload";
                storage.Save();
                updated++;
            }

            // Extract live cookies from running GenLogin port if open
            if (runningPorts.TryGetValue(apiId, out int genDebugPort) && genDebugPort > 0)
            {
                try
                {
                    var liveCookies = await ExtractCookiesFromDebugPortAsync(genDebugPort, ct).ConfigureAwait(false);
                    if (liveCookies.Count > 0)
                    {
                        int activeLitePort = runner.GetActiveDebugPort(targetProfile.Id);
                        int written = await CdpCookieService.ImportCookiesAsync(targetProfile, storage, activeLitePort, liveCookies, ct).ConfigureAwait(false);
                        if (written > 0)
                        {
                            cookiesMoved++;
                            details.Add($"✔ [{name}] (ID {apiId}): Đã chuyển {written} Cookie phiên đăng nhập trực tiếp!");
                        }
                    }
                }
                catch (Exception ex)
                {
                    details.Add($"⚠ [{name}] (ID {apiId}): Lỗi chép Cookie ({ex.Message})");
                }
            }
            else
            {
                details.Add($"• [{name}] (ID {apiId}): Đã tạo cấu hình (GenLogin đang đóng nên chưa hút Cookie trực tiếp).");
            }
        }

        return new GenLoginImportResult(imported, updated, cookiesMoved, dcWarnings, details);
    }

    private static async Task<List<CookieEntry>> ExtractCookiesFromDebugPortAsync(int port, CancellationToken ct)
    {
        var verJson = await Http.GetStringAsync($"http://127.0.0.1:{port}/json/version", ct).ConfigureAwait(false);
        using var verDoc = JsonDocument.Parse(verJson);
        var wsUrl = verDoc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var wp) ? wp.GetString() : null;
        if (string.IsNullOrWhiteSpace(wsUrl)) return [];

        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);

        var cmdBytes = Encoding.UTF8.GetBytes("""{"id":1,"method":"Storage.getCookies"}""");
        await ws.SendAsync(cmdBytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);

        var buf = new byte[65536];
        using var ms = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close) break;
                ms.Write(buf, 0, res.Count);
            } while (!res.EndOfMessage);

            using var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var idProp) && idProp.GetInt32() == 1)
            {
                var list = new List<CookieEntry>();
                if (doc.RootElement.TryGetProperty("result", out var rObj) &&
                    rObj.TryGetProperty("cookies", out var arr) &&
                    arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in arr.EnumerateArray())
                    {
                        var exp = c.TryGetProperty("expires", out var ep) && ep.ValueKind == JsonValueKind.Number ? ep.GetDouble() : -1;
                        list.Add(new CookieEntry
                        {
                            Name = c.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                            Value = c.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "",
                            Domain = c.TryGetProperty("domain", out var d) ? d.GetString() ?? "" : "",
                            Path = c.TryGetProperty("path", out var p) ? p.GetString() ?? "/" : "/",
                            Secure = c.TryGetProperty("secure", out var s) && s.ValueKind == JsonValueKind.True,
                            HttpOnly = c.TryGetProperty("httpOnly", out var h) && h.ValueKind == JsonValueKind.True,
                            SameSite = c.TryGetProperty("sameSite", out var ss) ? ss.GetString() : null,
                            ExpirationDate = exp > 0 ? exp : null
                        });
                    }
                }
                try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", ct).ConfigureAwait(false); } catch { }
                return list;
            }
            ms.SetLength(0);
        }
    }
}
