using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LiteLogin.Services;

public sealed class SignedGuardManifest
{
    public string Version { get; set; } = "1.3.0";
    public long SignedAtUnix { get; set; }
    public string ExpectedClientExeSha256 { get; set; } = string.Empty;
    public string EncryptedTelegramBotToken { get; set; } = string.Empty;
    public string EncryptedTelegramChatId { get; set; } = string.Empty;
    public string LicenseServerUrl { get; set; } = string.Empty;
    public string OnlineBlocklistUrl { get; set; } = string.Empty;
    public List<string> RevokedHardwareIds { get; set; } = [];
    public List<string> RevokedKeyIds { get; set; } = [];
}

public sealed class OnlineBlocklistDocument
{
    public long UpdatedUnix { get; set; }
    public string? AllowedExeSha256 { get; set; }
    public List<string> BlockedHwids { get; set; } = [];
    public List<string> BlockedKeys { get; set; } = [];
}

public sealed class HeartbeatResponse
{
    public bool Allowed { get; set; } = true;
    public string Reason { get; set; } = string.Empty;
    public long? UpdatedExpiresUnix { get; set; }
}

/// <summary>
/// Verifies client executable SHA-256 integrity against ECDSA-signed litelogin.guard,
/// reports tamper / activation events to Owner's Telegram / License Server,
/// and enforces real-time remote HWID & Key revocation.
/// </summary>
public static class SecurityGuardPolicyService
{
    private const string PubKeyQxB64 = "gIPU7U9/zjHNC/Av1XwHpcv9wf40NRfOYvNlSVZJIiI=";
    private const string PubKeyQyB64 = "XcbujvDgp8yy8CBuuEpdpJt+Ul1iFiCaLvAtHwiVEY4=";

    // Symmetric obfuscation salt derived with Public Key for decrypting alert credentials in memory only
    private const string ConfigSalt = "LL_GUARD_CFG_AES_2026_V1";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private static SignedGuardManifest? _loadedManifest;
    private static string? _computedSelfSha256;

    public static SignedGuardManifest? ActiveManifest => _loadedManifest;

    public static string GetCurrentExecutableSha256()
    {
        if (!string.IsNullOrEmpty(_computedSelfSha256))
            return _computedSelfSha256;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            return string.Empty;

        using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var hash = SHA256.HashData(fs);
        _computedSelfSha256 = Convert.ToHexString(hash);
        return _computedSelfSha256;
    }

    public static string LocateGuardFilePath()
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var localGuard = Path.Combine(exeDir, "litelogin.guard");
        if (File.Exists(localGuard))
            return localGuard;

