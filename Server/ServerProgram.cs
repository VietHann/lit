using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole();

var portArg = Environment.GetEnvironmentVariable("LITELOGIN_PORT") ?? "5188";
builder.WebHost.UseUrls($"http://0.0.0.0:{portArg}");

var app = builder.Build();
var store = new ServerStateStore();

bool CheckAdminAuth(HttpContext ctx)
{
    var headerSecret = ctx.Request.Headers["X-Admin-Secret"].FirstOrDefault() ?? "";
    return !string.IsNullOrWhiteSpace(store.State.AdminSecret) &&
           string.Equals(headerSecret, store.State.AdminSecret, StringComparison.Ordinal);
}

app.MapGet("/", () => Results.Ok(new
{
    Service = "LiteLogin License & Integrity Server",
    Version = "1.3.0",
    Status = "Online",
    ActiveDevices = store.State.Devices.Count,
    BlockedDevices = store.State.BlockedHwids.Count
}));

// Public read-only blocklist endpoint
app.MapGet("/api/v1/blocklist", () => Results.Ok(new
{
    UpdatedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
    AllowedExeSha256 = store.State.AllowedExeSha256,
    BlockedHwids = store.State.BlockedHwids.ToList(),
    BlockedKeys = store.State.BlockedKeys.ToList()
}));

// Client Heartbeat + SHA256 Binary Verification + Single-Device Lock
app.MapPost("/api/v1/heartbeat", async (HttpContext ctx, HeartbeatDto dto) =>
{
    var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var hwid = (dto.HardwareId ?? "").Trim().ToUpperInvariant();
    var keyId = (dto.KeyId ?? "").Trim().ToUpperInvariant();
    var exeSha = (dto.ExeSha256 ?? "").Trim().ToUpperInvariant();

    if (string.IsNullOrEmpty(hwid))
        return Results.Ok(new { Allowed = false, Reason = "Thiếu định danh thiết bị (HWID)." });

    bool hashValid = string.IsNullOrWhiteSpace(store.State.AllowedExeSha256) ||
                     string.Equals(exeSha, store.State.AllowedExeSha256, StringComparison.OrdinalIgnoreCase);

    if (!hashValid)
    {
        store.BlockHwid(hwid, keyId);
        var msg = $"🚨 PHÁT HIỆN FILE .EXE BỊ SỬA ĐỔI!\n• HWID: {hwid}\n• Máy: {dto.MachineName}\n• IP: {ip}\n• Key: {keyId} ({dto.Customer})\n• SHA256 lạ: {(exeSha.Length > 16 ? exeSha[..16] : exeSha)}...\n=> Đã tự động KHOÁ VĨNH VIỄN thiết bị này!";
        store.AddLog("BINARY_MODIFIED", hwid, keyId, ip, msg);
        await store.SendTelegramAlertAsync(msg);
        return Results.Ok(new { Allowed = false, Reason = "Phát hiện tệp thực thi đã bị chỉnh sửa trái phép! Thiết bị đã bị khoá." });
    }

    if (store.IsBlocked(hwid, keyId))
    {
        store.UpsertDevice(hwid, dto.MachineName, keyId, dto.Customer, ip, exeSha, hashValid: true, isBlocked: true, dto.ExpiresUnix);
        return Results.Ok(new { Allowed = false, Reason = $"Thiết bị [{hwid}] hoặc Khóa [{keyId}] đã bị Quản trị viên chặn từ xa." });
    }

    // Anti-Key-Sharing: check if same KeyId is already bound to a DIFFERENT HWID
    if (!string.IsNullOrEmpty(keyId) && keyId != "NONE")
    {
        var existingOtherDevice = store.FindOtherDeviceUsingKey(keyId, hwid);
        if (existingOtherDevice != null)
        {
            var shareMsg = $"⚠️ CẢNH BÁO DÙNG CHUNG KEY TRÊN NHIỀU MÁY!\n• Key: {keyId} ({dto.Customer})\n• Máy gốc: {existingOtherDevice}\n• Máy cố dùng chung: {hwid} ({dto.MachineName} - IP {ip})";
            store.AddLog("KEY_SHARING_BLOCKED", hwid, keyId, ip, shareMsg);
            await store.SendTelegramAlertAsync(shareMsg);
            return Results.Ok(new { Allowed = false, Reason = $"Khóa [{keyId}] đã được gắn cố định với thiết bị {existingOtherDevice}, không được dùng trên máy thứ hai!" });
        }
    }

    store.UpsertDevice(hwid, dto.MachineName, keyId, dto.Customer, ip, exeSha, hashValid: true, isBlocked: false, dto.ExpiresUnix);
    return Results.Ok(new { Allowed = true, Reason = "OK" });
});

