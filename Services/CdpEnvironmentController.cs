using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LiteLogin.Services;

public sealed record FingerprintOverrides(
    bool Enabled,
    bool NativeCppHandled,
    int Seed,
    string? WebGlVendor,
    string? WebGlRenderer,
    int HardwareConcurrency,
    int DeviceMemoryGb,
    int? ScreenWidth,
    int? ScreenHeight);

public sealed record EnvironmentOverrides(
    string? TimezoneId,
    string? PrimaryLocale,
    string? AcceptLanguage,
    string? CustomUserAgent,
    double? Latitude,
    double? Longitude,
    FingerprintOverrides? Fingerprint = null);

/// <summary>
/// Persistent, auto-reconnecting Browser-level CDP Stealth Controller (v2).
/// - Zero Emulation.setUserAgentOverride when using native Chrome/Edge UA (preserves 100% genuine Sec-CH-UA & userAgentData.brands).
/// - Zero ';q=' weight corruption in navigator.languages across main window, about:blank iframes, and Workers.
/// - Zero Worker hangs (child Target.setAutoAttach uses waitForDebuggerOnStart=false + WorkerNavigator sync).
/// - Native Proxy WeakMap Function.prototype.toString cloaking + Prototype-only descriptors (passes webmssdk & CreepJS).
/// </summary>
public sealed class CdpEnvironmentController : IAsyncDisposable, IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    private static readonly (string Vendor, string Renderer)[] WindowsAnglePresets =
    [
        ("Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce RTX 3060 (0x00002504) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
        ("Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce RTX 4060 (0x00002882) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
        ("Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce GTX 1660 SUPER (0x000021C4) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
        ("Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce RTX 3070 (0x00002484) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
        ("Google Inc. (AMD)", "ANGLE (AMD, AMD Radeon RX 6600 (0x000073FF) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
        ("Google Inc. (Intel)", "ANGLE (Intel, Intel(R) UHD Graphics 770 (0x00004680) Direct3D11 vs_5_0 ps_5_0, D3D11)")
    ];

    private readonly int _debugPort;
    private readonly EnvironmentOverrides _overrides;
    private readonly string? _initialNavigateUrl;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _targetToSession = new();
    private readonly ConcurrentDictionary<string, byte> _scriptedSessions = new();

    private ClientWebSocket? _ws;
    private Task? _supervisorTask;
    private int _msgId = 100;
    private int _didInitialNav;
    private long _startedTick;
    private bool _disposed;

    public CdpEnvironmentController(int debugPort, EnvironmentOverrides overrides, string? initialNavigateUrl = null)
    {
        _debugPort = debugPort;
        _overrides = overrides;
        _initialNavigateUrl = initialNavigateUrl;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        _startedTick = Environment.TickCount64;
        await ConnectAndInitializeOnceAsync(ct).ConfigureAwait(false);
        _supervisorTask = Task.Run(() => SupervisorLoopAsync(_cts.Token));
    }

    private async Task ConnectAndInitializeOnceAsync(CancellationToken ct)
    {
        var verJson = await Http.GetStringAsync($"http://127.0.0.1:{_debugPort}/json/version", ct).ConfigureAwait(false);
        string? wsUrl = null;
        using (var verDoc = JsonDocument.Parse(verJson))
        {
            if (verDoc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var wsProp))
                wsUrl = wsProp.GetString();
        }

        if (string.IsNullOrWhiteSpace(wsUrl))
            return;

        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);

        var oldWs = Interlocked.Exchange(ref _ws, ws);
        try { oldWs?.Dispose(); } catch { }
        _targetToSession.Clear();
        _scriptedSessions.Clear();

        await SendCommandFireAndForgetAsync("Target.setAutoAttach", new
        {
            autoAttach = true,
            waitForDebuggerOnStart = true,
            flatten = true
        }, sessionId: null, ct).ConfigureAwait(false);

        await SendCommandFireAndForgetAsync("Target.setDiscoverTargets", new
        {
            discover = true
        }, sessionId: null, ct).ConfigureAwait(false);
    }

    private async Task SupervisorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            try
            {
                if (_ws == null || _ws.State != WebSocketState.Open)
                {
                    if (!await CdpCookieService.IsDebugPortAliveAsync(_debugPort, ct).ConfigureAwait(false))
                        break;
                    await ConnectAndInitializeOnceAsync(ct).ConfigureAwait(false);
                }

                await ReceiveLoopAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Transient socket error; reconnect if browser is still alive
            }

            if (!ct.IsCancellationRequested && !_disposed)
            {
                try { await Task.Delay(400, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var ws = _ws;
        if (ws == null) return;

        var buf = new byte[32768];
        using var ms = new MemoryStream();

        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buf, 0, res.Count);
            } while (!res.EndOfMessage);

            using var doc = JsonDocument.Parse(ms.ToArray());
            var root = doc.RootElement;
            if (!root.TryGetProperty("method", out var methodProp))
                continue;

            var method = methodProp.GetString();
            if (method == "Target.attachedToTarget" && root.TryGetProperty("params", out var p))
            {
                var sessionId = p.TryGetProperty("sessionId", out var sidProp) ? sidProp.GetString() : null;
                var waiting = p.TryGetProperty("waitingForDebugger", out var waitProp) && waitProp.ValueKind == JsonValueKind.True;
                string targetId = "";
                string targetType = "";
                string targetUrl = "";
                if (p.TryGetProperty("targetInfo", out var ti))
                {
                    targetId = ti.TryGetProperty("targetId", out var idp) ? idp.GetString() ?? "" : "";
                    targetType = ti.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                    targetUrl = ti.TryGetProperty("url", out var up) ? up.GetString() ?? "" : "";
                }

                if (!string.IsNullOrEmpty(sessionId))
                {
                    if (!string.IsNullOrEmpty(targetId))
                        _targetToSession[targetId] = sessionId;

                    _ = Task.Run(() => ConfigureAttachedSessionAsync(sessionId, targetType, targetUrl, waiting, isInitialAttach: true, ct), ct);
                }
            }
            else if (method == "Target.targetCreated" && root.TryGetProperty("params", out var tc))
            {
                if (tc.TryGetProperty("targetInfo", out var ti))
                {
                    var targetId = ti.TryGetProperty("targetId", out var idp) ? idp.GetString() ?? "" : "";
                    var targetType = ti.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                    var targetUrl = ti.TryGetProperty("url", out var up) ? up.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(targetId) && targetUrl.StartsWith("chrome://profile-picker", StringComparison.OrdinalIgnoreCase))
                    {
                        _ = SendCommandFireAndForgetAsync("Target.closeTarget", new { targetId }, sessionId: null, ct);
                        continue;
                    }
                    // Dedicated workers are already auto-attached via parent page Target.setAutoAttach; skip browser-level attach to avoid 2x worker attach storms!
                    if (!string.IsNullOrEmpty(targetId) &&
                        targetType is "page" or "webview" or "service_worker" or "shared_worker" &&
                        !_targetToSession.ContainsKey(targetId))
                    {
                        _ = SendCommandFireAndForgetAsync("Target.attachToTarget", new
                        {
                            targetId,
                            flatten = true
                        }, sessionId: null, ct);
                    }
                }
            }
            else if (method == "Target.targetInfoChanged" && root.TryGetProperty("params", out var tic))
            {
                if (tic.TryGetProperty("targetInfo", out var ti))
                {
                    var targetId = ti.TryGetProperty("targetId", out var idp) ? idp.GetString() ?? "" : "";
                    var targetType = ti.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                    var targetUrl = ti.TryGetProperty("url", out var up) ? up.GetString() ?? "" : "";
                    if (targetType == "page" &&
                        _targetToSession.TryGetValue(targetId, out var sid) &&
                        !targetUrl.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase))
                    {
                        var bareWordMatch = Regex.Match(targetUrl, @"^http://(?<kw>[a-z0-9-]+)/*$", RegexOptions.IgnoreCase);
                        if (bareWordMatch.Success)
                        {
                            var kw = bareWordMatch.Groups["kw"].Value.ToLowerInvariant();
                            if (kw != "localhost")
                            {
                                string smartUrl = kw switch
                                {
                                    "tiktok" => "https://www.tiktok.com",
                                    "youtube" or "yt" => "https://www.youtube.com",
                                    "facebook" or "fb" => "https://www.facebook.com",
                                    "google" => "https://www.google.com",
                                    "whoer" => "https://whoer.net",
                                    _ => $"https://www.google.com/search?q={Uri.EscapeDataString(kw)}"
                                };
                                _ = SendCommandFireAndForgetAsync("Page.navigate", new { url = smartUrl }, sid, ct);
                                continue;
                            }
                        }

                        _ = Task.Run(() => ApplyEmulationCommandsAsync(sid, targetType, ct), ct);
                    }
                }
            }
            else if (method == "Target.detachedFromTarget" && root.TryGetProperty("params", out var dp))
            {
                if (dp.TryGetProperty("sessionId", out var sp) && sp.GetString() is string detachedSid)
                {
                    _scriptedSessions.TryRemove(detachedSid, out _);
                }
                if (dp.TryGetProperty("targetId", out var tidProp) && tidProp.GetString() is string tid &&
                    _targetToSession.TryRemove(tid, out var sid))
                {
                    _scriptedSessions.TryRemove(sid, out _);
                }
            }
        }
    }

    private async Task ConfigureAttachedSessionAsync(
        string sessionId,
        string targetType,
        string targetUrl,
        bool waitingForDebugger,
        bool isInitialAttach,
        CancellationToken ct)
    {
        try
        {
            bool isWorker = targetType is "worker" or "service_worker" or "shared_worker";
            bool isDomTarget = targetType is "page" or "iframe" or "webview";

            if ((isDomTarget || isWorker) &&
                !targetUrl.StartsWith("devtools://", StringComparison.OrdinalIgnoreCase) &&
                !targetUrl.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
            {
                await ApplyEmulationCommandsAsync(sessionId, targetType, ct).ConfigureAwait(false);

                if (_overrides.Fingerprint is { Enabled: true, NativeCppHandled: false } fp &&
                    _scriptedSessions.TryAdd(sessionId, 1))
                {
                    if (isDomTarget)
                    {
                        await InjectWindowFingerprintScriptAsync(sessionId, fp, ct).ConfigureAwait(false);
                    }
                    else if (isWorker)
                    {
                        await InjectWorkerFingerprintScriptAsync(sessionId, fp, ct).ConfigureAwait(false);
                    }
                }

                // Child auto-attach MUST use waitForDebuggerOnStart=false so Dedicated Blob Workers NEVER deadlock!
                if (targetType is "page" or "iframe")
                {
                    await SendCommandFireAndForgetAsync(
                        "Target.setAutoAttach",
                        new { autoAttach = true, waitForDebuggerOnStart = false, flatten = true },
                        sessionId, ct).ConfigureAwait(false);
                }

                if (isInitialAttach && targetType == "page" && Environment.TickCount64 - _startedTick < 2500)
                {
                    if (!string.IsNullOrWhiteSpace(_initialNavigateUrl) &&
                        Interlocked.CompareExchange(ref _didInitialNav, 1, 0) == 0)
                    {
                        long elapsedSinceStart = Environment.TickCount64 - _startedTick;
                        if (elapsedSinceStart < 260)
                        {
                            // Allow MV3 proxy-auth service worker (on cold profile boot) to finish registering onAuthRequired
                            await Task.Delay((int)(260 - elapsedSinceStart), ct).ConfigureAwait(false);
                        }
                        await SendCommandFireAndForgetAsync(
                            "Page.navigate",
                            new { url = _initialNavigateUrl },
                            sessionId, ct).ConfigureAwait(false);
                    }
                    else if (!waitingForDebugger &&
                             (targetUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                              targetUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
                    {
                        await SendCommandFireAndForgetAsync("Page.reload", new { }, sessionId, ct)
                            .ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            if (waitingForDebugger)
            {
                try
                {
                    await SendCommandFireAndForgetAsync("Runtime.runIfWaitingForDebugger", new { }, sessionId, ct)
                        .ConfigureAwait(false);
                }
                catch { }
            }
        }
    }

    private async Task ApplyEmulationCommandsAsync(string sessionId, string targetType, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_overrides.TimezoneId))
        {
            await SendCommandFireAndForgetAsync(
                "Emulation.setTimezoneOverride",
                new { timezoneId = _overrides.TimezoneId },
                sessionId, ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(_overrides.PrimaryLocale) && targetType is "page" or "iframe" or "webview")
        {
            await SendCommandFireAndForgetAsync(
                "Emulation.setLocaleOverride",
                new { locale = _overrides.PrimaryLocale },
                sessionId, ct).ConfigureAwait(false);
        }

        // CRITICAL STEALTH RULE:
        // NEVER call Emulation.setUserAgentOverride when CustomUserAgent is empty!
        // Native Chrome already receives --lang and clean --accept-lang at launch, preserving 100% authentic
        // navigator.userAgentData.brands, getHighEntropyValues(), Sec-CH-UA headers, and clean navigator.languages.
        if (!string.IsNullOrWhiteSpace(_overrides.CustomUserAgent))
        {
            string cleanAccept = StripQualityWeights(_overrides.AcceptLanguage);
            var uaMeta = BuildUserAgentMetadata(_overrides.CustomUserAgent);
            await SendCommandFireAndForgetAsync(
                "Emulation.setUserAgentOverride",
                new
                {
                    userAgent = _overrides.CustomUserAgent,
                    acceptLanguage = string.IsNullOrEmpty(cleanAccept) ? null : cleanAccept,
                    platform = "Win32",
                    userAgentMetadata = uaMeta
                },
                sessionId, ct).ConfigureAwait(false);
        }
    }

    private static string StripQualityWeights(string? rawAcceptLang)
    {
        if (string.IsNullOrWhiteSpace(rawAcceptLang)) return string.Empty;
        return string.Join(',', rawAcceptLang
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Split(';')[0].Trim())
            .Where(s => !string.IsNullOrEmpty(s)));
    }

    private static object BuildUserAgentMetadata(string customUa)
    {
        string fullVer = "135.0.0.0";
        string majorVer = "135";
        var m = Regex.Match(customUa, @"Chrome/(?<maj>\d+)(?:\.(?<rest>\d+\.\d+\.\d+))?");
        if (m.Success)
        {
            majorVer = m.Groups["maj"].Value;
            fullVer = m.Groups["rest"].Success ? $"{majorVer}.{m.Groups["rest"].Value}" : $"{majorVer}.0.0.0";
        }

        return new
        {
            brands = new object[]
            {
                new { brand = "Google Chrome", version = majorVer },
                new { brand = "Chromium", version = majorVer },
                new { brand = "Not_A Brand", version = "24" }
            },
            fullVersionList = new object[]
            {
                new { brand = "Google Chrome", version = fullVer },
                new { brand = "Chromium", version = fullVer },
                new { brand = "Not_A Brand", version = "24.0.0.0" }
            },
            platform = "Windows",
            platformVersion = "15.0.0",
            architecture = "x86",
            model = "",
            mobile = false,
            bitness = "64",
            wow64 = false
        };
    }

    private static (string Vendor, string Renderer, int HwConc, int DevMem, int ScrW, int ScrH, int Seed) ResolveConsistentHardware(FingerprintOverrides fp)
    {
        int seed = fp.Seed > 0 ? fp.Seed : 184521;
        var preset = WindowsAnglePresets[Math.Abs(seed) % WindowsAnglePresets.Length];
        string vendor = !string.IsNullOrWhiteSpace(fp.WebGlVendor) ? fp.WebGlVendor : preset.Vendor;
        string renderer = !string.IsNullOrWhiteSpace(fp.WebGlRenderer) ? fp.WebGlRenderer : preset.Renderer;

        int[] validCores = [8, 12, 16];
        int[] validMem = [8, 16, 32];
        int hwConc = fp.HardwareConcurrency >= 4 ? fp.HardwareConcurrency : validCores[Math.Abs(seed >> 3) % validCores.Length];
        int devMem = fp.DeviceMemoryGb >= 4 ? fp.DeviceMemoryGb : validMem[Math.Abs(seed >> 5) % validMem.Length];
        int scrW = fp.ScreenWidth is >= 1280 ? fp.ScreenWidth.Value : 1920;
        int scrH = fp.ScreenHeight is >= 720 ? fp.ScreenHeight.Value : 1080;

        return (vendor, renderer, hwConc, devMem, scrW, scrH, seed);
    }

    private async Task InjectWindowFingerprintScriptAsync(string sessionId, FingerprintOverrides fp, CancellationToken ct)
    {
        var (vendor, renderer, hwConc, devMem, scrW, scrH, seed) = ResolveConsistentHardware(fp);
        string vendorJson = JsonSerializer.Serialize(vendor);
        string rendererJson = JsonSerializer.Serialize(renderer);
        int deltaR = ((seed & 1) == 0) ? 1 : -1;
        int deltaG = (((seed >> 1) & 1) == 0) ? 1 : -1;
        double audioDelta = ((seed & 2) == 0 ? 1 : -1) * 0.0000001 * ((seed % 7) + 1);
        string audioDeltaInv = audioDelta.ToString("G17", System.Globalization.CultureInfo.InvariantCulture);

        string script = $$"""
(function() {
  'use strict';
  const GUARD_SYM = Symbol.for('__ll.native.v2');
  const patchRealm = (win) => {
    try {
      if (!win || !win.Object || win[GUARD_SYM]) return;
      win.Object.defineProperty(win, GUARD_SYM, { value: true, enumerable: false, configurable: false, writable: false });

      const spoofed = new win.WeakMap();
      const origToString = win.Function.prototype.toString;
      const makeProxy = (origFn, nativeName, handlerApply) => {
        if (typeof origFn !== 'function') return origFn;
        const p = new win.Proxy(origFn, { apply: handlerApply });
        spoofed.set(p, `function ${nativeName}() { [native code] }`);
        return p;
      };

      const proxiedToString = new win.Proxy(origToString, {
        apply(target, thisArg, args) {
          if (thisArg && spoofed.has(thisArg)) return spoofed.get(thisArg);
          return win.Reflect.apply(target, thisArg, args);
        }
      });
      spoofed.set(proxiedToString, 'function toString() { [native code] }');
      win.Object.defineProperty(win.Function.prototype, 'toString', {
        value: proxiedToString, writable: true, enumerable: false, configurable: true
      });

      const patchProtoGetter = (proto, prop, val) => {
        if (!proto) return;
        const desc = win.Object.getOwnPropertyDescriptor(proto, prop);
        if (!desc || typeof desc.get !== 'function') return;
        const g = makeProxy(desc.get, `get ${prop}`, () => val);
        win.Object.defineProperty(proto, prop, {
          get: g, set: desc.set, enumerable: desc.enumerable, configurable: desc.configurable
        });
      };

      // 1. Prototype-level Navigator & Screen (zero instance own-properties)
      if (win.Navigator && win.Navigator.prototype) {
        patchProtoGetter(win.Navigator.prototype, 'hardwareConcurrency', {{hwConc}});
        patchProtoGetter(win.Navigator.prototype, 'deviceMemory', {{devMem}});
      }
      if (win.Screen && win.Screen.prototype) {
        patchProtoGetter(win.Screen.prototype, 'width', {{scrW}});
        patchProtoGetter(win.Screen.prototype, 'height', {{scrH}});
        patchProtoGetter(win.Screen.prototype, 'availWidth', {{scrW}});
        patchProtoGetter(win.Screen.prototype, 'availHeight', {{scrH - 40}});
      }

      // 2. WebGL1 & WebGL2 Windows ANGLE Direct3D11 Vendor / Renderer
      const patchGl = (Ctor) => {
        if (!Ctor || !Ctor.prototype || typeof Ctor.prototype.getParameter !== 'function') return;
        const origGet = Ctor.prototype.getParameter;
        Ctor.prototype.getParameter = makeProxy(origGet, 'getParameter', (target, thisArg, args) => {
          const pname = args && args[0];
          if (pname === 0x9245) return {{vendorJson}};
          if (pname === 0x9246) return {{rendererJson}};
          return win.Reflect.apply(target, thisArg, args);
        });
      };
      patchGl(win.WebGLRenderingContext);
      patchGl(win.WebGL2RenderingContext);

      // 3. Non-destructive Offscreen Clone 2D Canvas Noise (leaves WebGL & visible DOM untouched)
      const ctx2dCanvases = new win.WeakSet();
      if (win.HTMLCanvasElement && win.HTMLCanvasElement.prototype) {
        const origGetCtx = win.HTMLCanvasElement.prototype.getContext;
        if (typeof origGetCtx === 'function') {
          win.HTMLCanvasElement.prototype.getContext = makeProxy(origGetCtx, 'getContext', (target, thisArg, args) => {
            const ctx = win.Reflect.apply(target, thisArg, args);
            if (ctx && args && String(args[0]).toLowerCase() === '2d' && thisArg) {
              ctx2dCanvases.add(thisArg);
            }
            return ctx;
          });
        }

        const cloneWithNoise = (srcCanvas) => {
          if (!srcCanvas || !ctx2dCanvases.has(srcCanvas)) return srcCanvas;
          const w = srcCanvas.width | 0, h = srcCanvas.height | 0;
          if (w < 2 || h < 2 || w > 4096 || h > 4096) return srcCanvas;
          try {
            const off = win.document.createElement('canvas');
            off.width = w; off.height = h;
            const octx = origGetCtx.call(off, '2d');
            if (!octx) return srcCanvas;
            octx.drawImage(srcCanvas, 0, 0);
            const img = octx.getImageData(0, 0, Math.min(w, 16), Math.min(h, 16));
            const d = img.data;
            const idx = (({{seed}} % Math.max(1, (d.length >> 2))) << 2);
            d[idx] = Math.max(0, Math.min(255, d[idx] + ({{deltaR}})));
            d[idx + 1] = Math.max(0, Math.min(255, d[idx + 1] + ({{deltaG}})));
            octx.putImageData(img, 0, 0);
            return off;
          } catch (_) { return srcCanvas; }
        };

        const origToDataURL = win.HTMLCanvasElement.prototype.toDataURL;
        if (typeof origToDataURL === 'function') {
          win.HTMLCanvasElement.prototype.toDataURL = makeProxy(origToDataURL, 'toDataURL', (target, thisArg, args) => {
            return win.Reflect.apply(target, cloneWithNoise(thisArg), args);
          });
        }
        const origToBlob = win.HTMLCanvasElement.prototype.toBlob;
        if (typeof origToBlob === 'function') {
          win.HTMLCanvasElement.prototype.toBlob = makeProxy(origToBlob, 'toBlob', (target, thisArg, args) => {
            return win.Reflect.apply(target, cloneWithNoise(thisArg), args);
          });
        }
      }

      // 4. Deterministic AudioBuffer subtle noise (keeps integer sampleRate valid!)
      if (win.AudioBuffer && win.AudioBuffer.prototype && typeof win.AudioBuffer.prototype.getChannelData === 'function') {
        const nudgedBuffers = new win.WeakSet();
        const origChan = win.AudioBuffer.prototype.getChannelData;
        win.AudioBuffer.prototype.getChannelData = makeProxy(origChan, 'getChannelData', (target, thisArg, args) => {
          const arr = win.Reflect.apply(target, thisArg, args);
          if (arr && arr.length > 16 && !nudgedBuffers.has(arr)) {
            nudgedBuffers.add(arr);
            for (let i = 0; i < arr.length; i += 64) {
              if (arr[i] !== 0) arr[i] += {{audioDeltaInv}};
            }
          }
          return arr;
        });
      }

      // 5. Synchronous about:blank <iframe> realm synchronization
      if (win.HTMLIFrameElement && win.HTMLIFrameElement.prototype) {
        const cwDesc = win.Object.getOwnPropertyDescriptor(win.HTMLIFrameElement.prototype, 'contentWindow');
        if (cwDesc && typeof cwDesc.get === 'function') {
          const proxiedCw = makeProxy(cwDesc.get, 'get contentWindow', (target, thisArg, args) => {
            const childWin = win.Reflect.apply(target, thisArg, args);
            if (childWin) { try { patchRealm(childWin); } catch (_) {} }
            return childWin;
          });
          win.Object.defineProperty(win.HTMLIFrameElement.prototype, 'contentWindow', {
            get: proxiedCw, set: cwDesc.set, enumerable: cwDesc.enumerable, configurable: cwDesc.configurable
          });
        }
      }
    } catch (_) {}
  };
  patchRealm(window);
})();
""";

        await SendCommandFireAndForgetAsync(
            "Page.enable",
            new { },
            sessionId, ct).ConfigureAwait(false);

        await SendCommandFireAndForgetAsync(
            "Page.addScriptToEvaluateOnNewDocument",
            new { source = script },
            sessionId, ct).ConfigureAwait(false);

        await SendCommandFireAndForgetAsync(
            "Runtime.evaluate",
            new { expression = script, silent = true },
            sessionId, ct).ConfigureAwait(false);
    }

    private async Task InjectWorkerFingerprintScriptAsync(string sessionId, FingerprintOverrides fp, CancellationToken ct)
    {
        var (vendor, renderer, hwConc, devMem, _, _, _) = ResolveConsistentHardware(fp);
        string vendorJson = JsonSerializer.Serialize(vendor);
        string rendererJson = JsonSerializer.Serialize(renderer);

        string workerExpr = $$"""
(function() {
  try {
    const GUARD_SYM = Symbol.for('__ll.native.v2');
    if (self[GUARD_SYM]) return;
    Object.defineProperty(self, GUARD_SYM, { value: true, enumerable: false });
    const spoofed = new WeakMap();
    const origTs = Function.prototype.toString;
    const makeProxy = (origFn, name, handlerApply) => {
      if (typeof origFn !== 'function') return origFn;
      const p = new Proxy(origFn, { apply: handlerApply });
      spoofed.set(p, `function ${name}() { [native code] }`);
      return p;
    };
    const pTs = new Proxy(origTs, {
      apply(t, thisArg, a) { return (thisArg && spoofed.has(thisArg)) ? spoofed.get(thisArg) : Reflect.apply(t, thisArg, a); }
    });
    spoofed.set(pTs, 'function toString() { [native code] }');
    Object.defineProperty(Function.prototype, 'toString', { value: pTs, writable: true, enumerable: false, configurable: true });

    if (typeof WorkerNavigator !== 'undefined' && WorkerNavigator.prototype) {
      const patchG = (prop, val) => {
        const d = Object.getOwnPropertyDescriptor(WorkerNavigator.prototype, prop);
        if (d && typeof d.get === 'function') {
          Object.defineProperty(WorkerNavigator.prototype, prop, {
            get: makeProxy(d.get, `get ${prop}`, () => val), set: d.set, enumerable: d.enumerable, configurable: d.configurable
          });
        }
      };
      patchG('hardwareConcurrency', {{hwConc}});
      patchG('deviceMemory', {{devMem}});
    }
    const patchGl = (Ctor) => {
      if (!Ctor || !Ctor.prototype || typeof Ctor.prototype.getParameter !== 'function') return;
      const orig = Ctor.prototype.getParameter;
      Ctor.prototype.getParameter = makeProxy(orig, 'getParameter', (t, thisArg, a) => {
        if (a && a[0] === 0x9245) return {{vendorJson}};
        if (a && a[0] === 0x9246) return {{rendererJson}};
        return Reflect.apply(t, thisArg, a);
      });
    };
    if (typeof WebGLRenderingContext !== 'undefined') patchGl(WebGLRenderingContext);
    if (typeof WebGL2RenderingContext !== 'undefined') patchGl(WebGL2RenderingContext);
  } catch (_) {}
})();
""";

        await SendCommandFireAndForgetAsync(
            "Runtime.evaluate",
            new { expression = workerExpr, silent = true },
            sessionId, ct).ConfigureAwait(false);
    }

    private async Task SendCommandFireAndForgetAsync(string method, object parameters, string? sessionId, CancellationToken ct)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open) return;

        int id = Interlocked.Increment(ref _msgId);
        string json = sessionId == null
            ? JsonSerializer.Serialize(new { id, method, @params = parameters })
            : JsonSerializer.Serialize(new { id, sessionId, method, @params = parameters });

        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            var ws = _ws;
            if (ws is { State: WebSocketState.Open })
            {
                var detachJson = Encoding.UTF8.GetBytes("""{"id":999999,"method":"Target.setAutoAttach","params":{"autoAttach":false,"waitForDebuggerOnStart":false,"flatten":true}}""");
                ws.SendAsync(detachJson, WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult();
            }
        }
        catch { }
        try { _cts.Cancel(); } catch { }
        try { _ws?.Dispose(); } catch { }
        _sendLock.Dispose();
        _cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        Dispose();
        if (_supervisorTask != null)
        {
            try { await _supervisorTask.ConfigureAwait(false); } catch { }
        }
    }
}