        var vaultGuard = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LiteLogin", "SecurityVault", "litelogin.guard");
        return vaultGuard;
    }

    /// <summary>
    /// Verifies ECDSA signature of litelogin.guard AND verifies that LiteLogin.exe on disk
    /// has not been modified by even 1 byte compared to ExpectedClientExeSha256.
    /// </summary>
    public static bool VerifyBinaryAndGuardIntegrity(bool allowMissingInDevTest, out string failureReason)
    {
        failureReason = string.Empty;
        var guardPath = LocateGuardFilePath();

        if (!File.Exists(guardPath))
        {
            if (allowMissingInDevTest)
                return true;

            failureReason = "Thiếu tệp chứng thực toàn vẹn bảo mật (litelogin.guard). Vui lòng cài đặt lại bản gốc.";
            return false;
        }

        string rawGuard;
        try
        {
            rawGuard = File.ReadAllText(guardPath).Trim();
        }
        catch
        {
            failureReason = "Không thể đọc tệp bảo mật litelogin.guard.";
            return false;
        }

        if (!VerifySignedEnvelope(rawGuard, "LLG1", out var manifestBytes))
        {
            failureReason = "Tệp chứng thực bảo mật (litelogin.guard) đã bị can thiệp chữ ký số!";
            return false;
        }

        SignedGuardManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<SignedGuardManifest>(manifestBytes);
        }
        catch
        {
            failureReason = "Cấu trúc tệp bảo mật không hợp lệ.";
            return false;
        }

        if (manifest == null)
        {
            failureReason = "Tệp bảo mật rỗng.";
            return false;
        }

        _loadedManifest = manifest;

        // Verify exact SHA-256 of running LiteLogin.exe!
        if (!string.IsNullOrWhiteSpace(manifest.ExpectedClientExeSha256) && !allowMissingInDevTest)
        {
            var actualExeHash = GetCurrentExecutableSha256();
            if (!actualExeHash.Equals(manifest.ExpectedClientExeSha256, StringComparison.OrdinalIgnoreCase))
            {
                failureReason = "Phát hiện tệp thực thi LiteLogin.exe đã bị chỉnh sửa trái phép (Lệch chữ ký SHA-256)!";
                _ = ReportSecurityEventAsync(
                    "BINARY_MODIFIED",
                    $"CẢNH BÁO ĐỎ: File LiteLogin.exe đã bị chỉnh sửa mã nhị phân!\n• SHA256 gốc: {manifest.ExpectedClientExeSha256[..16]}...\n• SHA256 lạ: {(actualExeHash.Length >= 16 ? actualExeHash[..16] : actualExeHash)}...");
                return false;
            }
        }

        // Check static embedded revocation list in manifest
        var localHwid = LicenseGuardService.GetHardwareId();
        if (manifest.RevokedHardwareIds.Any(x => x.Equals(localHwid, StringComparison.OrdinalIgnoreCase)))
        {
            failureReason = $"Thiết bị [{localHwid}] đã bị Quản trị viên khoá quyền sử dụng.";
            return false;
        }

        var activeKeyId = LicenseGuardService.CurrentLicense?.KeyId;
        if (!string.IsNullOrEmpty(activeKeyId) &&
            manifest.RevokedKeyIds.Any(x => x.Equals(activeKeyId, StringComparison.OrdinalIgnoreCase)))
        {
            failureReason = $"Khóa bản quyền [{activeKeyId}] đã bị Quản trị viên thu hồi.";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Checks both Live License Server (if configured) and ECDSA-signed Online Blocklist URL (e.g. GitHub Gist / Raw URL)
    /// so Owner can remotely block any HWID or KeyId in real time.
    /// </summary>
    public static async Task<(bool Allowed, string Reason)> CheckRemoteAuthorizationAsync()
    {
        var manifest = _loadedManifest;
        var hwid = LicenseGuardService.GetHardwareId();
        var lic = LicenseGuardService.CurrentLicense;
        var keyId = lic?.KeyId ?? "NONE";
        var customer = lic?.Customer ?? "Unknown";
        var exeHash = GetCurrentExecutableSha256();

        if (manifest == null)
            return (true, string.Empty);

        // 1. Check Live License Server Heartbeat if configured
        if (!string.IsNullOrWhiteSpace(manifest.LicenseServerUrl))
        {
            try
            {
                var endpoint = manifest.LicenseServerUrl.TrimEnd('/') + "/api/v1/heartbeat";
                var reqBody = new
                {
                    HardwareId = hwid,
                    KeyId = keyId,
                    Customer = customer,
                    ExeSha256 = exeHash,
                    MachineName = Environment.MachineName,
                    ExpiresUnix = lic?.ExpiresUnix ?? 0
                };

                using var resp = await Http.PostAsJsonAsync(endpoint, reqBody).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    var hb = await resp.Content.ReadFromJsonAsync<HeartbeatResponse>().ConfigureAwait(false);
                    if (hb != null && !hb.Allowed)
                    {
                        return (false, string.IsNullOrWhiteSpace(hb.Reason)
                            ? "Quyền truy cập đã bị thu hồi từ máy chủ quản trị."
                            : hb.Reason);
                    }
                }
            }
            catch
            {
                // Network transient glitch; fall through to signed online blocklist check
            }
        }

        // 2. Check ECDSA-Signed Online Blocklist URL (GitHub Gist / Web JSON) if configured
        if (!string.IsNullOrWhiteSpace(manifest.OnlineBlocklistUrl))
        {
            try
            {
                var sep = manifest.OnlineBlocklistUrl.Contains('?') ? "&" : "?";
                var rawText = (await Http.GetStringAsync($"{manifest.OnlineBlocklistUrl}{sep}_t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}")
                    .ConfigureAwait(false)).Trim();

                OnlineBlocklistDocument? doc = null;
                if (rawText.StartsWith("LLB1.", StringComparison.Ordinal))
                {
                    if (VerifySignedEnvelope(rawText, "LLB1", out var payloadBytes))
                    {
                        doc = JsonSerializer.Deserialize<OnlineBlocklistDocument>(payloadBytes);
                    }
                }
                else if (rawText.StartsWith('{'))
                {
                    doc = JsonSerializer.Deserialize<OnlineBlocklistDocument>(rawText, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                }

                if (doc != null)
                {
                    if (doc.BlockedHwids.Any(x => x.Equals(hwid, StringComparison.OrdinalIgnoreCase)))
                        return (false, $"Thiết bị [{hwid}] đã bị chủ phần mềm chặn từ xa.");

                    if (!string.IsNullOrEmpty(keyId) &&
                        doc.BlockedKeys.Any(x => x.Equals(keyId, StringComparison.OrdinalIgnoreCase)))
                        return (false, $"Khóa bản quyền [{keyId}] đã bị thu hồi từ xa.");

                    if (!string.IsNullOrWhiteSpace(doc.AllowedExeSha256) &&
                        !doc.AllowedExeSha256.Equals(exeHash, StringComparison.OrdinalIgnoreCase))
                    {
                        await ReportSecurityEventAsync("BINARY_MODIFIED_ONLINE", $"Phát hiện bản chạy khác mã SHA256 chuẩn online ({exeHash[..12]}...).").ConfigureAwait(false);
                        return (false, "Phiên bản thực thi không khớp chữ ký gốc của nhà phát hành.");
                    }
                }
            }
            catch { }
        }

        return (true, string.Empty);
    }

    public static async Task ReportSecurityEventAsync(string eventType, string detail)
    {
        var manifest = _loadedManifest;
        if (manifest == null) return;

        var hwid = LicenseGuardService.GetHardwareId();
        var lic = LicenseGuardService.CurrentLicense;
        var keyInfo = lic != null ? $"{lic.KeyId} ({lic.Customer})" : "Chưa kích hoạt";
        var exeHash = GetCurrentExecutableSha256();
        var shortHash = exeHash.Length >= 12 ? exeHash[..12] : exeHash;

        // 1. Report to License Server if configured
        if (!string.IsNullOrWhiteSpace(manifest.LicenseServerUrl))
        {
            try
            {
                var url = manifest.LicenseServerUrl.TrimEnd('/') + "/api/v1/security-event";
                await Http.PostAsJsonAsync(url, new
                {
                    EventType = eventType,
                    HardwareId = hwid,
                    KeyId = lic?.KeyId ?? "",
                    Customer = lic?.Customer ?? "",
                    MachineName = Environment.MachineName,
                    ExeSha256 = exeHash,
                    Detail = detail,
                    TimestampUtc = DateTimeOffset.UtcNow
                }).ConfigureAwait(false);
            }
            catch { }
        }

        // 2. Direct encrypted Telegram Bot alert (works serverless 24/7 even without a VPS!)
        var botToken = DecryptConfigString(manifest.EncryptedTelegramBotToken);
        var chatId = DecryptConfigString(manifest.EncryptedTelegramChatId);
        if (!string.IsNullOrWhiteSpace(botToken) && !string.IsNullOrWhiteSpace(chatId))
        {
            try
            {
                string icon = eventType switch
                {
                    "LICENSE_ACTIVATED" => "✅",
                    "HWID_MISMATCH" or "INVALID_SIGNATURE" => "⚠️",
                    _ => "🚨"
                };

                var text =
                    $"{icon} [LiteLogin Security — {eventType}]\n" +
                    $"• Thiết bị (HWID): {hwid}\n" +
                    $"• Tên máy: {Environment.MachineName}\n" +
                    $"• Khóa: {keyInfo}\n" +
                    $"• SHA256 Exe: {shortHash}...\n" +
                    $"• Thời gian: {DateTime.Now:dd/MM/yyyy HH:mm:ss}\n" +
                    $"• Chi tiết: {detail}";

                var tgUrl = $"https://api.telegram.org/bot{botToken}/sendMessage";
                await Http.PostAsJsonAsync(tgUrl, new
                {
                    chat_id = chatId,
                    text
                }).ConfigureAwait(false);
            }
            catch { }
        }
    }

    public static bool VerifySignedEnvelope(string rawEnvelope, string expectedPrefix, out byte[] payloadBytes)
    {
        payloadBytes = [];
        var parts = rawEnvelope.Split('.');
        if (parts.Length != 3 || !parts[0].Equals(expectedPrefix, StringComparison.Ordinal))
            return false;

        try
        {
            payloadBytes = LicenseGuardService.FromBase64Url(parts[1]);
            var sigBytes = LicenseGuardService.FromBase64Url(parts[2]);

            var ecParams = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = Convert.FromBase64String(PubKeyQxB64),
                    Y = Convert.FromBase64String(PubKeyQyB64)
                }
            };

            using var ecdsa = ECDsa.Create(ecParams);
            return ecdsa.VerifyData(payloadBytes, sigBytes, HashAlgorithmName.SHA256);
        }
        catch
        {
            return false;
        }
    }

    public static string DecryptConfigString(string? cipherB64)
    {
        if (string.IsNullOrWhiteSpace(cipherB64)) return string.Empty;
        try
        {
            var raw = Convert.FromBase64String(cipherB64);
            if (raw.Length < 29) return string.Empty; // 12 nonce + 16 tag + >=1 cipher

            var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{ConfigSalt}|{PubKeyQxB64}|{PubKeyQyB64}"));
            var nonce = raw.AsSpan(0, 12);
            var tag = raw.AsSpan(12, 16);
            var cipher = raw.AsSpan(28);
            var plain = new byte[cipher.Length];

            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }
}