// Client Security / Tamper / Activation Event Receiver
app.MapPost("/api/v1/security-event", async (HttpContext ctx, SecurityEventDto ev) =>
{
    var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    var hwid = (ev.HardwareId ?? "").Trim().ToUpperInvariant();
    var keyId = (ev.KeyId ?? "").Trim().ToUpperInvariant();

    if (ev.EventType is "BINARY_MODIFIED" or "DEBUGGER_ATTACHED" or "PUBKEY_TAMPERED")
    {
        if (store.State.AutoBlockOnTamper && !string.IsNullOrEmpty(hwid))
        {
            store.BlockHwid(hwid, keyId);
        }
    }

    store.AddLog(ev.EventType, hwid, keyId, ip, ev.Detail);

    string badge = ev.EventType == "LICENSE_ACTIVATED" ? "✅" : "🚨";
    var tgText =
        $"{badge} [LiteLogin Server — {ev.EventType}]\n" +
        $"• HWID: {hwid} ({ev.MachineName})\n" +
        $"• IP mạng: {ip}\n" +
        $"• Key: {keyId} ({ev.Customer})\n" +
        $"• Nội dung: {ev.Detail}" +
        (store.IsBlocked(hwid, keyId) ? "\n⛔ Trạng thái: ĐÃ TỰ ĐỘNG KHOÁ HWID!" : "");

    await store.SendTelegramAlertAsync(tgText);
    return Results.Ok(new { Received = true });
});

// Admin Management APIs
app.MapGet("/api/admin/overview", (HttpContext ctx) =>
{
    if (!CheckAdminAuth(ctx)) return Results.Unauthorized();
    return Results.Ok(store.GetSnapshot());
});

app.MapPost("/api/admin/block", async (HttpContext ctx, BlockRequestDto req) =>
{
    if (!CheckAdminAuth(ctx)) return Results.Unauthorized();
    store.BlockHwid(req.HardwareId, req.KeyId);
    store.AddLog("ADMIN_MANUAL_BLOCK", req.HardwareId ?? "", req.KeyId ?? "", "admin", req.Note ?? "Khoá thủ công từ Admin");
    await store.SendTelegramAlertAsync($"⛔ [ADMIN KHOÁ TỪ XA]\n• HWID: {req.HardwareId}\n• Key: {req.KeyId}\n• Ghi chú: {req.Note}");
    return Results.Ok(new { Success = true });
});

app.MapPost("/api/admin/unblock", (HttpContext ctx, BlockRequestDto req) =>
{
    if (!CheckAdminAuth(ctx)) return Results.Unauthorized();
    store.Unblock(req.HardwareId, req.KeyId);
    store.AddLog("ADMIN_UNBLOCK", req.HardwareId ?? "", req.KeyId ?? "", "admin", "Gỡ khoá từ Admin");
    return Results.Ok(new { Success = true });
});

app.MapPost("/api/admin/config", (HttpContext ctx, ServerConfigDto cfg) =>
{
    if (!CheckAdminAuth(ctx)) return Results.Unauthorized();
    store.UpdateConfig(cfg);
    return Results.Ok(new { Success = true });
});

