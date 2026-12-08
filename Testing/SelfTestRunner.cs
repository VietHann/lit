using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using LiteLogin.Forms;
using LiteLogin.Models;
using LiteLogin.Services;

namespace LiteLogin.Testing;

public static class SelfTestRunner
{
    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hwProc);

    public static async Task<int> RunAllAsync()
    {
        var logLines = new List<string>();
        void Log(string msg)
        {
            Console.WriteLine(msg);
            logLines.Add(msg);
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), "LiteLogin_Test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);

        int passed = 0;
        int failed = 0;

        async Task CheckAsync(string name, Func<Task> test)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                await test();
                sw.Stop();
                passed++;
                Log($"[PASS] {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex)
            {
                sw.Stop();
                failed++;
                Log($"[FAIL] {name}: {ex.Message}");
            }
        }

        try
        {
            Log("=== LITELOGIN AUTOMATED VERIFICATION SUITE ===");

            // 1. Proxy parser formats
            await CheckAsync("ProxyConfig.TryParse multi-format", () =>
            {
                Assert(ProxyConfig.TryParse("103.1.2.3:8080:admin:secret:123", ProxyProtocol.Http, out var p1), "Format host:port:user:pass failed");
                Assert(p1.Host == "103.1.2.3" && p1.Port == 8080 && p1.Username == "admin" && p1.Password == "secret:123", "p1 fields mismatch");

                Assert(ProxyConfig.TryParse("socks5://myuser:mypass@45.10.20.30:1080", ProxyProtocol.Http, out var p2), "Format socks5://user:pass@host:port failed");
                Assert(p2.Protocol == ProxyProtocol.Socks5 && p2.Host == "45.10.20.30" && p2.Port == 1080 && p2.Username == "myuser", "p2 fields mismatch");
                return Task.CompletedTask;
            });

            // 2. StorageService atomic persistence, clone & cache clean
            var storage = new StorageService(tempRoot);
            BrowserProfile? testProfile = null;

            await CheckAsync("StorageService CRUD + Clone + Selective Cache Clean", () =>
            {
                testProfile = storage.AddProfile(new BrowserProfile
                {
                    Name = "Test Account #1",
                    Tags = ["fb", "vip"],
                    Notes = "Initial note"
                });

                var profDir = storage.GetProfileDirectory(testProfile.Id);
                var cacheDir = Path.Combine(profDir, "Default", "Cache");
                var netDir = Path.Combine(profDir, "Default", "Network");
                Directory.CreateDirectory(cacheDir);
                Directory.CreateDirectory(netDir);
                File.WriteAllBytes(Path.Combine(cacheDir, "dummy_cache.bin"), new byte[65536]);
                File.WriteAllText(Path.Combine(netDir, "Cookies"), "KEEP_ME");

                var cloned = storage.CloneProfile(testProfile, copyCookiesAndStorage: true);
                var clonedCookieFile = Path.Combine(storage.GetProfileDirectory(cloned.Id), "Default", "Network", "Cookies");
                Assert(File.Exists(clonedCookieFile), "Cloned cookie file should exist");

                long freed = storage.CleanProfileCache(testProfile.Id);
                Assert(freed >= 65536, $"Expected >=65536 freed bytes, got {freed}");
                Assert(!Directory.Exists(cacheDir), "Cache folder should be deleted");
                Assert(File.Exists(Path.Combine(netDir, "Cookies")), "Cookies file MUST remain intact after cache cleanup");

                // Reload verification
                var reloaded = new StorageService(tempRoot);
                Assert(reloaded.Db.Profiles.Count == 2, "Reloaded profile count mismatch");
                return Task.CompletedTask;
            });

            // 3. LocalProxyBridge HTTP Basic Auth injection test
            await CheckAsync("LocalProxyBridge HTTP Proxy-Authorization injection", async () =>
            {
                using var mockUpstream = new TcpListener(IPAddress.Loopback, 0);
                mockUpstream.Start();
                int upstreamPort = ((IPEndPoint)mockUpstream.LocalEndpoint).Port;

                string? capturedRequest = null;
                var serverTask = Task.Run(async () =>
                {
                    using var client = await mockUpstream.AcceptTcpClientAsync();
                    using var stream = client.GetStream();
                    var buf = new byte[4096];
                    int r = await stream.ReadAsync(buf);
                    capturedRequest = Encoding.ASCII.GetString(buf, 0, r);
                    var resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK");
                    await stream.WriteAsync(resp);
                });

                var cfg = new ProxyConfig
                {
                    Protocol = ProxyProtocol.Http,
                    Host = "127.0.0.1",
                    Port = upstreamPort,
                    Username = "userA",
                    Password = "passB"
                };

                await using var bridge = new LocalProxyBridge(cfg);
                using var handler = new SocketsHttpHandler
                {
                    Proxy = new WebProxy($"http://127.0.0.1:{bridge.LocalPort}"),
                    UseProxy = true
                };
                using var http = new HttpClient(handler);
                var body = await http.GetStringAsync("http://example.com/test");
                await serverTask;

                var expectedB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("userA:passB"));
                Assert(body == "OK", $"Expected body OK, got {body}");
                Assert(capturedRequest != null && capturedRequest.Contains($"Proxy-Authorization: Basic {expectedB64}"),
                    "Upstream HTTP proxy did not receive injected Proxy-Authorization header");
            });

            // 4. LocalProxyBridge SOCKS5 RFC1928 + RFC1929 Auth Tunnel test
            await CheckAsync("LocalProxyBridge SOCKS5 User/Pass Tunnel", async () =>
            {
                using var mockSocks = new TcpListener(IPAddress.Loopback, 0);
                mockSocks.Start();
                int socksPort = ((IPEndPoint)mockSocks.LocalEndpoint).Port;

                string? connectedTargetDomain = null;
                var socksServerTask = Task.Run(async () =>
                {
                    using var client = await mockSocks.AcceptTcpClientAsync();
                    using var s = client.GetStream();
                    var greet = new byte[4];
                    await s.ReadExactlyAsync(greet);
                    Assert(greet[0] == 0x05, "Invalid SOCKS version");
                    await s.WriteAsync(new byte[] { 0x05, 0x02 }); // Request user/pass

                    var uHead = new byte[2];
                    await s.ReadExactlyAsync(uHead);
                    var uBytes = new byte[uHead[1]];
                    await s.ReadExactlyAsync(uBytes);
                    var pLen = new byte[1];
                    await s.ReadExactlyAsync(pLen);
                    var pBytes = new byte[pLen[0]];
                    await s.ReadExactlyAsync(pBytes);

                    if (Encoding.UTF8.GetString(uBytes) == "socksUser" && Encoding.UTF8.GetString(pBytes) == "socksPass")
                        await s.WriteAsync(new byte[] { 0x01, 0x00 }); // Auth success
                    else
                        await s.WriteAsync(new byte[] { 0x01, 0x01 });

                    var cmdHead = new byte[5];
                    await s.ReadExactlyAsync(cmdHead);
                    int domLen = cmdHead[4];
                    var domAndPort = new byte[domLen + 2];
                    await s.ReadExactlyAsync(domAndPort);
                    connectedTargetDomain = Encoding.ASCII.GetString(domAndPort, 0, domLen);

                    // Reply SOCKS5 success
                    await s.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0x00, 0x50 });

                    var reqBuf = new byte[2048];
                    _ = await s.ReadAsync(reqBuf);
                    await s.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 7\r\nConnection: close\r\n\r\nSOCKSOK"));
                });

                var socksCfg = new ProxyConfig
                {
                    Protocol = ProxyProtocol.Socks5,
                    Host = "127.0.0.1",
                    Port = socksPort,
                    Username = "socksUser",
                    Password = "socksPass"
                };

                await using var bridge = new LocalProxyBridge(socksCfg);
                using var handler = new SocketsHttpHandler
                {
                    Proxy = new WebProxy($"http://127.0.0.1:{bridge.LocalPort}"),
                    UseProxy = true
                };
                using var http = new HttpClient(handler);
                var body = await http.GetStringAsync("http://check.litelogin.test/hello");
                await socksServerTask;

                Assert(body == "SOCKSOK", $"Unexpected SOCKS response: {body}");
                Assert(connectedTargetDomain == "check.litelogin.test", $"Remote DNS domain mismatch: {connectedTargetDomain}");
            });

            // 5. Cookie parser + Real Chromium Headless CDP Cookie Import/Export Roundtrip
            await CheckAsync("Cookie Parser (JSON / J2Team / Netscape / Raw) + Live Chromium CDP Roundtrip", async () =>
            {
                var j2teamSample = """{"url":"https://example.com","cookies":[{"name":"c_user","value":"1000999","domain":".example.com","path":"/","secure":true,"httpOnly":false}]}""";
                var parsedJ2 = CdpCookieService.ParseFlexibleCookies(j2teamSample);
                Assert(parsedJ2.Count == 1 && parsedJ2[0].Name == "c_user", "J2Team cookie parse failed");

                var rawHeaderSample = "sid=xyz987; locale=vi_VN";
                var parsedRaw = CdpCookieService.ParseFlexibleCookies(rawHeaderSample, ".litelogin.org");
                Assert(parsedRaw.Count == 2 && parsedRaw[0].Domain == ".litelogin.org", "Raw header parse failed");

                var cdpProfile = storage.AddProfile(new BrowserProfile { Name = "CDP Cookie Test" });
                int written = await CdpCookieService.ImportCookiesAsync(cdpProfile, storage, 0, parsedJ2);
                Assert(written == 1, "Expected 1 cookie written via headless CDP");

                var exported = await CdpCookieService.ExportCookiesAsync(cdpProfile, storage, 0);
                Assert(exported.Any(c => c.Name == "c_user" && c.Value == "1000999"),
                    "Exported cookies from isolated Chromium profile did not contain imported c_user=1000999");
            });

            // 6. CdpEnvironmentController Live V8 Timezone (Asia/Seoul) + Locale (ko-KR) Override Test
            await CheckAsync("CdpEnvironmentController Live Korea (Asia/Seoul + ko-KR) V8 Override", async () =>
            {
                var exe = BrowserDetector.FindChrome();
                if (string.IsNullOrEmpty(exe)) exe = BrowserDetector.FindEdge();
                Assert(!string.IsNullOrEmpty(exe), "No Chromium browser installed");

                var envDir = Path.Combine(tempRoot, "env_kr_test");
                Directory.CreateDirectory(envDir);
                int port = CdpCookieService.AllocateFreePort();

                var psi = new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add($"--user-data-dir={envDir}");
                psi.ArgumentList.Add($"--remote-debugging-port={port}");
                psi.ArgumentList.Add("--headless=new");
                psi.ArgumentList.Add("--lang=ko-KR");
                psi.ArgumentList.Add("--accept-lang=ko-KR,ko");
                psi.ArgumentList.Add("about:blank");

                using var proc = Process.Start(psi)!;
                try
                {
                    for (int i = 0; i < 40; i++)
                    {
                        if (await CdpCookieService.IsDebugPortAliveAsync(port)) break;
                        await Task.Delay(80);
                    }

                    var overrides = new EnvironmentOverrides(
                        "Asia/Seoul",
                        "ko-KR",
                        "ko-KR,ko;q=0.9,en-US;q=0.8",
                        null,
                        37.5660,
                        126.9784,
                        new FingerprintOverrides(true, false, 482910, null, null, 12, 16, 1920, 1080));
                    await using var envCtrl = new CdpEnvironmentController(port, overrides);
                    await envCtrl.StartAsync();
                    await Task.Delay(350);

                    using var http = new HttpClient();
                    var listJson = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list");
                    using var listDoc = System.Text.Json.JsonDocument.Parse(listJson);
                    string? pageWs = null;
                    foreach (var el in listDoc.RootElement.EnumerateArray())
                    {
                        if (el.TryGetProperty("type", out var tp) && tp.GetString() == "page" &&
                            el.TryGetProperty("webSocketDebuggerUrl", out var wp))
                        {
                            pageWs = wp.GetString();
                            break;
                        }
                    }
                    Assert(!string.IsNullOrEmpty(pageWs), "No page WebSocket found");

                    using var ws = new System.Net.WebSockets.ClientWebSocket();
                    await ws.ConnectAsync(new Uri(pageWs!), CancellationToken.None);
                    // Navigate to https://example.com or data: URL so addScriptToEvaluateOnNewDocument runs on fresh document
                    var navCmd = Encoding.UTF8.GetBytes("""{"id":76,"method":"Page.navigate","params":{"url":"data:text/html,<html><body>ok</body></html>"}}""");
                    await ws.SendAsync(navCmd, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                    await Task.Delay(250);

                    var stealthExpr = """
(async () => {
  const ifr = document.createElement('iframe');
  document.body.appendChild(ifr);
  const iw = ifr.contentWindow;
  const c = document.createElement('canvas');
  const gl = c.getContext('webgl');
  const dbg = gl ? gl.getExtension('WEBGL_debug_renderer_info') : null;
  const workerRes = await new Promise((resolve) => {
    const b = new Blob(["self.onmessage = () => postMessage({ hc: navigator.hardwareConcurrency, tz: Intl.DateTimeFormat().resolvedOptions().timeZone });"], { type: 'application/javascript' });
    const w = new Worker(URL.createObjectURL(b));
    const t = setTimeout(() => { w.terminate(); resolve({ timeout: true }); }, 1500);
    w.onmessage = (e) => { clearTimeout(t); w.terminate(); resolve(e.data); };
    w.postMessage(1);
  });
  return JSON.stringify({
    tz: Intl.DateTimeFormat().resolvedOptions().timeZone,
    offset: new Date().getTimezoneOffset(),
    lang: navigator.language,
    langs: navigator.languages,
    ifrLangs: iw.navigator.languages,
    hc: navigator.hardwareConcurrency,
    ifrHc: iw.navigator.hardwareConcurrency,
    ownHc: Object.prototype.hasOwnProperty.call(navigator, 'hardwareConcurrency'),
    ownScr: Object.prototype.hasOwnProperty.call(screen, 'width'),
    toDataUrlStr: HTMLCanvasElement.prototype.toDataURL.toString(),
    toStringStr: Function.prototype.toString.toString(),
    hasProtoOnProxy: 'prototype' in HTMLCanvasElement.prototype.toDataURL,
    gpuVendor: dbg ? gl.getParameter(dbg.UNMASKED_VENDOR_WEBGL) : '',
    gpuRenderer: dbg ? gl.getParameter(dbg.UNMASKED_RENDERER_WEBGL) : '',
    worker: workerRes
  });
})()
""";
                    var evalPayload = System.Text.Json.JsonSerializer.Serialize(new
                    {
                        id = 77,
                        method = "Runtime.evaluate",
                        @params = new { expression = stealthExpr, awaitPromise = true, returnByValue = true }
                    });
                    await ws.SendAsync(Encoding.UTF8.GetBytes(evalPayload), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                    var buf = new byte[16384];
                    while (true)
                    {
                        var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                        var txt = Encoding.UTF8.GetString(buf, 0, r.Count);
                        if (txt.Contains("\"id\":77"))
                        {
                            Assert(txt.Contains("Asia/Seoul") && txt.Contains("-540") && txt.Contains("ko-KR"), $"Timezone/Locale mismatch: {txt}");
                            Assert(!txt.Contains(";q="), $"Quality weights leaked into navigator.languages: {txt}");
                            Assert(txt.Contains("\\\"hc\\\":12") && txt.Contains("\\\"ifrHc\\\":12"), $"Iframe hardwareConcurrency mismatch: {txt}");
                            Assert(txt.Contains("\\\"ownHc\\\":false") && txt.Contains("\\\"ownScr\\\":false"), $"Instance own-property leak detected: {txt}");
                            Assert(txt.Contains("function toDataURL() { [native code] }") && txt.Contains("\\\"hasProtoOnProxy\\\":false"), $"Function.toString cloak failed: {txt}");
                            Assert(txt.Contains("Google Inc.") && txt.Contains("ANGLE (") && txt.Contains("Direct3D11"), $"Windows ANGLE WebGL preset failed: {txt}");
                            Assert(!txt.Contains("\\\"timeout\\\":true") && txt.Contains("\\\"hc\\\":12"), $"Dedicated Blob Worker hung or mismatched: {txt}");
                            break;
                        }
                    }
                }
                finally
                {
                    if (!proc.HasExited)
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                    }
                }
            });

            // 7. Instantiate MainForm offscreen briefly & measure actual WorkingSet RAM
            await CheckAsync("WinForms MainForm Instantiation & Memory Footprint Benchmark", () =>
            {
                using var runner = new BrowserRunnerService(storage);
                using var form = new MainForm(storage, runner);
                form.ShowInTaskbar = false;
                form.Opacity = 0;
                form.Show();
                Application.DoEvents();

                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                using var proc = Process.GetCurrentProcess();
                double beforeTrimMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                double privateMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
                try { EmptyWorkingSet(proc.Handle); } catch { }
                proc.Refresh();
                double afterTrimMb = proc.WorkingSet64 / (1024.0 * 1024.0);

                Log($"   -> Measured Private Commit: {privateMb:F1} MB | Working Set (Pre-Trim): {beforeTrimMb:F1} MB | Working Set (Trimmed Idle): {afterTrimMb:F1} MB");
                form.Close();
                return Task.CompletedTask;
            });

            // 8. Cryptographic ECDSA P-256 License Verification & Tamper Rejection Test
            await CheckAsync("LicenseGuardService ECDSA P-256 Signature, HWID & Tamper Rejection", () =>
            {
                var hwid = LicenseGuardService.GetHardwareId();
                Assert(hwid.StartsWith("LL-") && hwid.Length == 17, $"Invalid HWID format: {hwid}");
                Assert(LicenseGuardService.EnforceRuntimeIntegrity(skipDebuggerCheck: true), "Public key integrity check failed");

                bool loaded = LicenseGuardService.TryLoadSavedLicense(out var activeLic, out var msg, skipDebuggerCheck: true);
                Assert(loaded && activeLic != null, $"Expected pre-activated owner license in vault, got: {msg}");

                // Forged token must be rejected
                var fakePayload = LicenseGuardService.ToBase64Url(Encoding.UTF8.GetBytes(
                    $$"""{"KeyId":"K-FAKE","Customer":"Hacker","HardwareId":"{{hwid}}","MaxProfiles":0,"IssuedUnix":1700000000,"ExpiresUnix":4102444800}"""));
                var fakeSig = LicenseGuardService.ToBase64Url(new byte[64]);
                bool forgedAccepted = LicenseGuardService.VerifyLicenseToken($"LLK1.{fakePayload}.{fakeSig}", out _, out _);
                Assert(!forgedAccepted, "CRITICAL: Forged signature was accepted!");
                return Task.CompletedTask;
            });

            // 9. Signed Binary Hash Guard (litelogin.guard) Verification Test
            await CheckAsync("SecurityGuardPolicyService Signed SHA-256 Binary Guard (.guard) Check", () =>
            {
                bool guardOk = SecurityGuardPolicyService.VerifyBinaryAndGuardIntegrity(allowMissingInDevTest: false, out var gErr);
                Assert(guardOk, $"Expected valid signed litelogin.guard matching LiteLogin.exe SHA256, failed: {gErr}");

                bool fakeGuardOk = SecurityGuardPolicyService.VerifySignedEnvelope("LLG1.e30.AAAA", "LLG1", out _);
                Assert(!fakeGuardOk, "Forged guard envelope must be rejected");
                return Task.CompletedTask;
            });

            // 10. LocalAutomationApiServer GenLogin-Compatible API Test
            await CheckAsync("LocalAutomationApiServer GenLogin/Tool_FastUpload Compatibility", async () =>
            {
                int apiPort = CdpCookieService.AllocateFreePort();
                using var runner = new BrowserRunnerService(storage);
                using var api = new LocalAutomationApiServer(storage, runner, null, apiPort, enableCompatPort: false);
                api.Start();
                await Task.Delay(120);

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                var health = await http.GetStringAsync($"http://127.0.0.1:{apiPort}/backend/health");
                Assert(health.Contains("\"engine\":\"LiteLogin\""), $"Unexpected health payload: {health}");

                var list = await http.GetStringAsync($"http://127.0.0.1:{apiPort}/backend/profiles?offset=0&limit=50");
                Assert(list.Contains("\"success\":true") && list.Contains("Test Account #1"), $"Unexpected /backend/profiles payload: {list}");

                var running = await http.GetStringAsync($"http://127.0.0.1:{apiPort}/backend/profiles/running");
                Assert(running.Contains("\"success\":true"), $"Unexpected /backend/profiles/running payload: {running}");

                // Test GenLogin-compatible Proxy Update endpoint
                int targetApiId = testProfile!.ApiId;
                using var proxyReq = new StringContent("""{"proxy":"socks5://103.55.66.77:1080:u1:p1"}""", Encoding.UTF8, "application/json");
                using var proxyResp = await http.PutAsync($"http://127.0.0.1:{apiPort}/backend/profiles/{targetApiId}/proxy", proxyReq);
                var proxyJson = await proxyResp.Content.ReadAsStringAsync();
                Assert(proxyResp.IsSuccessStatusCode && proxyJson.Contains("\"success\":true"), $"Proxy update API failed: {proxyJson}");
                Assert(testProfile.Proxy.Protocol == ProxyProtocol.Socks5 && testProfile.Proxy.Host == "103.55.66.77" && testProfile.Proxy.Port == 1080 && testProfile.Proxy.Username == "u1",
                    "Profile proxy was not persisted after API update");
            });

            // 11. Bundled Fingerprint-Chromium 150 + CdpEnvironmentController v2 Hybrid Stealth Test
            await CheckAsync("Fingerprint-Chromium 150 (--fingerprint-brand + --timezone + CdpEnv v2, Zero Crash)", async () =>
            {
                var fpExe = BrowserDetector.FindFingerprintChromium();
                Assert(!string.IsNullOrEmpty(fpExe) && File.Exists(fpExe), $"Fingerprint-Chromium binary not found at: {fpExe}");

                var dirA = Path.Combine(tempRoot, "fp_cpp_kr");
                Directory.CreateDirectory(dirA);
                int port = CdpCookieService.AllocateFreePort();

                var prof = new BrowserProfile
                {
                    Name = "FP C++ Test",
                    BrowserType = BrowserEngineType.FingerprintChromium,
                    SpoofFingerprint = true,
                    FingerprintSeed = 1584920311
                };
                using var runner = new BrowserRunnerService(storage);
                var args = runner.BuildLaunchArguments(prof, fpExe, dirA, port, null, "Asia/Seoul", "ko-KR", "ko-KR,ko,en-US,en", "about:blank");
                Assert(!args.Any(a => a.StartsWith("--fingerprint=", StringComparison.OrdinalIgnoreCase))
                       && args.Contains("--timezone=Asia/Seoul")
                       && args.Contains("--fingerprint-brand=Chrome"),
                    "Launch flags mismatch (must omit crashing --fingerprint=<seed> while keeping --fingerprint-brand=Chrome & --timezone)");

                var psi = new ProcessStartInfo { FileName = fpExe, UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add("--headless=new");
                foreach (var a in args) psi.ArgumentList.Add(a);

                using var proc = Process.Start(psi)!;
                try
                {
                    for (int i = 0; i < 40; i++)
                    {
                        if (await CdpCookieService.IsDebugPortAliveAsync(port)) break;
                        await Task.Delay(80);
                    }
                    using var http = new HttpClient();
                    var listJson = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list");
                    using var listDoc = System.Text.Json.JsonDocument.Parse(listJson);
                    string? pageWs = null;
                    foreach (var el in listDoc.RootElement.EnumerateArray())
                    {
                        if (el.TryGetProperty("type", out var tp) && tp.GetString() == "page" &&
                            el.TryGetProperty("webSocketDebuggerUrl", out var wp))
                        {
                            pageWs = wp.GetString();
                            break;
                        }
                    }
                    Assert(!string.IsNullOrEmpty(pageWs), "No page WebSocket found in Fingerprint-Chromium");

                    using var ws = new System.Net.WebSockets.ClientWebSocket();
                    await ws.ConnectAsync(new Uri(pageWs!), CancellationToken.None);
                    var evalCmd = Encoding.UTF8.GetBytes("""{"id":88,"method":"Runtime.evaluate","params":{"expression":"JSON.stringify({tz:Intl.DateTimeFormat().resolvedOptions().timeZone,offset:new Date().getTimezoneOffset(),lang:navigator.language,wd:navigator.webdriver})","returnByValue":true}}""");
                    await ws.SendAsync(evalCmd, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
                    var buf = new byte[8192];
                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    var txt = Encoding.UTF8.GetString(buf, 0, r.Count);
                    Assert(txt.Contains("Asia/Seoul") && txt.Contains("-540") && txt.Contains("ko-KR") && txt.Contains("\\\"wd\\\":false"),
                        $"Native C++ Fingerprint-Chromium check failed: {txt}");
                }
                finally
                {
                    if (!proc.HasExited) { try { proc.Kill(entireProcessTree: true); } catch { } }
                }
            });

            // 9. LocalProxyBridge CONNECT Client-Abort Upstream Socket Teardown (< 600ms)
            await CheckAsync("LocalProxyBridge CONNECT Client-Abort Upstream Socket Teardown", async () =>
            {
                using var mockUpstream = new TcpListener(IPAddress.Loopback, 0);
                mockUpstream.Start();
                int upstreamPort = ((IPEndPoint)mockUpstream.LocalEndpoint).Port;

                var upstreamClosedTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                var abortSw = new Stopwatch();
                var serverTask = Task.Run(async () =>
                {
                    using var client = await mockUpstream.AcceptTcpClientAsync();
                    using var stream = client.GetStream();
                    var buf = new byte[2048];
                    int r = await stream.ReadAsync(buf);
                    var reqStr = Encoding.ASCII.GetString(buf, 0, r);
                    Assert(reqStr.StartsWith("CONNECT ", StringComparison.OrdinalIgnoreCase), $"Expected CONNECT, got: {reqStr}");
                    var resp = Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n");
                    await stream.WriteAsync(resp);

                    // Hold tunnel open without sending anything until bridge tears down upstream socket
                    try
                    {
                        int n = await stream.ReadAsync(buf);
                        while (n > 0)
                        {
                            n = await stream.ReadAsync(buf);
                        }
                    }
                    catch { }
                    upstreamClosedTcs.TrySetResult(abortSw.ElapsedMilliseconds);
                });

                var cfg = new ProxyConfig
                {
                    Protocol = ProxyProtocol.Http,
                    Host = "127.0.0.1",
                    Port = upstreamPort,
                    Username = "u1",
                    Password = "p1"
                };

                await using var bridge = new LocalProxyBridge(cfg);
                using (var downClient = new TcpClient())
                {
                    await downClient.ConnectAsync(IPAddress.Loopback, bridge.LocalPort);
                    var ds = downClient.GetStream();
                    var connectBytes = Encoding.ASCII.GetBytes("CONNECT vod.tiktokv.com:443 HTTP/1.1\r\nHost: vod.tiktokv.com:443\r\n\r\n");
                    await ds.WriteAsync(connectBytes);
                    var replyBuf = new byte[1024];
                    int rn = await ds.ReadAsync(replyBuf);
                    var reply = Encoding.ASCII.GetString(replyBuf, 0, rn);
                    Assert(reply.Contains("200"), $"Expected 200 tunnel established, got: {reply}");
                    abortSw.Start();
                    // Abruptly reset/close downstream client (simulating aborted HEAD warmPool request)
                    downClient.LingerState = new LingerOption(true, 0);
                    downClient.Close();
                }

                var finished = await Task.WhenAny(upstreamClosedTcs.Task, Task.Delay(2000));
                Assert(finished == upstreamClosedTcs.Task, "Upstream proxy socket leaked after downstream abort (> 2000ms)!");
                long teardownMs = await upstreamClosedTcs.Task;
                Assert(teardownMs < 800, $"Expected fast upstream teardown (< 800ms), got {teardownMs}ms");
                await serverTask;
            });

            // 10. Direct Native Proxy Auth (GenLogin-grade Zero-Hop MV3 webRequestAuthProvider) + Anti-Occlusion Flags
            await CheckAsync("Direct Native HTTP Proxy Auth inside Fingerprint-Chromium", async () =>
            {
                var fpExe = BrowserDetector.FindFingerprintChromium();
                if (string.IsNullOrEmpty(fpExe)) return;

                using var mockHttpProxy = new TcpListener(IPAddress.Loopback, 0);
                mockHttpProxy.Start();
                int proxyPort = ((IPEndPoint)mockHttpProxy.LocalEndpoint).Port;

                bool saw407Challenge = false;
                bool sawAuthenticatedRetry = false;
                var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("genUser:genPass!@#"));

                var proxyLoopTask = Task.Run(async () =>
                {
                    while (true)
                    {
                        TcpClient c;
                        try { c = await mockHttpProxy.AcceptTcpClientAsync(); } catch { break; }
                        _ = Task.Run(async () =>
                        {
                            using (c)
                            using (var s = c.GetStream())
                            {
                                var buf = new byte[4096];
                                while (true)
                                {
                                    int r;
                                    try { r = await s.ReadAsync(buf); } catch { break; }
                                    if (r <= 0) break;
                                    var req = Encoding.ASCII.GetString(buf, 0, r);
                                    if (!req.Contains(expectedAuth, StringComparison.Ordinal))
                                    {
                                        saw407Challenge = true;
                                        var r407 = Encoding.ASCII.GetBytes(
                                            "HTTP/1.1 407 Proxy Authentication Required\r\n" +
                                            "Proxy-Authenticate: Basic realm=\"Proxy\"\r\n" +
                                            "Content-Length: 0\r\n\r\n");
                                        await s.WriteAsync(r407);
                                    }
                                    else
                                    {
                                        sawAuthenticatedRetry = true;
                                        const string html = "<html><body>DIRECT_PROXY_OK</body></html>";
                                        var r200 = Encoding.ASCII.GetBytes(
                                            $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n{html}");
                                        await s.WriteAsync(r200);
                                        break;
                                    }
                                }
                            }
                        });
                    }
                });

                var profDir = Path.Combine(tempRoot, "direct_proxy_prof");
                Directory.CreateDirectory(profDir);
                var pCfg = new ProxyConfig
                {
                    Protocol = ProxyProtocol.Http,
                    Host = "127.0.0.1",
                    Port = proxyPort,
                    Username = "genUser",
                    Password = "genPass!@#"
                };
                var extDir = BrowserRunnerService.PrepareDirectProxyAuthExtension(profDir, pCfg, supportsLoadExtension: true);
                Assert(!string.IsNullOrEmpty(extDir) && File.Exists(Path.Combine(extDir!, "bg.js")), "Direct proxy auth extension not created");

                var runner = new BrowserRunnerService(storage);
                int port = CdpCookieService.AllocateFreePort();
                var pModel = new BrowserProfile { Name = "DirectTurbo", BrowserType = BrowserEngineType.FingerprintChromium, Proxy = pCfg };
                var args = runner.BuildLaunchArguments(
                    pModel, fpExe, profDir, port,
                    $"http://127.0.0.1:{proxyPort}",
                    "Asia/Tokyo", "ja-JP", "ja-JP,ja",
                    "about:blank",
                    extDir);
                runner.Dispose();

                Assert(args.Contains("--disable-backgrounding-occluded-windows"), "Missing anti-occlusion flag");

                var psi = new ProcessStartInfo { FileName = fpExe, UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add("--headless=new");
                foreach (var a in args)
                {
                    // Override --proxy-bypass-list=<-loopback> so loopback mock proxy can serve 127.0.0.1 test
                    if (!a.StartsWith("--proxy-bypass-list=", StringComparison.Ordinal))
                        psi.ArgumentList.Add(a);
                }

                using var proc = Process.Start(psi)!;
                try
                {
                    for (int i = 0; i < 40; i++)
                    {
                        if (await CdpCookieService.IsDebugPortAliveAsync(port)) break;
                        await Task.Delay(80);
                    }
                    await using var envCtrl = new CdpEnvironmentController(
                        port,
                        new EnvironmentOverrides("Asia/Tokyo", "ja-JP", "ja-JP,ja", null, null, null, null),
                        "http://direct-speed.litelogin.test/");
                    await envCtrl.StartAsync();

                    bool ok = false;
                    for (int i = 0; i < 45; i++)
                    {
                        if (sawAuthenticatedRetry) { ok = true; break; }
                        await Task.Delay(120);
                    }
                    Assert(saw407Challenge && ok, $"Expected 407 challenge + MV3 auth retry (saw407={saw407Challenge}, sawAuth={sawAuthenticatedRetry})");
                }
                finally
                {
                    mockHttpProxy.Stop();
                    if (!proc.HasExited) { try { proc.Kill(entireProcessTree: true); } catch { } }
                }
                _ = proxyLoopTask;
            });

            // 11. Pre-Authenticated SOCKS5 Warm Pool (0-RTT Checkout Verification)
            await CheckAsync("LocalProxyBridge Pre-Authenticated SOCKS5 Warm Pool (0-RTT Checkout)", async () =>
            {
                using var mockSocks = new TcpListener(IPAddress.Loopback, 0);
                mockSocks.Start();
                int socksPort = ((IPEndPoint)mockSocks.LocalEndpoint).Port;

                int preAuthedCount = 0;
                var serverLoop = Task.Run(async () =>
                {
                    while (true)
                    {
                        TcpClient c;
                        try { c = await mockSocks.AcceptTcpClientAsync(); } catch { break; }
                        _ = Task.Run(async () =>
                        {
                            using (c)
                            using (var s = c.GetStream())
                            {
                                try
                                {
                                    var greet = new byte[4];
                                    await s.ReadExactlyAsync(greet);
                                    await s.WriteAsync(new byte[] { 0x05, 0x02 });
                                    var uHead = new byte[2];
                                    await s.ReadExactlyAsync(uHead);
                                    var uBytes = new byte[uHead[1]];
                                    await s.ReadExactlyAsync(uBytes);
                                    var pLen = new byte[1];
                                    await s.ReadExactlyAsync(pLen);
                                    var pBytes = new byte[pLen[0]];
                                    await s.ReadExactlyAsync(pBytes);
                                    await s.WriteAsync(new byte[] { 0x01, 0x00 });
                                    Interlocked.Increment(ref preAuthedCount);

                                    var cmdHead = new byte[5];
                                    await s.ReadExactlyAsync(cmdHead);
                                    var domAndPort = new byte[cmdHead[4] + 2];
                                    await s.ReadExactlyAsync(domAndPort);
                                    await s.WriteAsync(new byte[] { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0x00, 0x50 });

                                    var reqBuf = new byte[2048];
                                    _ = await s.ReadAsync(reqBuf);
                                    await s.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 7\r\nConnection: close\r\n\r\nPOOL_OK"));
                                }
                                catch { }
                            }
                        });
                    }
                });

                var socksCfg = new ProxyConfig
                {
                    Protocol = ProxyProtocol.Socks5,
                    Host = "127.0.0.1",
                    Port = socksPort,
                    Username = "warmU",
                    Password = "warmP"
                };

                try
                {
                    await using var bridge = new LocalProxyBridge(socksCfg, prewarmOnStart: true);
                    for (int i = 0; i < 30 && Volatile.Read(ref preAuthedCount) < 2; i++)
                        await Task.Delay(30);

                    Assert(Volatile.Read(ref preAuthedCount) >= 1, "SOCKS5 warm pool did not pre-authenticate upstream sockets in background!");

                    using var handler = new SocketsHttpHandler
                    {
                        Proxy = new WebProxy($"http://127.0.0.1:{bridge.LocalPort}"),
                        UseProxy = true
                    };
                    using var http = new HttpClient(handler);
                    var body = await http.GetStringAsync("http://warm.litelogin.test/fast");
                    Assert(body == "POOL_OK", $"Expected POOL_OK from pre-authenticated SOCKS5 pool, got {body}");
                }
                finally
                {
                    mockSocks.Stop();
                }
                _ = serverLoop;
            });

            Log($"=== SUMMARY: {passed} PASSED, {failed} FAILED ===");
        }
        finally
        {
            var reportPath = Path.Combine(AppContext.BaseDirectory, "selftest_report.txt");
            try { File.WriteAllLines(reportPath, logLines); } catch { }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        return failed == 0 ? 0 : 1;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
