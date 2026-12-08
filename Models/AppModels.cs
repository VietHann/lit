using System.Text.Json.Serialization;

namespace LiteLogin.Models;

public enum BrowserEngineType
{
    Chrome = 0,
    Edge = 1,
    Custom = 2,
    FingerprintChromium = 3
}

public enum ProxyProtocol
{
    None = 0,
    Http = 1,
    Socks5 = 2
}

public enum ProfileRunStatus
{
    Ready = 0,
    Starting = 1,
    Running = 2,
    Stopping = 3
}

public sealed class ProxyConfig
{
    public ProxyProtocol Protocol { get; set; } = ProxyProtocol.None;
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string LastKnownIp { get; set; } = string.Empty;
    public string LastKnownCountry { get; set; } = string.Empty;
    public string LastKnownCountryName { get; set; } = string.Empty;
    public string LastKnownCity { get; set; } = string.Empty;
    public string LastKnownTimezone { get; set; } = string.Empty;
    public double? LastKnownLat { get; set; }
    public double? LastKnownLon { get; set; }
    public string LastKnownIsp { get; set; } = string.Empty;
    public bool IsDatacenterHosting { get; set; }
    public int LastLatencyMs { get; set; }
    public string LastCheckError { get; set; } = string.Empty;
    public DateTime? LastCheckedAt { get; set; }

    [JsonIgnore]
    public bool IsEnabled => Protocol != ProxyProtocol.None && !string.IsNullOrWhiteSpace(Host) && Port is > 0 and <= 65535;

    [JsonIgnore]
    public bool HasAuth => !string.IsNullOrEmpty(Username) || !string.IsNullOrEmpty(Password);

    public ProxyConfig Clone() => new()
    {
        Protocol = Protocol,
        Host = Host,
        Port = Port,
        Username = Username,
        Password = Password,
        LastKnownIp = LastKnownIp,
        LastKnownCountry = LastKnownCountry,
        LastKnownCountryName = LastKnownCountryName,
        LastKnownCity = LastKnownCity,
        LastKnownTimezone = LastKnownTimezone,
        LastKnownLat = LastKnownLat,
        LastKnownLon = LastKnownLon,
        LastKnownIsp = LastKnownIsp,
        IsDatacenterHosting = IsDatacenterHosting,
        LastLatencyMs = LastLatencyMs,
        LastCheckError = LastCheckError,
        LastCheckedAt = LastCheckedAt
    };

    public string GetResolvedCountryName()
    {
        return LiteLogin.Services.GeoLocaleHelper.GetCountryDisplayName(LastKnownCountry, LastKnownCountryName);
    }

    public string ToDisplayString()
    {
        if (!IsEnabled) return "Không dùng (Direct)";
        var proto = Protocol == ProxyProtocol.Socks5 ? "SOCKS5" : "HTTP";
        if (!string.IsNullOrWhiteSpace(LastCheckError))
            return $"[✖ Lỗi Proxy] {proto}://{Host}:{Port}";

        var countryName = GetResolvedCountryName();
        if (!string.IsNullOrWhiteSpace(countryName))
        {
            var codePrefix = !string.IsNullOrWhiteSpace(LastKnownCountry) ? $"{LastKnownCountry.ToUpperInvariant()} - " : "";
            var dcTag = LastCheckedAt.HasValue ? (IsDatacenterHosting ? " • VPS" : " • ISP") : "";
            return $"[{codePrefix}{countryName}{dcTag}] {Host}:{Port}";
        }

        if (!string.IsNullOrWhiteSpace(LastKnownIp))
            return $"[{LastKnownIp}] {proto}://{Host}:{Port}";

        return $"{proto}://{Host}:{Port}";
    }

    public string ToRawFormat()
    {
        if (!IsEnabled) return string.Empty;
        var scheme = Protocol == ProxyProtocol.Socks5 ? "socks5://" : "http://";
        return HasAuth
            ? $"{scheme}{Host}:{Port}:{Username}:{Password}"
            : $"{scheme}{Host}:{Port}";
    }