Console.WriteLine($"======================================================");
Console.WriteLine($" LiteLogin License & Anti-Tamper Server v1.3 ONLINE");
Console.WriteLine($" Listening on: http://0.0.0.0:{portArg}");
Console.WriteLine($" Admin Secret: {store.State.AdminSecret}");
Console.WriteLine($"======================================================");

app.Run();

public sealed record HeartbeatDto(string HardwareId, string KeyId, string Customer, string ExeSha256, string MachineName, long ExpiresUnix);
public sealed record SecurityEventDto(string EventType, string HardwareId, string KeyId, string Customer, string MachineName, string ExeSha256, string Detail);
public sealed record BlockRequestDto(string? HardwareId, string? KeyId, string? Note);
public sealed record ServerConfigDto(string? AllowedExeSha256, string? TelegramBotToken, string? TelegramChatId, bool AutoBlockOnTamper);

public sealed class ConnectedDeviceInfo
{
    public string HardwareId { get; set; } = string.Empty;
    public string MachineName { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public string Customer { get; set; } = string.Empty;
    public string LastIp { get; set; } = string.Empty;
    public string ExeSha256 { get; set; } = string.Empty;
    public bool HashValid { get; set; } = true;
    public bool IsBlocked { get; set; }
    public long ExpiresUnix { get; set; }
    public DateTime LastSeenLocal { get; set; } = DateTime.Now;
}

public sealed class SecurityLogItem
{
    public string TimeLocal { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public string HardwareId { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
}

public sealed class ServerPersistentState
{
    public string AdminSecret { get; set; } = "LL-ADMIN-2026-MASTER";
    public string AllowedExeSha256 { get; set; } = string.Empty;
    public string TelegramBotToken { get; set; } = string.Empty;
    public string TelegramChatId { get; set; } = string.Empty;
    public bool AutoBlockOnTamper { get; set; } = true;
    public HashSet<string> BlockedHwids { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> BlockedKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ConnectedDeviceInfo> Devices { get; set; } = [];
    public List<SecurityLogItem> Logs { get; set; } = [];
}

public sealed class ServerStateStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Lock _lock = new();
    private readonly string _filePath;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(6) };

    public ServerPersistentState State { get; private set; } = new();

    public ServerStateStore()
    {
        var baseDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        _filePath = Path.Combine(baseDir, "server_security_db.json");
        if (File.Exists(_filePath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<ServerPersistentState>(File.ReadAllText(_filePath), JsonOpts);
                if (loaded != null) State = loaded;
            }
            catch { }
        }
        Save();
    }

    public void Save()
    {
        lock (_lock)
        {
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(State, JsonOpts));
            File.Move(tmp, _filePath, overwrite: true);
        }
    }

