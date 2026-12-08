using System.Diagnostics;
using System.Reflection;
using Microsoft.Win32;

namespace LiteLogin.Setup;

internal static class SetupProgram
{
    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            PerformUninstall();
            return 0;
        }

        if (args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase)))
        {
            var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LiteLogin");
            InstallEngine.ExecuteInstall(defaultDir, createDesktopShortcut: true, createStartMenuShortcut: true, migrateExistingData: true, launchAfter: false);
            return 0;
        }

        Application.Run(new InstallerForm());
        return 0;
    }

    private static void PerformUninstall()
    {
        var installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LiteLogin");
        var ans = MessageBox.Show(
            "Bạn có muốn gỡ cài đặt ứng dụng LiteLogin khỏi Windows không?\n(Lưu ý: Chọn Yes chỉ gỡ phần mềm và Shortcut, thư mục Data chứa Profile sẽ được giữ an toàn nếu bạn không xoá thủ công).",
            "Gỡ cài đặt LiteLogin",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);

        if (ans != DialogResult.Yes) return;

        foreach (var p in Process.GetProcessesByName("LiteLogin"))
        {
            try { p.Kill(); p.WaitForExit(2000); } catch { }
        }

        try
        {
            var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LiteLogin.lnk");
            if (File.Exists(desktopLnk)) File.Delete(desktopLnk);

            var startMenuLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "LiteLogin.lnk");
            if (File.Exists(startMenuLnk)) File.Delete(startMenuLnk);

            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\LiteLogin", throwOnMissingSubKey: false);

            var exePath = Path.Combine(installDir, "LiteLogin.exe");
            if (File.Exists(exePath)) File.Delete(exePath);
        }
        catch { }

        MessageBox.Show("Đã gỡ cài đặt LiteLogin hoàn tất.", "LiteLogin", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}

public static class InstallEngine
{
    public static string ExecuteInstall(
        string installDir,
        bool createDesktopShortcut,
        bool createStartMenuShortcut,
        bool migrateExistingData,
        bool launchAfter)
    {
        // Close running LiteLogin instance if updating
        foreach (var p in Process.GetProcessesByName("LiteLogin"))
        {
            try { p.CloseMainWindow(); p.WaitForExit(1500); if (!p.HasExited) p.Kill(); } catch { }
        }

        Directory.CreateDirectory(installDir);
        var targetExe = Path.Combine(installDir, "LiteLogin.exe");

        using (var resStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("LiteLogin.Payload.exe")
               ?? throw new InvalidOperationException("Không tìm thấy gói thực thi bên trong bộ cài."))
        using (var fs = File.Create(targetExe))
        {
            resStream.CopyTo(fs);
        }

        // Extract signed integrity & security policy file (litelogin.guard)
        var guardRes = Assembly.GetExecutingAssembly().GetManifestResourceStream("LiteLogin.Payload.guard");
        if (guardRes != null)
        {
            using (guardRes)
            using (var gfs = File.Create(Path.Combine(installDir, "litelogin.guard")))
            {
                guardRes.CopyTo(gfs);
            }
        }

        // Copy Setup binary as Uninstaller helper
        var uninstallerExe = Path.Combine(installDir, "Uninstall-LiteLogin.exe");
        if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
        {
            try
            {
                if (!Environment.ProcessPath.Equals(uninstallerExe, StringComparison.OrdinalIgnoreCase))
                    File.Copy(Environment.ProcessPath, uninstallerExe, overwrite: true);
            }
            catch { }
        }

        if (migrateExistingData)
        {
            TryMigrateDataIfEmpty(installDir);
        }

        if (createDesktopShortcut)
        {
            var desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "LiteLogin.lnk");
            CreateWindowsShortcut(desktopLnk, targetExe, installDir, "LiteLogin — Quản lý Đa Profile Trình duyệt Siêu Nhẹ");
        }

