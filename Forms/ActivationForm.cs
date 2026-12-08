using LiteLogin.Services;
using LiteLogin.UI;

namespace LiteLogin.Forms;

public sealed class ActivationForm : Form
{
    private TextBox _txtHwid = null!;
    private TextBox _txtLicenseKey = null!;
    private Label _lblMessage = null!;
    private readonly bool _isSwitchKeyMode;

    public ActivationForm(string? initialReason = null, bool isSwitchKeyMode = false)
    {
        _isSwitchKeyMode = isSwitchKeyMode;
        InitializeUi(initialReason);
    }

    private void InitializeUi(string? initialReason)
    {
        Text = "Kích hoạt Bản quyền — LiteLogin";
        Size = new Size(580, 455);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = !_isSwitchKeyMode;
        BackColor = Color.White;
        Font = UiTheme.FontRegular;

        try
        {
            if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
                Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
        }
        catch { }

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 84,
            BackColor = UiTheme.SidebarBg,
            Padding = new Padding(22, 16, 22, 14)
        };
        header.Controls.Add(new Label
        {
            Text = "🔐 Xác thực Bản quyền LiteLogin",
            Location = new Point(22, 14),
            AutoSize = true,
            Font = UiTheme.FontBrand,
            ForeColor = Color.White
        });
        header.Controls.Add(new Label
        {
            Text = "Ứng dụng yêu cầu khóa cấp phép hợp lệ từ quản trị viên để sử dụng.",
            Location = new Point(24, 48),
            AutoSize = true,
            Font = UiTheme.FontSmall,
            ForeColor = Color.FromArgb(148, 163, 184)
        });
        Controls.Add(header);

        int y = 102;
        Controls.Add(new Label
        {
            Text = "1. Mã định danh thiết bị của bạn (Gửi mã này cho chủ phần mềm):",
            Location = new Point(24, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.TextPrimary
        });

        _txtHwid = new TextBox
        {
            Location = new Point(24, y + 24),
            Width = 375,
            ReadOnly = true,
            Text = LicenseGuardService.GetHardwareId(),
            Font = new Font("Consolas", 11.5f, FontStyle.Bold),
            BackColor = Color.FromArgb(241, 245, 249),
            ForeColor = UiTheme.Primary,
            TextAlign = HorizontalAlignment.Center
        };
        Controls.Add(_txtHwid);

        var btnCopyHwid = UiTheme.CreateSecondaryButton("📋 Sao chép Mã máy", 135, 30);
        btnCopyHwid.Location = new Point(408, y + 23);
        btnCopyHwid.Click += (_, _) =>
        {
            Clipboard.SetText(_txtHwid.Text);
            _lblMessage.ForeColor = UiTheme.SuccessText;
            _lblMessage.Text = "✔ Đã sao chép Mã máy vào Clipboard! Hãy gửi cho Admin để nhận Key.";
        };
        Controls.Add(btnCopyHwid);
        y += 72;

        Controls.Add(new Label
        {
            Text = "2. Dán Khóa kích hoạt bản quyền (LLK1...) vào ô bên dưới:",
            Location = new Point(24, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.TextPrimary
        });

        _txtLicenseKey = new TextBox
        {
            Location = new Point(24, y + 24),
            Size = new Size(518, 108),
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Font = UiTheme.FontMono,
            PlaceholderText = "LLK1.eyJ..."
        };
        Controls.Add(_txtLicenseKey);
        y += 144;

        _lblMessage = new Label
        {
            Location = new Point(24, y),
            Size = new Size(518, 38),
            Font = UiTheme.FontSmallBold,
            ForeColor = string.IsNullOrWhiteSpace(initialReason) ? UiTheme.TextMuted : UiTheme.DangerText,
            Text = string.IsNullOrWhiteSpace(initialReason)
                ? (LicenseGuardService.CurrentLicense != null
                    ? $"Đang kích hoạt: {LicenseGuardService.FormatLicenseSummary(LicenseGuardService.CurrentLicense)}"
                    : "Chưa có bản quyền trên thiết bị này.")
                : initialReason
        };
        Controls.Add(_lblMessage);
        y += 44;

        var btnActivate = UiTheme.CreatePrimaryButton("🔓 Kích hoạt Bản quyền", 195, 38);
        btnActivate.Location = new Point(347, y);
        btnActivate.Click += (_, _) => OnActivateClicked();
        Controls.Add(btnActivate);

        var btnExit = UiTheme.CreateSecondaryButton(_isSwitchKeyMode ? "Đóng" : "Thoát", 100, 38);
        btnExit.Location = new Point(236, y);
        btnExit.Click += (_, _) => DialogResult = DialogResult.Cancel;
        Controls.Add(btnExit);
    }

    private void OnActivateClicked()
    {
        if (LicenseGuardService.ActivateAndSaveLicense(_txtLicenseKey.Text, out var payload, out var msg))
        {
            MessageBox.Show(
                this,
                $"🎉 Kích hoạt thành công!\n\n• Khách hàng: {payload!.Customer}\n• Thiết bị: {payload.HardwareId}\n• Thời hạn: {(payload.IsLifetime ? "Vĩnh viễn" : payload.ExpiresLocal.ToString("dd/MM/yyyy HH:mm"))}",
                "LiteLogin Bản quyền",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            DialogResult = DialogResult.OK;
        }
        else
        {
            _lblMessage.ForeColor = UiTheme.DangerText;
            _lblMessage.Text = $"✖ {msg}";
        }
    }
}
