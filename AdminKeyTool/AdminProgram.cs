using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

namespace LiteLogin.Admin;

public sealed class AdminLicensePayload
{
    public string KeyId { get; set; } = string.Empty;
    public string Customer { get; set; } = string.Empty;
    public string HardwareId { get; set; } = string.Empty;
    public int MaxProfiles { get; set; }
    public long IssuedUnix { get; set; }
    public long ExpiresUnix { get; set; }
}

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

public sealed class AdminGuardSettings
{
    public string TelegramBotToken { get; set; } = string.Empty;
    public string TelegramChatId { get; set; } = string.Empty;
    public string LicenseServerUrl { get; set; } = "http://127.0.0.1:5188";
    public string ServerAdminSecret { get; set; } = "LL-ADMIN-2026-MASTER";
    public string OnlineBlocklistUrl { get; set; } = string.Empty;
    public List<string> LocalBlockedHwids { get; set; } = [];
    public List<string> LocalBlockedKeys { get; set; } = [];
}

public sealed class IssuedRecord
{
    public string CreatedAt { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public string Customer { get; set; } = string.Empty;
    public string HardwareId { get; set; } = string.Empty;
    public int MaxProfiles { get; set; }
    public string ExpiresDisplay { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
}

internal static class AdminProgram
{
    // OWNER PRIVATE KEY — KEEP EXCLUSIVELY IN ADMIN TOOL
    private const string OwnerQxB64 = "gIPU7U9/zjHNC/Av1XwHpcv9wf40NRfOYvNlSVZJIiI=";
    private const string OwnerQyB64 = "XcbujvDgp8yy8CBuuEpdpJt+Ul1iFiCaLvAtHwiVEY4=";
    private const string OwnerPrivateDB64 = "M/5dbnDjrTmsl2c+OU02XrVRW0U3I+17SV5cRO4UVrM=";
    private const string ConfigSalt = "LL_GUARD_CFG_AES_2026_V1";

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

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args.Any(a => a.Equals("--activate-owner", StringComparison.OrdinalIgnoreCase)))
        {
            var hwid = GetLocalHardwareId();
            var token = SignLicenseToken("Owner Master (Chủ phần mềm)", hwid, 0, DateTimeOffset.FromUnixTimeSeconds(4102444800L));
            SaveTokenToLocalVault(hwid, token);
            return 0;
        }

        // CLI mode: --sign-guard <clientExePath> <outputGuardPath>
        int signIdx = Array.FindIndex(args, a => a.Equals("--sign-guard", StringComparison.OrdinalIgnoreCase));
        if (signIdx >= 0 && args.Length >= signIdx + 3)
        {
            var clientExe = args[signIdx + 1];
            var outGuard = args[signIdx + 2];
            var settings = LoadAdminSettings();
            var signedGuard = BuildAndSignGuardManifest(clientExe, settings);
            File.WriteAllText(outGuard, signedGuard);
            var vaultGuard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteLogin", "SecurityVault", "litelogin.guard");
            Directory.CreateDirectory(Path.GetDirectoryName(vaultGuard)!);
            File.WriteAllText(vaultGuard, signedGuard);
            return 0;
        }

        Application.Run(new AdminKeyGenForm());
        return 0;
    }

    public static string GetBaseDir() => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