        if (createStartMenuShortcut)
        {
            var startLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "LiteLogin.lnk");
            CreateWindowsShortcut(startLnk, targetExe, installDir, "LiteLogin — Quản lý Đa Profile Trình duyệt Siêu Nhẹ");
        }

        RegisterWindowsAppEntry(installDir, targetExe, uninstallerExe);

        if (launchAfter)
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = targetExe,
                WorkingDirectory = installDir,
                UseShellExecute = true
            });
        }

        return targetExe;
    }

    private static void TryMigrateDataIfEmpty(string installDir)
    {
        var destData = Path.Combine(installDir, "Data");
        var destDb = Path.Combine(destData, "litelogin_db.json");
        if (File.Exists(destDb)) return; // Already has data in target folder

        var setupDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        string[] candidateSources =
        [
            Path.Combine(setupDir, "Portable", "Data"),
            Path.Combine(setupDir, "Data"),
            @"C:\Users\Mazino\.gemini\antigravity\scratch\LiteLogin\bin\Release\net9.0-windows\Data"
        ];

        foreach (var src in candidateSources)
        {
            if (File.Exists(Path.Combine(src, "litelogin_db.json")))
            {
                CopyDirRecursive(src, destData);
                // Reset DataDirectory to relative portable mode in installed copy
                try
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(destDb));
                    if (node?["Settings"] is System.Text.Json.Nodes.JsonObject settingsObj)
                    {
                        settingsObj["DataDirectory"] = "";
                        File.WriteAllText(destDb, node.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                    }
                }
                catch { }
                break;
            }
        }
    }

    private static void CopyDirRecursive(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src))
        {
            var name = Path.GetFileName(file);
            if (name.Equals("LOCK", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                continue;
            try { File.Copy(file, Path.Combine(dst, name), overwrite: true); } catch { }
        }
        foreach (var sub in Directory.EnumerateDirectories(src))
        {
            CopyDirRecursive(sub, Path.Combine(dst, Path.GetFileName(sub)));
        }
    }

    private static void CreateWindowsShortcut(string shortcutPath, string targetExe, string workingDir, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetExe;
        shortcut.WorkingDirectory = workingDir;
        shortcut.IconLocation = $"{targetExe},0";
        shortcut.Description = description;
        shortcut.Save();
    }

    private static void RegisterWindowsAppEntry(string installDir, string targetExe, string uninstallerExe)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\LiteLogin");
            key.SetValue("DisplayName", "LiteLogin Browser Manager");
            key.SetValue("DisplayVersion", "1.2.0");
            key.SetValue("Publisher", "LiteLogin Desktop");
            key.SetValue("DisplayIcon", targetExe);
            key.SetValue("InstallLocation", installDir);
            key.SetValue("UninstallString", $"\"{uninstallerExe}\" --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        catch { }
    }
}

public sealed class InstallerForm : Form
{
    private TextBox _txtPath = null!;
    private CheckBox _chkDesktop = null!;
    private CheckBox _chkStartMenu = null!;
    private CheckBox _chkMigrate = null!;
    private CheckBox _chkLaunch = null!;
    private Button _btnInstall = null!;
    private Label _lblStatus = null!;

    public InstallerForm()
    {
        Text = "Cài đặt LiteLogin Desktop v1.2";
        Size = new Size(560, 420);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = Color.White;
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
            Height = 82,
            BackColor = Color.FromArgb(15, 23, 42),
            Padding = new Padding(22, 16, 22, 14)
        };
        header.Controls.Add(new Label
        {
            Text = "⚡ LiteLogin Desktop v1.2",
            Location = new Point(22, 14),
            AutoSize = true,
            Font = new Font("Segoe UI", 14.5f, FontStyle.Bold),
            ForeColor = Color.White
        });
        header.Controls.Add(new Label
        {
            Text = "Trình quản lý đa Profile trình duyệt siêu nhẹ cho Windows (~20 MB RAM)",
            Location = new Point(24, 46),
            AutoSize = true,
            Font = new Font("Segoe UI", 9f),
            ForeColor = Color.FromArgb(148, 163, 184)
        });
        Controls.Add(header);

