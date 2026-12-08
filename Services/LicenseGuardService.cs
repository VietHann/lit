using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace LiteLogin.Services;

public sealed class LicensePayload
{
    public string KeyId { get; set; } = string.Empty;
    public string Customer { get; set; } = string.Empty;
    public string HardwareId { get; set; } = string.Empty;
    public int MaxProfiles { get; set; } // 0 = Unlimited
    public long IssuedUnix { get; set; }
    public long ExpiresUnix { get; set; }

    public bool IsLifetime => ExpiresUnix >= 4000000000L; // Year ~2096+
    public DateTime ExpiresLocal => DateTimeOffset.FromUnixTimeSeconds(ExpiresUnix).LocalDateTime;
}

public static class LicenseGuardService
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsDebuggerPresent();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CheckRemoteDebuggerPresent(IntPtr hProcess, ref bool isDebuggerPresent);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(
        string rootPathName,
        StringBuilder? volumeNameBuffer,
        int volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        StringBuilder? fileSystemNameBuffer,
        int nFileSystemNameSize);

    // Owner ECDSA P-256 Public Key ONLY (Private scalar D exists exclusively in AdminKeyTool)
    private const string PubKeyQxB64 = "gIPU7U9/zjHNC/Av1XwHpcv9wf40NRfOYvNlSVZJIiI=";
    private const string PubKeyQyB64 = "XcbujvDgp8yy8CBuuEpdpJt+Ul1iFiCaLvAtHwiVEY4=";
    private const string PinPartA = "97E79E7B16FDD844FBE23701BA36FBC0";
    private const string PinPartB = "9B5BA8136F70D201FF2318CBEB4B01BA";

    private static string? _cachedHwid;
    private static string? _activeRawToken;
    private static LicensePayload? _activePayload;
    private static long _networkUtcUnix;
    private static long _monotonicBaseUnix;
    private static long _monotonicBaseTick;
    private static long _lastDiskAnchorSaveTick;

    public static LicensePayload? CurrentLicense => _activePayload;

    private static string VaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteLogin", "SecurityVault");

    private static string LicenseVaultFile => Path.Combine(VaultDirectory, "license_auth.bin");
    private static string ClockStateFile => Path.Combine(VaultDirectory, "clock_anchor.bin");

    public static string GetHardwareId()
    {
        if (!string.IsNullOrEmpty(_cachedHwid))
            return _cachedHwid;

        var machineGuid = ReadMachineGuid();
        uint volSerial = 0;
        try
        {
            var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            GetVolumeInformation(sysRoot, null, 0, out volSerial, out _, out _, null, 0);
        }
        catch { }

        var rawIdentity = $"LL_HW_V1|{machineGuid}|{volSerial:X8}|{Environment.MachineName.ToUpperInvariant()}|{Environment.ProcessorCount}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawIdentity));
        var hex = Convert.ToHexString(hash);
        _cachedHwid = $"LL-{hex[..4]}-{hex[4..8]}-{hex[8..12]}";
        return _cachedHwid;
    }

    private static string ReadMachineGuid()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var sub = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (sub?.GetValue("MachineGuid") is string mg && !string.IsNullOrWhiteSpace(mg))
                return mg.Trim();
        }
        catch { }
        return Environment.UserDomainName;
    }

    public static bool EnforceRuntimeIntegrity(bool skipDebuggerCheck = false)
    {
        if (!VerifyPublicKeyIntegrity())
        {
            ReportTamperSyncSafe("PUBKEY_TAMPERED", "Phát hiện sửa đổi khóa công khai ECDSA trong bộ nhớ ứng dụng!");
            RevokeLocalAuthorization();
            return false;
        }

        if (!skipDebuggerCheck && DetectInspectionAttached())
        {
            ReportTamperSyncSafe("DEBUGGER_ATTACHED", "Phát hiện gắn công cụ gỡ lỗi / dịch ngược (Debugger) vào tiến trình LiteLogin!");
            RevokeLocalAuthorization();
            return false;
        }

        return true;
    }

    private static void ReportTamperSyncSafe(string eventType, string detail)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Task.Run(() => SecurityGuardPolicyService.ReportSecurityEventAsync(eventType, detail), cts.Token)
                .Wait(cts.Token);
        }
        catch { }
    }

    private static bool VerifyPublicKeyIntegrity()
    {
        try
        {
            var qx = Convert.FromBase64String(PubKeyQxB64);
            var qy = Convert.FromBase64String(PubKeyQyB64);
            if (qx.Length != 32 || qy.Length != 32) return false;

            var combined = new byte[64];
            Buffer.BlockCopy(qx, 0, combined, 0, 32);
            Buffer.BlockCopy(qy, 0, combined, 32, 32);
            var actualHex = Convert.ToHexString(SHA256.HashData(combined));
            return string.Equals(actualHex, PinPartA + PinPartB, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool DetectInspectionAttached()
    {
        if (Debugger.IsAttached || Debugger.IsLogging())
            return true;

        try
        {
            if (IsDebuggerPresent())
                return true;

            bool remoteDbg = false;
            if (CheckRemoteDebuggerPresent(Process.GetCurrentProcess().Handle, ref remoteDbg) && remoteDbg)
                return true;
        }
        catch { }

        return false;
    }

    public static async Task SyncNetworkClockAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://www.cloudflare.com");
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            if (resp.Headers.Date.HasValue)
            {
                var netUnix = resp.Headers.Date.Value.ToUnixTimeSeconds();
                Interlocked.Exchange(ref _networkUtcUnix, netUnix);
                Interlocked.Exchange(ref _monotonicBaseUnix, netUnix);
                Interlocked.Exchange(ref _monotonicBaseTick, Environment.TickCount64);
                UpdateMonotonicClockAnchor(netUnix);
            }
        }
        catch { }
    }

    public static long GetTrustedCurrentUnixTime()
    {
        long sysUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long netUnix = Interlocked.Read(ref _networkUtcUnix);
        long anchorUnix = ReadMonotonicClockAnchor();

        long baseUnix = Interlocked.Read(ref _monotonicBaseUnix);
        long baseTick = Interlocked.Read(ref _monotonicBaseTick);
        long nowTick = Environment.TickCount64;

        long monoUnix = 0;
        if (baseUnix > 0)
        {
            monoUnix = baseUnix + Math.Max(0, (nowTick - baseTick) / 1000);
        }

        long trusted = Math.Max(Math.Max(sysUnix, netUnix), Math.Max(anchorUnix, monoUnix));

        if (baseUnix == 0 || trusted > monoUnix + 2)
        {
            Interlocked.Exchange(ref _monotonicBaseUnix, trusted);
            Interlocked.Exchange(ref _monotonicBaseTick, nowTick);
        }

        if (trusted > anchorUnix && (nowTick - Interlocked.Read(ref _lastDiskAnchorSaveTick) > 60_000 || anchorUnix == 0))
        {
            Interlocked.Exchange(ref _lastDiskAnchorSaveTick, nowTick);
            UpdateMonotonicClockAnchor(trusted);
        }

        return trusted;
    }

    public static bool CheckLiveExpiration(out TimeSpan remaining)
    {
        var p = _activePayload;
        if (p == null)
        {
            remaining = TimeSpan.Zero;
            return false;
        }

        if (p.IsLifetime)
        {
            remaining = TimeSpan.MaxValue;
            return true;
        }

        long secsLeft = p.ExpiresUnix - GetTrustedCurrentUnixTime();
        if (secsLeft <= 0)
        {
            remaining = TimeSpan.Zero;
            return false;
        }

        remaining = TimeSpan.FromSeconds(secsLeft);
        return true;
    }

    private static long ReadMonotonicClockAnchor()
    {
        try
        {
            if (!File.Exists(ClockStateFile)) return 0;
            var enc = File.ReadAllBytes(ClockStateFile);
            var dec = ProtectedData.Unprotect(enc, Encoding.UTF8.GetBytes(GetHardwareId()), DataProtectionScope.CurrentUser);
            return BitConverter.ToInt64(dec, 0);
        }
        catch
        {
            return 0;
        }
    }

    private static void UpdateMonotonicClockAnchor(long unixSeconds)
    {
        try
        {
            Directory.CreateDirectory(VaultDirectory);
            var raw = BitConverter.GetBytes(unixSeconds);
            var enc = ProtectedData.Protect(raw, Encoding.UTF8.GetBytes(GetHardwareId()), DataProtectionScope.CurrentUser);
            File.WriteAllBytes(ClockStateFile, enc);
        }
        catch { }
    }

    public static bool TryLoadSavedLicense(out LicensePayload? payload, out string statusMessage, bool skipDebuggerCheck = false)
    {
        payload = null;
        statusMessage = "Chưa kích hoạt bản quyền.";

        if (!EnforceRuntimeIntegrity(skipDebuggerCheck))
        {
            statusMessage = "Phát hiện can thiệp trái phép vào môi trường thực thi.";
            return false;
        }

        if (!File.Exists(LicenseVaultFile))
            return false;

        try
        {
            var encrypted = File.ReadAllBytes(LicenseVaultFile);
            var entropy = Encoding.UTF8.GetBytes($"LL_VAULT|{GetHardwareId()}");
            var decrypted = ProtectedData.Unprotect(encrypted, entropy, DataProtectionScope.CurrentUser);
            var rawToken = Encoding.UTF8.GetString(decrypted).Trim();

            if (VerifyLicenseToken(rawToken, out var verified, out statusMessage))
            {
                _activeRawToken = rawToken;
                _activePayload = verified;
                payload = verified;
                return true;
            }
            else
            {
                RevokeLocalAuthorization();
                return false;
            }
        }
        catch
        {
            RevokeLocalAuthorization();
            statusMessage = "Dữ liệu kích hoạt không hợp lệ hoặc đã bị thay đổi.";
            return false;
        }
    }

    public static bool ActivateAndSaveLicense(string rawToken, out LicensePayload? payload, out string message, bool skipDebuggerCheck = false)
    {
        payload = null;
        if (!EnforceRuntimeIntegrity(skipDebuggerCheck))
        {
            message = "Môi trường không an toàn.";
            return false;
        }

        var cleaned = rawToken.Trim();
        if (!VerifyLicenseToken(cleaned, out var verified, out message))
        {
            if (message.Contains("Chữ ký số", StringComparison.OrdinalIgnoreCase))
            {
                _ = SecurityGuardPolicyService.ReportSecurityEventAsync("INVALID_SIGNATURE", $"Cố gắng nhập khóa giả mạo chữ ký: {cleaned[..Math.Min(24, cleaned.Length)]}...");
            }
            else if (message.Contains("thiết bị khác", StringComparison.OrdinalIgnoreCase))
            {
                _ = SecurityGuardPolicyService.ReportSecurityEventAsync("HWID_MISMATCH", message);
            }
            return false;
        }

        try
        {
            Directory.CreateDirectory(VaultDirectory);
            var entropy = Encoding.UTF8.GetBytes($"LL_VAULT|{GetHardwareId()}");
            var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(cleaned), entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(LicenseVaultFile, encrypted);

            _activeRawToken = cleaned;
            _activePayload = verified;
            payload = verified;

            _ = SecurityGuardPolicyService.ReportSecurityEventAsync(
                "LICENSE_ACTIVATED",
                $"Kích hoạt hợp lệ gói [{verified!.Customer}] — Mã Key: {verified.KeyId}");
            return true;
        }
        catch (Exception ex)
        {
            message = $"Lỗi lưu trữ bản quyền: {ex.Message}";
            return false;
        }
    }

    public static bool VerifyLicenseToken(string? token, out LicensePayload? payload, out string message)
    {
        payload = null;
        message = string.Empty;

        if (string.IsNullOrWhiteSpace(token))
        {
            message = "Vui lòng nhập khóa kích hoạt.";
            return false;
        }

        var parts = token.Trim().Split('.');
        if (parts.Length != 3 || !parts[0].Equals("LLK1", StringComparison.Ordinal))
        {
            message = "Định dạng khóa bản quyền không hợp lệ (Chuẩn yêu cầu: LLK1.xxx.yyy).";
            return false;
        }

        byte[] payloadBytes;
        byte[] signatureBytes;
        try
        {
            payloadBytes = FromBase64Url(parts[1]);
            signatureBytes = FromBase64Url(parts[2]);
        }
        catch
        {
            message = "Khóa bản quyền bị hỏng dữ liệu mã hóa.";
            return false;
        }

        // Verify cryptographic ECDSA P-256 signature using Owner Public Key
        try
        {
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
            bool validSig = ecdsa.VerifyData(payloadBytes, signatureBytes, HashAlgorithmName.SHA256);
            if (!validSig)
            {
                message = "Chữ ký số không hợp lệ! Khóa bản quyền không phải do chủ sở hữu phát hành hoặc đã bị chỉnh sửa.";
                return false;
            }
        }
        catch
        {
            message = "Không thể xác minh chữ ký số ECDSA.";
            return false;
        }

        LicensePayload? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<LicensePayload>(payloadBytes);
        }
        catch
        {
            message = "Nội dung gói bản quyền lỗi định dạng.";
            return false;
        }

        if (parsed == null || string.IsNullOrWhiteSpace(parsed.HardwareId))
        {
            message = "Khóa bản quyền thiếu định danh thiết bị.";
            return false;
        }

        var localHwid = GetHardwareId();
        if (parsed.HardwareId != "*" && !parsed.HardwareId.Equals(localHwid, StringComparison.OrdinalIgnoreCase))
        {
            message = $"Khóa này được cấp riêng cho thiết bị khác ({parsed.HardwareId}), không khớp với máy hiện tại ({localHwid}).";
            return false;
        }

        long nowUnix = GetTrustedCurrentUnixTime();
        if (parsed.ExpiresUnix <= nowUnix)
        {
            var expDate = DateTimeOffset.FromUnixTimeSeconds(parsed.ExpiresUnix).LocalDateTime;
            message = $"Khóa bản quyền đã hết hạn vào lúc {expDate:dd/MM/yyyy HH:mm}. Vui lòng liên hệ quản trị viên để gia hạn.";
            return false;
        }

        payload = parsed;
        message = "Bản quyền hợp lệ.";
        return true;
    }

    /// <summary>
    /// Secondary cryptographic check invoked directly inside core browser & profile operations
    /// so bypassing the UI startup dialog still blocks unauthorized execution.
    /// </summary>
    public static void EnsureAuthorizedForOperation(int currentProfileCount = 0, int addingCount = 0, bool skipDebuggerCheck = false)
    {
        if (!EnforceRuntimeIntegrity(skipDebuggerCheck))
        {
            Environment.Exit(0);
        }

        string err = "Chưa có khóa bản quyền.";
        if (string.IsNullOrWhiteSpace(_activeRawToken) ||
            !VerifyLicenseToken(_activeRawToken, out var verified, out err))
        {
            RevokeLocalAuthorization();
            throw new UnauthorizedAccessException($"Chưa được cấp phép sử dụng hợp lệ: {err}");
        }

        _activePayload = verified;
        if (verified!.MaxProfiles > 0 && addingCount > 0 && (currentProfileCount + addingCount) > verified.MaxProfiles)
        {
            throw new InvalidOperationException(
                $"Gói bản quyền hiện tại của bạn giới hạn tối đa {verified.MaxProfiles} Profile. Vui lòng liên hệ quản trị viên để nâng cấp.");
        }
    }

    public static void RevokeLocalAuthorization()
    {
        _activeRawToken = null;
        _activePayload = null;
        try
        {
            if (File.Exists(LicenseVaultFile))
                File.Delete(LicenseVaultFile);
        }
        catch { }
    }

    public static string FormatLicenseSummary(LicensePayload? p)
    {
        if (p == null) return "Chưa kích hoạt";
        var quota = p.MaxProfiles <= 0 ? "Unlim" : $"Max {p.MaxProfiles}";
        if (p.IsLifetime)
            return $"{p.Customer} • Vĩnh viễn ({quota})";

        long secsLeft = Math.Max(0, p.ExpiresUnix - GetTrustedCurrentUnixTime());
        var ts = TimeSpan.FromSeconds(secsLeft);
        var timeStr = ts.TotalDays >= 1
            ? $"Còn {(int)ts.TotalDays} ngày {ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"Còn {ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        return $"{p.Customer} • ⏳ {timeStr} ({quota})";
    }

    public static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}