    public static bool TryParse(string? input, ProxyProtocol defaultProtocol, out ProxyConfig result)
    {
        result = new ProxyConfig();
        if (string.IsNullOrWhiteSpace(input))
            return false;

        var s = input.Trim();
        var protocol = defaultProtocol == ProxyProtocol.None ? ProxyProtocol.Http : defaultProtocol;

        if (s.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("socks://", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ProxyProtocol.Socks5;
            s = s[(s.IndexOf("://", StringComparison.Ordinal) + 3)..];
        }
        else if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                 s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            protocol = ProxyProtocol.Http;
            s = s[(s.IndexOf("://", StringComparison.Ordinal) + 3)..];
        }

        // Format 1: user:pass@host:port
        var atIdx = s.LastIndexOf('@');
        if (atIdx > 0)
        {
            var authPart = s[..atIdx];
            var hostPart = s[(atIdx + 1)..];
            var hostSplits = hostPart.Split(':', StringSplitOptions.TrimEntries);
            if (hostSplits.Length == 2 && int.TryParse(hostSplits[1], out var p1) && p1 is > 0 and <= 65535)
            {
                var authSplits = authPart.Split(':', 2);
                result = new ProxyConfig
                {
                    Protocol = protocol,
                    Host = hostSplits[0],
                    Port = p1,
                    Username = Uri.UnescapeDataString(authSplits[0]),
                    Password = authSplits.Length > 1 ? Uri.UnescapeDataString(authSplits[1]) : string.Empty
                };
                return !string.IsNullOrWhiteSpace(result.Host);
            }
        }

        // Format 2: host:port or host:port:user:pass
        var parts = s.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length >= 2 && int.TryParse(parts[1], out var port) && port is > 0 and <= 65535)
        {
            result = new ProxyConfig
            {
                Protocol = protocol,
                Host = parts[0],
                Port = port,
                Username = parts.Length >= 3 ? parts[2] : string.Empty,
                Password = parts.Length >= 4 ? string.Join(':', parts.Skip(3)) : string.Empty
            };
            return !string.IsNullOrWhiteSpace(result.Host);
        }

        return false;
    }
}

