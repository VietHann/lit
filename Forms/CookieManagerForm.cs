using LiteLogin.Models;
using LiteLogin.Services;
using LiteLogin.UI;

namespace LiteLogin.Forms;

public sealed class CookieManagerForm : Form
{
    private readonly BrowserProfile _profile;
    private readonly StorageService _storage;
    private readonly BrowserRunnerService _runner;

    private TextBox _txtCookieData = null!;
    private TextBox _txtFallbackDomain = null!;
    private Label _lblStatus = null!;
    private Button _btnExport = null!;
    private Button _btnImport = null!;

    public CookieManagerForm(BrowserProfile profile, StorageService storage, BrowserRunnerService runner)
    {
        _profile = profile;
        _storage = storage;
        _runner = runner;
        InitializeUi();
    }

    private void InitializeUi()
    {
        Text = $"Quản lý Cookie — {_profile.Name}";
        Size = new Size(740, 560);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = Color.White;
        Font = UiTheme.FontRegular;

        var lblGuide = new Label
        {
            Location = new Point(18, 14),
            Size = new Size(690, 38),
            ForeColor = UiTheme.TextMuted,
            Text = "Hỗ trợ đầy đủ 3 chuẩn: JSON Array (GenLogin / EditThisCookie / J2Team), Netscape Cookie File, hoặc chuỗi Header (c_user=...; xs=...). Hoạt động trực tiếp qua CDP kể cả khi Profile đang đóng hay đang chạy."
        };
        Controls.Add(lblGuide);

        var topBar = new Panel { Location = new Point(18, 56), Size = new Size(690, 38) };

        _btnExport = UiTheme.CreatePrimaryButton("⬇ Xuất Cookie từ Profile", 195, 34);
        _btnExport.Location = new Point(0, 0);
        _btnExport.Click += async (_, _) => await HandleExportAsync();
        topBar.Controls.Add(_btnExport);

        var btnLoadFile = UiTheme.CreateSecondaryButton("📂 Mở từ file...", 125, 34);
        btnLoadFile.Location = new Point(205, 0);
        btnLoadFile.Click += (_, _) =>
        {
            using var ofd = new OpenFileDialog { Filter = "Cookie Files (*.json;*.txt)|*.json;*.txt|All files (*.*)|*.*" };
            if (ofd.ShowDialog(this) == DialogResult.OK)
            {
                _txtCookieData.Text = File.ReadAllText(ofd.FileName);
                _lblStatus.Text = $"Đã nạp nội dung từ file: {Path.GetFileName(ofd.FileName)}";
            }
        };
        topBar.Controls.Add(btnLoadFile);

        var btnSaveFile = UiTheme.CreateSecondaryButton("💾 Lưu ra file .json", 145, 34);
        btnSaveFile.Location = new Point(338, 0);
        btnSaveFile.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_txtCookieData.Text)) return;
            using var sfd = new SaveFileDialog
            {
                FileName = $"cookies_{_profile.Id}.json",
                Filter = "JSON Cookie (*.json)|*.json|Text File (*.txt)|*.txt"
            };
            if (sfd.ShowDialog(this) == DialogResult.OK)
            {
                File.WriteAllText(sfd.FileName, _txtCookieData.Text);
                _lblStatus.Text = $"Đã lưu Cookie ra: {sfd.FileName}";
            }
        };
        topBar.Controls.Add(btnSaveFile);

        var btnCopy = UiTheme.CreateSecondaryButton("📋 Sao chép", 110, 34);
        btnCopy.Location = new Point(491, 0);
        btnCopy.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_txtCookieData.Text))
            {
                Clipboard.SetText(_txtCookieData.Text);
                _lblStatus.Text = "Đã sao chép Cookie vào Clipboard.";
            }
        };
        topBar.Controls.Add(btnCopy);
        Controls.Add(topBar);

        _txtCookieData = new TextBox
        {
            Location = new Point(18, 102),
            Size = new Size(690, 330),
            Multiline = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = UiTheme.FontMono,
            PlaceholderText = "Dán JSON Cookie, Netscape Cookie, hoặc chuỗi key=value; vào đây để Nạp vào Profile — hoặc bấm [Xuất Cookie từ Profile] ở trên..."
        };
        Controls.Add(_txtCookieData);

        Controls.Add(new Label
        {
            Text = "Domain mặc định (chỉ dùng khi dán chuỗi thô key=value;):",
            Location = new Point(18, 444),
            AutoSize = true,
            Font = UiTheme.FontSmall
        });

        _txtFallbackDomain = new TextBox
        {
            Location = new Point(332, 440),
            Width = 155,
            Text = ".facebook.com"
        };
        Controls.Add(_txtFallbackDomain);

        _btnImport = UiTheme.CreateSuccessButton("⬆ Nạp Cookie vào Profile", 205, 36);
        _btnImport.Location = new Point(503, 435);
        _btnImport.Click += async (_, _) => await HandleImportAsync();
        Controls.Add(_btnImport);

        _lblStatus = new Label
        {
            Location = new Point(18, 482),
            Size = new Size(690, 28),
            ForeColor = UiTheme.TextPrimary,
            Font = UiTheme.FontBold,
            Text = "Sẵn sàng."
        };
        Controls.Add(_lblStatus);
    }

    private async Task HandleExportAsync()
    {
        ToggleBusy(true, "Đang trích xuất Cookie từ Profile...");
        try
        {
            int debugPort = _runner.GetActiveDebugPort(_profile.Id);
            var cookies = await CdpCookieService.ExportCookiesAsync(_profile, _storage, debugPort);
            _txtCookieData.Text = CdpCookieService.SerializeCookiesJson(cookies);
            _lblStatus.ForeColor = UiTheme.SuccessText;
            _lblStatus.Text = $"✔ Đã xuất thành công {cookies.Count} cookies từ Profile [{_profile.Name}].";
        }
        catch (Exception ex)
        {
            _lblStatus.ForeColor = UiTheme.DangerText;
            _lblStatus.Text = $"✖ Lỗi xuất Cookie: {ex.Message}";
        }
        finally
        {
            ToggleBusy(false);
        }
    }

    private async Task HandleImportAsync()
    {
        var parsed = CdpCookieService.ParseFlexibleCookies(_txtCookieData.Text, _txtFallbackDomain.Text);
        if (parsed.Count == 0)
        {
            _lblStatus.ForeColor = UiTheme.DangerText;
            _lblStatus.Text = "✖ Không tìm thấy Cookie hợp lệ nào từ dữ liệu đã nhập.";
            return;
        }

        ToggleBusy(true, $"Đang nạp {parsed.Count} cookies vào Profile...");
        try
        {
            int debugPort = _runner.GetActiveDebugPort(_profile.Id);
            int written = await CdpCookieService.ImportCookiesAsync(_profile, _storage, debugPort, parsed);
            _lblStatus.ForeColor = UiTheme.SuccessText;
            _lblStatus.Text = $"✔ Đã nạp thành công {written} cookies vào Profile [{_profile.Name}]!";
        }
        catch (Exception ex)
        {
            _lblStatus.ForeColor = UiTheme.DangerText;
            _lblStatus.Text = $"✖ Lỗi nạp Cookie: {ex.Message}";
        }
        finally
        {
            ToggleBusy(false);
        }
    }

    private void ToggleBusy(bool busy, string? msg = null)
    {
        _btnExport.Enabled = !busy;
        _btnImport.Enabled = !busy;
        Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        if (msg != null)
        {
            _lblStatus.ForeColor = UiTheme.Primary;
            _lblStatus.Text = msg;
        }
    }
}