    public bool IsBlocked(string? hwid, string? keyId)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(hwid) && State.BlockedHwids.Contains(hwid.Trim())) return true;
            if (!string.IsNullOrWhiteSpace(keyId) && State.BlockedKeys.Contains(keyId.Trim())) return true;
            return false;
        }
    }

    public void BlockHwid(string? hwid, string? keyId)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(hwid))
            {
                State.BlockedHwids.Add(hwid.Trim().ToUpperInvariant());
                foreach (var d in State.Devices.Where(x => x.HardwareId.Equals(hwid.Trim(), StringComparison.OrdinalIgnoreCase)))
                    d.IsBlocked = true;
            }
            if (!string.IsNullOrWhiteSpace(keyId) && keyId != "NONE")
            {
                State.BlockedKeys.Add(keyId.Trim().ToUpperInvariant());
                foreach (var d in State.Devices.Where(x => x.KeyId.Equals(keyId.Trim(), StringComparison.OrdinalIgnoreCase)))
                    d.IsBlocked = true;
            }
            Save();
        }
    }

    public void Unblock(string? hwid, string? keyId)
    {
        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(hwid))
            {
                State.BlockedHwids.Remove(hwid.Trim());
                foreach (var d in State.Devices.Where(x => x.HardwareId.Equals(hwid.Trim(), StringComparison.OrdinalIgnoreCase)))
                    d.IsBlocked = false;
            }
            if (!string.IsNullOrWhiteSpace(keyId))
            {
                State.BlockedKeys.Remove(keyId.Trim());
                foreach (var d in State.Devices.Where(x => x.KeyId.Equals(keyId.Trim(), StringComparison.OrdinalIgnoreCase)))
                    d.IsBlocked = false;
            }
            Save();
        }
    }

    public string? FindOtherDeviceUsingKey(string keyId, string currentHwid)
    {
        lock (_lock)
        {
            var other = State.Devices.FirstOrDefault(d =>
                d.KeyId.Equals(keyId, StringComparison.OrdinalIgnoreCase) &&
                !d.HardwareId.Equals(currentHwid, StringComparison.OrdinalIgnoreCase));
            return other?.HardwareId;
        }
    }

    public void UpsertDevice(string hwid, string machineName, string keyId, string customer, string ip, string exeSha, bool hashValid, bool isBlocked, long expiresUnix)
    {
        lock (_lock)
        {
            var existing = State.Devices.FirstOrDefault(x => x.HardwareId.Equals(hwid, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                existing = new ConnectedDeviceInfo { HardwareId = hwid };
                State.Devices.Insert(0, existing);
            }
            existing.MachineName = machineName;
            existing.KeyId = keyId;
            existing.Customer = customer;
            existing.LastIp = ip;
            existing.ExeSha256 = exeSha;
            existing.HashValid = hashValid;
            existing.IsBlocked = isBlocked;
            existing.ExpiresUnix = expiresUnix;
            existing.LastSeenLocal = DateTime.Now;
            Save();
        }
    }

    public void AddLog(string type, string hwid, string keyId, string ip, string detail)
    {
        lock (_lock)
        {
            State.Logs.Insert(0, new SecurityLogItem
            {
                TimeLocal = DateTime.Now.ToString("dd/MM HH:mm:ss"),
                EventType = type,
                HardwareId = hwid,
                KeyId = keyId,
                Ip = ip,
                Detail = detail
            });
            if (State.Logs.Count > 300)
                State.Logs.RemoveRange(300, State.Logs.Count - 300);
            Save();
        }
    }

    public void UpdateConfig(ServerConfigDto cfg)
    {
        lock (_lock)
        {
            if (cfg.AllowedExeSha256 != null) State.AllowedExeSha256 = cfg.AllowedExeSha256.Trim();
            if (cfg.TelegramBotToken != null) State.TelegramBotToken = cfg.TelegramBotToken.Trim();
            if (cfg.TelegramChatId != null) State.TelegramChatId = cfg.TelegramChatId.Trim();
            State.AutoBlockOnTamper = cfg.AutoBlockOnTamper;
            Save();
        }
    }

    public object GetSnapshot()
    {
        lock (_lock)
        {
            return new
            {
                State.AllowedExeSha256,
                State.AutoBlockOnTamper,
                HasTelegramConfigured = !string.IsNullOrWhiteSpace(State.TelegramBotToken) && !string.IsNullOrWhiteSpace(State.TelegramChatId),
                BlockedHwids = State.BlockedHwids.ToList(),
                BlockedKeys = State.BlockedKeys.ToList(),
                Devices = State.Devices.ToList(),
                Logs = State.Logs.Take(100).ToList()
            };
        }
    }

    public async Task SendTelegramAlertAsync(string message)
    {
        string token, chatId;
        lock (_lock)
        {
            token = State.TelegramBotToken;
            chatId = State.TelegramChatId;
        }
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(chatId))
            return;

        try
        {
            var url = $"https://api.telegram.org/bot{token}/sendMessage";
            await _http.PostAsJsonAsync(url, new { chat_id = chatId, text = message }).ConfigureAwait(false);
        }
        catch { }
    }
}
