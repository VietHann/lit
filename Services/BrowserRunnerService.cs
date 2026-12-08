using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LiteLogin.Models;

namespace LiteLogin.Services;

public sealed class RunningProfileSession : IDisposable
{
    public required string ProfileId { get; init; }
    public required Process BrowserProcess { get; init; }
    public required int DebugPort { get; init; }
    public LocalProxyBridge? ProxyBridge { get; init; }
    public CdpEnvironmentController? EnvController { get; set; }
    public DateTime StartedAt { get; init; } = DateTime.Now;
    public ProfileRunStatus Status { get; set; } = ProfileRunStatus.Running;

    public void Dispose()
    {
        EnvController?.Dispose();
        ProxyBridge?.Dispose();
        try { BrowserProcess.Dispose(); } catch { }
    }
}

public sealed class BrowserRunnerService : IDisposable
{
    private readonly StorageService _storage;
    private readonly ConcurrentDictionary<string, RunningProfileSession> _sessions = new();
    private readonly System.Threading.Timer _healthTimer;
    private bool _disposed;

    public event Action<string, ProfileRunStatus>? ProfileStatusChanged;

    public BrowserRunnerService(StorageService storage)
    {
        _storage = storage;
        _healthTimer = new System.Threading.Timer(CheckRunningSessionsCallback, null, 2000, 2000);
    }

    public int RunningCount => _sessions.Values.Count(s => s.Status is ProfileRunStatus.Running or ProfileRunStatus.Starting);

    public IReadOnlyList<int> GetRunningProcessIds()
    {
        var pids = new List<int>();
        foreach (var s in _sessions.Values)
        {
            try
            {
                if (!s.BrowserProcess.HasExited)
                    pids.Add(s.BrowserProcess.Id);
            }
            catch { }
        }
        return pids;
    }

    public ProfileRunStatus GetStatus(string profileId)
    {
        return _sessions.TryGetValue(profileId, out var session)
            ? session.Status
            : ProfileRunStatus.Ready;
    }

    public int GetActiveDebugPort(string profileId)
    {
        return _sessions.TryGetValue(profileId, out var session) && session.Status == ProfileRunStatus.Running
            ? session.DebugPort
            : 0;
    }

    public RunningProfileSession? GetRunningSession(string profileId)
    {
        return _sessions.TryGetValue(profileId, out var session) &&
               session.Status is ProfileRunStatus.Running or ProfileRunStatus.Starting
            ? session
            : null;
    }

    public IReadOnlyList<RunningProfileSession> GetAllRunningSessions()
    {
        return _sessions.Values
            .Where(s => s.Status is ProfileRunStatus.Running or ProfileRunStatus.Starting)
            .ToList();
    }

    public async Task StartProfileAsync(BrowserProfile profile, string? overrideStartupUrl = null, CancellationToken ct = default)
    {
        LicenseGuardService.EnsureAuthorizedForOperation();

        if (_sessions.ContainsKey(profile.Id))
            return;

        // ── Proxy rotation: pick next proxy from pool if configured ───────────
        if (profile.ProxyRotationPoolIds.Count > 0)
        {
            var poolIds = profile.ProxyRotationPoolIds;
            int idx = profile.ProxyRotationIndex % poolIds.Count;
            var nextId = poolIds[idx];
            var poolProxy = _storage.Db.SavedProxies.FirstOrDefault(p => p.Id == nextId);
            if (poolProxy != null)
            {
                profile.Proxy = poolProxy.Proxy.Clone();
                profile.ProxyRotationIndex = (idx + 1) % poolIds.Count;
                _storage.Save();
            }
        }

        var exePath = BrowserDetector.ResolveExecutable(profile, _storage.Db.Settings);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            throw new FileNotFoundException(
                "Không tìm thấy trình duyệt Chrome hoặc Edge. Hãy kiểm tra mục Cài đặt hệ thống.");
        }

        var profileDir = _storage.GetProfileDirectory(profile.Id);
        Directory.CreateDirectory(profileDir);
        PatchProfileIdentityAndCleanExit(profileDir, profile);