public sealed class BrowserProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public int ApiId { get; set; }
    public int DisplayOrder { get; set; }
    public string Name { get; set; } = "New Profile";
    public string GroupId { get; set; } = "default";
    public List<string> Tags { get; set; } = [];
    public string Notes { get; set; } = string.Empty;

    public BrowserEngineType BrowserType { get; set; } = BrowserEngineType.Chrome;
    public string CustomBrowserPath { get; set; } = string.Empty;

    public string UserAgent { get; set; } = string.Empty;
    public int WindowWidth { get; set; } = 1280;
    public int WindowHeight { get; set; } = 800;
    public string Language { get; set; } = "en-US,en";
    public bool AutoGeoMatchProxy { get; set; } = true;
    public string CustomTimezone { get; set; } = string.Empty;
    public string StartupUrl { get; set; } = string.Empty;
    public bool RestoreLastSession { get; set; } = true;
    public bool DisableWebRtcUdpLeak { get; set; } = true;
    public bool MuteAudio { get; set; }
    public List<string> ExtensionPaths { get; set; } = [];
    public string CustomLaunchArgs { get; set; } = string.Empty;

    // ── Fingerprint spoofing (Canvas / WebGL / Audio / Navigator) ──────────────
    public bool SpoofFingerprint { get; set; } = true;
    // Seed for deterministic per-profile noise (auto-persisted > 0 per profile)
    public int FingerprintSeed { get; set; } = 0;
    public string WebGlVendor { get; set; } = string.Empty;      // Windows ANGLE format: e.g. "Google Inc. (NVIDIA)"
    public string WebGlRenderer { get; set; } = string.Empty;    // Windows ANGLE format: e.g. "ANGLE (NVIDIA, NVIDIA GeForce RTX 3060 (0x00002504) Direct3D11 vs_5_0 ps_5_0, D3D11)"
    public int HardwareConcurrency { get; set; } = 8;            // navigator.hardwareConcurrency
    public int DeviceMemoryGb { get; set; } = 8;                 // navigator.deviceMemory
    public int ScreenWidth { get; set; } = 1920;                 // Realistic FullHD desktop monitor
    public int ScreenHeight { get; set; } = 1080;

    // ── Proxy rotation mode ───────────────────────────────────────────────────
    // When non-empty, these proxy IDs are picked in round-robin on each Start.
    // The active Proxy field is overwritten at launch time (not persisted).
    public List<string> ProxyRotationPoolIds { get; set; } = [];
    // Index into rotation pool (persisted so round-robin survives restart)
    public int ProxyRotationIndex { get; set; } = 0;

    public ProxyConfig Proxy { get; set; } = new();

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? LastOpenedAt { get; set; }

    public BrowserProfile Clone(string newName) => new()
    {
        Id = Guid.NewGuid().ToString("N")[..10],
        Name = newName,
        GroupId = GroupId,
        Tags = [.. Tags],
        Notes = Notes,
        BrowserType = BrowserType,
        CustomBrowserPath = CustomBrowserPath,
        UserAgent = UserAgent,
        WindowWidth = WindowWidth,
        WindowHeight = WindowHeight,
        Language = Language,
        AutoGeoMatchProxy = AutoGeoMatchProxy,
        CustomTimezone = CustomTimezone,
        StartupUrl = StartupUrl,
        RestoreLastSession = RestoreLastSession,
        DisableWebRtcUdpLeak = DisableWebRtcUdpLeak,
        MuteAudio = MuteAudio,
        ExtensionPaths = [.. ExtensionPaths],
        CustomLaunchArgs = CustomLaunchArgs,
        SpoofFingerprint = SpoofFingerprint,
        FingerprintSeed = FingerprintSeed,
        WebGlVendor = WebGlVendor,
        WebGlRenderer = WebGlRenderer,
        HardwareConcurrency = HardwareConcurrency,
        DeviceMemoryGb = DeviceMemoryGb,
        ScreenWidth = ScreenWidth,
        ScreenHeight = ScreenHeight,
        ProxyRotationPoolIds = [.. ProxyRotationPoolIds],
        ProxyRotationIndex = ProxyRotationIndex,
        Proxy = Proxy.Clone(),
        CreatedAt = DateTime.Now
    };
}

public sealed class ProfileGroup
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public sealed class SavedProxyItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Label { get; set; } = string.Empty;
    public ProxyConfig Proxy { get; set; } = new();
    public string Note { get; set; } = string.Empty;
}

public sealed class SharedExtensionItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public bool EnabledForAll { get; set; } = true;
}

public sealed class AppSettings
{
    public string DataDirectory { get; set; } = string.Empty;
    public BrowserEngineType DefaultBrowser { get; set; } = BrowserEngineType.Chrome;
    public string ChromeExecutablePath { get; set; } = string.Empty;
    public string EdgeExecutablePath { get; set; } = string.Empty;
    public string DefaultStartupUrl { get; set; } = string.Empty;
    public string DefaultLanguage { get; set; } = "vi-VN,vi";
    public int DefaultWindowWidth { get; set; } = 1280;
    public int DefaultWindowHeight { get; set; } = 800;
    public int TileColumns { get; set; } = 0; // 0 = Auto grid
}

public sealed class AppDatabase
{
    public AppSettings Settings { get; set; } = new();
    public List<ProfileGroup> Groups { get; set; } =
    [
        new ProfileGroup { Id = "default", Name = "Mặc định", Description = "Nhóm mặc định cho các Profile" }
    ];
    public List<BrowserProfile> Profiles { get; set; } = [];
    public List<SavedProxyItem> SavedProxies { get; set; } = [];
    public List<SharedExtensionItem> SharedExtensions { get; set; } = [];
}

public sealed class CookieEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    [JsonPropertyName("domain")]
    public string Domain { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = "/";

    [JsonPropertyName("secure")]
    public bool Secure { get; set; }

    [JsonPropertyName("httpOnly")]
    public bool HttpOnly { get; set; }

    [JsonPropertyName("sameSite")]
    public string? SameSite { get; set; }

    [JsonPropertyName("expirationDate")]
    public double? ExpirationDate { get; set; }
}
