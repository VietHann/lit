using LiteLogin.Models;
using LiteLogin.Services;
using LiteLogin.UI;

namespace LiteLogin.Forms;

public sealed class ProfileEditForm : Form
{
    private readonly StorageService _storage;
    private readonly BrowserProfile _workingProfile;
    private readonly bool _isNew;

    private TextBox _txtName = null!;
    private ComboBox _cboGroup = null!;
    private ComboBox _cboBrowser = null!;
    private TextBox _txtCustomBrowser = null!;
    private Button _btnBrowseExe = null!;
    private TextBox _txtTags = null!;
    private TextBox _txtStartupUrl = null!;
    private CheckBox _chkRestoreSession = null!;
    private TextBox _txtNotes = null!;

    private ComboBox _cboProxyProtocol = null!;
    private ComboBox _cboSavedProxy = null!;
    private TextBox _txtQuickProxy = null!;
    private TextBox _txtProxyHost = null!;
    private NumericUpDown _numProxyPort = null!;
    private TextBox _txtProxyUser = null!;
    private TextBox _txtProxyPass = null!;
    private CheckBox _chkAutoGeoMatch = null!;
    private Label _lblProxyStatus = null!;
    private Button _btnTestProxy = null!;

    private ComboBox _cboUaPreset = null!;
    private TextBox _txtUserAgent = null!;
    private ComboBox _cboResolution = null!;
    private NumericUpDown _numWidth = null!;
    private NumericUpDown _numHeight = null!;
    private ComboBox _cboLanguage = null!;
    private ComboBox _cboTimezone = null!;
    private CheckBox _chkWebRtcSafe = null!;
    private CheckBox _chkMuteAudio = null!;
    private TextBox _txtCustomArgs = null!;
    private ListBox _lstExtensions = null!;

    // ── Fingerprint tab fields ────────────────────────────────────────────────
    private CheckBox _chkSpoofFp = null!;
    private NumericUpDown _numFpSeed = null!;
    private ComboBox _cboWebGlPreset = null!;
    private TextBox _txtWebGlVendor = null!;
    private TextBox _txtWebGlRenderer = null!;
    private NumericUpDown _numHwConc = null!;
    private NumericUpDown _numDevMem = null!;

    private Label _lblSummaryContent = null!;

    public BrowserProfile ResultProfile => _workingProfile;

    public ProfileEditForm(StorageService storage, BrowserProfile? existing = null)
    {
        _storage = storage;
        _isNew = existing == null;
        _workingProfile = existing != null
            ? CloneExact(existing)
            : new BrowserProfile
            {
                Name = $"Profile #{storage.Db.Profiles.Count + 1}",
                BrowserType = storage.Db.Settings.DefaultBrowser,
                Language = storage.Db.Settings.DefaultLanguage,
                StartupUrl = storage.Db.Settings.DefaultStartupUrl,
                WindowWidth = storage.Db.Settings.DefaultWindowWidth,
                WindowHeight = storage.Db.Settings.DefaultWindowHeight
            };

        InitializeUi();
        PopulateFields();
        UpdateSummaryPanel();
    }

    private static BrowserProfile CloneExact(BrowserProfile p) => new()
    {
        Id = p.Id,
        ApiId = p.ApiId,
        DisplayOrder = p.DisplayOrder,
        Name = p.Name,
        GroupId = p.GroupId,
        Tags = [.. p.Tags],
        Notes = p.Notes,
        BrowserType = p.BrowserType,
        CustomBrowserPath = p.CustomBrowserPath,
        UserAgent = p.UserAgent,
        WindowWidth = p.WindowWidth,
        WindowHeight = p.WindowHeight,
        Language = p.Language,
        AutoGeoMatchProxy = p.AutoGeoMatchProxy,
        CustomTimezone = p.CustomTimezone,
        StartupUrl = p.StartupUrl,
        RestoreLastSession = p.RestoreLastSession,
        DisableWebRtcUdpLeak = p.DisableWebRtcUdpLeak,
        MuteAudio = p.MuteAudio,
        ExtensionPaths = [.. p.ExtensionPaths],
        CustomLaunchArgs = p.CustomLaunchArgs,
        SpoofFingerprint = p.SpoofFingerprint,
        FingerprintSeed = p.FingerprintSeed,
        WebGlVendor = p.WebGlVendor,
        WebGlRenderer = p.WebGlRenderer,
        HardwareConcurrency = p.HardwareConcurrency,
        DeviceMemoryGb = p.DeviceMemoryGb,
        ScreenWidth = p.ScreenWidth,
        ScreenHeight = p.ScreenHeight,
        ProxyRotationPoolIds = [.. p.ProxyRotationPoolIds],
        ProxyRotationIndex = p.ProxyRotationIndex,
        Proxy = p.Proxy.Clone(),
        CreatedAt = p.CreatedAt,
        LastOpenedAt = p.LastOpenedAt
    };