    public static AdminGuardSettings LoadAdminSettings()
    {
        var path = Path.Combine(GetBaseDir(), "admin_security_config.json");
        if (File.Exists(path))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<AdminGuardSettings>(File.ReadAllText(path));
                if (loaded != null) return loaded;
            }
            catch { }
        }
        return new AdminGuardSettings();
    }

    public static void SaveAdminSettings(AdminGuardSettings s)
    {
        var path = Path.Combine(GetBaseDir(), "admin_security_config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(s, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }));
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    public static string BuildAndSignGuardManifest(string clientExePath, AdminGuardSettings cfg)
    {
        var sha = File.Exists(clientExePath) ? ComputeFileSha256(clientExePath) : string.Empty;
        var manifest = new SignedGuardManifest
        {
            Version = "1.3.0",
            SignedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ExpectedClientExeSha256 = sha,
            EncryptedTelegramBotToken = EncryptConfigString(cfg.TelegramBotToken),
            EncryptedTelegramChatId = EncryptConfigString(cfg.TelegramChatId),
            LicenseServerUrl = cfg.LicenseServerUrl.Trim(),
            OnlineBlocklistUrl = cfg.OnlineBlocklistUrl.Trim(),
            RevokedHardwareIds = [.. cfg.LocalBlockedHwids],
            RevokedKeyIds = [.. cfg.LocalBlockedKeys]
        };

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        return SignEnvelope("LLG1", payloadBytes);
    }

    public static string BuildSignedOnlineBlocklist(string? allowedExeSha256, AdminGuardSettings cfg)
    {
        var doc = new
        {
            UpdatedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            AllowedExeSha256 = allowedExeSha256 ?? "",
            BlockedHwids = cfg.LocalBlockedHwids,
            BlockedKeys = cfg.LocalBlockedKeys
        };
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(doc);
        return SignEnvelope("LLB1", payloadBytes);
    }

    public static string SignEnvelope(string prefix, byte[] payloadBytes)
    {
        var ecParams = new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = Convert.FromBase64String(OwnerQxB64),
                Y = Convert.FromBase64String(OwnerQyB64)
            },
            D = Convert.FromBase64String(OwnerPrivateDB64)
        };

        using var ecdsa = ECDsa.Create(ecParams);
        var sigBytes = ecdsa.SignData(payloadBytes, HashAlgorithmName.SHA256);
        return $"{prefix}.{ToBase64Url(payloadBytes)}.{ToBase64Url(sigBytes)}";
    }

    public static string EncryptConfigString(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText)) return string.Empty;
        var key = SHA256.HashData(Encoding.UTF8.GetBytes($"{ConfigSalt}|{OwnerQxB64}|{OwnerQyB64}"));
        var plainBytes = Encoding.UTF8.GetBytes(plainText.Trim());
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        var combined = new byte[12 + 16 + cipher.Length];
        Buffer.BlockCopy(nonce, 0, combined, 0, 12);
        Buffer.BlockCopy(tag, 0, combined, 12, 16);
        Buffer.BlockCopy(cipher, 0, combined, 28, cipher.Length);
        return Convert.ToBase64String(combined);
    }

    public static string GetLocalHardwareId()
    {
        string machineGuid = Environment.UserDomainName;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var sub = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            if (sub?.GetValue("MachineGuid") is string mg && !string.IsNullOrWhiteSpace(mg))
                machineGuid = mg.Trim();
        }
        catch { }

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
        return $"LL-{hex[..4]}-{hex[4..8]}-{hex[8..12]}";
    }

    public static string SignLicenseToken(string customer, string hardwareId, int maxProfiles, DateTimeOffset expiresUtc)
    {
        var payload = new AdminLicensePayload
        {
            KeyId = "K-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
            Customer = string.IsNullOrWhiteSpace(customer) ? "Khách hàng" : customer.Trim(),
            HardwareId = hardwareId.Trim().ToUpperInvariant(),
            MaxProfiles = Math.Max(0, maxProfiles),
            IssuedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ExpiresUnix = expiresUtc.ToUnixTimeSeconds()
        };

        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

        var token = SignEnvelope("LLK1", payloadBytes);
        AppendIssuedHistory(payload, expiresUtc, token);
        return token;
    }

    public static void SaveTokenToLocalVault(string localHwid, string token)
    {
        var vaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteLogin", "SecurityVault");
        Directory.CreateDirectory(vaultDir);
        var vaultFile = Path.Combine(vaultDir, "license_auth.bin");
        var entropy = Encoding.UTF8.GetBytes($"LL_VAULT|{localHwid}");
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), entropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(vaultFile, encrypted);
    }

    private static void AppendIssuedHistory(AdminLicensePayload p, DateTimeOffset expiresUtc, string token)
    {
        try
        {
            var historyPath = Path.Combine(GetBaseDir(), "issued_licenses_history.json");
            var list = new List<IssuedRecord>();
            if (File.Exists(historyPath))
            {
                var existing = JsonSerializer.Deserialize<List<IssuedRecord>>(File.ReadAllText(historyPath));
                if (existing != null) list = existing;
            }

            list.Insert(0, new IssuedRecord
            {
                CreatedAt = DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss"),
                KeyId = p.KeyId,
                Customer = p.Customer,
                HardwareId = p.HardwareId,
                MaxProfiles = p.MaxProfiles,
                ExpiresDisplay = p.ExpiresUnix >= 4000000000L ? "Vĩnh viễn" : expiresUtc.LocalDateTime.ToString("dd/MM/yyyy HH:mm:ss"),
                Token = token
            });

            File.WriteAllText(historyPath, JsonSerializer.Serialize(list, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
        }
        catch { }
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public sealed class AdminKeyGenForm : Form
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(6) };
    private AdminGuardSettings _cfg;

    // Tab 1: KeyGen
    private TextBox _txtCustomer = null!;
    private TextBox _txtHwid = null!;
    private NumericUpDown _numDurationVal = null!;
    private ComboBox _cboDurationUnit = null!;
    private ComboBox _cboMaxProfiles = null!;
    private Label _lblExpiryPreview = null!;
    private TextBox _txtOutputKey = null!;
    private DataGridView _gridHistory = null!;
    private Label _lblStatus = null!;

    // Tab 2: Telegram & Anti-Tamper Binary Hash
    private TextBox _txtTgToken = null!;
    private TextBox _txtTgChatId = null!;
    private TextBox _txtServerUrl = null!;
    private TextBox _txtAdminSecret = null!;
    private TextBox _txtBlocklistUrl = null!;
    private TextBox _txtCurrentSha256 = null!;
    private Label _lblSecStatus = null!;

    // Tab 3: Remote Blocklist & Live Server Monitor
    private DataGridView _gridLiveDevices = null!;
    private DataGridView _gridSecLogs = null!;
    private TextBox _txtManualBlockHwid = null!;
    private TextBox _txtManualBlockKey = null!;
    private Label _lblServerLiveBadge = null!;

    public AdminKeyGenForm()
    {
        _cfg = AdminProgram.LoadAdminSettings();

        Text = "👑 LiteLogin ADMIN v1.3 — Cấp Quyền, Cảnh Báo Telegram & Khoá Từ Xa (CHỈ CHỦ SỞ HỮU GIỮ)";
        Size = new Size(920, 700);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Color.FromArgb(241, 245, 249);
        Font = new Font("Segoe UI", 9.5f);

        try
        {
            if (!string.IsNullOrEmpty(Environment.ProcessPath))
                Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
        }
        catch { }

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 72,
            BackColor = Color.FromArgb(15, 23, 42),
            Padding = new Padding(20, 12, 20, 10)
        };
        header.Controls.Add(new Label
        {
            Text = "👑 TRUNG TÂM ĐIỀU HÀNH BẢN QUYỀN & CHỐNG CAN THIỆP — LITELOGIN ADMIN",
            Location = new Point(20, 11),
            AutoSize = true,
            Font = new Font("Segoe UI", 13f, FontStyle.Bold),
            ForeColor = Color.FromArgb(250, 204, 21)
        });
        header.Controls.Add(new Label
        {
            Text = "Cấp Key theo Ngày/Tháng • Báo động Telegram khi bị sửa file/Debugger • Khoá chết HWID từ xa",
            Location = new Point(22, 41),
            AutoSize = true,
            Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
            ForeColor = Color.FromArgb(134, 239, 172)
        });
        Controls.Add(header);

        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Padding = new Point(14, 7),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold)
        };

        tabs.TabPages.Add(BuildTabKeyGen());
        tabs.TabPages.Add(BuildTabTelegramAndGuard());
        tabs.TabPages.Add(BuildTabRemoteControl());
        tabs.SelectedIndexChanged += async (_, _) =>
        {
            if (tabs.SelectedIndex == 1) RefreshClientShaDisplay();
            if (tabs.SelectedIndex == 2) await RefreshLiveServerDataAsync();
        };

        var host = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12) };
        host.Controls.Add(tabs);
        Controls.Add(host);
        host.BringToFront();

        UpdatePreview();
        LoadHistory();
        RefreshClientShaDisplay();
    }

    // =========================================================================
    // TAB 1: KEY GENERATOR
    // =========================================================================
    private TabPage BuildTabKeyGen()
    {
        var page = new TabPage("1. 🔑 Cấp Khóa & Thời Hạn") { BackColor = Color.FromArgb(241, 245, 249), Font = new Font("Segoe UI", 9.5f) };

        var card = new Panel { Location = new Point(12, 12), Size = new Size(846, 310), BackColor = Color.White };
        int y = 14;

        AddLabel(card, "Tên khách hàng / Ghi chú:", 18, y);
        _txtCustomer = new TextBox { Location = new Point(18, y + 22), Width = 350, Text = "Khách thuê" };
        card.Controls.Add(_txtCustomer);

        AddLabel(card, "Mã máy của khách (Hardware ID):", 388, y);
        _txtHwid = new TextBox
        {
            Location = new Point(388, y + 22),
            Width = 295,
            Font = new Font("Consolas", 10f, FontStyle.Bold),
            PlaceholderText = "LL-XXXX-XXXX-XXXX"
        };
        _txtHwid.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                GenerateKeyClicked();
            }
        };
        card.Controls.Add(_txtHwid);

        var btnPasteHwid = CreateButton("📋 Dán mã máy", Color.FromArgb(226, 232, 240), Color.FromArgb(15, 23, 42), 135, 29);
        btnPasteHwid.Location = new Point(692, y + 21);
        btnPasteHwid.Click += (_, _) => PasteClientHwidClicked();
        card.Controls.Add(btnPasteHwid);
        y += 60;

        AddLabel(card, "Thời gian cấp phép (Hết hạn tự đóng Chrome & khoá app):", 18, y);
        _numDurationVal = new NumericUpDown
        {
            Location = new Point(18, y + 22),
            Width = 105,
            Minimum = 1,
            Maximum = 3650,
            Value = 1,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold)
        };
        _numDurationVal.ValueChanged += (_, _) => UpdatePreview();
        card.Controls.Add(_numDurationVal);

        _cboDurationUnit = new ComboBox { Location = new Point(132, y + 22), Width = 236, DropDownStyle = ComboBoxStyle.DropDownList };
        _cboDurationUnit.Items.AddRange(
        [
            "Ngày (1 ngày, 2 ngày...)",
            "Tháng (30 ngày / tháng)",
            "Giờ (tiếng)",
            "Phút (test tự đóng nhanh)",
            "Vĩnh viễn (Không giới hạn)"
        ]);
        _cboDurationUnit.SelectedIndex = 0;
        _cboDurationUnit.SelectedIndexChanged += (_, _) =>
        {
            _numDurationVal.Enabled = _cboDurationUnit.SelectedIndex != 4;
            UpdatePreview();
        };
        card.Controls.Add(_cboDurationUnit);

        AddLabel(card, "Giới hạn số lượng Profile:", 388, y);
        _cboMaxProfiles = new ComboBox { Location = new Point(388, y + 22), Width = 439, DropDownStyle = ComboBoxStyle.DropDownList };
        _cboMaxProfiles.Items.AddRange(
        [
            "Không giới hạn số lượng Profile (Unlimited)",
            "Tối đa 5 Profile",
            "Tối đa 10 Profile",
            "Tối đa 30 Profile",
            "Tối đa 100 Profile",
            "Tối đa 500 Profile"
        ]);
        _cboMaxProfiles.SelectedIndex = 0;
        card.Controls.Add(_cboMaxProfiles);
        y += 56;

        var presetFlow = new FlowLayoutPanel { Location = new Point(15, y), Size = new Size(810, 34), WrapContents = false };
        presetFlow.Controls.Add(new Label { Text = "Chọn nhanh:", AutoSize = true, Margin = new Padding(3, 7, 8, 0), Font = new Font("Segoe UI", 8.8f, FontStyle.Bold) });
        AddQuickPreset(presetFlow, "1 Ngày", 1, 0);
        AddQuickPreset(presetFlow, "2 Ngày", 2, 0);
        AddQuickPreset(presetFlow, "3 Ngày", 3, 0);
        AddQuickPreset(presetFlow, "7 Ngày", 7, 0);
        AddQuickPreset(presetFlow, "1 Tháng", 1, 1);
        AddQuickPreset(presetFlow, "3 Tháng", 3, 1);
        AddQuickPreset(presetFlow, "Vĩnh viễn", 1, 4);
        AddQuickPreset(presetFlow, "⚡ Test 1 Phút", 1, 3);
        card.Controls.Add(presetFlow);
        y += 38;

        _lblExpiryPreview = new Label { Location = new Point(18, y), Size = new Size(810, 22), Font = new Font("Segoe UI", 9f, FontStyle.Bold), ForeColor = Color.FromArgb(37, 99, 235) };
        card.Controls.Add(_lblExpiryPreview);
        y += 26;

        var btnGen = CreateButton("🔑 Tạo Khóa cho Khách & Copy", Color.FromArgb(37, 99, 235), Color.White, 290, 38);
        btnGen.Location = new Point(18, y);
        btnGen.Click += (_, _) => GenerateKeyClicked();
        card.Controls.Add(btnGen);

        var btnSelfActivate = CreateButton("👑 Kích hoạt máy Chủ (Admin)", Color.FromArgb(16, 185, 129), Color.White, 290, 38);
        btnSelfActivate.Location = new Point(320, y);
        btnSelfActivate.Click += (_, _) =>
        {
            var localHwid = AdminProgram.GetLocalHardwareId();
            var typedHwid = _txtHwid.Text.Trim().ToUpperInvariant();
            if (!string.IsNullOrEmpty(typedHwid) && !typedHwid.Equals(localHwid, StringComparison.OrdinalIgnoreCase))
            {
                var confirm = MessageBox.Show(
                    this,
                    $"Bạn đang nhập mã máy khách [{typedHwid}] ở ô trên.\nNút này chỉ kích hoạt Vĩnh Viễn cho MÁY CHỦ CỦA BẠN ({localHwid}).\n\nMuốn cấp Key cho khách, hãy bấm nút màu xanh dương [🔑 Tạo Khóa cho Khách & Copy].\nBạn có chắc vẫn muốn kích hoạt cho máy Chủ không?",
                    "Xác nhận kích hoạt máy Chủ",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (confirm != DialogResult.Yes) return;
            }

            var token = AdminProgram.SignLicenseToken("Owner Master (Chủ phần mềm)", localHwid, 0, DateTimeOffset.FromUnixTimeSeconds(4102444800L));
            AdminProgram.SaveTokenToLocalVault(localHwid, token);
            _txtOutputKey.Text = token;
            LoadHistory();
            MessageBox.Show(this, $"Đã kích hoạt bản quyền Vĩnh Viễn cho máy Chủ ({localHwid})!", "Owner Master", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        card.Controls.Add(btnSelfActivate);
        y += 46;

        _txtOutputKey = new TextBox
        {
            Location = new Point(18, y),
            Size = new Size(810, 44),
            Multiline = true,
            ReadOnly = true,
            Font = new Font("Consolas", 8.8f),
            BackColor = Color.FromArgb(248, 250, 252)
        };
        card.Controls.Add(_txtOutputKey);

        _lblStatus = new Label { Location = new Point(18, y + 46), Size = new Size(810, 20), Font = new Font("Segoe UI", 8.5f, FontStyle.Bold), ForeColor = Color.FromArgb(21, 128, 61) };
        card.Controls.Add(_lblStatus);

        page.Controls.Add(card);

        _gridHistory = new DataGridView
        {
            Location = new Point(12, 332),
            Size = new Size(846, 212),
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None,
            RowHeadersVisible = false,
            AllowUserToAddRows = false,
            ReadOnly = true,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        _gridHistory.Columns.Add("ColTime", "Lúc cấp");
        _gridHistory.Columns.Add("ColKeyId", "Mã Key");
        _gridHistory.Columns.Add("ColCust", "Khách hàng");
        _gridHistory.Columns.Add("ColHwid", "Mã máy (HWID)");
        _gridHistory.Columns.Add("ColExp", "Tự đóng lúc");
        _gridHistory.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && _gridHistory.Rows[e.RowIndex].Tag is IssuedRecord rec)
            {
                _txtOutputKey.Text = rec.Token;
                Clipboard.SetText(rec.Token);
                _lblStatus.Text = $"✔ Đã copy lại khóa {rec.KeyId} của [{rec.Customer}].";
            }
        };
        page.Controls.Add(_gridHistory);
        return page;
    }

    // =========================================================================
    // TAB 2: TELEGRAM ALERT & SHA-256 BINARY GUARD
    // =========================================================================
    private TabPage BuildTabTelegramAndGuard()
    {
        var page = new TabPage("2. 📨 Cảnh Báo Telegram & Chống Sửa File") { BackColor = Color.White, Font = new Font("Segoe UI", 9.5f), Padding = new Padding(20) };
        int y = 16;

        page.Controls.Add(new Label
        {
            Text = "Cấu hình nhận tin nhắn báo động về Telegram của bạn ngay khi có người kích hoạt Key, dùng sai máy, gắn Debugger dịch ngược, hoặc sửa dù chỉ 1 byte trong file LiteLogin.exe!",
            Location = new Point(20, y),
            Size = new Size(820, 38),
            ForeColor = Color.FromArgb(37, 99, 235),
            Font = new Font("Segoe UI", 9.2f, FontStyle.Bold)
        });
        y += 48;

        AddLabel(page, "1. Telegram Bot Token (tạo từ @BotFather — được mã hoá AES-256-GCM khi đóng gói):", 20, y);
        _txtTgToken = new TextBox { Location = new Point(20, y + 22), Width = 490, Text = _cfg.TelegramBotToken, PlaceholderText = "Ví dụ: 7123456789:AAF_xxxxxxxxxxxxxxxxxxxxxxxxx" };
        page.Controls.Add(_txtTgToken);

        AddLabel(page, "2. Telegram Chat ID của bạn (lấy từ @userinfobot):", 530, y);
        _txtTgChatId = new TextBox { Location = new Point(530, y + 22), Width = 175, Text = _cfg.TelegramChatId, PlaceholderText = "Ví dụ: 5912345678" };
        page.Controls.Add(_txtTgChatId);

        var btnTestTg = CreateButton("📨 Test Telegram", Color.FromArgb(16, 185, 129), Color.White, 135, 30);
        btnTestTg.Location = new Point(715, y + 21);
        btnTestTg.Click += async (_, _) => await TestTelegramDirectAsync();
        page.Controls.Add(btnTestTg);
        y += 66;

        AddLabel(page, "3. Địa chỉ Máy chủ Quản lý Online (LiteLogin-Server — để kiểm soát thiết bị & khoá tức thì):", 20, y);
        _txtServerUrl = new TextBox { Location = new Point(20, y + 22), Width = 490, Text = _cfg.LicenseServerUrl, PlaceholderText = "http://127.0.0.1:5188 hoặc https://license.tenmiencuaban.com" };
        page.Controls.Add(_txtServerUrl);

        AddLabel(page, "Mật khẩu Admin Server (X-Admin-Secret):", 530, y);
        _txtAdminSecret = new TextBox { Location = new Point(530, y + 22), Width = 320, Text = _cfg.ServerAdminSecret };
        page.Controls.Add(_txtAdminSecret);
        y += 66;

        AddLabel(page, "4. (Tuỳ chọn Không cần VPS) Link Raw Danh sách chặn Online (GitHub Gist Raw / Pastebin Raw):", 20, y);
        _txtBlocklistUrl = new TextBox { Location = new Point(20, y + 22), Width = 830, Text = _cfg.OnlineBlocklistUrl, PlaceholderText = "https://gist.githubusercontent.com/.../raw/blocklist.txt (để trống nếu dùng LiteLogin-Server ở mục 3)" };
        page.Controls.Add(_txtBlocklistUrl);
        y += 66;

        AddLabel(page, "5. Chữ ký mã băm SHA-256 chuẩn của bản gốc LiteLogin.exe hiện tại (Khóa cứng chống sửa 1 byte):", 20, y);
        _txtCurrentSha256 = new TextBox
        {
            Location = new Point(20, y + 22),
            Width = 830,
            ReadOnly = true,
            Font = new Font("Consolas", 9.5f, FontStyle.Bold),
            BackColor = Color.FromArgb(241, 245, 249),
            ForeColor = Color.FromArgb(15, 23, 42)
        };
        page.Controls.Add(_txtCurrentSha256);
        y += 66;

        var btnSaveAndPack = CreateButton("🛡 Lưu Cấu Hình, Ký Chữ Ký Số (.guard) & Đóng Gói Lại LiteLogin-Setup.exe", Color.FromArgb(37, 99, 235), Color.White, 560, 44);
        btnSaveAndPack.Location = new Point(20, y);
        btnSaveAndPack.Click += async (_, _) => await SaveSignAndRepackClientAsync();
        page.Controls.Add(btnSaveAndPack);

        var btnExportBlockTxt = CreateButton("📄 Copy chuỗi Blocklist ký số (Dán Gist)", Color.FromArgb(71, 85, 105), Color.White, 260, 44);
        btnExportBlockTxt.Location = new Point(590, y);
        btnExportBlockTxt.Click += (_, _) =>
        {
            SyncInputsToConfig();
            var signedBlock = AdminProgram.BuildSignedOnlineBlocklist(_txtCurrentSha256.Text, _cfg);
            Clipboard.SetText(signedBlock);
            _lblSecStatus.Text = "✔ Đã sao chép nội dung Blocklist ký số (LLB1...) vào Clipboard! Bạn có thể dán lên GitHub Gist.";
        };
        page.Controls.Add(btnExportBlockTxt);
        y += 58;

        _lblSecStatus = new Label
        {
            Location = new Point(20, y),
            Size = new Size(830, 56),
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            ForeColor = Color.FromArgb(21, 128, 61),
            Text = "Sẵn sàng. Sau khi điền Telegram Token & Chat ID, hãy bấm nút màu xanh [Lưu Cấu Hình, Ký Chữ Ký Số & Đóng Gói Lại] để cập nhật vào bộ cài LiteLogin-Setup.exe."
        };
        page.Controls.Add(_lblSecStatus);

        return page;
    }

    // =========================================================================
    // TAB 3: LIVE REMOTE DEVICE MONITOR & BLACKLIST
    // =========================================================================
    private TabPage BuildTabRemoteControl()
    {
        var page = new TabPage("3. 🚫 Quản Lý Máy Khách & Khoá Từ Xa") { BackColor = Color.FromArgb(241, 245, 249), Font = new Font("Segoe UI", 9.5f) };

        var topBar = new Panel { Location = new Point(12, 10), Size = new Size(846, 88), BackColor = Color.White };

        _lblServerLiveBadge = new Label
        {
            Location = new Point(14, 10),
            Size = new Size(420, 24),
            Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "Trạng thái LiteLogin-Server: Nhấn [Làm mới] hoặc [Bật Server trên máy này]"
        };
        topBar.Controls.Add(_lblServerLiveBadge);

        var btnStartLocalServer = CreateButton("▶ Bật LiteLogin-Server ngay", Color.FromArgb(16, 185, 129), Color.White, 210, 30);
        btnStartLocalServer.Location = new Point(450, 7);
        btnStartLocalServer.Click += async (_, _) => await StartLocalServerProcessAsync();
        topBar.Controls.Add(btnStartLocalServer);

        var btnRefresh = CreateButton("🔄 Làm mới danh sách", Color.FromArgb(37, 99, 235), Color.White, 165, 30);
        btnRefresh.Location = new Point(668, 7);
        btnRefresh.Click += async (_, _) => await RefreshLiveServerDataAsync();
        topBar.Controls.Add(btnRefresh);

        _txtManualBlockHwid = new TextBox { Location = new Point(14, 46), Width = 220, PlaceholderText = "Nhập HWID cần khoá (LL-XXXX...)" };
        _txtManualBlockKey = new TextBox { Location = new Point(242, 46), Width = 180, PlaceholderText = "Hoặc Mã Key (K-XXXX...)" };
        topBar.Controls.AddRange([_txtManualBlockHwid, _txtManualBlockKey]);

        var btnBlockNow = CreateButton("🚫 Khoá chết từ xa (Blacklist)", Color.FromArgb(239, 68, 68), Color.White, 220, 31);
        btnBlockNow.Location = new Point(432, 44);
        btnBlockNow.Click += async (_, _) => await ExecuteBlockUnblockAsync(block: true);
        topBar.Controls.Add(btnBlockNow);

        var btnUnblockNow = CreateButton("🔓 Gỡ khoá", Color.FromArgb(71, 85, 105), Color.White, 173, 31);
        btnUnblockNow.Location = new Point(660, 44);
        btnUnblockNow.Click += async (_, _) => await ExecuteBlockUnblockAsync(block: false);
        topBar.Controls.Add(btnUnblockNow);

        page.Controls.Add(topBar);

        page.Controls.Add(new Label
        {
            Text = "🖥 Thiết bị đang hoạt động (Nhấp chọn dòng để điền nhanh HWID & Mã Key cần khoá):",
            Location = new Point(14, 104),
            AutoSize = true,
            Font = new Font("Segoe UI", 8.8f, FontStyle.Bold)
        });

        _gridLiveDevices = new DataGridView
        {
            Location = new Point(12, 125),
            Size = new Size(846, 195),
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None,
            RowHeadersVisible = false,
            AllowUserToAddRows = false,
            ReadOnly = true,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        _gridLiveDevices.Columns.Add("ColDHwid", "Mã máy (HWID)");
        _gridLiveDevices.Columns.Add("ColDName", "Tên máy / IP");
        _gridLiveDevices.Columns.Add("ColDKey", "Khóa / Khách");
        _gridLiveDevices.Columns.Add("ColDHash", "Toàn vẹn File .exe");
        _gridLiveDevices.Columns.Add("ColDState", "Trạng thái");
        _gridLiveDevices.Columns.Add("ColDSeen", "Online lúc");
        _gridLiveDevices.CellClick += (_, e) =>
        {
            if (e.RowIndex >= 0)
            {
                _txtManualBlockHwid.Text = _gridLiveDevices.Rows[e.RowIndex].Cells[0].Value?.ToString() ?? "";
                var keyCell = _gridLiveDevices.Rows[e.RowIndex].Cells[2].Value?.ToString() ?? "";
                _txtManualBlockKey.Text = keyCell.Split(' ')[0];
            }
        };
        page.Controls.Add(_gridLiveDevices);

        page.Controls.Add(new Label
        {
            Text = "🚨 Nhật ký Cảnh báo Bảo mật & Phát hiện Can thiệp (Sửa file .exe / Debugger / Dùng chung Key):",
            Location = new Point(14, 327),
            AutoSize = true,
            Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
            ForeColor = Color.FromArgb(185, 28, 28)
        });

        _gridSecLogs = new DataGridView
        {
            Location = new Point(12, 348),
            Size = new Size(846, 196),
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None,
            RowHeadersVisible = false,
            AllowUserToAddRows = false,
            ReadOnly = true,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        _gridSecLogs.Columns.Add("ColLTime", "Thời gian");
        _gridSecLogs.Columns.Add("ColLType", "Sự kiện");
        _gridSecLogs.Columns.Add("ColLHwid", "HWID / IP");
        _gridSecLogs.Columns.Add("ColLDetail", "Chi tiết");
        _gridSecLogs.Columns[0].FillWeight = 65;
        _gridSecLogs.Columns[1].FillWeight = 85;
        _gridSecLogs.Columns[2].FillWeight = 90;
        _gridSecLogs.Columns[3].FillWeight = 220;
        page.Controls.Add(_gridSecLogs);

        return page;
    }

    // =========================================================================
    // LOGIC HANDLERS
    // =========================================================================
    private string ResolvePortableClientExePath()
    {
        var baseDir = AdminProgram.GetBaseDir();
        string[] candidates =
        [
            Path.GetFullPath(Path.Combine(baseDir, "..", "Portable", "LiteLogin.exe")),
            @"C:\Users\Mazino\.gemini\antigravity\scratch\LiteLogin\ReleaseApp\Portable\LiteLogin.exe"
        ];
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    private void RefreshClientShaDisplay()
    {
        var clientExe = ResolvePortableClientExePath();
        if (File.Exists(clientExe))
        {
            _txtCurrentSha256.Text = AdminProgram.ComputeFileSha256(clientExe);
        }
        else
        {
            _txtCurrentSha256.Text = "(Chưa tìm thấy Portable\\LiteLogin.exe)";
        }
    }

    private void SyncInputsToConfig()
    {
        _cfg.TelegramBotToken = _txtTgToken.Text.Trim();
        _cfg.TelegramChatId = _txtTgChatId.Text.Trim();
        _cfg.LicenseServerUrl = _txtServerUrl.Text.Trim();
        _cfg.ServerAdminSecret = _txtAdminSecret.Text.Trim();
        _cfg.OnlineBlocklistUrl = _txtBlocklistUrl.Text.Trim();
        AdminProgram.SaveAdminSettings(_cfg);
    }

    private async Task TestTelegramDirectAsync()
    {
        SyncInputsToConfig();
        if (string.IsNullOrWhiteSpace(_cfg.TelegramBotToken) || string.IsNullOrWhiteSpace(_cfg.TelegramChatId))
        {
            MessageBox.Show(this, "Vui lòng điền cả Telegram Bot Token và Telegram Chat ID trước khi bấm Test.", "Thiếu thông tin Telegram", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        try
        {
            var url = $"https://api.telegram.org/bot{_cfg.TelegramBotToken}/sendMessage";
            var resp = await _http.PostAsJsonAsync(url, new
            {
                chat_id = _cfg.TelegramChatId,
                text = $"✅ [LiteLogin Admin Kết Nối Thành Công]\n• Máy chủ Admin: {Environment.MachineName}\n• Lúc: {DateTime.Now:dd/MM/yyyy HH:mm:ss}\n• Chế độ cảnh báo chống sửa file .exe & Debugger đã sẵn sàng!"
            });
            if (resp.IsSuccessStatusCode)
            {
                _lblSecStatus.ForeColor = Color.FromArgb(21, 128, 61);
                _lblSecStatus.Text = "✔ Đã gửi tin nhắn thử nghiệm về Telegram của bạn thành công! Kiểm tra điện thoại ngay.";
            }
            else
            {
                var err = await resp.Content.ReadAsStringAsync();
                _lblSecStatus.ForeColor = Color.FromArgb(185, 28, 28);
                _lblSecStatus.Text = $"✖ Telegram trả lỗi: {err}";
            }
        }
        catch (Exception ex)
        {
            _lblSecStatus.ForeColor = Color.FromArgb(185, 28, 28);
            _lblSecStatus.Text = $"✖ Không gọi được API Telegram: {ex.Message}";
        }
    }

    private async Task SaveSignAndRepackClientAsync()
    {
        SyncInputsToConfig();
        Cursor = Cursors.WaitCursor;
        _lblSecStatus.ForeColor = Color.FromArgb(37, 99, 235);
        _lblSecStatus.Text = "⏳ Đang tính mã băm SHA-256, ký số ECDSA (litelogin.guard) và cập nhật bộ cài LiteLogin-Setup.exe...";
        Application.DoEvents();

        try
        {
            var clientExe = ResolvePortableClientExePath();
            if (!File.Exists(clientExe))
                throw new FileNotFoundException("Không tìm thấy file Portable\\LiteLogin.exe để ký mã băm.");

            var signedGuard = AdminProgram.BuildAndSignGuardManifest(clientExe, _cfg);
            var portableGuardPath = Path.Combine(Path.GetDirectoryName(clientExe)!, "litelogin.guard");
            File.WriteAllText(portableGuardPath, signedGuard);

            // Update local vault & installed folder on owner PC as well
            var vaultGuard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiteLogin", "SecurityVault", "litelogin.guard");
            Directory.CreateDirectory(Path.GetDirectoryName(vaultGuard)!);
            File.WriteAllText(vaultGuard, signedGuard);

            var installedGuard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LiteLogin", "litelogin.guard");
            if (Directory.Exists(Path.GetDirectoryName(installedGuard)!))
                File.WriteAllText(installedGuard, signedGuard);

            // Sync SHA256 & Telegram config to LiteLogin-Server if reachable
            if (!string.IsNullOrWhiteSpace(_cfg.LicenseServerUrl))
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.LicenseServerUrl.TrimEnd('/') + "/api/admin/config");
                    req.Headers.Add("X-Admin-Secret", _cfg.ServerAdminSecret);
                    req.Content = JsonContent.Create(new
                    {
                        AllowedExeSha256 = AdminProgram.ComputeFileSha256(clientExe),
                        TelegramBotToken = _cfg.TelegramBotToken,
                        TelegramChatId = _cfg.TelegramChatId,
                        AutoBlockOnTamper = true
                    });
                    await _http.SendAsync(req);
                }
                catch { }
            }

            // Rebuild LiteLogin-Setup.exe if Setup project exists so Setup.exe carries the newly signed litelogin.guard
            var setupProj = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(clientExe)!, "..", "..", "Setup", "LiteLogin.Setup.csproj"));
            var releaseOut = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(clientExe)!, ".."));
            if (File.Exists(setupProj))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = $"publish \"{setupProj}\" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=none -o \"{releaseOut}\" --nologo",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using var p = Process.Start(psi);
                if (p != null) await p.WaitForExitAsync();
            }

            RefreshClientShaDisplay();
            _lblSecStatus.ForeColor = Color.FromArgb(21, 128, 61);
            _lblSecStatus.Text = "✔ HOÀN TẤT! Đã khóa chữ ký SHA-256 vào litelogin.guard và cập nhật xong bộ cài LiteLogin-Setup.exe!";
        }
        catch (Exception ex)
        {
            _lblSecStatus.ForeColor = Color.FromArgb(185, 28, 28);
            _lblSecStatus.Text = $"✖ Lỗi: {ex.Message}";
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private async Task StartLocalServerProcessAsync()
    {
        var baseDir = AdminProgram.GetBaseDir();
        string[] serverCandidates =
        [
            Path.Combine(baseDir, "LiteLogin-Server.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "Server", "LiteLogin-Server.exe")),
            @"C:\Users\Mazino\.gemini\antigravity\scratch\LiteLogin\ReleaseApp\Server\LiteLogin-Server.exe"
        ];
        var srvExe = serverCandidates.FirstOrDefault(File.Exists);
        if (srvExe == null)
        {
            MessageBox.Show(this, "Không tìm thấy LiteLogin-Server.exe.", "Thiếu file Server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (Process.GetProcessesByName("LiteLogin-Server").Length == 0)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = srvExe,
                WorkingDirectory = Path.GetDirectoryName(srvExe)!,
                UseShellExecute = true
            });
            await Task.Delay(900);
        }

        // Push current SHA256 + Telegram settings to Server
        SyncInputsToConfig();
        var clientExe = ResolvePortableClientExePath();
        var sha = File.Exists(clientExe) ? AdminProgram.ComputeFileSha256(clientExe) : "";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.LicenseServerUrl.TrimEnd('/') + "/api/admin/config");
            req.Headers.Add("X-Admin-Secret", _cfg.ServerAdminSecret);
            req.Content = JsonContent.Create(new
            {
                AllowedExeSha256 = sha,
                TelegramBotToken = _cfg.TelegramBotToken,
                TelegramChatId = _cfg.TelegramChatId,
                AutoBlockOnTamper = true
            });
            await _http.SendAsync(req);
        }
        catch { }

        await RefreshLiveServerDataAsync();
    }

    private async Task RefreshLiveServerDataAsync()
    {
        SyncInputsToConfig();
        if (string.IsNullOrWhiteSpace(_cfg.LicenseServerUrl)) return;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _cfg.LicenseServerUrl.TrimEnd('/') + "/api/admin/overview");
            req.Headers.Add("X-Admin-Secret", _cfg.ServerAdminSecret);
            using var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                _lblServerLiveBadge.ForeColor = Color.FromArgb(185, 28, 28);
                _lblServerLiveBadge.Text = $"✖ Server trả mã lỗi {(int)resp.StatusCode} (Kiểm tra X-Admin-Secret)";
                return;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var root = doc.RootElement;

            _gridLiveDevices.Rows.Clear();
            if (root.TryGetProperty("devices", out var devs) && devs.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in devs.EnumerateArray())
                {
                    var hwid = d.GetProperty("hardwareId").GetString() ?? "";
                    var mname = d.GetProperty("machineName").GetString() ?? "";
                    var ip = d.GetProperty("lastIp").GetString() ?? "";
                    var key = d.GetProperty("keyId").GetString() ?? "";
                    var cust = d.GetProperty("customer").GetString() ?? "";
                    bool hashOk = d.GetProperty("hashValid").GetBoolean();
                    bool blocked = d.GetProperty("isBlocked").GetBoolean();
                    var seen = d.GetProperty("lastSeenLocal").GetDateTime().ToString("dd/MM HH:mm:ss");

                    int r = _gridLiveDevices.Rows.Add(
                        hwid,
                        $"{mname} ({ip})",
                        $"{key} ({cust})",
                        hashOk ? "✔ Nguyên bản" : "🚨 ĐÃ BỊ SỬA!",
                        blocked ? "⛔ ĐÃ KHOÁ" : "🟢 Đang hoạt động",
                        seen);

                    if (blocked || !hashOk)
                        _gridLiveDevices.Rows[r].DefaultCellStyle.ForeColor = Color.FromArgb(185, 28, 28);
                }
            }

            _gridSecLogs.Rows.Clear();
            if (root.TryGetProperty("logs", out var logs) && logs.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in logs.EnumerateArray())
                {
                    _gridSecLogs.Rows.Add(
                        l.GetProperty("timeLocal").GetString(),
                        l.GetProperty("eventType").GetString(),
                        $"{l.GetProperty("hardwareId").GetString()} ({l.GetProperty("ip").GetString()})",
                        l.GetProperty("detail").GetString());
                }
            }

            _lblServerLiveBadge.ForeColor = Color.FromArgb(21, 128, 61);
            _lblServerLiveBadge.Text = $"🟢 Đã kết nối LiteLogin-Server ({_cfg.LicenseServerUrl}) — {_gridLiveDevices.Rows.Count} thiết bị";
        }
        catch
        {
            _lblServerLiveBadge.ForeColor = Color.FromArgb(180, 83, 9);
            _lblServerLiveBadge.Text = $"⚪ Server tại {_cfg.LicenseServerUrl} đang tắt (Bấm [▶ Bật LiteLogin-Server ngay] để chạy)";
        }
    }

    private async Task ExecuteBlockUnblockAsync(bool block)
    {
        SyncInputsToConfig();
        var hwid = _txtManualBlockHwid.Text.Trim().ToUpperInvariant();
        var key = _txtManualBlockKey.Text.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(hwid) && string.IsNullOrEmpty(key))
        {
            MessageBox.Show(this, "Hãy chọn 1 dòng thiết bị trên bảng hoặc nhập HWID / Mã Key.", "Thiếu thông tin", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (block)
        {
            if (!string.IsNullOrEmpty(hwid) && !_cfg.LocalBlockedHwids.Contains(hwid, StringComparer.OrdinalIgnoreCase))
                _cfg.LocalBlockedHwids.Add(hwid);
            if (!string.IsNullOrEmpty(key) && !_cfg.LocalBlockedKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
                _cfg.LocalBlockedKeys.Add(key);
        }
        else
        {
            _cfg.LocalBlockedHwids.RemoveAll(x => x.Equals(hwid, StringComparison.OrdinalIgnoreCase));
            _cfg.LocalBlockedKeys.RemoveAll(x => x.Equals(key, StringComparison.OrdinalIgnoreCase));
        }
        AdminProgram.SaveAdminSettings(_cfg);

        // Push to live Server if online
        try
        {
            var route = block ? "/api/admin/block" : "/api/admin/unblock";
            using var req = new HttpRequestMessage(HttpMethod.Post, _cfg.LicenseServerUrl.TrimEnd('/') + route);
            req.Headers.Add("X-Admin-Secret", _cfg.ServerAdminSecret);
            req.Content = JsonContent.Create(new { HardwareId = hwid, KeyId = key, Note = block ? "Chặn từ bảng Admin" : "Gỡ chặn" });
            await _http.SendAsync(req);
        }
        catch { }

        await RefreshLiveServerDataAsync();
        MessageBox.Show(
            this,
            block
                ? $"⛔ Đã đưa [{hwid} {key}] vào danh sách KHOÁ TỪ XA!\nTrong vòng tối đa 20 giây, máy khách sẽ tự động đóng toàn bộ Chrome và khoá ứng dụng."
                : $"🔓 Đã gỡ khoá cho [{hwid} {key}].",
            "Cập nhật Danh sách chặn",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void AddQuickPreset(FlowLayoutPanel panel, string label, int val, int unitIndex)
    {
        var btn = new Button
        {
            Text = label,
            AutoSize = true,
            Height = 28,
            Margin = new Padding(0, 2, 6, 0),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(239, 246, 255),
            ForeColor = Color.FromArgb(29, 78, 216),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderColor = Color.FromArgb(191, 219, 254);
        btn.Click += (_, _) =>
        {
            _cboDurationUnit.SelectedIndex = unitIndex;
            if (unitIndex != 4) _numDurationVal.Value = val;
            UpdatePreview();
        };
        panel.Controls.Add(btn);
    }

    private DateTimeOffset ComputeSelectedExpiryUtc()
    {
        int n = (int)_numDurationVal.Value;
        return _cboDurationUnit.SelectedIndex switch
        {
            0 => DateTimeOffset.UtcNow.AddDays(n),
            1 => DateTimeOffset.UtcNow.AddDays(n * 30),
            2 => DateTimeOffset.UtcNow.AddHours(n),
            3 => DateTimeOffset.UtcNow.AddMinutes(n),
            _ => DateTimeOffset.FromUnixTimeSeconds(4102444800L)
        };
    }

    private void UpdatePreview()
    {
        if (_lblExpiryPreview == null) return;
        _lblExpiryPreview.Text = _cboDurationUnit.SelectedIndex == 4
            ? "⏰ Thời điểm hết hạn: VĨNH VIỄN (Không bao giờ tự đóng)"
            : $"⏰ Ứng dụng của khách sẽ tự động đóng trình duyệt & khoá vào lúc: {ComputeSelectedExpiryUtc().LocalDateTime:dd/MM/yyyy HH:mm:ss}";
    }

    private static string NormalizeHwidInput(string raw)
    {
        var upper = (raw ?? string.Empty).Trim().ToUpperInvariant();
        var match = System.Text.RegularExpressions.Regex.Match(upper, @"LL-[A-Z0-9]{4}-[A-Z0-9]{4}-[A-Z0-9]{4}");
        return match.Success ? match.Value : upper;
    }

    private void PasteClientHwidClicked()
    {
        try
        {
            if (!Clipboard.ContainsText())
            {
                _lblStatus.ForeColor = Color.FromArgb(180, 83, 9);
                _lblStatus.Text = "Clipboard hiện chưa có nội dung chữ để dán.";
                return;
            }

            var hwid = NormalizeHwidInput(Clipboard.GetText());
            _txtHwid.Text = hwid;
            _lblStatus.ForeColor = Color.FromArgb(21, 128, 61);
            _lblStatus.Text = $"✔ Đã dán mã máy [{hwid}]. Bấm [🔑 Tạo Khóa cho Khách & Copy] để tạo key.";
        }
        catch (Exception ex)
        {
            _lblStatus.ForeColor = Color.FromArgb(185, 28, 28);
            _lblStatus.Text = $"Không dán được từ Clipboard: {ex.Message}";
        }
    }

    private void GenerateKeyClicked()
    {
        var hwid = NormalizeHwidInput(_txtHwid.Text);
        _txtHwid.Text = hwid;
        if (string.IsNullOrWhiteSpace(hwid))
        {
            MessageBox.Show(this, "Vui lòng nhập Mã máy (HWID) mà khách gửi.", "Thiếu Mã máy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var localHwid = AdminProgram.GetLocalHardwareId();
        if (hwid.Equals(localHwid, StringComparison.OrdinalIgnoreCase))
        {
            var confirm = MessageBox.Show(
                this,
                $"Mã máy đang nhập ({hwid}) trùng với HWID máy Admin của bạn.\nBạn vẫn muốn tạo key cho mã máy này chứ?",
                "Cảnh báo trùng mã máy Admin",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (confirm != DialogResult.Yes) return;
        }

        var expiresUtc = ComputeSelectedExpiryUtc();
        int maxProfiles = _cboMaxProfiles.SelectedIndex switch
        {
            1 => 5,
            2 => 10,
            3 => 30,
            4 => 100,
            5 => 500,
            _ => 0
        };

        var token = AdminProgram.SignLicenseToken(_txtCustomer.Text, hwid, maxProfiles, expiresUtc);
        _txtOutputKey.Text = token;
        Clipboard.SetText(token);
        _lblStatus.Text = $"✔ Đã tạo & copy Key cho [{hwid}] vào Clipboard!";
        LoadHistory();
    }

    private void LoadHistory()
    {
        try
        {
            var historyPath = Path.Combine(AdminProgram.GetBaseDir(), "issued_licenses_history.json");
            if (!File.Exists(historyPath)) return;
            var list = JsonSerializer.Deserialize<List<IssuedRecord>>(File.ReadAllText(historyPath));
            if (list == null) return;

            _gridHistory.Rows.Clear();
            foreach (var r in list)
            {
                int idx = _gridHistory.Rows.Add(r.CreatedAt, r.KeyId, r.Customer, r.HardwareId, r.ExpiresDisplay);
                _gridHistory.Rows[idx].Tag = r;
            }
        }
        catch { }
    }

    private static void AddLabel(Control p, string text, int x, int y)
    {
        p.Controls.Add(new Label
        {
            Text = text,
            Location = new Point(x, y),
            AutoSize = true,
            Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
            ForeColor = Color.FromArgb(51, 65, 85)
        });
    }

    private static Button CreateButton(string text, Color bg, Color fg, int w, int h)
    {
        var b = new Button
        {
            Text = text,
            Size = new Size(w, h),
            FlatStyle = FlatStyle.Flat,
            BackColor = bg,
            ForeColor = fg,
            Font = new Font("Segoe UI", 9.2f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        b.FlatAppearance.BorderSize = 0;
        return b;
    }
}
