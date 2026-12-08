using LiteLogin.Models;
using LiteLogin.Services;
using LiteLogin.UI;

namespace LiteLogin.Forms;

public sealed class BulkCreateForm : Form
{
    private readonly StorageService _storage;
    private NumericUpDown _numCount = null!;
    private TextBox _txtPrefix = null!;
    private ComboBox _cboGroup = null!;
    private ComboBox _cboBrowser = null!;
    private TextBox _txtTags = null!;
    private TextBox _txtStartupUrl = null!;
    private ComboBox _cboDefaultProto = null!;
    private TextBox _txtProxyLines = null!;

    public List<BrowserProfile> CreatedProfiles { get; } = [];

    public BulkCreateForm(StorageService storage)
    {
        _storage = storage;
        InitializeUi();
    }

    private void InitializeUi()
    {
        Text = "Tạo nhanh hàng loạt Profile — LiteLogin";
        Size = new Size(640, 560);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = Color.White;
        Font = UiTheme.FontRegular;

        int y = 18;
        AddLabel("Số lượng Profile muốn tạo:", 20, y);
        _numCount = new NumericUpDown
        {
            Location = new Point(20, y + 22),
            Width = 140,
            Minimum = 1,
            Maximum = 500,
            Value = 10
        };
        Controls.Add(_numCount);

        AddLabel("Tiền tố tên Profile:", 180, y);
        _txtPrefix = new TextBox
        {
            Location = new Point(180, y + 22),
            Width = 220,
            Text = "Account #"
        };
        Controls.Add(_txtPrefix);

        AddLabel("Nhân trình duyệt:", 420, y);
        _cboBrowser = new ComboBox
        {
            Location = new Point(420, y + 22),
            Width = 180,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboBrowser.Items.AddRange(["Google Chrome", "Microsoft Edge"]);
        _cboBrowser.SelectedIndex = _storage.Db.Settings.DefaultBrowser == BrowserEngineType.Edge ? 1 : 0;
        Controls.Add(_cboBrowser);
        y += 64;

        AddLabel("Nhóm lưu trữ:", 20, y);
        _cboGroup = new ComboBox
        {
            Location = new Point(20, y + 22),
            Width = 220,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        foreach (var g in _storage.Db.Groups)
            _cboGroup.Items.Add(new GroupItem(g.Id, g.Name));
        if (_cboGroup.Items.Count > 0) _cboGroup.SelectedIndex = 0;
        Controls.Add(_cboGroup);

        AddLabel("Tags chung (phân tách dấu phẩy):", 260, y);
        _txtTags = new TextBox
        {
            Location = new Point(260, y + 22),
            Width = 340,
            PlaceholderText = "clone, batch1"
        };
        Controls.Add(_txtTags);
        y += 64;

        AddLabel("URL mở mặc định (không bắt buộc):", 20, y);
        _txtStartupUrl = new TextBox
        {
            Location = new Point(20, y + 22),
            Width = 580,
            Text = _storage.Db.Settings.DefaultStartupUrl
        };
        Controls.Add(_txtStartupUrl);
        y += 64;

        AddLabel("Danh sách Proxy gắn tự động (mỗi dòng 1 Proxy: host:port:user:pass — để trống nếu không dùng):", 20, y);
        _cboDefaultProto = new ComboBox
        {
            Location = new Point(470, y - 4),
            Width = 130,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboDefaultProto.Items.AddRange(["Mặc định HTTP", "Mặc định SOCKS5"]);
        _cboDefaultProto.SelectedIndex = 0;
        Controls.Add(_cboDefaultProto);

        _txtProxyLines = new TextBox
        {
            Location = new Point(20, y + 24),
            Size = new Size(580, 175),
            Multiline = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = UiTheme.FontMono,
            PlaceholderText = "103.10.20.30:8080:user1:pass1\r\nsocks5://45.11.22.33:1080:user2:pass2"
        };
        Controls.Add(_txtProxyLines);
        y += 215;

        var btnCreate = UiTheme.CreatePrimaryButton("⚡ Tạo hàng loạt ngay", 180, 38);
        btnCreate.Location = new Point(420, y);
        btnCreate.Click += (_, _) => ExecuteBulkCreate();
        Controls.Add(btnCreate);

        var btnCancel = UiTheme.CreateSecondaryButton("Huỷ", 100, 38);
        btnCancel.Location = new Point(310, y);
        btnCancel.Click += (_, _) => DialogResult = DialogResult.Cancel;
        Controls.Add(btnCancel);
    }

    private void ExecuteBulkCreate()
    {
        int count = (int)_numCount.Value;
        var prefix = string.IsNullOrWhiteSpace(_txtPrefix.Text) ? "Profile #" : _txtPrefix.Text;
        var groupId = (_cboGroup.SelectedItem as GroupItem)?.Id ?? "default";
        var browser = _cboBrowser.SelectedIndex == 1 ? BrowserEngineType.Edge : BrowserEngineType.Chrome;
        var tags = _txtTags.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var defaultProto = _cboDefaultProto.SelectedIndex == 1 ? ProxyProtocol.Socks5 : ProxyProtocol.Http;

        var parsedProxies = new List<ProxyConfig>();
        var rawLines = _txtProxyLines.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in rawLines)
        {
            if (ProxyConfig.TryParse(line, defaultProto, out var p))
                parsedProxies.Add(p);
        }

        int startNumber = _storage.Db.Profiles.Count + 1;
        for (int i = 0; i < count; i++)
        {
            var prof = new BrowserProfile
            {
                Name = $"{prefix}{startNumber + i}",
                GroupId = groupId,
                BrowserType = browser,
                Tags = [.. tags],
                StartupUrl = _txtStartupUrl.Text.Trim(),
                Language = _storage.Db.Settings.DefaultLanguage,
                WindowWidth = _storage.Db.Settings.DefaultWindowWidth,
                WindowHeight = _storage.Db.Settings.DefaultWindowHeight
            };

            if (parsedProxies.Count > 0)
            {
                prof.Proxy = parsedProxies[i % parsedProxies.Count].Clone();
            }

            _storage.AddProfile(prof);
            CreatedProfiles.Add(prof);
        }

        DialogResult = DialogResult.OK;
    }

    private void AddLabel(string text, int x, int y)
    {
        Controls.Add(new Label
        {
            Text = text,
            Location = new Point(x, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = Color.FromArgb(51, 65, 85)
        });
    }

    private sealed record GroupItem(string Id, string Name)
    {
        public override string ToString() => Name;
    }
}