    private void InitializeUi()
    {
        Text = _isNew ? "Tạo Profile Mới — LiteLogin" : $"Chỉnh sửa Profile: {_workingProfile.Name}";
        Size = new Size(920, 640);
        MinimumSize = new Size(860, 580);
        StartPosition = FormStartPosition.CenterParent;
        BackColor = UiTheme.WorkspaceBg;
        Font = UiTheme.FontRegular;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        var mainSplit = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 2,
            Padding = new Padding(14)
        };
        mainSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 68f));
        mainSplit.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 32f));
        mainSplit.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        mainSplit.RowStyles.Add(new RowStyle(SizeType.Absolute, 52f));

        var tabs = new TabControl
        {
            Dock = DockStyle.Fill,
            Font = UiTheme.FontRegular,
            Padding = new Point(12, 6)
        };

        tabs.TabPages.Add(BuildGeneralTab());
        tabs.TabPages.Add(BuildProxyTab());
        tabs.TabPages.Add(BuildEnvironmentTab());
        tabs.TabPages.Add(BuildFingerprintTab());

        var summaryPanel = BuildSummaryPanel();
        summaryPanel.Margin = new Padding(12, 0, 0, 0);

        var bottomBar = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(0, 10, 0, 0)
        };

        var btnSave = UiTheme.CreatePrimaryButton(_isNew ? "Tạo Profile" : "Lưu thay đổi", 140, 36);
        btnSave.Click += (_, _) => OnSaveClicked();

        var btnCancel = UiTheme.CreateSecondaryButton("Huỷ bỏ", 100, 36);
        btnCancel.Margin = new Padding(0, 0, 10, 0);
        btnCancel.Click += (_, _) => DialogResult = DialogResult.Cancel;

        bottomBar.Controls.Add(btnSave);
        bottomBar.Controls.Add(btnCancel);

        mainSplit.Controls.Add(tabs, 0, 0);
        mainSplit.Controls.Add(summaryPanel, 1, 0);
        mainSplit.Controls.Add(bottomBar, 0, 1);
        mainSplit.SetColumnSpan(bottomBar, 2);

        Controls.Add(mainSplit);
    }

    private TabPage BuildGeneralTab()
    {
        var page = new TabPage("1. Thông tin cơ bản") { BackColor = Color.White, Padding = new Padding(16) };
        var y = 14;

        AddLabel(page, "Tên Profile *", 16, y);
        _txtName = AddTextBox(page, 16, y + 22, 530);
        _txtName.TextChanged += (_, _) => UpdateSummaryPanel();
        y += 62;

        AddLabel(page, "Nhóm (Thư mục)", 16, y);
        _cboGroup = new ComboBox
        {
            Location = new Point(16, y + 22),
            Width = 255,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        foreach (var g in _storage.Db.Groups)
            _cboGroup.Items.Add(new ComboItem(g.Id, g.Name));
        _cboGroup.SelectedIndexChanged += (_, _) => UpdateSummaryPanel();
        page.Controls.Add(_cboGroup);

        AddLabel(page, "Nhân trình duyệt", 290, y);
        _cboBrowser = new ComboBox
        {
            Location = new Point(290, y + 22),
            Width = 256,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboBrowser.Items.AddRange([
            "Google Chrome (Sẵn có trên máy)",
            "Microsoft Edge (Sẵn có trên máy)",
            "Trình duyệt Chromium tuỳ chỉnh",
            "🛡 Fingerprint-Chromium 150 (Nhân C++ Antidetect — Khuyên dùng TikTok)"
        ]);
        _cboBrowser.SelectedIndexChanged += (_, _) =>
        {
            bool custom = _cboBrowser.SelectedIndex == 2;
            _txtCustomBrowser.Enabled = custom;
            _btnBrowseExe.Enabled = custom;
            UpdateSummaryPanel();
        };
        page.Controls.Add(_cboBrowser);
        y += 62;

        AddLabel(page, "Đường dẫn trình duyệt tuỳ chỉnh (nếu chọn Tuỳ chỉnh)", 16, y);
        _txtCustomBrowser = AddTextBox(page, 16, y + 22, 435);
        _btnBrowseExe = UiTheme.CreateSecondaryButton("Chọn...", 85, 29);
        _btnBrowseExe.Location = new Point(460, y + 21);
        _btnBrowseExe.Click += (_, _) =>
        {
            using var ofd = new OpenFileDialog { Filter = "Browser Executable (*.exe)|*.exe" };
            if (ofd.ShowDialog(this) == DialogResult.OK)
                _txtCustomBrowser.Text = ofd.FileName;
        };
        page.Controls.Add(_btnBrowseExe);
        y += 62;

        AddLabel(page, "Tags (phân tách bằng dấu phẩy, ví dụ: fb, ads, shop1)", 16, y);
        _txtTags = AddTextBox(page, 16, y + 22, 530);
        _txtTags.TextChanged += (_, _) => UpdateSummaryPanel();
        y += 62;

        AddLabel(page, "URL mở đầu tiên (để trống nếu muốn mở tab mới / phiên cũ)", 16, y);
        _txtStartupUrl = AddTextBox(page, 16, y + 22, 530);
        y += 56;

        _chkRestoreSession = new CheckBox
        {
            Text = "Tự động khôi phục các tab của phiên làm việc trước",
            Location = new Point(16, y),
            AutoSize = true
        };
        page.Controls.Add(_chkRestoreSession);
        y += 32;

        AddLabel(page, "Ghi chú Profile", 16, y);
        _txtNotes = new TextBox
        {
            Location = new Point(16, y + 22),
            Size = new Size(530, 82),
            Multiline = true,
            ScrollBars = ScrollBars.Vertical
        };
        page.Controls.Add(_txtNotes);

        return page;
    }

    private TabPage BuildProxyTab()
    {
        var page = new TabPage("2. Proxy & Kết nối") { BackColor = Color.White, Padding = new Padding(16) };
        var y = 14;

        AddLabel(page, "Loại kết nối Proxy", 16, y);
        _cboProxyProtocol = new ComboBox
        {
            Location = new Point(16, y + 22),
            Width = 250,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboProxyProtocol.Items.AddRange(["Không dùng Proxy (Mạng trực tiếp)", "HTTP Proxy", "SOCKS5 Proxy"]);
        _cboProxyProtocol.SelectedIndexChanged += (_, _) =>
        {
            ToggleProxyInputs();
            UpdateSummaryPanel();
        };
        page.Controls.Add(_cboProxyProtocol);

        AddLabel(page, "Hoặc chọn nhanh từ Kho Proxy đã lưu", 285, y);
        _cboSavedProxy = new ComboBox
        {
            Location = new Point(285, y + 22),
            Width = 260,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboSavedProxy.Items.Add(new ComboItem("", "-- Chọn từ Kho Proxy --"));
        foreach (var sp in _storage.Db.SavedProxies)
        {
            _cboSavedProxy.Items.Add(new ComboItem(sp.Id, $"{sp.Label} ({sp.Proxy.Host}:{sp.Proxy.Port})"));
        }
        _cboSavedProxy.SelectedIndexChanged += (_, _) =>
        {
            if (_cboSavedProxy.SelectedItem is ComboItem item && !string.IsNullOrEmpty(item.Id))
            {
                var found = _storage.Db.SavedProxies.FirstOrDefault(x => x.Id == item.Id);
                if (found != null) ApplyProxyToInputs(found.Proxy);
            }
        };
        page.Controls.Add(_cboSavedProxy);
        y += 66;

        AddLabel(page, "Dán nhanh chuỗi Proxy (tự động tách host:port:user:pass hoặc socks5://...)", 16, y);
        _txtQuickProxy = AddTextBox(page, 16, y + 22, 420);
        _txtQuickProxy.PlaceholderText = "Ví dụ: 103.11.22.33:8080:myuser:mypass";
        var btnParse = UiTheme.CreateSecondaryButton("Tách tự động", 102, 29);
        btnParse.Location = new Point(444, y + 21);
        btnParse.Click += (_, _) => ParseQuickProxyString();
        _txtQuickProxy.TextChanged += (_, _) =>
        {
            if (_txtQuickProxy.Text.Contains(':'))
                ParseQuickProxyString();
        };
        page.Controls.Add(btnParse);
        y += 66;

        AddLabel(page, "Máy chủ (Host / IP)", 16, y);
        _txtProxyHost = AddTextBox(page, 16, y + 22, 360);
        _txtProxyHost.TextChanged += (_, _) => UpdateSummaryPanel();

        AddLabel(page, "Cổng (Port)", 392, y);
        _numProxyPort = new NumericUpDown
        {
            Location = new Point(392, y + 22),
            Width = 154,
            Minimum = 0,
            Maximum = 65535,
            Value = 8080
        };
        _numProxyPort.ValueChanged += (_, _) => UpdateSummaryPanel();
        page.Controls.Add(_numProxyPort);
        y += 64;

        AddLabel(page, "Tài khoản Proxy (Username - không bắt buộc)", 16, y);
        _txtProxyUser = AddTextBox(page, 16, y + 22, 260);
        _txtProxyUser.TextChanged += (_, _) => UpdateSummaryPanel();

        AddLabel(page, "Mật khẩu Proxy (Password)", 290, y);
        _txtProxyPass = AddTextBox(page, 290, y + 22, 256);
        page.Controls.Add(_txtProxyPass);
        y += 60;

        _chkAutoGeoMatch = new CheckBox
        {
            Text = "Tự động đồng bộ Múi giờ, Ngôn ngữ & Tọa độ GPS theo đúng quốc gia IP Proxy (Khuyên dùng)",
            Location = new Point(16, y),
            AutoSize = true,
            Font = UiTheme.FontBold,
            ForeColor = UiTheme.Primary
        };
        _chkAutoGeoMatch.CheckedChanged += (_, _) => UpdateSummaryPanel();
        page.Controls.Add(_chkAutoGeoMatch);
        y += 32;

        _btnTestProxy = UiTheme.CreateSuccessButton("⚡ Kiểm tra kết nối Proxy", 210, 36);
        _btnTestProxy.Location = new Point(16, y);
        _btnTestProxy.Click += async (_, _) => await TestProxyClickedAsync();
        page.Controls.Add(_btnTestProxy);

        _lblProxyStatus = new Label
        {
            Location = new Point(16, y + 46),
            Size = new Size(530, 68),
            ForeColor = UiTheme.TextMuted,
            Text = "Hỗ trợ Local Auth Relay + CDP Geo-Sync: tự đồng bộ Múi giờ (Timezone), Ngôn ngữ và tắt QUIC UDP tránh rò vùng Việt Nam."
        };
        page.Controls.Add(_lblProxyStatus);

        return page;
    }

    private TabPage BuildEnvironmentTab()
    {
        var page = new TabPage("3. Môi trường & Tiện ích") { BackColor = Color.White, Padding = new Padding(16) };
        var y = 12;

        AddLabel(page, "Mẫu User-Agent", 16, y);
        _cboUaPreset = new ComboBox
        {
            Location = new Point(16, y + 22),
            Width = 530,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboUaPreset.Items.AddRange(
        [
            "Mặc định gốc theo nhân Chrome/Edge trên máy (Khuyên dùng)",
            "Windows 11 — Chrome 134.0",
            "Windows 11 — Edge 134.0",
            "macOS Sequoia — Chrome 134.0",
            "Tuỳ chỉnh thủ công"
        ]);
        _cboUaPreset.SelectedIndexChanged += (_, _) =>
        {
            switch (_cboUaPreset.SelectedIndex)
            {
                case 0:
                    _txtUserAgent.Text = string.Empty;
                    break;
                case 1:
                    _txtUserAgent.Text = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";
                    break;
                case 2:
                    _txtUserAgent.Text = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36 Edg/134.0.0.0";
                    break;
                case 3:
                    _txtUserAgent.Text = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/134.0.0.0 Safari/537.36";
                    break;
            }
            UpdateSummaryPanel();
        };
        page.Controls.Add(_cboUaPreset);
        y += 56;

        _txtUserAgent = AddTextBox(page, 16, y, 530);
        _txtUserAgent.PlaceholderText = "Để trống = dùng User-Agent chuẩn gốc của trình duyệt";
        _txtUserAgent.TextChanged += (_, _) => UpdateSummaryPanel();
        y += 38;

        AddLabel(page, "Độ phân giải cửa sổ", 16, y);
        _cboResolution = new ComboBox
        {
            Location = new Point(16, y + 22),
            Width = 180,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboResolution.Items.AddRange(["1280 x 800", "1366 x 768", "1440 x 900", "1920 x 1080", "960 x 640", "500 x 800", "Tuỳ chỉnh"]);
        _cboResolution.SelectedIndexChanged += (_, _) =>
        {
            var txt = _cboResolution.SelectedItem?.ToString() ?? "";
            if (txt.Contains('x'))
            {
                var sp = txt.Split('x', StringSplitOptions.TrimEntries);
                if (int.TryParse(sp[0], out var w) && int.TryParse(sp[1], out var h))
                {
                    _numWidth.Value = w;
                    _numHeight.Value = h;
                }
            }
            UpdateSummaryPanel();
        };
        page.Controls.Add(_cboResolution);

        _numWidth = new NumericUpDown { Location = new Point(208, y + 22), Width = 80, Minimum = 320, Maximum = 3840, Value = 1280 };
        _numHeight = new NumericUpDown { Location = new Point(296, y + 22), Width = 80, Minimum = 320, Maximum = 2160, Value = 800 };
        _numWidth.ValueChanged += (_, _) => UpdateSummaryPanel();
        _numHeight.ValueChanged += (_, _) => UpdateSummaryPanel();
        page.Controls.Add(_numWidth);
        page.Controls.Add(_numHeight);

        AddLabel(page, "Ngôn ngữ (khi tắt tự động)", 390, y);
        _cboLanguage = new ComboBox
        {
            Location = new Point(390, y + 22),
            Width = 156,
            DropDownStyle = ComboBoxStyle.DropDown
        };
        _cboLanguage.Items.AddRange(["en-US,en", "ko-KR,ko", "ja-JP,ja", "vi-VN,vi", "en-GB,en", "zh-CN,zh"]);
        _cboLanguage.TextChanged += (_, _) => UpdateSummaryPanel();
        page.Controls.Add(_cboLanguage);
        y += 56;

        AddLabel(page, "Múi giờ (Timezone — để trống = Tự động theo IP Proxy)", 16, y);
        _cboTimezone = new ComboBox
        {
            Location = new Point(345, y - 3),
            Width = 201,
            DropDownStyle = ComboBoxStyle.DropDown
        };
        _cboTimezone.Items.AddRange(["", "Asia/Seoul", "Asia/Tokyo", "America/New_York", "America/Los_Angeles", "Europe/London", "Europe/Berlin", "Asia/Singapore", "Asia/Ho_Chi_Minh"]);
        _cboTimezone.TextChanged += (_, _) => UpdateSummaryPanel();
        page.Controls.Add(_cboTimezone);
        y += 28;

        _chkWebRtcSafe = new CheckBox
        {
            Text = "Ngăn rò rỉ IP cục bộ qua UDP WebRTC khi dùng Proxy",
            Location = new Point(16, y),
            AutoSize = true
        };
        _chkWebRtcSafe.CheckedChanged += (_, _) => UpdateSummaryPanel();
        page.Controls.Add(_chkWebRtcSafe);

        _chkMuteAudio = new CheckBox
        {
            Text = "Tắt âm thanh trình duyệt (Mute Audio)",
            Location = new Point(355, y),
            AutoSize = true
        };
        _chkMuteAudio.CheckedChanged += (_, _) => UpdateSummaryPanel();
        page.Controls.Add(_chkMuteAudio);
        y += 30;

        AddLabel(page, "Tham số dòng lệnh nâng cao (Custom Flags)", 16, y);
        _txtCustomArgs = AddTextBox(page, 16, y + 20, 530);
        _txtCustomArgs.PlaceholderText = "Ví dụ: --disable-notifications --start-maximized";
        y += 54;

        AddLabel(page, "Thư mục Extension riêng của Profile này (chứa manifest.json)", 16, y);
        _lstExtensions = new ListBox
        {
            Location = new Point(16, y + 20),
            Size = new Size(430, 82)
        };
        page.Controls.Add(_lstExtensions);

        var btnAddExt = UiTheme.CreateSecondaryButton("+ Thêm", 92, 30);
        btnAddExt.Location = new Point(454, y + 20);
        btnAddExt.Click += (_, _) =>
        {
            using var fbd = new FolderBrowserDialog { Description = "Chọn thư mục Extension đã giải nén (có file manifest.json)" };
            if (fbd.ShowDialog(this) == DialogResult.OK)
            {
                if (!BrowserRunnerService.IsValidExtensionFolder(fbd.SelectedPath))
                {
                    MessageBox.Show(this, "Thư mục đã chọn không chứa file manifest.json hợp lệ.", "Thiếu manifest.json", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (!_lstExtensions.Items.Contains(fbd.SelectedPath))
                {
                    _lstExtensions.Items.Add(fbd.SelectedPath);
                    UpdateSummaryPanel();
                }
            }
        };
        page.Controls.Add(btnAddExt);

        var btnRemExt = UiTheme.CreateSecondaryButton("Xoá", 92, 30);
        btnRemExt.Location = new Point(454, y + 56);
        btnRemExt.Click += (_, _) =>
        {
            if (_lstExtensions.SelectedIndex >= 0)
            {
                _lstExtensions.Items.RemoveAt(_lstExtensions.SelectedIndex);
                UpdateSummaryPanel();
            }
        };
        page.Controls.Add(btnRemExt);

        return page;
    }

    private Panel BuildSummaryPanel()
    {
        var card = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = UiTheme.SidebarBg,
            Padding = new Padding(16)
        };

        var lblHeader = new Label
        {
            Text = "TÓM TẮT PROFILE",
            Dock = DockStyle.Top,
            Height = 32,
            Font = UiTheme.FontBold,
            ForeColor = Color.FromArgb(96, 165, 250)
        };

        _lblSummaryContent = new Label
        {
            Dock = DockStyle.Fill,
            Font = UiTheme.FontRegular,
            ForeColor = Color.FromArgb(226, 232, 240),
            AutoEllipsis = true
        };

        card.Controls.Add(_lblSummaryContent);
        card.Controls.Add(lblHeader);
        return card;
    }

    private void PopulateFields()
    {
        _txtName.Text = _workingProfile.Name;

        int grpIdx = 0;
        for (int i = 0; i < _cboGroup.Items.Count; i++)
        {
            if (_cboGroup.Items[i] is ComboItem ci && ci.Id == _workingProfile.GroupId)
            {
                grpIdx = i;
                break;
            }
        }
        if (_cboGroup.Items.Count > 0) _cboGroup.SelectedIndex = grpIdx;

        _cboBrowser.SelectedIndex = (int)_workingProfile.BrowserType;
        _txtCustomBrowser.Text = _workingProfile.CustomBrowserPath;
        _txtCustomBrowser.Enabled = _workingProfile.BrowserType == BrowserEngineType.Custom;
        _btnBrowseExe.Enabled = _workingProfile.BrowserType == BrowserEngineType.Custom;

        _txtTags.Text = string.Join(", ", _workingProfile.Tags);
        _txtStartupUrl.Text = _workingProfile.StartupUrl;
        _chkRestoreSession.Checked = _workingProfile.RestoreLastSession;
        _txtNotes.Text = _workingProfile.Notes;

        ApplyProxyToInputs(_workingProfile.Proxy);
        _chkAutoGeoMatch.Checked = _workingProfile.AutoGeoMatchProxy;
        _cboSavedProxy.SelectedIndex = 0;

        _txtUserAgent.Text = _workingProfile.UserAgent;
        _cboUaPreset.SelectedIndex = string.IsNullOrWhiteSpace(_workingProfile.UserAgent) ? 0 : 4;
        _numWidth.Value = Math.Clamp(_workingProfile.WindowWidth, 320, 3840);
        _numHeight.Value = Math.Clamp(_workingProfile.WindowHeight, 320, 2160);
        _cboResolution.SelectedItem = $"{_workingProfile.WindowWidth} x {_workingProfile.WindowHeight}";
        if (_cboResolution.SelectedIndex < 0) _cboResolution.SelectedIndex = 6;

        _cboLanguage.Text = _workingProfile.Language;
        _cboTimezone.Text = _workingProfile.CustomTimezone;
        _chkWebRtcSafe.Checked = _workingProfile.DisableWebRtcUdpLeak;
        _chkMuteAudio.Checked = _workingProfile.MuteAudio;
        _txtCustomArgs.Text = _workingProfile.CustomLaunchArgs;

        _lstExtensions.Items.Clear();
        foreach (var ext in _workingProfile.ExtensionPaths)
            _lstExtensions.Items.Add(ext);

        // Fingerprint tab
        _chkSpoofFp.Checked = _workingProfile.SpoofFingerprint;
        _numFpSeed.Value = Math.Clamp(_workingProfile.FingerprintSeed, 0, int.MaxValue);
        _txtWebGlVendor.Text = _workingProfile.WebGlVendor;
        _txtWebGlRenderer.Text = _workingProfile.WebGlRenderer;
        _numHwConc.Value = Math.Clamp(_workingProfile.HardwareConcurrency, 1, 32);
        _numDevMem.Value = Math.Clamp(_workingProfile.DeviceMemoryGb, 1, 64);
        ToggleFingerprintInputs(_workingProfile.SpoofFingerprint);
    }

    private void ApplyProxyToInputs(ProxyConfig proxy)
    {
        _cboProxyProtocol.SelectedIndex = (int)proxy.Protocol;
        _txtProxyHost.Text = proxy.Host;
        _numProxyPort.Value = proxy.Port is > 0 and <= 65535 ? proxy.Port : 8080;
        _txtProxyUser.Text = proxy.Username;
        _txtProxyPass.Text = proxy.Password;
        ToggleProxyInputs();
    }

    private void ToggleProxyInputs()
    {
        bool enabled = _cboProxyProtocol.SelectedIndex > 0;
        _txtProxyHost.Enabled = enabled;
        _numProxyPort.Enabled = enabled;
        _txtProxyUser.Enabled = enabled;
        _txtProxyPass.Enabled = enabled;
        _btnTestProxy.Enabled = enabled;
    }

    private void ParseQuickProxyString()
    {
        var defaultProto = _cboProxyProtocol.SelectedIndex == 2 ? ProxyProtocol.Socks5 : ProxyProtocol.Http;
        if (ProxyConfig.TryParse(_txtQuickProxy.Text, defaultProto, out var parsed))
        {
            ApplyProxyToInputs(parsed);
            _lblProxyStatus.ForeColor = UiTheme.SuccessText;
            _lblProxyStatus.Text = $"Đã nhận diện: {parsed.Protocol.ToString().ToUpper()} — {parsed.Host}:{parsed.Port}" +
                                   (parsed.HasAuth ? $" (Có xác thực User: {parsed.Username})" : " (Không mật khẩu)");
            UpdateSummaryPanel();
        }
    }

    private ProxyConfig BuildCurrentProxyFromInputs()
    {
        var proto = (ProxyProtocol)Math.Max(0, _cboProxyProtocol.SelectedIndex);
        bool sameEndpoint = _workingProfile.Proxy.Host.Equals(_txtProxyHost.Text.Trim(), StringComparison.OrdinalIgnoreCase)
                            && _workingProfile.Proxy.Port == (int)_numProxyPort.Value;

        return new ProxyConfig
        {
            Protocol = proto,
            Host = _txtProxyHost.Text.Trim(),
            Port = (int)_numProxyPort.Value,
            Username = _txtProxyUser.Text.Trim(),
            Password = _txtProxyPass.Text,
            LastKnownIp = sameEndpoint ? _workingProfile.Proxy.LastKnownIp : string.Empty,
            LastKnownCountry = sameEndpoint ? _workingProfile.Proxy.LastKnownCountry : string.Empty,
            LastKnownCity = sameEndpoint ? _workingProfile.Proxy.LastKnownCity : string.Empty,
            LastKnownTimezone = sameEndpoint ? _workingProfile.Proxy.LastKnownTimezone : string.Empty,
            LastKnownLat = sameEndpoint ? _workingProfile.Proxy.LastKnownLat : null,
            LastKnownLon = sameEndpoint ? _workingProfile.Proxy.LastKnownLon : null,
            LastLatencyMs = sameEndpoint ? _workingProfile.Proxy.LastLatencyMs : 0,
            LastCheckedAt = sameEndpoint ? _workingProfile.Proxy.LastCheckedAt : null
        };
    }

    private async Task TestProxyClickedAsync()
    {
        var proxy = BuildCurrentProxyFromInputs();
        if (!proxy.IsEnabled)
        {
            _lblProxyStatus.ForeColor = UiTheme.DangerText;
            _lblProxyStatus.Text = "Vui lòng nhập đầy đủ Host và Port hợp lệ trước khi kiểm tra.";
            return;
        }

        _btnTestProxy.Enabled = false;
        _lblProxyStatus.ForeColor = UiTheme.TextPrimary;
        _lblProxyStatus.Text = "Đang kiểm tra kết nối & định vị vùng địa lý Proxy...";

        try
        {
            var res = await ProxyChecker.CheckAsync(proxy);
            if (res.Success)
            {
                _workingProfile.Proxy = proxy;
                res.ApplyTo(_workingProfile.Proxy);

                _lblProxyStatus.ForeColor = res.IsDatacenterHosting ? UiTheme.WarningText : UiTheme.SuccessText;
                string ispBadge = res.IsDatacenterHosting
                    ? $"⚠ CẢNH BÁO: IP Máy chủ ảo Datacenter/VPS ({res.IspName}) — Rất dễ dính Shadowban TikTok! Hãy đổi sang IP Dân cư (ISP)."
                    : $"✔ IP Nhà mạng Dân cư sạch ({(string.IsNullOrEmpty(res.IspName) ? "ISP" : res.IspName)})";
                _lblProxyStatus.Text =
                    $"✔ Kết nối tốt! IP: {res.IpAddress} ({res.CountryCode}{(string.IsNullOrEmpty(res.City) ? "" : $" - {res.City}")}) — Múi giờ: {res.Timezone} ({res.LatencyMs} ms)\n" +
                    ispBadge;
            }
            else
            {
                _lblProxyStatus.ForeColor = UiTheme.DangerText;
                _lblProxyStatus.Text = $"✖ Lỗi Proxy: {res.ErrorMessage}";
            }
        }
        finally
        {
            _btnTestProxy.Enabled = true;
            UpdateSummaryPanel();
        }
    }

    private void UpdateSummaryPanel()
    {
        if (_lblSummaryContent == null) return;

        var engine = _cboBrowser?.SelectedIndex switch
        {
            1 => "Microsoft Edge",
            2 => "Chromium Tuỳ chỉnh",
            3 => "Fingerprint-Chromium 150 (C++)",
            _ => "Google Chrome"
        };
        var groupName = (_cboGroup?.SelectedItem as ComboItem)?.Text ?? "Mặc định";
        var proxy = _cboProxyProtocol != null ? BuildCurrentProxyFromInputs() : _workingProfile.Proxy;
        var uaInfo = string.IsNullOrWhiteSpace(_txtUserAgent?.Text) ? "Gốc theo trình duyệt" : "Tuỳ chỉnh";
        bool autoGeo = _chkAutoGeoMatch?.Checked ?? true;
        var tzDisplay = !string.IsNullOrWhiteSpace(_cboTimezone?.Text)
            ? _cboTimezone.Text
            : (proxy.IsEnabled && autoGeo
                ? (!string.IsNullOrWhiteSpace(proxy.LastKnownTimezone) ? $"{proxy.LastKnownTimezone} (Theo IP)" : "Tự động theo IP")
                : "Theo máy tính");
        var langDisplay = proxy.IsEnabled && autoGeo
            ? (!string.IsNullOrWhiteSpace(proxy.LastKnownCountry)
                ? $"{GeoLocaleHelper.ResolveByCountry(proxy.LastKnownCountry).PrimaryLocale} (Theo IP {proxy.LastKnownCountry})"
                : "Tự động theo IP Proxy")
            : (_cboLanguage?.Text ?? "en-US,en");

        int sharedExtCount = _storage.Db.SharedExtensions.Count(e => e.EnabledForAll);
        int localExtCount = _lstExtensions?.Items.Count ?? 0;

        _lblSummaryContent.Text =
            $"• ID thư mục: {_workingProfile.Id}\n\n" +
            $"• Tên: {_txtName?.Text}\n" +
            $"• Nhóm: {groupName}\n" +
            $"• Nhân chạy: {engine}\n\n" +
            $"• Cửa sổ: {_numWidth?.Value ?? 1280} x {_numHeight?.Value ?? 800}\n" +
            $"• Múi giờ: {tzDisplay}\n" +
            $"• Ngôn ngữ: {langDisplay}\n" +
            $"• User-Agent: {uaInfo}\n" +
            $"• WebRTC/QUIC: {(_chkWebRtcSafe?.Checked == true ? "Khoá rò IP" : "Mặc định")}\n\n" +
            $"• Proxy: {proxy.ToDisplayString()}\n" +
            $"• Tiện ích nạp: {sharedExtCount} chung + {localExtCount} riêng";
    }

    private void OnSaveClicked()
    {
        if (string.IsNullOrWhiteSpace(_txtName.Text))
        {
            MessageBox.Show(this, "Vui lòng nhập Tên Profile.", "Thiếu thông tin", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var proxy = BuildCurrentProxyFromInputs();
        if (proxy.Protocol != ProxyProtocol.None && (string.IsNullOrWhiteSpace(proxy.Host) || proxy.Port <= 0))
        {
            MessageBox.Show(this, "Cấu hình Proxy thiếu Host hoặc Port.", "Lỗi Proxy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _workingProfile.Name = _txtName.Text.Trim();
        _workingProfile.GroupId = (_cboGroup.SelectedItem as ComboItem)?.Id ?? "default";
        _workingProfile.BrowserType = (BrowserEngineType)Math.Clamp(_cboBrowser.SelectedIndex, 0, 3);
        _workingProfile.CustomBrowserPath = _txtCustomBrowser.Text.Trim();
        _workingProfile.Tags = _txtTags.Text
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _workingProfile.StartupUrl = _txtStartupUrl.Text.Trim();
        _workingProfile.RestoreLastSession = _chkRestoreSession.Checked;
        _workingProfile.Notes = _txtNotes.Text.Trim();

        _workingProfile.Proxy = proxy;
        _workingProfile.AutoGeoMatchProxy = _chkAutoGeoMatch.Checked;
        _workingProfile.CustomTimezone = _cboTimezone.Text.Trim();
        _workingProfile.UserAgent = _txtUserAgent.Text.Trim();
        _workingProfile.WindowWidth = (int)_numWidth.Value;
        _workingProfile.WindowHeight = (int)_numHeight.Value;
        _workingProfile.Language = string.IsNullOrWhiteSpace(_cboLanguage.Text) ? "en-US,en" : _cboLanguage.Text.Trim();
        _workingProfile.DisableWebRtcUdpLeak = _chkWebRtcSafe.Checked;
        _workingProfile.MuteAudio = _chkMuteAudio.Checked;
        _workingProfile.CustomLaunchArgs = _txtCustomArgs.Text.Trim();
        _workingProfile.ExtensionPaths = _lstExtensions.Items.Cast<string>().ToList();

        // Fingerprint
        _workingProfile.SpoofFingerprint = _chkSpoofFp.Checked;
        _workingProfile.FingerprintSeed = (int)_numFpSeed.Value;
        _workingProfile.WebGlVendor = _txtWebGlVendor.Text.Trim();
        _workingProfile.WebGlRenderer = _txtWebGlRenderer.Text.Trim();
        _workingProfile.HardwareConcurrency = (int)_numHwConc.Value;
        _workingProfile.DeviceMemoryGb = (int)_numDevMem.Value;

        DialogResult = DialogResult.OK;
    }

    private TabPage BuildFingerprintTab()
    {
        var page = new TabPage("4. Fingerprint & Bảo mật") { BackColor = Color.White, Padding = new Padding(16) };
        var y = 14;

        // ── Enable toggle ──────────────────────────────────────────────────────
        _chkSpoofFp = new CheckBox
        {
            Text = "🛡 Bật giả lập Fingerprint (Canvas / WebGL / Audio / Navigator)",
            Location = new Point(16, y),
            AutoSize = true,
            Font = UiTheme.FontRegular,
            Checked = true
        };
        _chkSpoofFp.CheckedChanged += (_, _) => ToggleFingerprintInputs(_chkSpoofFp.Checked);
        page.Controls.Add(_chkSpoofFp);
        y += 32;

        AddLabel(page, "Seed cố định (0 = tự động theo session)", 16, y);
        _numFpSeed = new NumericUpDown
        {
            Location = new Point(16, y + 20),
            Width = 180,
            Minimum = 0,
            Maximum = int.MaxValue,
            Value = 0,
            Font = UiTheme.FontRegular
        };
        page.Controls.Add(_numFpSeed);
        y += 60;

        // ── WebGL preset picker ───────────────────────────────────────────────
        AddLabel(page, "Preset GPU (chọn hoặc nhập tay bên dưới)", 16, y);
        _cboWebGlPreset = new ComboBox
        {
            Location = new Point(16, y + 20),
            Width = 400,
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = UiTheme.FontRegular
        };
        var gpuPresets = new[]
        {
            ("Tự động theo Seed (Windows ANGLE Direct3D11 chuẩn)", "", ""),
            ("NVIDIA GeForce RTX 3060 (Windows ANGLE)", "Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce RTX 3060 (0x00002504) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
            ("NVIDIA GeForce RTX 4060 (Windows ANGLE)", "Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce RTX 4060 (0x00002882) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
            ("NVIDIA GeForce RTX 3070 (Windows ANGLE)", "Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce RTX 3070 (0x00002484) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
            ("NVIDIA GeForce GTX 1660 SUPER (Windows ANGLE)", "Google Inc. (NVIDIA)", "ANGLE (NVIDIA, NVIDIA GeForce GTX 1660 SUPER (0x000021C4) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
            ("AMD Radeon RX 6600 (Windows ANGLE)", "Google Inc. (AMD)", "ANGLE (AMD, AMD Radeon RX 6600 (0x000073FF) Direct3D11 vs_5_0 ps_5_0, D3D11)"),
            ("Intel UHD Graphics 770 (Windows ANGLE)", "Google Inc. (Intel)", "ANGLE (Intel, Intel(R) UHD Graphics 770 (0x00004680) Direct3D11 vs_5_0 ps_5_0, D3D11)")
        };
        foreach (var (label, _, _) in gpuPresets)
            _cboWebGlPreset.Items.Add(label);
        _cboWebGlPreset.SelectedIndex = 0;
        _cboWebGlPreset.SelectedIndexChanged += (_, _) =>
        {
            int idx = _cboWebGlPreset.SelectedIndex;
            if (idx > 0 && idx < gpuPresets.Length)
            {
                _txtWebGlVendor.Text = gpuPresets[idx].Item2;
                _txtWebGlRenderer.Text = gpuPresets[idx].Item3;
            }
        };
        page.Controls.Add(_cboWebGlPreset);
        y += 60;

        AddLabel(page, "WebGL Vendor (Để trống = Tự động Windows ANGLE chuẩn)", 16, y);
        _txtWebGlVendor = AddTextBox(page, 16, y + 20, 350);
        _txtWebGlVendor.PlaceholderText = "Google Inc. (NVIDIA)";
        y += 60;

        AddLabel(page, "WebGL Renderer (Để trống = Tự động Windows ANGLE chuẩn)", 16, y);
        _txtWebGlRenderer = AddTextBox(page, 16, y + 20, 500);
        _txtWebGlRenderer.PlaceholderText = "ANGLE (NVIDIA, NVIDIA GeForce RTX 3060 (0x00002504) Direct3D11 vs_5_0 ps_5_0, D3D11)";
        y += 60;

        // ── Navigator properties ───────────────────────────────────────────────
        AddLabel(page, "navigator.hardwareConcurrency (CPU threads)", 16, y);
        _numHwConc = new NumericUpDown
        {
            Location = new Point(16, y + 20),
            Width = 100,
            Minimum = 1,
            Maximum = 32,
            Value = 4,
            Font = UiTheme.FontRegular
        };
        page.Controls.Add(_numHwConc);

        AddLabel(page, "navigator.deviceMemory (GB)", 300, y);
        _numDevMem = new NumericUpDown
        {
            Location = new Point(300, y + 20),
            Width = 100,
            Minimum = 1,
            Maximum = 64,
            Value = 8,
            Font = UiTheme.FontRegular
        };
        page.Controls.Add(_numDevMem);
        y += 60;

        // Info note
        var lblNote = new Label
        {
            Location = new Point(16, y),
            Size = new Size(600, 60),
            Font = new Font(UiTheme.FontRegular.FontFamily, 8f),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "ℹ️  Canvas toDataURL, WebGL getParameter (Vendor/Renderer), AudioContext sampleRate,\n" +
                   "navigator.hardwareConcurrency & deviceMemory được tiêm vào mọi tab + iframe + worker\n" +
                   "qua CDP Page.addScriptToEvaluateOnNewDocument — riêng biệt mỗi Profile."
        };
        page.Controls.Add(lblNote);

        return page;
    }

    private void ToggleFingerprintInputs(bool enabled)
    {
        if (_numFpSeed == null) return;
        _numFpSeed.Enabled = enabled;
        _cboWebGlPreset.Enabled = enabled;
        _txtWebGlVendor.Enabled = enabled;
        _txtWebGlRenderer.Enabled = enabled;
        _numHwConc.Enabled = enabled;
        _numDevMem.Enabled = enabled;
    }

    private static void AddLabel(Control parent, string text, int x, int y)    {        parent.Controls.Add(new Label
        {
            Text = text,
            Location = new Point(x, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = Color.FromArgb(51, 65, 85)
        });
    }

    private static TextBox AddTextBox(Control parent, int x, int y, int width)
    {
        var tb = new TextBox
        {
            Location = new Point(x, y),
            Width = width,
            Font = UiTheme.FontRegular
        };
        parent.Controls.Add(tb);
        return tb;
    }

    private sealed record ComboItem(string Id, string Text)
    {
        public override string ToString() => Text;
    }
}