        int debugPort = CdpCookieService.AllocateFreePort();
        LocalProxyBridge? bridge = null;
        CdpEnvironmentController? envController = null;

        Process? process = null;
        try
        {
            NotifyStatus(profile.Id, ProfileRunStatus.Starting);

            // Auto-verify Proxy & fetch fresh GeoIP (Country, Timezone, City, Lat/Lon) so browser environment matches IP 100%
            if (profile.Proxy.IsEnabled)
            {
                bool hasCachedGeo = !string.IsNullOrWhiteSpace(profile.Proxy.LastKnownTimezone)
                                    && !string.IsNullOrWhiteSpace(profile.Proxy.LastKnownCountry);
                bool needsFreshGeo = !hasCachedGeo
                                     || !profile.Proxy.LastCheckedAt.HasValue
                                     || (DateTime.Now - profile.Proxy.LastCheckedAt.Value).TotalMinutes > 30;

                if (needsFreshGeo)
                {
                    var check = await ProxyChecker.CheckAsync(profile.Proxy, ct).ConfigureAwait(false);
                    if (check.Success)
                    {
                        check.ApplyTo(profile.Proxy);
                        _storage.Save();
                        PatchProfileIdentityAndCleanExit(profileDir, profile);
                    }
                    else if (!hasCachedGeo)
                    {
                        throw new InvalidOperationException(
                            $"Proxy [{profile.Proxy.Host}:{profile.Proxy.Port}] không kết nối được ({check.ErrorMessage}).\nĐã tự động chặn mở trình duyệt để bảo vệ tài khoản không lộ IP gốc!");
                    }
                }
            }

            var envOverrides = ResolveEnvironmentOverrides(profile, exePath);
            bool nativeCppEngine = IsNativeFingerprintBrowser(profile, exePath);

            string? proxyArg = null;
            string? directAuthExtDir = PrepareDirectProxyAuthExtension(profileDir, profile.Proxy, nativeCppEngine);
            if (profile.Proxy.IsEnabled)
            {
                if (!string.IsNullOrEmpty(directAuthExtDir))
                {
                    // GenLogin-grade Direct Native Proxy mode: Chromium C++ connects directly to upstream HTTP proxy
                    // with full OS TCP Window Auto-Tuning (up to 16MB BDP window) & zero localhost C# relay hop!
                    proxyArg = $"http://{profile.Proxy.Host}:{profile.Proxy.Port}";
                }
                else if (profile.Proxy.HasAuth)
                {
                    bridge = new LocalProxyBridge(profile.Proxy, prewarmOnStart: true);
                    proxyArg = $"http://127.0.0.1:{bridge.LocalPort}";
                }
                else
                {
                    var scheme = profile.Proxy.Protocol == ProxyProtocol.Socks5 ? "socks5" : "http";
                    proxyArg = $"{scheme}://{profile.Proxy.Host}:{profile.Proxy.Port}";
                }
            }

            bool needsCdpController = !nativeCppEngine
                                      || profile.SpoofFingerprint
                                      || !string.IsNullOrWhiteSpace(envOverrides.CustomUserAgent)
                                      || !string.IsNullOrEmpty(directAuthExtDir);

            var targetFirstUrl = !string.IsNullOrWhiteSpace(overrideStartupUrl)
                ? overrideStartupUrl.Trim()
                : profile.StartupUrl.Trim();

            bool deferUrlToCdp = needsCdpController &&
                                 !string.IsNullOrWhiteSpace(targetFirstUrl) &&
                                 (!string.IsNullOrEmpty(directAuthExtDir)
                                  || (!nativeCppEngine && (!string.IsNullOrWhiteSpace(envOverrides.TimezoneId) || !string.IsNullOrWhiteSpace(envOverrides.PrimaryLocale)))
                                  || profile.SpoofFingerprint);

            var args = BuildLaunchArguments(
                profile,
                exePath,
                profileDir,
                debugPort,
                proxyArg,
                envOverrides.TimezoneId,
                envOverrides.PrimaryLocale,
                envOverrides.AcceptLanguage,
                deferUrlToCdp ? "about:blank" : targetFirstUrl,
                directAuthExtDir);

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            process = Process.Start(psi)
                ?? throw new InvalidOperationException("Không thể khởi chạy trình duyệt.");

            DisableProcessEcoQoS(process);

            var session = new RunningProfileSession
            {
                ProfileId = profile.Id,
                BrowserProcess = process,
                DebugPort = debugPort,
                ProxyBridge = bridge,
                Status = ProfileRunStatus.Running
            };

            if (!_sessions.TryAdd(profile.Id, session))
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                session.Dispose();
                return;
            }