        int y = 100;
        Controls.Add(new Label
        {
            Text = "Thư mục cài đặt ứng dụng:",
            Location = new Point(24, y),
            AutoSize = true,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold)
        });

        var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "LiteLogin");
        _txtPath = new TextBox { Location = new Point(24, y + 22), Width = 400, Text = defaultDir };
        var btnBrowse = new Button
        {
            Text = "Chọn...",
            Location = new Point(432, y + 21),
            Size = new Size(88, 29),
            FlatStyle = FlatStyle.Flat
        };
        btnBrowse.Click += (_, _) =>
        {
            using var fbd = new FolderBrowserDialog { SelectedPath = _txtPath.Text };
            if (fbd.ShowDialog(this) == DialogResult.OK)
                _txtPath.Text = Path.Combine(fbd.SelectedPath, "LiteLogin");
        };
        Controls.AddRange([_txtPath, btnBrowse]);
        y += 66;

        _chkDesktop = new CheckBox { Text = "Tạo biểu tượng LiteLogin ngoài màn hình Desktop", Location = new Point(24, y), AutoSize = true, Checked = true };
        y += 30;
        _chkStartMenu = new CheckBox { Text = "Thêm vào menu Start & thanh tìm kiếm Windows", Location = new Point(24, y), AutoSize = true, Checked = true };
        y += 30;
        _chkMigrate = new CheckBox { Text = "Giữ nguyên & chuyển dữ liệu Profile sẵn có sang bản cài đặt", Location = new Point(24, y), AutoSize = true, Checked = true };
        y += 30;
        _chkLaunch = new CheckBox { Text = "Khởi động LiteLogin ngay sau khi cài đặt xong", Location = new Point(24, y), AutoSize = true, Checked = true };
        Controls.AddRange([_chkDesktop, _chkStartMenu, _chkMigrate, _chkLaunch]);
        y += 42;

        _lblStatus = new Label
        {
            Location = new Point(24, y + 8),
            Size = new Size(310, 28),
            ForeColor = Color.FromArgb(100, 116, 139),
            Text = "Không yêu cầu quyền Quản trị viên (No UAC)."
        };
        Controls.Add(_lblStatus);

        _btnInstall = new Button
        {
            Text = "🚀 Cài đặt ngay",
            Location = new Point(350, y),
            Size = new Size(170, 40),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(37, 99, 235),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        _btnInstall.FlatAppearance.BorderSize = 0;
        _btnInstall.Click += (_, _) => OnInstallClicked();
        Controls.Add(_btnInstall);
    }

    private void OnInstallClicked()
    {
        _btnInstall.Enabled = false;
        _lblStatus.ForeColor = Color.FromArgb(37, 99, 235);
        _lblStatus.Text = "Đang cài đặt LiteLogin...";
        Application.DoEvents();

        try
        {
            InstallEngine.ExecuteInstall(
                _txtPath.Text.Trim(),
                _chkDesktop.Checked,
                _chkStartMenu.Checked,
                _chkMigrate.Checked,
                _chkLaunch.Checked);

            _lblStatus.ForeColor = Color.FromArgb(21, 128, 61);
            _lblStatus.Text = "✔ Cài đặt hoàn tất!";
            MessageBox.Show(
                this,
                "Đã cài đặt ứng dụng LiteLogin thành công!\nBạn có thể mở ứng dụng bất cứ lúc nào từ biểu tượng ngoài màn hình Desktop hoặc Start Menu.",
                "Hoàn tất cài đặt",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            Close();
        }
        catch (Exception ex)
        {
            _btnInstall.Enabled = true;
            _lblStatus.ForeColor = Color.FromArgb(185, 28, 28);
            _lblStatus.Text = "Lỗi cài đặt.";
            MessageBox.Show(this, $"Không thể hoàn tất cài đặt:\n{ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