            process.EnableRaisingEvents = true;
            process.Exited += (_, _) =>
            {
                // StopProfileAsync owns cleanup while it waits for this process.
                if (session.Status != ProfileRunStatus.Stopping)
                    _ = CleanupExitedSessionAsync(profile.Id);
            };

            profile.LastOpenedAt = DateTime.Now;
            _storage.Save();

            // Wait for CDP endpoint to come online, then attach persistent Environment Controller
            bool cdpOnline = false;
            for (int i = 0; i < 40; i++)
            {
                if (process.HasExited) break;
                if (await CdpCookieService.IsDebugPortAliveAsync(debugPort, ct).ConfigureAwait(false))
                {
                    cdpOnline = true;
                    break;
                }
                await Task.Delay(60, ct).ConfigureAwait(false);
            }

            if (cdpOnline && !process.HasExited && needsCdpController)
            {
                envController = new CdpEnvironmentController(
                    debugPort,
                    envOverrides,
                    deferUrlToCdp ? targetFirstUrl : null);
                session.EnvController = envController;
                await envController.StartAsync(ct).ConfigureAwait(false);
            }

            NotifyStatus(profile.Id, ProfileRunStatus.Running);
        }
        catch
        {
            try { if (process != null && !process.HasExited) process.Kill(true); } catch { }
            try { process?.Dispose(); } catch { }
            envController?.Dispose();
            bridge?.Dispose();
            _sessions.TryRemove(profile.Id, out _);
            NotifyStatus(profile.Id, ProfileRunStatus.Ready);
            throw;
        }
    }

    public static EnvironmentOverrides ResolveEnvironmentOverrides(BrowserProfile profile, string? resolvedExePath = null)
    {
        var geo = GeoLocaleHelper.ResolveByCountry(profile.Proxy.LastKnownCountry);

        string? timezone = null;
        if (!string.IsNullOrWhiteSpace(profile.CustomTimezone))
        {
            timezone = profile.CustomTimezone.Trim();
        }
        else if (profile.Proxy.IsEnabled && profile.AutoGeoMatchProxy)
        {
            timezone = !string.IsNullOrWhiteSpace(profile.Proxy.LastKnownTimezone)
                ? profile.Proxy.LastKnownTimezone
                : geo.FallbackTimezone;
        }

        string primaryLocale;
        string acceptLang;
        if (profile.Proxy.IsEnabled && profile.AutoGeoMatchProxy)
        {
            primaryLocale = geo.PrimaryLocale;
            acceptLang = geo.AcceptLanguage;
        }
        else
        {
            var raw = string.IsNullOrWhiteSpace(profile.Language) ? "en-US,en" : profile.Language.Trim();
            primaryLocale = raw.Split(',')[0].Split(';')[0].Trim();
            acceptLang = raw;
        }

        double? lat = profile.Proxy.IsEnabled && profile.AutoGeoMatchProxy ? profile.Proxy.LastKnownLat : null;
        double? lon = profile.Proxy.IsEnabled && profile.AutoGeoMatchProxy ? profile.Proxy.LastKnownLon : null;
        string? customUa = string.IsNullOrWhiteSpace(profile.UserAgent) ? null : profile.UserAgent.Trim();

        // Fingerprint overrides
        FingerprintOverrides? fp = null;
        if (profile.SpoofFingerprint)
        {
            int seed = profile.FingerprintSeed > 0
                ? profile.FingerprintSeed
                : StorageService.ComputeDeterministicSeed(profile.Id);
            // NOTE: Fingerprint-Chromium 150's C++ '--fingerprint=<seed>' flag causes a renderer segfault
            // (Crashpad_NotConnectedToHandler) on TikTok webmssdk login pages, whereas '--fingerprint-brand=Chrome' +
            // '--timezone=...' + CdpEnvironmentController v2 prototype hooks are 100% crash-free and stealthy.
            fp = new FingerprintOverrides(
                Enabled: true,
                NativeCppHandled: false,
                Seed: seed,
                WebGlVendor: profile.WebGlVendor,
                WebGlRenderer: profile.WebGlRenderer,
                HardwareConcurrency: profile.HardwareConcurrency,
                DeviceMemoryGb: profile.DeviceMemoryGb,
                ScreenWidth: profile.ScreenWidth > 0 ? profile.ScreenWidth : 1920,
                ScreenHeight: profile.ScreenHeight > 0 ? profile.ScreenHeight : 1080);
        }

        return new EnvironmentOverrides(timezone, primaryLocale, acceptLang, customUa, lat, lon, fp);
    }

    public static bool IsNativeFingerprintBrowser(BrowserProfile profile, string? resolvedExePath = null)
    {
        if (profile.BrowserType == BrowserEngineType.FingerprintChromium)
        {
            var checkPath = resolvedExePath ?? BrowserDetector.FindFingerprintChromium();
            if (!string.IsNullOrWhiteSpace(checkPath) && checkPath.Contains("FingerprintChromium", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        if (profile.CustomLaunchArgs.Contains("--fingerprint", StringComparison.OrdinalIgnoreCase))
            return true;
        string p = resolvedExePath ?? profile.CustomBrowserPath;
        if (!string.IsNullOrWhiteSpace(p))
        {
            return p.Contains("FingerprintChromium", StringComparison.OrdinalIgnoreCase)
                   || p.Contains("fingerprint-chromium", StringComparison.OrdinalIgnoreCase)
                   || p.Contains("ungoogled", StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    public List<string> BuildLaunchArguments(
        BrowserProfile profile,
        string resolvedExePath,
        string profileDir,
        int debugPort,
        string? proxyServerUri,
        string? timezoneId,
        string? primaryLocale,
        string? acceptLanguage,
        string? startupTargetUrl,
        string? internalProxyAuthExtDir = null)
    {
        var args = new List<string>
        {
            $"--user-data-dir={profileDir}",
            "--profile-directory=Default",
            $"--remote-debugging-port={debugPort}",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-default-apps",
            "--disable-popup-blocking",
            "--disk-cache-size=268435456",
            "--disable-backgrounding-occluded-windows",
            "--disable-renderer-backgrounding",
            "--disable-background-timer-throttling",
            "--enable-features=ParallelDownloading",
            "--disable-features=CalculateNativeWinOcclusion,IntensiveWakeUpThrottling,UseEcoQoSForBackgroundProcess",
            "--new-window"
        };

        bool isFpEngine = IsNativeFingerprintBrowser(profile, resolvedExePath);
        if (isFpEngine)
        {
            if (profile.SpoofFingerprint && !profile.CustomLaunchArgs.Contains("--fingerprint-brand=", StringComparison.OrdinalIgnoreCase))
            {
                args.Add("--fingerprint-brand=Chrome");
            }
            if (!string.IsNullOrWhiteSpace(timezoneId) && !profile.CustomLaunchArgs.Contains("--timezone=", StringComparison.OrdinalIgnoreCase))
            {
                args.Add($"--timezone={timezoneId}");
            }
        }
        else if (!profile.CustomLaunchArgs.Contains("AutomationControlled", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--disable-blink-features=AutomationControlled");
        }

        int w = profile.WindowWidth > 200 ? profile.WindowWidth : 1280;
        int h = profile.WindowHeight > 200 ? profile.WindowHeight : 800;
        args.Add($"--window-size={w},{h}");

        if (!string.IsNullOrWhiteSpace(profile.Name))
        {
            args.Add($"--window-name={profile.Name.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(primaryLocale))
        {
            args.Add($"--lang={primaryLocale}");
        }
        if (!string.IsNullOrWhiteSpace(acceptLanguage))
        {
            var cleanAccept = string.Join(',', acceptLanguage
                .Split(',')
                .Select(s => s.Split(';')[0].Trim())
                .Where(s => !string.IsNullOrEmpty(s)));
            args.Add($"--accept-lang={cleanAccept}");
        }

        if (!string.IsNullOrWhiteSpace(profile.UserAgent))
        {
            args.Add($"--user-agent={profile.UserAgent.Trim()}");
        }

        if (profile.DisableWebRtcUdpLeak)
        {
            args.Add("--webrtc-ip-handling-policy=disable_non_proxied_udp");
            args.Add("--force-webrtc-ip-handling-policy");
        }

        if (profile.MuteAudio)
        {
            args.Add("--mute-audio");
        }

        if (!string.IsNullOrWhiteSpace(proxyServerUri))
        {
            args.Add($"--proxy-server={proxyServerUri}");
            // Bypass proxy ONLY for loopback & stateless TikTok TOS upload storage (1Gbps local Anycast);
            // 100% of www.tiktok.com / vod-*.bytevcloudapi.com / mcs-*.tiktokv.com account & post traffic stays strictly on proxy!
            args.Add("--proxy-bypass-list=<-loopback>;tos-*.tiktokcdn.com;tos-*.tiktokcdn-us.com;tos-*.tiktokcdn-eu.com;tos-*.tiktokcdn-kr.com;tos-*.byteoversea.com;tos-*.ibyteimg.com;tos-*.tiktokv.com;tos-*.tiktokv-us.com;tos-*.tiktokv-eu.com;*-up.tiktokcdn.com;*-up.tiktokcdn-us.com;*-up.tiktokcdn-eu.com;*-tos.tiktokcdn.com");
            // Force HTTP/3 QUIC UDP off so 100% of traffic tunnels through TCP Proxy
            args.Add("--disable-quic");
        }

        // Extensions: combine internal zero-hop proxy auth helper + global shared extensions + profile-specific unpacked folders
        var extDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (IsValidExtensionFolder(internalProxyAuthExtDir))
        {
            extDirs.Add(internalProxyAuthExtDir!);
        }
        foreach (var shared in _storage.Db.SharedExtensions.Where(e => e.EnabledForAll))
        {
            if (IsValidExtensionFolder(shared.FolderPath))
                extDirs.Add(shared.FolderPath);
        }
        foreach (var pExt in profile.ExtensionPaths)
        {
            if (IsValidExtensionFolder(pExt))
                extDirs.Add(pExt);
        }
        if (extDirs.Count > 0)
        {
            args.Add($"--load-extension={string.Join(',', extDirs)}");
        }

        if (!string.IsNullOrWhiteSpace(profile.CustomLaunchArgs))
        {
            var customTokens = profile.CustomLaunchArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            args.AddRange(customTokens);
        }

        if (!string.IsNullOrWhiteSpace(startupTargetUrl))
        {
            args.Add(startupTargetUrl);
        }
        else if (profile.RestoreLastSession)
        {
            args.Add("--restore-last-session");
        }

        return args;
    }

    public static string? PrepareDirectProxyAuthExtension(string profileDir, ProxyConfig proxy, bool supportsLoadExtension)
    {
        var extDir = Path.Combine(profileDir, "_ll_proxy_auth");
        if (!supportsLoadExtension || !proxy.IsEnabled || proxy.Protocol != ProxyProtocol.Http || !proxy.HasAuth)
        {
            try
            {
                if (Directory.Exists(extDir))
                    Directory.Delete(extDir, recursive: true);
            }
            catch { }
            return null;
        }

        try
        {
            Directory.CreateDirectory(extDir);
            const string manifestJson = """
            {
              "manifest_version": 3,
              "name": "System Network Helper",
              "version": "1.0.0",
              "permissions": ["webRequest", "webRequestAuthProvider"],
              "host_permissions": ["<all_urls>"],
              "background": { "service_worker": "bg.js" }
            }
            """;

            string uJson = System.Text.Json.JsonSerializer.Serialize(proxy.Username ?? string.Empty);
            string pJson = System.Text.Json.JsonSerializer.Serialize(proxy.Password ?? string.Empty);
            string bgJs = $$"""
            const U = {{uJson}};
            const P = {{pJson}};
            const tried = new Map();
            chrome.webRequest.onAuthRequired.addListener(
              (details) => {
                if (!details.isProxy) return {};
                const n = (tried.get(details.requestId) || 0) + 1;
                tried.set(details.requestId, n);
                setTimeout(() => tried.delete(details.requestId), 30000);
                if (n > 2) return { cancel: true };
                return { authCredentials: { username: U, password: P } };
              },
              { urls: ["<all_urls>"] },
              ["blocking"]
            );
            """;

            File.WriteAllText(Path.Combine(extDir, "manifest.json"), manifestJson);
            File.WriteAllText(Path.Combine(extDir, "bg.js"), bgJs);
            return extDir;
        }
        catch
        {
            return null;
        }
    }

    public static bool IsValidExtensionFolder(string? folderPath)
    {
        return !string.IsNullOrWhiteSpace(folderPath)
               && Directory.Exists(folderPath)
               && File.Exists(Path.Combine(folderPath, "manifest.json"));
    }

    private static void PatchProfileIdentityAndCleanExit(string profileDir, BrowserProfile profile)
    {
        var defaultDir = Path.Combine(profileDir, "Default");
        Directory.CreateDirectory(defaultDir);

        string displayName = string.IsNullOrWhiteSpace(profile.Name) ? $"Profile {profile.ApiId}" : profile.Name.Trim();
        string countrySuffix = profile.Proxy.IsEnabled && !string.IsNullOrWhiteSpace(profile.Proxy.LastKnownCountry)
            ? $" [{profile.Proxy.LastKnownCountry.Trim().ToUpperInvariant()}]"
            : string.Empty;
        string pillTitle = $"{displayName}{countrySuffix}";

        // 1. Patch Local State -> profile.info_cache so Chromium's native top-right toolbar Avatar button
        //    automatically expands into a rounded pill showing the Profile Name (just like GenLogin!)
        try
        {
            var localStatePath = Path.Combine(profileDir, "Local State");
            JsonObject lsRoot;
            if (File.Exists(localStatePath))
            {
                lsRoot = JsonNode.Parse(File.ReadAllText(localStatePath)) as JsonObject ?? new JsonObject();
            }
            else
            {
                lsRoot = new JsonObject();
            }

            var profSection = lsRoot["profile"] as JsonObject ?? new JsonObject();
            lsRoot["profile"] = profSection;
            profSection["profiles_created"] = 2;
            profSection["show_picker_on_startup"] = false;
            profSection["picker_shown"] = true;
            profSection["last_used"] = "Default";
            lsRoot["profiles"] = new JsonObject { ["show_picker_on_startup"] = false };
            var browserSection = lsRoot["browser"] as JsonObject ?? new JsonObject();
            lsRoot["browser"] = browserSection;
            browserSection["show_profile_picker_on_startup"] = false;

            var infoCache = profSection["info_cache"] as JsonObject ?? new JsonObject();
            profSection["info_cache"] = infoCache;

            var defEntry = infoCache["Default"] as JsonObject ?? new JsonObject();
            infoCache["Default"] = defEntry;
            defEntry["name"] = pillTitle;
            defEntry["is_using_default_name"] = false;
            defEntry["is_using_default_avatar"] = false;
            if (defEntry["avatar_icon"] == null)
                defEntry["avatar_icon"] = "chrome://theme/IDR_PROFILE_AVATAR_26";

            // Second lightweight metadata entry triggers Chromium C++ AvatarToolbarButton to always display the profile name chip!
            if (infoCache["_ll_badge"] is not JsonObject)
            {
                infoCache["_ll_badge"] = new JsonObject
                {
                    ["name"] = "LiteLogin",
                    ["is_using_default_name"] = false
                };
            }

            // Raise Chromium 150 SystemNetworkContextManager proxy socket pool ceiling (default 128 -> 192 HTTP / 64 WS)
            // directly in Local State with ZERO "Managed by your organization" policy banner!
            var netSection = lsRoot["net"] as JsonObject ?? new JsonObject();
            lsRoot["net"] = netSection;
            netSection["max_connections_per_proxy"] = 192;
            netSection["max_connections_per_proxy_for_websocket"] = 64;

            File.WriteAllText(localStatePath, lsRoot.ToJsonString());
        }
        catch { }

        // 2. Patch Default\Preferences -> clean exit + profile name + show Bookmarks Bar badge + enable network preconnect/prediction
        try
        {
            var prefPath = Path.Combine(defaultDir, "Preferences");
            JsonObject root;
            if (File.Exists(prefPath))
            {
                root = JsonNode.Parse(File.ReadAllText(prefPath)) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            var profObj = root["profile"] as JsonObject ?? new JsonObject();
            root["profile"] = profObj;
            profObj["name"] = pillTitle;
            profObj["exit_type"] = "Normal";
            profObj["exited_cleanly"] = true;

            var prefNet = root["net"] as JsonObject ?? new JsonObject();
            root["net"] = prefNet;
            prefNet["network_prediction_options"] = 0;

            var bmBar = root["bookmark_bar"] as JsonObject ?? new JsonObject();
            root["bookmark_bar"] = bmBar;
            bmBar["show_on_all_tabs"] = true;

            File.WriteAllText(prefPath, root.ToJsonString());
        }
        catch { }

        // 3. Patch Default\Bookmarks -> place crisp "[🎛 profileName]" badge right under Back/Reload buttons (top-left, GenLogin position)
        //    while preserving 100% of any user-added bookmarks!
        try
        {
            var bmPath = Path.Combine(defaultDir, "Bookmarks");
            JsonObject bmRoot;
            if (File.Exists(bmPath))
            {
                bmRoot = JsonNode.Parse(File.ReadAllText(bmPath)) as JsonObject ?? new JsonObject();
            }
            else
            {
                bmRoot = new JsonObject { ["version"] = 1 };
            }

            var roots = bmRoot["roots"] as JsonObject ?? new JsonObject();
            bmRoot["roots"] = roots;

            var bar = roots["bookmark_bar"] as JsonObject ?? new JsonObject
            {
                ["date_added"] = "13350000000000000",
                ["guid"] = "0bc5d13f-2cba-5d74-951f-3f233fe6c908",
                ["id"] = "1",
                ["name"] = "Bookmarks bar",
                ["type"] = "folder"
            };
            roots["bookmark_bar"] = bar;
            roots["other"] ??= new JsonObject { ["children"] = new JsonArray(), ["id"] = "2", ["name"] = "Other bookmarks", ["type"] = "folder" };
            roots["synced"] ??= new JsonObject { ["children"] = new JsonArray(), ["id"] = "3", ["name"] = "Mobile bookmarks", ["type"] = "folder" };

            var children = bar["children"] as JsonArray ?? new JsonArray();
            bar["children"] = children;

            // Remove old LiteLogin auto-badges before inserting fresh profile label
            for (int i = children.Count - 1; i >= 0; i--)
            {
                if (children[i] is JsonObject item &&
                    item["meta_info"] is JsonObject meta &&
                    meta["litelogin_badge"]?.ToString() == "1")
                {
                    children.RemoveAt(i);
                }
            }

            string badgeTargetUrl = !string.IsNullOrWhiteSpace(profile.StartupUrl)
                ? profile.StartupUrl.Trim()
                : "https://www.tiktok.com/tiktokstudio/upload?from=upload";

            JsonObject MakeBadgeItem(string id, string guid, string name, string url) => new()
            {
                ["date_added"] = "13350000000000001",
                ["guid"] = guid,
                ["id"] = id,
                ["meta_info"] = new JsonObject { ["litelogin_badge"] = "1" },
                ["name"] = name,
                ["type"] = "url",
                ["url"] = url
            };

            children.Insert(0, MakeBadgeItem("900002", "22222222-2cba-5d74-951f-3f233fe6c902", "🎬 TikTok Studio", "https://www.tiktok.com/tiktokstudio/upload?from=upload"));
            children.Insert(0, MakeBadgeItem("900001", "11111111-2cba-5d74-951f-3f233fe6c901", $"🎛 {pillTitle}", badgeTargetUrl));

            // Remove checksum so Chromium recalculates cleanly on startup without resetting bookmarks
            bmRoot.Remove("checksum");
            File.WriteAllText(bmPath, bmRoot.ToJsonString());
        }
        catch { }
    }

    public async Task StopProfileAsync(string profileId, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(profileId, out var session))
            return;

        session.Status = ProfileRunStatus.Stopping;
        NotifyStatus(profileId, ProfileRunStatus.Stopping);

        try
        {
            session.EnvController?.Dispose();

            var closedGracefully = await CdpCookieService.TryGracefulCloseBrowserAsync(session.DebugPort, ct).ConfigureAwait(false);
            if (closedGracefully)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(5));
                try { await session.BrowserProcess.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); } catch { }
            }

            if (!session.BrowserProcess.HasExited)
            {
                try { session.BrowserProcess.CloseMainWindow(); } catch { }
                using var winWaitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                winWaitCts.CancelAfter(TimeSpan.FromMilliseconds(1200));
                try { await session.BrowserProcess.WaitForExitAsync(winWaitCts.Token).ConfigureAwait(false); } catch { }
            }

            if (!session.BrowserProcess.HasExited)
            {
                try { session.BrowserProcess.Kill(entireProcessTree: true); } catch { }
            }
        }
        finally
        {
            await CleanupExitedSessionAsync(profileId).ConfigureAwait(false);
        }
    }

    public async Task StopAllProfilesAsync()
    {
        var ids = _sessions.Keys.ToList();
        await Parallel.ForEachAsync(ids, async (id, ct) =>
        {
            await StopProfileAsync(id, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async void CheckRunningSessionsCallback(object? state)
    {
        if (_disposed) return;

        foreach (var kvp in _sessions)
        {
            var id = kvp.Key;
            var session = kvp.Value;
            if (session.Status == ProfileRunStatus.Stopping) continue;

            bool alive = false;
            try
            {
                alive = !session.BrowserProcess.HasExited;
            }
            catch { }

            if (!alive)
            {
                alive = await CdpCookieService.IsDebugPortAliveAsync(session.DebugPort).ConfigureAwait(false);
            }

            if (!alive)
            {
                await CleanupExitedSessionAsync(id).ConfigureAwait(false);
            }
        }
    }

    private Task CleanupExitedSessionAsync(string profileId)
    {
        if (_sessions.TryRemove(profileId, out var session))
        {
            session.Dispose();
        }
        NotifyStatus(profileId, ProfileRunStatus.Ready);
        return Task.CompletedTask;
    }

    private void NotifyStatus(string profileId, ProfileRunStatus status)
    {
        try { ProfileStatusChanged?.Invoke(profileId, status); } catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        int processInformationSize);

    private static void DisableProcessEcoQoS(Process process)
    {
        try
        {
            const int ProcessPowerThrottling = 4;
            const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = 1,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = 0
            };
            SetProcessInformation(process.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _healthTimer.Dispose();
        foreach (var kvp in _sessions)
        {
            if (_sessions.TryRemove(kvp.Key, out var s))
                s.Dispose();
        }
    }
}
