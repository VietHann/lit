using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text.Json;
using LiteLogin.Models;
using LiteLogin.Services;
using LiteLogin.UI;

namespace LiteLogin.Forms;

public sealed class MainForm : Form
{
    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hwProc);

    private readonly StorageService _storage;
    private readonly BrowserRunnerService _runner;
    private readonly LocalAutomationApiServer _apiServer;
    private readonly HashSet<string> _checkedProfileIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _checkingProfileIds = new(StringComparer.Ordinal);

    private Panel _sidebar = null!;
    private readonly List<Button> _navButtons = [];
    private Panel _contentHost = null!;

    // Views
    private Panel _viewProfiles = null!;
    private Panel _viewGroups = null!;
    private Panel _viewProxies = null!;
    private Panel _viewExtensions = null!;
    private Panel _viewSettings = null!;

    // Profiles View Controls
    private TextBox _txtSearch = null!;
    private ComboBox _cboFilterGroup = null!;
    private ComboBox _cboFilterStatus = null!;
    private DataGridView _gridProfiles = null!;
    private ContextMenuStrip _profileMenu = null!;
    private bool _allHeaderChecked;

    // Groups View Controls
    private DataGridView _gridGroups = null!;

    // Proxies View Controls
    private DataGridView _gridProxies = null!;

    // Extensions View Controls
    private DataGridView _gridExtensions = null!;

    // Settings View Controls
    private TextBox _txtSetChrome = null!;
    private TextBox _txtSetEdge = null!;
    private TextBox _txtSetDataDir = null!;
    private ComboBox _cboSetDefaultBrowser = null!;
    private TextBox _txtSetStartupUrl = null!;
    private ComboBox _cboSetLang = null!;
    private NumericUpDown _numSetW = null!;
    private NumericUpDown _numSetH = null!;
    private ComboBox _cboSetTileCols = null!;
    private Label _lblDiskUsage = null!;

    // Footer Status & System Tray
    private Label _lblFooterStats = null!;
    private Label _lblFooterRam = null!;
    private System.Windows.Forms.Timer _ramTimer = null!;
    private NotifyIcon? _trayIcon;
    private Icon? _appIcon;
    private bool _isForceClosingOnExpiry;
    private bool _explicitQuitAllConfirmed;
    private int _clockSyncCounter;

    public MainForm(StorageService storage, BrowserRunnerService runner)
    {
        _storage = storage;
        _runner = runner;
        _runner.ProfileStatusChanged += OnProfileStatusChanged;
        _apiServer = new LocalAutomationApiServer(_storage, _runner, InvokeOnUiAsync);
        _apiServer.Start();

        InitializeWindow();
        BuildLayout();
        RefreshAllViews();
        SwitchNav(0);

        Shown += (_, _) =>
        {
            UpdateFooterTelemetry();
            Task.Delay(800).ContinueWith(_ =>
            {
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                if (!IsDisposed && IsHandleCreated)
                    BeginInvoke(UpdateFooterTelemetry);
            });
        };
    }

    private void InitializeWindow()
    {
        Text = "LiteLogin — Quản lý Đa Profile Trình duyệt Siêu Nhẹ";
        Size = new Size(1340, 780);
        MinimumSize = new Size(1060, 620);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = UiTheme.WorkspaceBg;
        Font = UiTheme.FontRegular;
        DoubleBuffered = true;

        try
        {
            if (!string.IsNullOrEmpty(Environment.ProcessPath) && File.Exists(Environment.ProcessPath))
            {
                _appIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
                if (_appIcon != null)
                    Icon = _appIcon;
            }
        }
        catch { }

        InitializeSystemTray();
    }

    private void InitializeSystemTray()
    {
        var trayMenu = new ContextMenuStrip { Font = UiTheme.FontRegular };
        trayMenu.Items.Add("⚡ Mở bảng điều khiển LiteLogin", null, (_, _) => RestoreFromTrayOrActivate());
        trayMenu.Items.Add("⊞ Sắp xếp các cửa sổ đang chạy", null, (_, _) => TileRunningWindows());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("❌ Đóng hết trình duyệt & Thoát hẳn", null, (_, _) =>
        {
            _explicitQuitAllConfirmed = true;
            Close();
        });

        _trayIcon = new NotifyIcon
        {
            Text = "LiteLogin — Quản lý Đa Profile",
            Icon = _appIcon ?? SystemIcons.Application,
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTrayOrActivate();
    }

    public void RestoreFromTrayOrActivate()
    {
        if (!Visible)
            Show();
        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
    }

    private void BuildLayout()
    {
        // Bottom Status Bar
        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 32,
            BackColor = Color.White,
            Padding = new Padding(14, 0, 14, 0)
        };
        footer.Paint += (_, e) =>
        {
            using var pen = new Pen(UiTheme.BorderColor);
            e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };

        _lblFooterStats = new Label
        {
            Dock = DockStyle.Left,
            Width = 560,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.TextMuted
        };

        _lblFooterRam = new Label
        {
            Dock = DockStyle.Right,
            Width = 450,
            TextAlign = ContentAlignment.MiddleRight,
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.SuccessText
        };

        footer.Controls.Add(_lblFooterStats);
        footer.Controls.Add(_lblFooterRam);

        // Left Sidebar (GenLogin style)
        _sidebar = new Panel
        {
            Dock = DockStyle.Left,
            Width = 225,
            BackColor = UiTheme.SidebarBg,
            Padding = new Padding(12, 16, 12, 16)
        };

        var lblBrand = new Label
        {
            Text = "⚡ LiteLogin",
            Dock = DockStyle.Top,
            Height = 36,
            Font = UiTheme.FontBrand,
            ForeColor = Color.White,
            Padding = new Padding(6, 0, 0, 0)
        };

        var lblSub = new Label
        {
            Text = "Native C# • Ultra-Light Core",
            Dock = DockStyle.Top,
            Height = 28,
            Font = UiTheme.FontSmall,
            ForeColor = Color.FromArgb(148, 163, 184),
            Padding = new Padding(8, 0, 0, 8)
        };

        var navStack = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(0, 12, 0, 0)
        };

        string[] navTitles =
        [
            "  🗂   Quản lý Profile",
            "  📁   Nhóm / Thư mục",
            "  🌐   Kho Proxy",
            "  🧩   Tiện ích (Extensions)",
            "  ⚙   Cài đặt hệ thống"
        ];

        for (int i = 0; i < navTitles.Length; i++)
        {
            int idx = i;
            var btn = new Button
            {
                Text = navTitles[i],
                Size = new Size(200, 42),
                Margin = new Padding(0, 0, 0, 6),
                FlatStyle = FlatStyle.Flat,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = UiTheme.FontBold,
                ForeColor = UiTheme.SidebarText,
                BackColor = UiTheme.SidebarBg,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = UiTheme.SidebarHover;
            btn.Click += (_, _) => SwitchNav(idx);
            _navButtons.Add(btn);
            navStack.Controls.Add(btn);
        }

        var btnLicenseInfo = new Button
        {
            Text = "🔐 Thông tin Bản quyền",
            Dock = DockStyle.Bottom,
            Height = 36,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(30, 41, 59),
            ForeColor = Color.FromArgb(147, 197, 253),
            Font = UiTheme.FontSmallBold,
            Cursor = Cursors.Hand
        };
        btnLicenseInfo.FlatAppearance.BorderSize = 0;
        btnLicenseInfo.Click += (_, _) =>
        {
            using var dlg = new ActivationForm(isSwitchKeyMode: true);
            if (dlg.ShowDialog(this) == DialogResult.OK)
                UpdateFooterTelemetry();
        };

        var sidebarSpacer = new Panel { Dock = DockStyle.Bottom, Height = 8, BackColor = Color.Transparent };

        var btnQuickCreate = UiTheme.CreatePrimaryButton("+ Tạo Profile mới", 200, 40);
        btnQuickCreate.Dock = DockStyle.Bottom;
        btnQuickCreate.Click += (_, _) => OpenCreateProfileDialog();

        _sidebar.Controls.Add(navStack);
        _sidebar.Controls.Add(btnLicenseInfo);
        _sidebar.Controls.Add(sidebarSpacer);
        _sidebar.Controls.Add(btnQuickCreate);
        _sidebar.Controls.Add(lblSub);
        _sidebar.Controls.Add(lblBrand);

        // Main Content Host
        _contentHost = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = UiTheme.WorkspaceBg,
            Padding = new Padding(16)
        };

        _viewProfiles = BuildProfilesView();
        _viewGroups = BuildGroupsView();
        _viewProxies = BuildProxiesView();
        _viewExtensions = BuildExtensionsView();
        _viewSettings = BuildSettingsView();

        _contentHost.Controls.Add(_viewProfiles);
        _contentHost.Controls.Add(_viewGroups);
        _contentHost.Controls.Add(_viewProxies);
        _contentHost.Controls.Add(_viewExtensions);
        _contentHost.Controls.Add(_viewSettings);

        Controls.Add(_contentHost);
        Controls.Add(_sidebar);
        Controls.Add(footer);

        _ramTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _ramTimer.Tick += (_, _) => UpdateFooterTelemetry();
        _ramTimer.Start();
    }

    private void SwitchNav(int index)
    {
        for (int i = 0; i < _navButtons.Count; i++)
        {
            bool active = i == index;
            _navButtons[i].BackColor = active ? UiTheme.SidebarActive : UiTheme.SidebarBg;
            _navButtons[i].ForeColor = active ? Color.White : UiTheme.SidebarText;
        }

        _viewProfiles.Visible = index == 0;
        _viewGroups.Visible = index == 1;
        _viewProxies.Visible = index == 2;
        _viewExtensions.Visible = index == 3;
        _viewSettings.Visible = index == 4;

        if (index == 0) RefreshProfilesGrid();
        else if (index == 1) RefreshGroupsGrid();
        else if (index == 2) RefreshProxiesGrid();
        else if (index == 3) RefreshExtensionsGrid();
        else if (index == 4) RefreshSettingsDiskInfo();
    }

    // =========================================================================
    // 1. PROFILES VIEW
    // =========================================================================
    private Panel BuildProfilesView()
    {
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = UiTheme.WorkspaceBg };

        // Top Filter & Action Card
        var topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = 98,
            BackColor = Color.White,
            Padding = new Padding(14, 10, 14, 10)
        };
        topBar.Paint += (_, e) =>
        {
            using var pen = new Pen(UiTheme.BorderColor);
            e.Graphics.DrawRectangle(pen, 0, 0, topBar.Width - 1, topBar.Height - 1);
        };

        // Row 1: Search + Filters + Create buttons
        _txtSearch = new TextBox
        {
            Location = new Point(14, 12),
            Width = 260,
            PlaceholderText = "🔍 Tìm tên, ID, Tag, IP, Ghi chú..."
        };
        _txtSearch.TextChanged += (_, _) => RefreshProfilesGrid();
        topBar.Controls.Add(_txtSearch);

        _cboFilterGroup = new ComboBox
        {
            Location = new Point(284, 12),
            Width = 175,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboFilterGroup.SelectedIndexChanged += (_, _) => RefreshProfilesGrid();
        topBar.Controls.Add(_cboFilterGroup);

        _cboFilterStatus = new ComboBox
        {
            Location = new Point(469, 12),
            Width = 145,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboFilterStatus.Items.AddRange(["Tất cả trạng thái", "Đang chạy", "Sẵn sàng"]);
        _cboFilterStatus.SelectedIndex = 0;
        _cboFilterStatus.SelectedIndexChanged += (_, _) => RefreshProfilesGrid();
        topBar.Controls.Add(_cboFilterStatus);

        var btnCreate = UiTheme.CreatePrimaryButton("+ Tạo Profile", 130, 32);
        btnCreate.Location = new Point(628, 10);
        btnCreate.Click += (_, _) => OpenCreateProfileDialog();
        topBar.Controls.Add(btnCreate);

        var btnBulkCreate = UiTheme.CreateSecondaryButton("⚡ Tạo hàng loạt", 135, 32);
        btnBulkCreate.Location = new Point(766, 10);
        btnBulkCreate.Click += (_, _) => OpenBulkCreateDialog();
        topBar.Controls.Add(btnBulkCreate);

        var btnImportGen = UiTheme.CreateSecondaryButton("🔄 Nhập từ GenLogin", 155, 32);
        btnImportGen.Location = new Point(909, 10);
        btnImportGen.Click += async (_, _) => await ImportFromGenLoginClickedAsync();
        topBar.Controls.Add(btnImportGen);

        // Row 2: Bulk Action Toolbar
        var actionFlow = new FlowLayoutPanel
        {
            Location = new Point(11, 52),
            Size = new Size(1080, 38),
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };

        var btnBulkStart = UiTheme.CreateSuccessButton("▶ Mở đã chọn", 116, 32);
        btnBulkStart.Margin = new Padding(3, 0, 5, 0);
        btnBulkStart.Click += async (_, _) => await StartSelectedProfilesAsync();

        var btnBulkStop = UiTheme.CreateDangerButton("⏹ Đóng đã chọn", 122, 32);
        btnBulkStop.Margin = new Padding(0, 0, 5, 0);
        btnBulkStop.Click += async (_, _) => await StopSelectedProfilesAsync();

        var btnBulkUpdateProxy = UiTheme.CreatePrimaryButton("↻ Cập nhật Proxy", 136, 32);
        btnBulkUpdateProxy.Margin = new Padding(0, 0, 5, 0);
        btnBulkUpdateProxy.Click += async (_, _) => await OpenBulkUpdateProxyDialogAsync();

        var btnBulkCheckProxy = UiTheme.CreateSecondaryButton("🌐 Check Proxy", 116, 32);
        btnBulkCheckProxy.Margin = new Padding(0, 0, 5, 0);
        btnBulkCheckProxy.Click += async (_, _) => await CheckSelectedProxiesAsync();

        var btnTileWindows = UiTheme.CreateSecondaryButton("⊞ Sắp xếp cửa sổ", 130, 32);
        btnTileWindows.Margin = new Padding(0, 0, 5, 0);
        btnTileWindows.Click += (_, _) => TileRunningWindows();

        var btnBulkCleanCache = UiTheme.CreateSecondaryButton("🧹 Dọn Cache", 108, 32);
        btnBulkCleanCache.Margin = new Padding(0, 0, 5, 0);
        btnBulkCleanCache.Click += (_, _) => CleanSelectedCaches();

        var btnBulkDelete = UiTheme.CreateSecondaryButton("🗑 Xoá", 76, 32);
        btnBulkDelete.Margin = new Padding(0, 0, 5, 0);
        btnBulkDelete.ForeColor = UiTheme.DangerText;
        btnBulkDelete.Click += (_, _) => DeleteSelectedProfiles();

        var btnExportZip = UiTheme.CreateSecondaryButton("📦 Xuất ZIP", 96, 32);
        btnExportZip.Margin = new Padding(0, 0, 5, 0);
        btnExportZip.Click += (_, _) => ExportSelectedProfilesZip();

        var btnImportZip = UiTheme.CreateSecondaryButton("📥 Nhập ZIP", 96, 32);
        btnImportZip.Click += (_, _) => ImportProfilesFromZip();

        actionFlow.Controls.AddRange([btnBulkStart, btnBulkStop, btnBulkUpdateProxy, btnBulkCheckProxy, btnTileWindows, btnBulkCleanCache, btnBulkDelete, btnExportZip, btnImportZip]);
        topBar.Controls.Add(actionFlow);

        // Spacer
        var spacer = new Panel { Dock = DockStyle.Top, Height = 12, BackColor = Color.Transparent };

        // Grid Container
        var gridCard = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(1) };
        gridCard.Paint += (_, e) =>
        {
            using var pen = new Pen(UiTheme.BorderColor);
            e.Graphics.DrawRectangle(pen, 0, 0, gridCard.Width - 1, gridCard.Height - 1);
        };

        _gridProfiles = new DataGridView { Dock = DockStyle.Fill };
        UiTheme.StyleDataGridView(_gridProfiles);
        SetupProfileGridColumns();
        BuildProfileContextMenu();

        gridCard.Controls.Add(_gridProfiles);

        panel.Controls.Add(gridCard);
        panel.Controls.Add(spacer);
        panel.Controls.Add(topBar);
        return panel;
    }

    private void SetupProfileGridColumns()
    {
        _gridProfiles.Columns.Add(new DataGridViewCheckBoxColumn
        {
            Name = "ColCheck",
            HeaderText = "✓",
            Width = 40,
            Resizable = DataGridViewTriState.False
        });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColOrder", HeaderText = "ID API", Width = 78, ReadOnly = true });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColName", HeaderText = "Tên Profile", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 180, ReadOnly = true });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColGroup", HeaderText = "Nhóm", Width = 115, ReadOnly = true });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColTags", HeaderText = "Tags", Width = 115, ReadOnly = true });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColProxy", HeaderText = "Proxy / Quốc gia", Width = 250, ReadOnly = true });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColStatus", HeaderText = "Trạng thái", Width = 122, ReadOnly = true });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColNotes", HeaderText = "Ghi chú (Sửa nhanh)", AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = 140, ReadOnly = false });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColLastOpen", HeaderText = "Hoạt động", Width = 115, ReadOnly = true });
        _gridProfiles.Columns.Add(new DataGridViewTextBoxColumn { Name = "ColAction", HeaderText = "Thao tác", Width = 138, ReadOnly = true });

        _gridProfiles.ColumnHeaderMouseClick += (_, e) =>
        {
            if (e.ColumnIndex == 0)
            {
                _allHeaderChecked = !_allHeaderChecked;
                foreach (DataGridViewRow row in _gridProfiles.Rows)
                {
                    if (row.Tag is BrowserProfile p)
                    {
                        row.Cells[0].Value = _allHeaderChecked;
                        if (_allHeaderChecked) _checkedProfileIds.Add(p.Id);
                        else _checkedProfileIds.Remove(p.Id);
                    }
                }
                _gridProfiles.EndEdit();
                UpdateFooterTelemetry();
            }
        };

        _gridProfiles.CellContentClick += (_, e) =>
        {
            if (e.RowIndex < 0) return;
            var row = _gridProfiles.Rows[e.RowIndex];
            if (row.Tag is not BrowserProfile profile) return;

            if (e.ColumnIndex == 0)
            {
                _gridProfiles.CommitEdit(DataGridViewDataErrorContexts.Commit);
                bool isChecked = Convert.ToBoolean(row.Cells[0].Value);
                if (isChecked) _checkedProfileIds.Add(profile.Id);
                else _checkedProfileIds.Remove(profile.Id);
                UpdateFooterTelemetry();
            }
        };

        _gridProfiles.CellMouseClick += async (_, e) =>
        {
            if (e.RowIndex < 0) return;
            var row = _gridProfiles.Rows[e.RowIndex];
            if (row.Tag is not BrowserProfile profile) return;

            if (e.Button == MouseButtons.Right)
            {
                row.Selected = true;
                _profileMenu.Tag = profile;
                _profileMenu.Show(Cursor.Position);
                return;
            }

            if (e.Button == MouseButtons.Left && e.ColumnIndex == _gridProfiles.Columns["ColProxy"]!.Index && profile.Proxy.IsEnabled)
            {
                var cellRect = _gridProfiles.GetCellDisplayRectangle(e.ColumnIndex, e.RowIndex, false);
                if (e.X >= cellRect.Width - 32)
                {
                    await QuickInlineCheckSingleProxyAsync(profile);
                    return;
                }
            }

            if (e.Button == MouseButtons.Left && e.ColumnIndex == _gridProfiles.Columns["ColAction"]!.Index)
            {
                var cellRect = _gridProfiles.GetCellDisplayRectangle(e.ColumnIndex, e.RowIndex, false);
                int relX = e.X;
                if (relX >= cellRect.Width - 38)
                {
                    row.Selected = true;
                    _profileMenu.Tag = profile;
                    _profileMenu.Show(Cursor.Position);
                }
                else
                {
                    await ToggleSingleProfileRunAsync(profile);
                }
            }
        };

        _gridProfiles.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0) return;
            if (e.ColumnIndex == 0 ||
                e.ColumnIndex == _gridProfiles.Columns["ColNotes"]!.Index ||
                e.ColumnIndex == _gridProfiles.Columns["ColAction"]!.Index)
                return;

            if (_gridProfiles.Rows[e.RowIndex].Tag is BrowserProfile profile)
            {
                EditSingleProfile(profile);
            }
        };

        _gridProfiles.CellEndEdit += (_, e) =>
        {
            if (e.RowIndex < 0) return;
            if (e.ColumnIndex == _gridProfiles.Columns["ColNotes"]!.Index &&
                _gridProfiles.Rows[e.RowIndex].Tag is BrowserProfile profile)
            {
                profile.Notes = _gridProfiles.Rows[e.RowIndex].Cells[e.ColumnIndex].Value?.ToString()?.Trim() ?? string.Empty;
                _storage.Save();
            }
        };

        _gridProfiles.CellPainting += OnProfileGridCellPainting;
    }

    private void OnProfileGridCellPainting(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex < 0 || e.Graphics == null) return;
        var row = _gridProfiles.Rows[e.RowIndex];
        if (row.Tag is not BrowserProfile profile) return;

        int proxyCol = _gridProfiles.Columns["ColProxy"]!.Index;
        int statusCol = _gridProfiles.Columns["ColStatus"]!.Index;
        int actionCol = _gridProfiles.Columns["ColAction"]!.Index;

        if (e.ColumnIndex == proxyCol)
        {
            e.PaintBackground(e.CellBounds, true);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            var pr = profile.Proxy;
            if (!pr.IsEnabled)
            {
                var directRect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y, e.CellBounds.Width - 14, e.CellBounds.Height);
                TextRenderer.DrawText(e.Graphics, "Không dùng (Direct)", UiTheme.FontRegular, directRect, UiTheme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                e.Handled = true;
                return;
            }

            var protoLabel = pr.Protocol == ProxyProtocol.Socks5 ? "SOCKS5" : "HTTP";
            bool isChecking = _checkingProfileIds.ContainsKey(profile.Id);

            // Mini inline Check button on right side of Proxy cell (GenLogin style)
            var checkBtnRect = new Rectangle(e.CellBounds.Right - 28, e.CellBounds.Y + 9, 22, e.CellBounds.Height - 18);
            using (var cPath = UiTheme.CreateRoundedRect(checkBtnRect, 5))
            using (var cBrush = new SolidBrush(isChecking ? UiTheme.WarningSoft : Color.FromArgb(239, 246, 255)))
            using (var cPen = new Pen(Color.FromArgb(191, 219, 254)))
            {
                e.Graphics.FillPath(cBrush, cPath);
                e.Graphics.DrawPath(cPen, cPath);
            }
            TextRenderer.DrawText(e.Graphics, isChecking ? "…" : "↻", UiTheme.FontSmallBold, checkBtnRect, UiTheme.Primary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            int textWidth = e.CellBounds.Width - 40;
            var topRect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y + 3, textWidth, 19);
            var botRect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y + 21, textWidth, 18);

            if (isChecking)
            {
                TextRenderer.DrawText(e.Graphics, "⏳ Đang kiểm tra quốc gia...", UiTheme.FontSmallBold, topRect, UiTheme.Primary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(e.Graphics, $"{protoLabel} • {pr.Host}:{pr.Port}", UiTheme.FontSmall, botRect, UiTheme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                e.Handled = true;
                return;
            }

            if (!string.IsNullOrWhiteSpace(pr.LastCheckError))
            {
                TextRenderer.DrawText(e.Graphics, "✖ Lỗi kết nối Proxy", UiTheme.FontSmallBold, topRect, UiTheme.DangerText,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(e.Graphics, $"{protoLabel} • {pr.Host}:{pr.Port}", UiTheme.FontSmall, botRect, UiTheme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                e.Handled = true;
                return;
            }

            var countryName = pr.GetResolvedCountryName();
            if (!string.IsNullOrWhiteSpace(countryName))
            {
                var code = string.IsNullOrWhiteSpace(pr.LastKnownCountry) ? "IP" : pr.LastKnownCountry.Trim().ToUpperInvariant();
                var badgeRect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y + 4, 30, 17);
                var badgeBg = pr.IsDatacenterHosting ? Color.FromArgb(254, 243, 199) : Color.FromArgb(219, 234, 254);
                var badgeFg = pr.IsDatacenterHosting ? UiTheme.WarningText : Color.FromArgb(29, 78, 216);

                using (var bPath = UiTheme.CreateRoundedRect(badgeRect, 4))
                using (var bBrush = new SolidBrush(badgeBg))
                {
                    e.Graphics.FillPath(bBrush, bPath);
                }
                TextRenderer.DrawText(e.Graphics, code, UiTheme.FontSmallBold, badgeRect, badgeFg,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

                var pingPart = pr.LastLatencyMs > 0 ? $" • {pr.LastLatencyMs}ms" : "";
                var ispPart = pr.LastCheckedAt.HasValue ? (pr.IsDatacenterHosting ? " • VPS" : " • ISP") : "";
                var countryRect = new Rectangle(badgeRect.Right + 5, e.CellBounds.Y + 3, Math.Max(40, textWidth - 35), 19);
                var nameColor = pr.IsDatacenterHosting ? Color.FromArgb(146, 64, 14) : UiTheme.SuccessText;

                TextRenderer.DrawText(e.Graphics, $"{countryName}{pingPart}{ispPart}", UiTheme.FontSmallBold, countryRect, nameColor,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

                var ipShow = !string.IsNullOrWhiteSpace(pr.LastKnownIp) && !pr.LastKnownIp.Equals(pr.Host, StringComparison.OrdinalIgnoreCase)
                    ? $"{protoLabel} • {pr.Host}:{pr.Port} ({pr.LastKnownIp})"
                    : $"{protoLabel} • {pr.Host}:{pr.Port}";
                TextRenderer.DrawText(e.Graphics, ipShow, UiTheme.FontSmall, botRect, UiTheme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
            else
            {
                TextRenderer.DrawText(e.Graphics, $"{protoLabel} • {pr.Host}:{pr.Port}", UiTheme.FontSmallBold, topRect, UiTheme.TextPrimary,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(e.Graphics, "Chưa check nước (Bấm ↻)", UiTheme.FontSmall, botRect, UiTheme.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }

            e.Handled = true;
            return;
        }

        if (e.ColumnIndex == statusCol)
        {
            e.PaintBackground(e.CellBounds, true);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            var status = _runner.GetStatus(profile.Id);
            var (bg, fg, label) = status switch
            {
                ProfileRunStatus.Running => (UiTheme.SuccessSoft, UiTheme.SuccessText, "● Đang chạy"),
                ProfileRunStatus.Starting => (UiTheme.WarningSoft, UiTheme.WarningText, "● Đang mở..."),
                ProfileRunStatus.Stopping => (UiTheme.DangerSoft, UiTheme.DangerText, "● Đang đóng"),
                _ => (Color.FromArgb(241, 245, 249), UiTheme.TextMuted, "● Sẵn sàng")
            };

            var pillRect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y + 8, e.CellBounds.Width - 16, e.CellBounds.Height - 16);
            using var path = UiTheme.CreateRoundedRect(pillRect, 11);
            using var brush = new SolidBrush(bg);
            e.Graphics.FillPath(brush, path);

            TextRenderer.DrawText(e.Graphics, label, UiTheme.FontSmallBold, pillRect, fg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            e.Handled = true;
        }
        else if (e.ColumnIndex == actionCol)
        {
            e.PaintBackground(e.CellBounds, true);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            var status = _runner.GetStatus(profile.Id);
            bool running = status is ProfileRunStatus.Running or ProfileRunStatus.Starting;

            var btnRect = new Rectangle(e.CellBounds.X + 8, e.CellBounds.Y + 6, e.CellBounds.Width - 46, e.CellBounds.Height - 13);
            using (var btnPath = UiTheme.CreateRoundedRect(btnRect, 6))
            using (var btnBrush = new SolidBrush(running ? UiTheme.Danger : UiTheme.Success))
            {
                e.Graphics.FillPath(btnBrush, btnPath);
            }

            TextRenderer.DrawText(
                e.Graphics,
                running ? "⏹ Đóng" : "▶ Mở",
                UiTheme.FontSmallBold,
                btnRect,
                Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            var moreRect = new Rectangle(e.CellBounds.Right - 34, e.CellBounds.Y + 6, 26, e.CellBounds.Height - 13);
            using (var morePath = UiTheme.CreateRoundedRect(moreRect, 6))
            using (var moreBrush = new SolidBrush(Color.FromArgb(241, 245, 249)))
            using (var morePen = new Pen(UiTheme.BorderColor))
            {
                e.Graphics.FillPath(moreBrush, morePath);
                e.Graphics.DrawPath(morePen, morePath);
            }

            TextRenderer.DrawText(e.Graphics, "⋯", UiTheme.FontBold, moreRect, UiTheme.TextPrimary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            e.Handled = true;
        }
    }

    private void BuildProfileContextMenu()
    {
        _profileMenu = new ContextMenuStrip { Font = UiTheme.FontRegular };

        _profileMenu.Items.Add("▶ Mở / Đóng Profile", null, async (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p) await ToggleSingleProfileRunAsync(p);
        });
        _profileMenu.Items.Add("🔍 Mở kèm trang kiểm tra IP & Múi giờ (Whoer.net)", null, async (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p)
            {
                try
                {
                    if (_runner.GetStatus(p.Id) != ProfileRunStatus.Ready)
                        await _runner.StopProfileAsync(p.Id);
                    await _runner.StartProfileAsync(p, "https://whoer.net");
                    RefreshProfilesGrid();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "Lỗi mở Profile", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        });
        _profileMenu.Items.Add(new ToolStripSeparator());
        _profileMenu.Items.Add("✏ Chỉnh sửa cấu hình...", null, (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p) EditSingleProfile(p);
        });
        _profileMenu.Items.Add("🍪 Quản lý Cookie (Import / Export)...", null, (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p)
            {
                using var dlg = new CookieManagerForm(p, _storage, _runner);
                dlg.ShowDialog(this);
            }
        });
        _profileMenu.Items.Add("↻ Cập nhật Proxy nhanh...", null, async (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p) await OpenBulkUpdateProxyDialogAsync([p]);
        });
        _profileMenu.Items.Add("🌐 Kiểm tra Proxy của Profile này", null, async (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p) await CheckSingleProfileProxyAsync(p);
        });
        _profileMenu.Items.Add(new ToolStripSeparator());
        _profileMenu.Items.Add("📋 Nhân bản Profile (Chỉ cấu hình)", null, (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p)
            {
                _storage.CloneProfile(p, copyCookiesAndStorage: false);
                RefreshProfilesGrid();
            }
        });
        _profileMenu.Items.Add("📦 Nhân bản đầy đủ (Kèm Cookie & Phiên đăng nhập)", null, (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p)
            {
                if (_runner.GetStatus(p.Id) != ProfileRunStatus.Ready)
                {
                    MessageBox.Show(this, "Hãy đóng Profile trước khi nhân bản toàn bộ dữ liệu phiên.", "Đang chạy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                _storage.CloneProfile(p, copyCookiesAndStorage: true);
                RefreshProfilesGrid();
            }
        });
        _profileMenu.Items.Add("📂 Mở thư mục dữ liệu Profile trên ổ cứng", null, (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p)
            {
                var dir = _storage.GetProfileDirectory(p.Id);
                Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", dir);
            }
        });
        _profileMenu.Items.Add("🧹 Dọn Cache giảm dung lượng (Giữ nguyên Cookie)", null, (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p)
            {
                if (_runner.GetStatus(p.Id) != ProfileRunStatus.Ready)
                {
                    MessageBox.Show(this, "Vui lòng đóng Profile trước khi dọn Cache.", "Đang chạy", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                long freed = _storage.CleanProfileCache(p.Id);
                MessageBox.Show(this, $"Đã giải phóng {StorageService.FormatBytes(freed)} bộ nhớ đệm cho [{p.Name}].", "Dọn Cache hoàn tất", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        });
        _profileMenu.Items.Add("🔄 Làm mới trắng dữ liệu Web (Xoá Cookie/Storage vùng cũ)", null, async (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p)
            {
                if (MessageBox.Show(this, $"Xoá toàn bộ Cookie và dữ liệu trang web cũ của [{p.Name}] để làm sạch vùng địa lý từ đầu (cấu hình Proxy giữ nguyên)?", "Làm mới sạch dữ liệu Web", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;
                if (_runner.GetStatus(p.Id) != ProfileRunStatus.Ready)
                    await _runner.StopProfileAsync(p.Id);
                _storage.ResetProfileSiteData(p.Id);
                MessageBox.Show(this, $"Đã làm sạch dữ liệu Web của [{p.Name}]. Mở lại Profile để nhận vùng IP & Múi giờ mới hoàn toàn!", "Hoàn tất", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        });
        _profileMenu.Items.Add(new ToolStripSeparator());
        var deleteItem = new ToolStripMenuItem("🗑 Xoá vĩnh viễn Profile", null, (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p) DeleteSingleProfile(p);
        })
        { ForeColor = UiTheme.DangerText };
        _profileMenu.Items.Add(deleteItem);
        _profileMenu.Items.Add(new ToolStripSeparator());
        _profileMenu.Items.Add("📦 Xuất Profile này ra file ZIP...", null, (_, _) =>
        {
            if (_profileMenu.Tag is BrowserProfile p) ExportSingleProfileZip(p);
        });
    }

    // =========================================================================
    // 2. GROUPS VIEW
    // =========================================================================
    private Panel BuildGroupsView()
    {
        var panel = new Panel { Dock = DockStyle.Fill, Visible = false };
        var top = CreateViewHeader("Quản lý Nhóm / Thư mục Profile", "Phân loại hàng trăm tài khoản theo chiến dịch, khách hàng hoặc nền tảng.");

        var btnAdd = UiTheme.CreatePrimaryButton("+ Thêm nhóm mới", 155, 34);
        btnAdd.Location = new Point(top.Width - 310, 18);
        btnAdd.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnAdd.Click += (_, _) =>
        {
            var name = PromptInput("Tạo nhóm mới", "Nhập tên nhóm (ví dụ: Facebook Ads, TikTok US, Shopee):", "");
            if (string.IsNullOrWhiteSpace(name)) return;
            var desc = PromptInput("Mô tả nhóm", "Ghi chú ngắn cho nhóm (không bắt buộc):", "") ?? "";
            _storage.Db.Groups.Add(new ProfileGroup { Name = name.Trim(), Description = desc.Trim() });
            _storage.Save();
            RefreshAllViews();
        };

        var btnDel = UiTheme.CreateDangerButton("🗑 Xoá nhóm", 130, 34);
        btnDel.Location = new Point(top.Width - 145, 18);
        btnDel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnDel.Click += (_, _) =>
        {
            if (_gridGroups.SelectedRows.Count == 0) return;
            if (_gridGroups.SelectedRows[0].Tag is not ProfileGroup g) return;
            if (g.Id == "default")
            {
                MessageBox.Show(this, "Không thể xoá nhóm Mặc định.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (MessageBox.Show(this, $"Xoá nhóm [{g.Name}]? Các Profile trong nhóm sẽ được chuyển về Mặc định.", "Xác nhận", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            {
                foreach (var p in _storage.Db.Profiles.Where(x => x.GroupId == g.Id))
                    p.GroupId = "default";
                _storage.Db.Groups.RemoveAll(x => x.Id == g.Id);
                _storage.Save();
                RefreshAllViews();
            }
        };

        top.Controls.Add(btnAdd);
        top.Controls.Add(btnDel);

        _gridGroups = new DataGridView { Dock = DockStyle.Fill };
        UiTheme.StyleDataGridView(_gridGroups);
        _gridGroups.Columns.Add("ColGName", "Tên Nhóm");
        _gridGroups.Columns.Add("ColGCount", "Số lượng Profile");
        _gridGroups.Columns.Add("ColGRunning", "Đang mở");
        _gridGroups.Columns.Add("ColGDesc", "Mô tả");
        _gridGroups.Columns[0].Width = 240;
        _gridGroups.Columns[1].Width = 150;
        _gridGroups.Columns[2].Width = 130;
        _gridGroups.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;

        _gridGroups.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0) return;
            if (_gridGroups.Rows[e.RowIndex].Tag is ProfileGroup g)
            {
                SwitchNav(0);
                for (int i = 0; i < _cboFilterGroup.Items.Count; i++)
                {
                    if (_cboFilterGroup.Items[i] is FilterGroupItem fgi && fgi.Id == g.Id)
                    {
                        _cboFilterGroup.SelectedIndex = i;
                        break;
                    }
                }
            }
        };

        var spacer = new Panel { Dock = DockStyle.Top, Height = 12 };
        panel.Controls.Add(_gridGroups);
        panel.Controls.Add(spacer);
        panel.Controls.Add(top);
        return panel;
    }

    // =========================================================================
    // 3. PROXY POOL VIEW
    // =========================================================================
    private Panel BuildProxiesView()
    {
        var panel = new Panel { Dock = DockStyle.Fill, Visible = false };
        var top = CreateViewHeader("Kho Proxy Tập Trung", "Nhập hàng loạt HTTP / SOCKS5 Proxy, kiểm tra IP & tốc độ đồng loạt, gán tự động cho Profile.");

        var btnImport = UiTheme.CreatePrimaryButton("+ Nhập lô Proxy", 145, 34);
        btnImport.Location = new Point(top.Width - 595, 18);
        btnImport.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnImport.Click += (_, _) => ShowBulkImportProxiesModal();

        var btnCheckAll = UiTheme.CreateSuccessButton("⚡ Check tất cả", 140, 34);
        btnCheckAll.Location = new Point(top.Width - 442, 18);
        btnCheckAll.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnCheckAll.Click += async (_, _) => await CheckAllSavedProxiesAsync();

        var btnAssign = UiTheme.CreateSecondaryButton("🔗 Gán vào Profile trống", 170, 34);
        btnAssign.Location = new Point(top.Width - 294, 18);
        btnAssign.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnAssign.Click += (_, _) => AutoAssignSavedProxiesToProfiles();

        var btnDel = UiTheme.CreateDangerButton("🗑 Xoá đã chọn", 110, 34);
        btnDel.Location = new Point(top.Width - 116, 18);
        btnDel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnDel.Click += (_, _) =>
        {
            foreach (DataGridViewRow r in _gridProxies.SelectedRows)
            {
                if (r.Tag is SavedProxyItem sp)
                    _storage.Db.SavedProxies.Remove(sp);
            }
            _storage.Save();
            RefreshProxiesGrid();
        };

        top.Controls.AddRange([btnImport, btnCheckAll, btnAssign, btnDel]);

        _gridProxies = new DataGridView { Dock = DockStyle.Fill };
        UiTheme.StyleDataGridView(_gridProxies);
        _gridProxies.Columns.Add("ColPLabel", "Nhãn");
        _gridProxies.Columns.Add("ColPProto", "Giao thức");
        _gridProxies.Columns.Add("ColPHost", "Host : Port");
        _gridProxies.Columns.Add("ColPAuth", "Tài khoản");
        _gridProxies.Columns.Add("ColPIp", "IP đầu ra / Quốc gia");
        _gridProxies.Columns.Add("ColPPing", "Độ trễ");
        _gridProxies.Columns[0].Width = 160;
        _gridProxies.Columns[1].Width = 100;
        _gridProxies.Columns[2].Width = 220;
        _gridProxies.Columns[3].Width = 160;
        _gridProxies.Columns[4].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        _gridProxies.Columns[5].Width = 120;

        var spacer = new Panel { Dock = DockStyle.Top, Height = 12 };
        panel.Controls.Add(_gridProxies);
        panel.Controls.Add(spacer);
        panel.Controls.Add(top);
        return panel;
    }

    // =========================================================================
    // 4. EXTENSIONS VIEW
    // =========================================================================
    private Panel BuildExtensionsView()
    {
        var panel = new Panel { Dock = DockStyle.Fill, Visible = false };
        var top = CreateViewHeader("Quản lý Tiện ích mở rộng (Extensions)", "Nạp sẵn các Extension giải nén (chứa manifest.json) tự động cho toàn bộ Profile khi mở.");

        var btnAdd = UiTheme.CreatePrimaryButton("+ Thêm thư mục Extension", 200, 34);
        btnAdd.Location = new Point(top.Width - 340, 18);
        btnAdd.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnAdd.Click += (_, _) => AddSharedExtensionFolder();

        var btnDel = UiTheme.CreateDangerButton("🗑 Gỡ bỏ", 115, 34);
        btnDel.Location = new Point(top.Width - 130, 18);
        btnDel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        btnDel.Click += (_, _) =>
        {
            foreach (DataGridViewRow r in _gridExtensions.SelectedRows)
            {
                if (r.Tag is SharedExtensionItem ext)
                    _storage.Db.SharedExtensions.Remove(ext);
            }
            _storage.Save();
            RefreshExtensionsGrid();
        };

        top.Controls.Add(btnAdd);
        top.Controls.Add(btnDel);

        _gridExtensions = new DataGridView { Dock = DockStyle.Fill };
        UiTheme.StyleDataGridView(_gridExtensions);
        _gridExtensions.Columns.Add(new DataGridViewCheckBoxColumn { Name = "ColExtOn", HeaderText = "Bật mặc định", Width = 110 });
        _gridExtensions.Columns.Add("ColExtName", "Tên Extension");
        _gridExtensions.Columns.Add("ColExtVer", "Phiên bản");
        _gridExtensions.Columns.Add("ColExtPath", "Đường dẫn thư mục");
        _gridExtensions.Columns[1].Width = 240;
        _gridExtensions.Columns[2].Width = 110;
        _gridExtensions.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;

        _gridExtensions.CellContentClick += (_, e) =>
        {
            if (e.RowIndex < 0 || e.ColumnIndex != 0) return;
            _gridExtensions.CommitEdit(DataGridViewDataErrorContexts.Commit);
            if (_gridExtensions.Rows[e.RowIndex].Tag is SharedExtensionItem item)
            {
                item.EnabledForAll = Convert.ToBoolean(_gridExtensions.Rows[e.RowIndex].Cells[0].Value);
                _storage.Save();
            }
        };

        var spacer = new Panel { Dock = DockStyle.Top, Height = 12 };
        panel.Controls.Add(_gridExtensions);
        panel.Controls.Add(spacer);
        panel.Controls.Add(top);
        return panel;
    }

    // =========================================================================
    // 5. SETTINGS VIEW
    // =========================================================================
    private Panel BuildSettingsView()
    {
        var panel = new Panel { Dock = DockStyle.Fill, Visible = false };
        var top = CreateViewHeader("Cài đặt Hệ thống & Tối ưu Bộ nhớ", "Tận dụng trực tiếp nhân Chrome / Edge sẵn có trên máy (0 MB trình duyệt rác đi kèm).");

        var card = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            Padding = new Padding(24),
            AutoScroll = true
        };

        int y = 20;
        AddSettingLabel(card, "Đường dẫn Google Chrome (chrome.exe):", 24, y);
        _txtSetChrome = new TextBox { Location = new Point(24, y + 22), Width = 540, Text = _storage.Db.Settings.ChromeExecutablePath };
        var btnBrowseChrome = UiTheme.CreateSecondaryButton("Chọn file...", 100, 29);
        btnBrowseChrome.Location = new Point(574, y + 21);
        btnBrowseChrome.Click += (_, _) => BrowseExeInto(_txtSetChrome);
        card.Controls.AddRange([_txtSetChrome, btnBrowseChrome]);
        y += 64;

        AddSettingLabel(card, "Đường dẫn Microsoft Edge (msedge.exe):", 24, y);
        _txtSetEdge = new TextBox { Location = new Point(24, y + 22), Width = 540, Text = _storage.Db.Settings.EdgeExecutablePath };
        var btnBrowseEdge = UiTheme.CreateSecondaryButton("Chọn file...", 100, 29);
        btnBrowseEdge.Location = new Point(574, y + 21);
        btnBrowseEdge.Click += (_, _) => BrowseExeInto(_txtSetEdge);
        card.Controls.AddRange([_txtSetEdge, btnBrowseEdge]);
        y += 64;

        AddSettingLabel(card, "Thư mục gốc lưu trữ dữ liệu các Profile (Data Directory):", 24, y);
        _txtSetDataDir = new TextBox { Location = new Point(24, y + 22), Width = 540, Text = _storage.GetDataRootDirectory() };
        var btnOpenData = UiTheme.CreateSecondaryButton("Mở thư mục", 100, 29);
        btnOpenData.Location = new Point(574, y + 21);
        btnOpenData.Click += (_, _) =>
        {
            Directory.CreateDirectory(_txtSetDataDir.Text);
            Process.Start("explorer.exe", _txtSetDataDir.Text);
        };
        card.Controls.AddRange([_txtSetDataDir, btnOpenData]);
        y += 64;

        AddSettingLabel(card, "Nhân trình duyệt mặc định khi tạo Profile mới:", 24, y);
        _cboSetDefaultBrowser = new ComboBox
        {
            Location = new Point(24, y + 22),
            Width = 220,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboSetDefaultBrowser.Items.AddRange([
            "Google Chrome",
            "Microsoft Edge",
            "🛡 Fingerprint-Chromium 150 (C++)"
        ]);
        _cboSetDefaultBrowser.SelectedIndex = _storage.Db.Settings.DefaultBrowser switch
        {
            BrowserEngineType.FingerprintChromium => 2,
            BrowserEngineType.Edge => 1,
            _ => 0
        };
        card.Controls.Add(_cboSetDefaultBrowser);

        AddSettingLabel(card, "Ngôn ngữ mặc định:", 265, y);
        _cboSetLang = new ComboBox
        {
            Location = new Point(265, y + 22),
            Width = 155,
            Text = _storage.Db.Settings.DefaultLanguage
        };
        _cboSetLang.Items.AddRange(["vi-VN,vi", "en-US,en", "ja-JP,ja", "ko-KR,ko"]);
        card.Controls.Add(_cboSetLang);

        AddSettingLabel(card, "Bố cục sắp xếp cửa sổ (Grid):", 440, y);
        _cboSetTileCols = new ComboBox
        {
            Location = new Point(440, y + 22),
            Width = 234,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboSetTileCols.Items.AddRange(["Tự động chia lưới đều (Auto)", "2 cột ngang", "3 cột ngang", "4 cột ngang"]);
        _cboSetTileCols.SelectedIndex = Math.Clamp(_storage.Db.Settings.TileColumns == 0 ? 0 : _storage.Db.Settings.TileColumns - 1, 0, 3);
        card.Controls.Add(_cboSetTileCols);
        y += 64;

        AddSettingLabel(card, "Kích thước cửa sổ mặc định (Rộng x Cao):", 24, y);
        _numSetW = new NumericUpDown { Location = new Point(24, y + 22), Width = 95, Minimum = 320, Maximum = 3840, Value = _storage.Db.Settings.DefaultWindowWidth };
        _numSetH = new NumericUpDown { Location = new Point(128, y + 22), Width = 95, Minimum = 320, Maximum = 2160, Value = _storage.Db.Settings.DefaultWindowHeight };
        card.Controls.AddRange([_numSetW, _numSetH]);

        AddSettingLabel(card, "URL mở mặc định cho Profile mới:", 265, y);
        _txtSetStartupUrl = new TextBox { Location = new Point(265, y + 22), Width = 409, Text = _storage.Db.Settings.DefaultStartupUrl };
        card.Controls.Add(_txtSetStartupUrl);
        y += 72;

        _lblDiskUsage = new Label
        {
            Location = new Point(24, y),
            Size = new Size(650, 28),
            Font = UiTheme.FontBold,
            ForeColor = UiTheme.TextPrimary,
            Text = "Đang tính dung lượng..."
        };
        card.Controls.Add(_lblDiskUsage);
        y += 42;

        var btnSaveSettings = UiTheme.CreatePrimaryButton("💾 Lưu cài đặt hệ thống", 200, 38);
        btnSaveSettings.Location = new Point(24, y);
        btnSaveSettings.Click += (_, _) =>
        {
            _storage.Db.Settings.ChromeExecutablePath = _txtSetChrome.Text.Trim();
            _storage.Db.Settings.EdgeExecutablePath = _txtSetEdge.Text.Trim();
            _storage.Db.Settings.DataDirectory = _txtSetDataDir.Text.Trim();
            _storage.Db.Settings.DefaultBrowser = _cboSetDefaultBrowser.SelectedIndex switch
            {
                2 => BrowserEngineType.FingerprintChromium,
                1 => BrowserEngineType.Edge,
                _ => BrowserEngineType.Chrome
            };
            _storage.Db.Settings.DefaultLanguage = _cboSetLang.Text.Trim();
            _storage.Db.Settings.DefaultWindowWidth = (int)_numSetW.Value;
            _storage.Db.Settings.DefaultWindowHeight = (int)_numSetH.Value;
            _storage.Db.Settings.DefaultStartupUrl = _txtSetStartupUrl.Text.Trim();
            _storage.Db.Settings.TileColumns = _cboSetTileCols.SelectedIndex == 0 ? 0 : _cboSetTileCols.SelectedIndex + 1;
            _storage.Save();
            MessageBox.Show(this, "Đã lưu cài đặt hệ thống thành công!", "LiteLogin", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };

        var btnTrimRam = UiTheme.CreateSuccessButton("⚡ Giải phóng tối đa RAM ngay", 225, 38);
        btnTrimRam.Location = new Point(238, y);
        btnTrimRam.Click += (_, _) =>
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            try { EmptyWorkingSet(Process.GetCurrentProcess().Handle); } catch { }
            UpdateFooterTelemetry();
            MessageBox.Show(this, $"Đã nén gọn bộ nhớ thành công!\n{_lblFooterRam.Text}", "Tối ưu RAM", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };

        var btnRedetect = UiTheme.CreateSecondaryButton("🔍 Dò lại Chrome/Edge", 175, 38);
        btnRedetect.Location = new Point(477, y);
        btnRedetect.Click += (_, _) =>
        {
            var (ch, ed) = BrowserDetector.DetectInstalledBrowsers();
            if (!string.IsNullOrEmpty(ch)) _txtSetChrome.Text = ch;
            if (!string.IsNullOrEmpty(ed)) _txtSetEdge.Text = ed;
        };

        card.Controls.AddRange([btnSaveSettings, btnTrimRam, btnRedetect]);

        var spacer = new Panel { Dock = DockStyle.Top, Height = 12 };
        panel.Controls.Add(card);
        panel.Controls.Add(spacer);
        panel.Controls.Add(top);
        return panel;
    }

    // =========================================================================
    // ACTIONS & REFRESH LOGIC
    // =========================================================================
    private void RefreshAllViews()
    {
        PopulateGroupFilterDropdown();
        RefreshProfilesGrid();
        RefreshGroupsGrid();
        RefreshProxiesGrid();
        RefreshExtensionsGrid();
        UpdateFooterTelemetry();
    }

    private void PopulateGroupFilterDropdown()
    {
        var prevId = (_cboFilterGroup.SelectedItem as FilterGroupItem)?.Id ?? "";
        _cboFilterGroup.Items.Clear();
        _cboFilterGroup.Items.Add(new FilterGroupItem("", "📁 Tất cả Nhóm"));
        foreach (var g in _storage.Db.Groups)
            _cboFilterGroup.Items.Add(new FilterGroupItem(g.Id, $"📁 {g.Name}"));

        int idx = 0;
        for (int i = 0; i < _cboFilterGroup.Items.Count; i++)
        {
            if (_cboFilterGroup.Items[i] is FilterGroupItem f && f.Id == prevId)
            {
                idx = i;
                break;
            }
        }
        _cboFilterGroup.SelectedIndex = idx;
    }

    private void RefreshProfilesGrid()
    {
        if (_gridProfiles == null) return;

        var keyword = _txtSearch.Text.Trim();
        var groupFilter = (_cboFilterGroup.SelectedItem as FilterGroupItem)?.Id ?? "";
        int statusFilter = _cboFilterStatus.SelectedIndex;

        var groupLookup = _storage.Db.Groups.ToDictionary(g => g.Id, g => g.Name, StringComparer.OrdinalIgnoreCase);

        _gridProfiles.SuspendLayout();
        _gridProfiles.Rows.Clear();

        foreach (var p in _storage.Db.Profiles)
        {
            var status = _runner.GetStatus(p.Id);
            if (!string.IsNullOrEmpty(groupFilter) && p.GroupId != groupFilter)
                continue;
            if (statusFilter == 1 && status is not (ProfileRunStatus.Running or ProfileRunStatus.Starting))
                continue;
            if (statusFilter == 2 && status != ProfileRunStatus.Ready)
                continue;

            if (!string.IsNullOrEmpty(keyword))
            {
                bool match = p.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                             || p.Id.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                             || p.ApiId.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase)
                             || p.Notes.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                             || p.Proxy.Host.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                             || p.Proxy.LastKnownIp.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                             || p.Tags.Any(t => t.Contains(keyword, StringComparison.OrdinalIgnoreCase));
                if (!match) continue;
            }

            var grpName = groupLookup.GetValueOrDefault(p.GroupId, "Mặc định");
            var engineBadge = p.BrowserType switch
            {
                BrowserEngineType.FingerprintChromium => "[FP-C++]",
                BrowserEngineType.Edge => "[Edge]",
                BrowserEngineType.Custom => "[Custom]",
                _ => "[Chrome]"
            };
            var lastOpenStr = p.LastOpenedAt.HasValue ? p.LastOpenedAt.Value.ToString("dd/MM HH:mm") : "Chưa mở";
            bool isChecked = _checkedProfileIds.Contains(p.Id);

            int rowIdx = _gridProfiles.Rows.Add(
                isChecked,
                p.ApiId,
                $"{p.Name}  {engineBadge}",
                grpName,
                p.Tags.Count > 0 ? string.Join(", ", p.Tags) : "—",
                p.Proxy.ToDisplayString(),
                "",
                p.Notes,
                lastOpenStr,
                ""
            );
            _gridProfiles.Rows[rowIdx].Tag = p;
        }

        _gridProfiles.ResumeLayout();
        UpdateFooterTelemetry();
    }

    private void RefreshGroupsGrid()
    {
        if (_gridGroups == null) return;
        _gridGroups.Rows.Clear();
        foreach (var g in _storage.Db.Groups)
        {
            int count = _storage.Db.Profiles.Count(p => p.GroupId == g.Id);
            int running = _storage.Db.Profiles.Count(p => p.GroupId == g.Id && _runner.GetStatus(p.Id) == ProfileRunStatus.Running);
            int idx = _gridGroups.Rows.Add(g.Name, $"{count} Profile", $"{running} đang chạy", g.Description);
            _gridGroups.Rows[idx].Tag = g;
        }
    }

    private void RefreshProxiesGrid()
    {
        if (_gridProxies == null) return;
        _gridProxies.Rows.Clear();
        foreach (var sp in _storage.Db.SavedProxies)
        {
            var p = sp.Proxy;
            var cName = p.GetResolvedCountryName();
            var ipTxt = string.IsNullOrEmpty(p.LastKnownIp)
                ? "Chưa kiểm tra"
                : $"{(string.IsNullOrEmpty(cName) ? "" : $"[{p.LastKnownCountry} - {cName}] ")}{p.LastKnownIp}";
            var pingTxt = p.LastLatencyMs > 0 ? $"{p.LastLatencyMs} ms" : "—";
            int idx = _gridProxies.Rows.Add(
                string.IsNullOrWhiteSpace(sp.Label) ? $"Proxy #{_gridProxies.Rows.Count + 1}" : sp.Label,
                p.Protocol.ToString().ToUpper(),
                $"{p.Host}:{p.Port}",
                p.HasAuth ? p.Username : "(Không mật khẩu)",
                ipTxt,
                pingTxt
            );
            _gridProxies.Rows[idx].Tag = sp;
        }
    }

    private void RefreshExtensionsGrid()
    {
        if (_gridExtensions == null) return;
        _gridExtensions.Rows.Clear();
        foreach (var ext in _storage.Db.SharedExtensions)
        {
            int idx = _gridExtensions.Rows.Add(ext.EnabledForAll, ext.Name, ext.Version, ext.FolderPath);
            _gridExtensions.Rows[idx].Tag = ext;
        }
    }

    private void RefreshSettingsDiskInfo()
    {
        Task.Run(() =>
        {
            long bytes = StorageService.CalculateDirectorySize(_storage.GetProfilesRootDirectory());
            if (!IsDisposed && IsHandleCreated)
            {
                BeginInvoke(() =>
                {
                    _lblDiskUsage.Text = $"📦 Tổng dung lượng dữ liệu của {_storage.Db.Profiles.Count} Profile trên ổ cứng: {StorageService.FormatBytes(bytes)}";
                });
            }
        });
    }

    private void OpenCreateProfileDialog()
    {
        using var dlg = new ProfileEditForm(_storage);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            _storage.AddProfile(dlg.ResultProfile);
            RefreshProfilesGrid();
        }
    }

    private void OpenBulkCreateDialog()
    {
        using var dlg = new BulkCreateForm(_storage);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            RefreshProfilesGrid();
        }
    }

    private async void EditSingleProfile(BrowserProfile profile)
    {
        using var dlg = new ProfileEditForm(_storage, profile);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            int idx = _storage.Db.Profiles.FindIndex(x => x.Id == profile.Id);
            if (idx >= 0)
            {
                var updated = dlg.ResultProfile;
                _storage.Db.Profiles[idx] = updated;
                _storage.Save();
                RefreshProfilesGrid();

                if (_runner.GetStatus(updated.Id) != ProfileRunStatus.Ready)
                {
                    var restart = MessageBox.Show(
                        this,
                        $"Profile [{updated.Name}] đang mở. Bạn có muốn tự động khởi động lại cửa sổ Chrome ngay để áp dụng Proxy / Múi giờ mới không?",
                        "Áp dụng cấu hình mới",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Question);

                    if (restart == DialogResult.Yes)
                    {
                        try
                        {
                            await _runner.StopProfileAsync(updated.Id);
                            await _runner.StartProfileAsync(updated);
                            RefreshProfilesGrid();
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(this, ex.Message, "Lỗi khởi động lại", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                    }
                }
            }
        }
    }

    private async Task ToggleSingleProfileRunAsync(BrowserProfile profile)
    {
        var st = _runner.GetStatus(profile.Id);
        try
        {
            if (st == ProfileRunStatus.Ready)
            {
                await _runner.StartProfileAsync(profile);
                RefreshProfilesGrid();
            }
            else if (st == ProfileRunStatus.Running)
            {
                await _runner.StopProfileAsync(profile.Id);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Lỗi khởi chạy Profile", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private List<BrowserProfile> GetTargetProfilesForBulkAction()
    {
        if (_checkedProfileIds.Count > 0)
        {
            return _storage.Db.Profiles.Where(p => _checkedProfileIds.Contains(p.Id)).ToList();
        }

        var selected = new List<BrowserProfile>();
        foreach (DataGridViewRow row in _gridProfiles.SelectedRows)
        {
            if (row.Tag is BrowserProfile p)
                selected.Add(p);
        }
        return selected;
    }

    private async Task StartSelectedProfilesAsync()
    {
        var targets = GetTargetProfilesForBulkAction()
            .Where(p => _runner.GetStatus(p.Id) == ProfileRunStatus.Ready)
            .ToList();
        if (targets.Count == 0) return;

        foreach (var p in targets)
        {
            try
            {
                await _runner.StartProfileAsync(p);
                await Task.Delay(180);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Lỗi mở [{p.Name}]: {ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                break;
            }
        }
    }

    private async Task StopSelectedProfilesAsync()
    {
        var targets = GetTargetProfilesForBulkAction()
            .Where(p => _runner.GetStatus(p.Id) is ProfileRunStatus.Running or ProfileRunStatus.Starting)
            .ToList();
        if (targets.Count == 0) return;

        await Parallel.ForEachAsync(targets, async (p, ct) =>
        {
            await _runner.StopProfileAsync(p.Id, ct);
        });
    }

    private void TileRunningWindows()
    {
        var pids = _runner.GetRunningProcessIds();
        if (pids.Count == 0)
        {
            MessageBox.Show(this, "Hiện chưa có cửa sổ Profile nào đang chạy để sắp xếp.", "Sắp xếp cửa sổ", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        int arranged = WindowArrangerService.ArrangeBrowserWindows(pids, _storage.Db.Settings.TileColumns);
        if (arranged == 0)
        {
            MessageBox.Show(this, "Không tìm thấy cửa sổ trình duyệt hiển thị trên màn hình.", "Sắp xếp cửa sổ", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void InvalidateProfileRow(string profileId)
    {
        if (IsDisposed || !IsHandleCreated) return;
        void UpdateRow()
        {
            foreach (DataGridViewRow row in _gridProfiles.Rows)
            {
                if (row.Tag is BrowserProfile p && p.Id == profileId)
                {
                    row.Cells["ColProxy"].Value = p.Proxy.ToDisplayString();
                    _gridProfiles.InvalidateRow(row.Index);
                    break;
                }
            }
        }
        if (InvokeRequired) BeginInvoke(UpdateRow);
        else UpdateRow();
    }

    private async Task QuickInlineCheckSingleProxyAsync(BrowserProfile profile)
    {
        if (!profile.Proxy.IsEnabled || !_checkingProfileIds.TryAdd(profile.Id, 1))
            return;

        InvalidateProfileRow(profile.Id);
        try
        {
            var res = await ProxyChecker.CheckAsync(profile.Proxy);
            res.ApplyTo(profile.Proxy);
            _storage.Save();
        }
        finally
        {
            _checkingProfileIds.TryRemove(profile.Id, out _);
            InvalidateProfileRow(profile.Id);
        }
    }

    private async Task CheckSingleProfileProxyAsync(BrowserProfile profile)
    {
        if (!profile.Proxy.IsEnabled)
        {
            MessageBox.Show(this, $"Profile [{profile.Name}] đang dùng kết nối trực tiếp (không cấu hình Proxy).", "Kiểm tra Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _checkingProfileIds.TryAdd(profile.Id, 1);
        InvalidateProfileRow(profile.Id);
        Cursor = Cursors.WaitCursor;
        try
        {
            var res = await ProxyChecker.CheckAsync(profile.Proxy);
            res.ApplyTo(profile.Proxy);
            _storage.Save();
            InvalidateProfileRow(profile.Id);

            if (res.Success)
            {
                var cName = GeoLocaleHelper.GetCountryDisplayName(res.CountryCode, res.CountryName);
                var ispLine = res.IsDatacenterHosting
                    ? $"⚠ Loại mạng: VPS / Datacenter ({res.IspName})"
                    : $"✔ Loại mạng: Dân cư / ISP sạch ({res.IspName})";
                MessageBox.Show(
                    this,
                    $"✔ Proxy hoạt động tốt!\nQuốc gia: {cName} ({res.CountryCode} - {res.City})\nIP: {res.IpAddress}\nMúi giờ: {res.Timezone}\nĐộ trễ: {res.LatencyMs} ms\n{ispLine}",
                    profile.Name,
                    MessageBoxButtons.OK,
                    res.IsDatacenterHosting ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            else
            {
                MessageBox.Show(this, $"✖ Proxy lỗi: {res.ErrorMessage}", profile.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _checkingProfileIds.TryRemove(profile.Id, out _);
            InvalidateProfileRow(profile.Id);
            Cursor = Cursors.Default;
        }
    }

    private async Task OpenBulkUpdateProxyDialogAsync(IReadOnlyList<BrowserProfile>? explicitTargets = null)
    {
        var targets = explicitTargets?.ToList() ?? GetTargetProfilesForBulkAction();
        if (targets.Count == 0)
        {
            MessageBox.Show(
                this,
                "Hãy tích chọn ô vuông ở đầu dòng của ít nhất 1 Profile (hoặc chọn dòng trên bảng) rồi bấm [↻ Cập nhật Proxy].",
                "Cập nhật Proxy",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        using var dlg = new BulkProxyUpdateForm(_storage, targets);
        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;

        RefreshAllViews();

        var runningTargets = targets
            .Where(p => _runner.GetStatus(p.Id) is ProfileRunStatus.Running or ProfileRunStatus.Starting)
            .ToList();

        if (runningTargets.Count > 0)
        {
            var restart = MessageBox.Show(
                this,
                $"Đã cập nhật Proxy thành công cho {dlg.UpdatedCount} hồ sơ!\n\n" +
                $"Đang có {runningTargets.Count} hồ sơ đang mở trình duyệt. Bạn có muốn tự động khởi động lại các cửa sổ này ngay để nhận IP & Múi giờ mới không?",
                "Áp dụng Proxy mới ngay",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (restart == DialogResult.Yes)
            {
                foreach (var p in runningTargets)
                {
                    try
                    {
                        await _runner.StopProfileAsync(p.Id);
                        await _runner.StartProfileAsync(p);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(this, $"Lỗi khởi động lại [{p.Name}]: {ex.Message}", "Cảnh báo Proxy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    }
                }
                RefreshProfilesGrid();
            }
        }
    }

    private async Task CheckSelectedProxiesAsync()
    {
        var targets = GetTargetProfilesForBulkAction().Where(p => p.Proxy.IsEnabled).ToList();
        if (targets.Count == 0)
        {
            // GenLogin UX: if no checkbox is ticked, check ALL profiles that have a proxy configured!
            targets = _storage.Db.Profiles.Where(p => p.Proxy.IsEnabled).ToList();
        }

        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Hiện chưa có Profile nào được gắn Proxy để kiểm tra.", "Kiểm tra Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        foreach (var p in targets)
        {
            _checkingProfileIds.TryAdd(p.Id, 1);
            InvalidateProfileRow(p.Id);
        }

        int ok = 0;
        try
        {
            await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (p, ct) =>
            {
                try
                {
                    var res = await ProxyChecker.CheckAsync(p.Proxy, ct);
                    res.ApplyTo(p.Proxy);
                    if (res.Success) Interlocked.Increment(ref ok);
                }
                finally
                {
                    _checkingProfileIds.TryRemove(p.Id, out _);
                    InvalidateProfileRow(p.Id);
                }
            });
            _storage.Save();
            _lblFooterStats.Text = $"✔ Check Proxy hoàn tất: {ok}/{targets.Count} Live — Đã hiện tên quốc gia ngay tại cột Proxy!";
        }
        catch
        {
            foreach (var p in targets)
            {
                _checkingProfileIds.TryRemove(p.Id, out _);
                InvalidateProfileRow(p.Id);
            }
        }
    }

    private void CleanSelectedCaches()
    {
        var targets = GetTargetProfilesForBulkAction()
            .Where(p => _runner.GetStatus(p.Id) == ProfileRunStatus.Ready)
            .ToList();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Hãy chọn ít nhất 1 Profile (đang ở trạng thái Sẵn sàng) để dọn Cache.", "Dọn Cache", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        long totalFreed = 0;
        foreach (var p in targets)
            totalFreed += _storage.CleanProfileCache(p.Id);

        MessageBox.Show(this, $"Đã dọn dẹp Cache của {targets.Count} Profile.\nGiải phóng: {StorageService.FormatBytes(totalFreed)} (giữ nguyên toàn bộ Cookie & phiên đăng nhập).", "Hoàn tất", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void DeleteSingleProfile(BrowserProfile profile)
    {
        if (_runner.GetStatus(profile.Id) != ProfileRunStatus.Ready)
        {
            MessageBox.Show(this, "Vui lòng đóng Profile trước khi xoá.", "Profile đang mở", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (MessageBox.Show(this, $"Xoá vĩnh viễn Profile [{profile.Name}] cùng toàn bộ thư mục dữ liệu của nó?", "Xác nhận xoá", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
        {
            _checkedProfileIds.Remove(profile.Id);
            _storage.DeleteProfile(profile.Id, deleteDiskData: true);
            RefreshProfilesGrid();
        }
    }

    private void DeleteSelectedProfiles()
    {
        var targets = GetTargetProfilesForBulkAction()
            .Where(p => _runner.GetStatus(p.Id) == ProfileRunStatus.Ready)
            .ToList();
        if (targets.Count == 0) return;

        if (MessageBox.Show(this, $"Xoá vĩnh viễn {targets.Count} Profile đã chọn cùng thư mục dữ liệu trên ổ cứng?", "Xác nhận xoá hàng loạt", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
        {
            foreach (var p in targets)
            {
                _checkedProfileIds.Remove(p.Id);
                _storage.DeleteProfile(p.Id, deleteDiskData: true);
            }
            RefreshProfilesGrid();
        }
    }

    private void ExportSingleProfileZip(BrowserProfile profile)
    {
        using var sfd = new SaveFileDialog
        {
            Title = $"Xuất Profile [{profile.Name}] ra ZIP",
            Filter = "LiteLogin Profile ZIP (*.zip)|*.zip",
            FileName = $"LiteLogin_Profile_{profile.Name.Replace(" ", "_")}_{DateTime.Now:yyyyMMdd}.zip"
        };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;

        var includeDlg = MessageBox.Show(this,
            "Có xuất kèm Cookie và dữ liệu đăng nhập (Session) không?\n\nChọn Có để xuất đầy đủ (file ZIP lớn hơn).\nChọn Không để chỉ xuất cấu hình.",
            "Tuỳ chọn xuất", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (includeDlg == DialogResult.Cancel) return;

        try
        {
            _storage.ExportProfilesZip([profile.Id], sfd.FileName, includeDlg == DialogResult.Yes);
            MessageBox.Show(this, $"✅ Đã xuất Profile [{profile.Name}] ra:\n{sfd.FileName}", "Xuất thành công", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Lỗi xuất ZIP: {ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportSelectedProfilesZip()
    {
        var targets = GetTargetProfilesForBulkAction();
        if (targets.Count == 0)
        {
            MessageBox.Show(this, "Chưa chọn Profile nào để xuất.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var sfd = new SaveFileDialog
        {
            Title = $"Xuất {targets.Count} Profile ra ZIP",
            Filter = "LiteLogin Profile ZIP (*.zip)|*.zip",
            FileName = $"LiteLogin_Profiles_{targets.Count}profiles_{DateTime.Now:yyyyMMdd}.zip"
        };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;

        var includeDlg = MessageBox.Show(this,
            $"Xuất {targets.Count} Profile.\nCó xuất kèm Cookie và dữ liệu đăng nhập không?\n\nChọn Không để chỉ xuất cấu hình (nhanh hơn).",
            "Tuỳ chọn xuất", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (includeDlg == DialogResult.Cancel) return;

        try
        {
            _storage.ExportProfilesZip(targets.Select(p => p.Id), sfd.FileName, includeDlg == DialogResult.Yes);
            MessageBox.Show(this, $"✅ Đã xuất {targets.Count} Profile ra:\n{sfd.FileName}", "Xuất thành công", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Lỗi xuất ZIP: {ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ImportProfilesFromZip()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "Nhập Profile từ file ZIP",
            Filter = "LiteLogin Profile ZIP (*.zip)|*.zip"
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;

        var overwriteAnswer = MessageBox.Show(this,
            "Nếu Profile đã tồn tại (cùng ID), có muốn ghi đè không?\n\nChọn Có: ghi đè.\nChọn Không: bỏ qua Profile trùng.",
            "Tuỳ chọn nhập", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (overwriteAnswer == DialogResult.Cancel) return;

        try
        {
            var (imported, skipped, log) = _storage.ImportProfilesZip(ofd.FileName, overwriteAnswer == DialogResult.Yes);
            RefreshAllViews();
            var summary = $"✅ Nhập thành công: {imported} Profile.\n⚠️ Bỏ qua: {skipped} Profile trùng.\n\nChi tiết:\n" + string.Join("\n", log.Take(20));
            MessageBox.Show(this, summary, "Kết quả nhập Profile", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Lỗi nhập ZIP: {ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ShowBulkImportProxiesModal()
    {
        using var dlg = new Form
        {
            Text = "Nhập hàng loạt Proxy vào Kho",
            Size = new Size(560, 420),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            BackColor = Color.White,
            Font = UiTheme.FontRegular
        };

        var cboProto = new ComboBox { Location = new Point(18, 16), Width = 180, DropDownStyle = ComboBoxStyle.DropDownList };
        cboProto.Items.AddRange(["Mặc định HTTP", "Mặc định SOCKS5"]);
        cboProto.SelectedIndex = 0;

        var txt = new TextBox
        {
            Location = new Point(18, 52),
            Size = new Size(508, 265),
            Multiline = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = UiTheme.FontMono,
            PlaceholderText = "Mỗi dòng 1 Proxy:\r\n103.1.2.3:8080:user:pass\r\nsocks5://45.6.7.8:1080:user:pass"
        };

        var btnOk = UiTheme.CreatePrimaryButton("Lưu vào Kho Proxy", 170, 36);
        btnOk.Location = new Point(356, 330);
        btnOk.Click += (_, _) =>
        {
            var proto = cboProto.SelectedIndex == 1 ? ProxyProtocol.Socks5 : ProxyProtocol.Http;
            int added = 0;
            foreach (var line in txt.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (ProxyConfig.TryParse(line, proto, out var p))
                {
                    added++;
                    _storage.Db.SavedProxies.Add(new SavedProxyItem
                    {
                        Label = $"Proxy #{_storage.Db.SavedProxies.Count + 1}",
                        Proxy = p
                    });
                }
            }
            _storage.Save();
            RefreshProxiesGrid();
            dlg.DialogResult = DialogResult.OK;
            MessageBox.Show(this, $"Đã nhập thành công {added} Proxy vào Kho.", "Kho Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };

        dlg.Controls.AddRange([cboProto, txt, btnOk]);
        dlg.ShowDialog(this);
    }

    private async Task CheckAllSavedProxiesAsync()
    {
        if (_storage.Db.SavedProxies.Count == 0) return;
        Cursor = Cursors.WaitCursor;
        int ok = 0;
        try
        {
            await Parallel.ForEachAsync(_storage.Db.SavedProxies, new ParallelOptions { MaxDegreeOfParallelism = 10 }, async (item, ct) =>
            {
                var res = await ProxyChecker.CheckAsync(item.Proxy, ct);
                if (res.Success)
                {
                    res.ApplyTo(item.Proxy);
                    Interlocked.Increment(ref ok);
                }
                else
                {
                    item.Proxy.LastKnownIp = "LỖI KẾT NỐI";
                    item.Proxy.LastLatencyMs = 0;
                }
            });
            _storage.Save();
            RefreshProxiesGrid();
            MessageBox.Show(this, $"Hoàn tất kiểm tra Kho Proxy: {ok}/{_storage.Db.SavedProxies.Count} Live.", "Kho Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private void AutoAssignSavedProxiesToProfiles()
    {
        if (_storage.Db.SavedProxies.Count == 0)
        {
            MessageBox.Show(this, "Kho Proxy đang trống. Hãy nhập Proxy vào kho trước.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var emptyProfiles = _storage.Db.Profiles.Where(p => !p.Proxy.IsEnabled).ToList();
        if (emptyProfiles.Count == 0)
        {
            MessageBox.Show(this, "Tất cả Profile hiện tại đều đã có Proxy.", "Thông báo", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        for (int i = 0; i < emptyProfiles.Count; i++)
        {
            emptyProfiles[i].Proxy = _storage.Db.SavedProxies[i % _storage.Db.SavedProxies.Count].Proxy.Clone();
        }
        _storage.Save();
        RefreshProfilesGrid();
        MessageBox.Show(this, $"Đã gán tự động Proxy cho {emptyProfiles.Count} Profile!", "Hoàn tất", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void AddSharedExtensionFolder()
    {
        using var fbd = new FolderBrowserDialog { Description = "Chọn thư mục Extension đã giải nén (có chứa manifest.json)" };
        if (fbd.ShowDialog(this) != DialogResult.OK) return;

        var manifestPath = Path.Combine(fbd.SelectedPath, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            MessageBox.Show(this, "Thư mục này không có file manifest.json.", "Extension không hợp lệ", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string extName = Path.GetFileName(fbd.SelectedPath);
        string extVer = "1.0";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.TryGetProperty("name", out var n) && !string.IsNullOrWhiteSpace(n.GetString()) && !n.GetString()!.StartsWith("__MSG_"))
                extName = n.GetString()!;
            if (doc.RootElement.TryGetProperty("version", out var v) && !string.IsNullOrWhiteSpace(v.GetString()))
                extVer = v.GetString()!;
        }
        catch { }

        if (_storage.Db.SharedExtensions.Any(x => x.FolderPath.Equals(fbd.SelectedPath, StringComparison.OrdinalIgnoreCase)))
            return;

        _storage.Db.SharedExtensions.Add(new SharedExtensionItem
        {
            Name = extName,
            Version = extVer,
            FolderPath = fbd.SelectedPath,
            EnabledForAll = true
        });
        _storage.Save();
        RefreshExtensionsGrid();
    }

    private void OnProfileStatusChanged(string profileId, ProfileRunStatus status)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            foreach (DataGridViewRow row in _gridProfiles.Rows)
            {
                if (row.Tag is BrowserProfile p && p.Id == profileId)
                {
                    row.Cells["ColProxy"].Value = p.Proxy.ToDisplayString();
                    _gridProfiles.InvalidateRow(row.Index);
                    break;
                }
            }
            UpdateFooterTelemetry();
        });
    }

    private void UpdateFooterTelemetry()
    {
        if (IsDisposed || _isForceClosingOnExpiry) return;

        if (++_clockSyncCounter >= 180)
        {
            _clockSyncCounter = 0;
            _ = LicenseGuardService.SyncNetworkClockAsync();
        }

        // Periodic 20-second online Heartbeat & Remote Blocklist check
        if (_clockSyncCounter % 20 == 10 && LicenseGuardService.CurrentLicense != null)
        {
            _ = PollRemoteRevocationAsync();
        }

        if (LicenseGuardService.CurrentLicense != null &&
            !LicenseGuardService.CheckLiveExpiration(out var rem))
        {
            _isForceClosingOnExpiry = true;
            _ramTimer.Stop();
            _ = TriggerLicenseExpiredAutoShutdownAsync();
            return;
        }

        int total = _storage.Db.Profiles.Count;
        int running = _runner.RunningCount;
        var apiBadge = _apiServer.IsCompatPortListening ? "API: 55555+55550" : (_apiServer.IsPrimaryListening ? "API: 55555" : "API: Off");
        var licText = LicenseGuardService.FormatLicenseSummary(LicenseGuardService.CurrentLicense);
        _lblFooterStats.Text = $"Tổng: {total} | Chạy: {running} | 🔌 {apiBadge} | 🔐 {licText}";
        _lblFooterStats.ForeColor = (LicenseGuardService.CurrentLicense is { IsLifetime: false } &&
                                     LicenseGuardService.CheckLiveExpiration(out var left) && left.TotalHours < 1)
            ? UiTheme.DangerText
            : UiTheme.TextMuted;

        if (_clockSyncCounter % 3 == 1)
        {
            using var proc = Process.GetCurrentProcess();
            double ramMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            _lblFooterRam.Text = $"⚡ LiteLogin RAM: {ramMb:F1} MB   |   HWID: {LicenseGuardService.GetHardwareId()}";
        }
    }

    private async Task TriggerLicenseExpiredAutoShutdownAsync()
    {
        try
        {
            // 1. Automatically shut down all open browser profiles immediately
            await _runner.StopAllProfilesAsync();
        }
        catch { }

        // 2. Wipe expired authorization vault
        LicenseGuardService.RevokeLocalAuthorization();

        // 3. Hide workspace & tray
        Hide();
        if (_trayIcon != null) _trayIcon.Visible = false;

        // 4. Show 8-second auto-closing notice (allows entering a renewal key, otherwise exits completely on its own)
        bool renewed = ShowAutoClosingExpiryNotice();
        if (renewed)
        {
            _isForceClosingOnExpiry = false;
            if (_trayIcon != null) _trayIcon.Visible = true;
            Show();
            Activate();
            _ramTimer.Start();
            UpdateFooterTelemetry();
        }
        else
        {
            Close();
        }
    }

    private async Task PollRemoteRevocationAsync()
    {
        if (_isForceClosingOnExpiry || IsDisposed) return;

        var (allowed, reason) = await SecurityGuardPolicyService.CheckRemoteAuthorizationAsync();
        if (!allowed && !_isForceClosingOnExpiry && !IsDisposed && IsHandleCreated)
        {
            BeginInvoke(async () =>
            {
                if (_isForceClosingOnExpiry) return;
                _isForceClosingOnExpiry = true;
                _ramTimer.Stop();

                try { await _runner.StopAllProfilesAsync(); } catch { }
                LicenseGuardService.RevokeLocalAuthorization();

                Hide();
                if (_trayIcon != null) _trayIcon.Visible = false;

                using var alert = new Form
                {
                    Text = "Khoá truy cập từ xa — LiteLogin",
                    Size = new Size(470, 220),
                    StartPosition = FormStartPosition.CenterScreen,
                    FormBorderStyle = FormBorderStyle.FixedDialog,
                    MaximizeBox = false,
                    MinimizeBox = false,
                    TopMost = true,
                    BackColor = Color.White,
                    Font = UiTheme.FontRegular
                };
                if (_appIcon != null) alert.Icon = _appIcon;

                alert.Controls.Add(new Label
                {
                    Text = "🚫 QUYỀN SỬ DỤNG ĐÃ BỊ KHOÁ TỪ XA",
                    Location = new Point(22, 18),
                    AutoSize = true,
                    Font = UiTheme.FontTitle,
                    ForeColor = UiTheme.DangerText
                });
                alert.Controls.Add(new Label
                {
                    Text = reason,
                    Location = new Point(24, 56),
                    Size = new Size(415, 65),
                    ForeColor = UiTheme.TextPrimary
                });
                var btnExit = UiTheme.CreateDangerButton("Đóng ứng dụng (5s)", 160, 36);
                btnExit.Location = new Point(275, 130);
                btnExit.Click += (_, _) => alert.Close();
                alert.Controls.Add(btnExit);

                int s = 5;
                using var closeTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                closeTimer.Tick += (_, _) =>
                {
                    if (--s <= 0) { closeTimer.Stop(); alert.Close(); }
                    else btnExit.Text = $"Đóng ứng dụng ({s}s)";
                };
                closeTimer.Start();

                alert.ShowDialog();
                Close();
            });
        }
    }

    private bool ShowAutoClosingExpiryNotice()
    {
        bool askRenew = false;
        int secs = 8;

        using var notice = new Form
        {
            Text = "Hết thời hạn sử dụng — LiteLogin",
            Size = new Size(480, 240),
            StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            TopMost = true,
            BackColor = Color.White,
            Font = UiTheme.FontRegular
        };
        if (_appIcon != null) notice.Icon = _appIcon;

        var lblTitle = new Label
        {
            Text = "⏰ ĐÃ HẾT THỜI HẠN SỬ DỤNG",
            Location = new Point(22, 20),
            AutoSize = true,
            Font = UiTheme.FontTitle,
            ForeColor = UiTheme.DangerText
        };
        var lblBody = new Label
        {
            Text = "Thời gian cấp phép do chủ phần mềm cấp đã kết thúc.\nToàn bộ cửa sổ trình duyệt đã được tự động đóng an toàn.",
            Location = new Point(24, 58),
            Size = new Size(425, 48),
            ForeColor = UiTheme.TextPrimary
        };
        var btnCloseNow = UiTheme.CreateSecondaryButton($"Tự đóng ({secs}s)", 135, 36);
        btnCloseNow.Location = new Point(165, 132);
        btnCloseNow.Click += (_, _) => notice.Close();

        var btnRenew = UiTheme.CreatePrimaryButton("🔑 Nhập Key mới", 145, 36);
        btnRenew.Location = new Point(308, 132);
        btnRenew.Click += (_, _) =>
        {
            askRenew = true;
            notice.Close();
        };

        using var t = new System.Windows.Forms.Timer { Interval = 1000 };
        t.Tick += (_, _) =>
        {
            secs--;
            if (secs <= 0)
            {
                t.Stop();
                notice.Close();
            }
            else
            {
                btnCloseNow.Text = $"Tự đóng ({secs}s)";
            }
        };
        t.Start();

        notice.Controls.AddRange([lblTitle, lblBody, btnCloseNow, btnRenew]);
        notice.ShowDialog();

        if (askRenew)
        {
            using var act = new ActivationForm("Khóa cũ đã hết hạn. Vui lòng nhập khóa gia hạn mới:");
            return act.ShowDialog() == DialogResult.OK;
        }
        return false;
    }

    private Task InvokeOnUiAsync(Func<Task> work)
    {
        if (!IsHandleCreated || IsDisposed)
            return work();

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(async () =>
        {
            try
            {
                await work();
                RefreshProfilesGrid();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    private async Task ImportFromGenLoginClickedAsync()
    {
        Cursor = Cursors.WaitCursor;
        try
        {
            var res = await GenLoginMigrationService.ImportFromGenLoginAsync(_storage, _runner);
            PopulateGroupFilterDropdown();
            RefreshProfilesGrid();

            var summary =
                $"• Tạo mới: {res.ProfilesImported} Profile | Cập nhật: {res.ProfilesUpdated} Profile\n" +
                $"• Đã chuyển trực tiếp phiên Cookie TikTok: {res.CookieSessionsTransferred} tài khoản\n" +
                (res.DatacenterProxiesDetected > 0
                    ? $"• ⚠ CẢNH BÁO: Phát hiện {res.DatacenterProxiesDetected} Proxy là IP Máy chủ ảo (VPS/Datacenter) — hãy thay sang IP Dân cư (ISP) riêng biệt trước khi đăng TikTok!\n\n"
                    : "\n") +
                string.Join("\n", res.Details.Take(10));

            MessageBox.Show(
                this,
                summary,
                "Đồng bộ từ GenLogin -> LiteLogin",
                MessageBoxButtons.OK,
                res.DatacenterProxiesDetected > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Lỗi khi nhập từ GenLogin:\n{ex.Message}", "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_isForceClosingOnExpiry && _runner.RunningCount > 0)
        {
            if (_explicitQuitAllConfirmed)
            {
                _explicitQuitAllConfirmed = false;
                var confirmAll = MessageBox.Show(
                    this,
                    $"Đóng gọn tất cả {_runner.RunningCount} trình duyệt đang mở và thoát hoàn toàn LiteLogin?",
                    "Thoát hoàn toàn LiteLogin",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (confirmAll != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                Cursor = Cursors.WaitCursor;
                Task.Run(() => _runner.StopAllProfilesAsync()).GetAwaiter().GetResult();
            }
            else
            {
                var ans = MessageBox.Show(
                    this,
                    $"Đang có {_runner.RunningCount} Profile trình duyệt đang chạy.\n\n" +
                    "• Chọn [Yes] để thu nhỏ xuống Khay hệ thống (Giữ sống Proxy, Múi giờ & cổng API Tool Reup 100% an toàn — Khuyên dùng).\n" +
                    "• Chọn [No] để đóng tất cả trình duyệt và thoát hoàn toàn LiteLogin.\n" +
                    "• Chọn [Cancel] để ở lại.",
                    "LiteLogin — Bảo vệ Môi trường & Proxy",
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Question);

                if (ans == DialogResult.Cancel)
                {
                    e.Cancel = true;
                    return;
                }

                if (ans == DialogResult.Yes)
                {
                    e.Cancel = true;
                    Hide();
                    _trayIcon?.ShowBalloonTip(
                        2500,
                        "LiteLogin đang chạy ngầm an toàn",
                        "Đang giữ cầu nối Proxy, Múi giờ & cổng API Reup cho các trình duyệt đang mở.",
                        ToolTipIcon.Info);
                    return;
                }

                Cursor = Cursors.WaitCursor;
                Task.Run(() => _runner.StopAllProfilesAsync()).GetAwaiter().GetResult();
            }
        }

        _ramTimer.Stop();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _apiServer.Dispose();
        _runner.Dispose();
        base.OnFormClosing(e);
    }

    private static Panel CreateViewHeader(string title, string subtitle)
    {
        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 72,
            BackColor = Color.White,
            Padding = new Padding(18, 12, 18, 12)
        };
        header.Paint += (_, e) =>
        {
            using var pen = new Pen(UiTheme.BorderColor);
            e.Graphics.DrawRectangle(pen, 0, 0, header.Width - 1, header.Height - 1);
        };

        header.Controls.Add(new Label
        {
            Text = title,
            Location = new Point(18, 12),
            AutoSize = true,
            Font = UiTheme.FontTitle,
            ForeColor = UiTheme.TextPrimary
        });
        header.Controls.Add(new Label
        {
            Text = subtitle,
            Location = new Point(19, 40),
            AutoSize = true,
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.TextMuted
        });
        return header;
    }

    private static void AddSettingLabel(Control parent, string text, int x, int y)
    {
        parent.Controls.Add(new Label
        {
            Text = text,
            Location = new Point(x, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = Color.FromArgb(51, 65, 85)
        });
    }

    private void BrowseExeInto(TextBox target)
    {
        using var ofd = new OpenFileDialog { Filter = "Executable (*.exe)|*.exe" };
        if (ofd.ShowDialog(this) == DialogResult.OK)
            target.Text = ofd.FileName;
    }

    private string? PromptInput(string title, string label, string defaultVal)
    {
        using var form = new Form
        {
            Text = title,
            Size = new Size(420, 175),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            BackColor = Color.White,
            Font = UiTheme.FontRegular
        };

        var lbl = new Label { Text = label, Location = new Point(16, 16), AutoSize = true };
        var txt = new TextBox { Text = defaultVal, Location = new Point(16, 44), Width = 370 };
        var btnOk = UiTheme.CreatePrimaryButton("Đồng ý", 100, 32);
        btnOk.Location = new Point(286, 88);
        btnOk.DialogResult = DialogResult.OK;
        form.AcceptButton = btnOk;
        form.Controls.AddRange([lbl, txt, btnOk]);

        return form.ShowDialog(this) == DialogResult.OK ? txt.Text : null;
    }

    private sealed record FilterGroupItem(string Id, string Text)
    {
        public override string ToString() => Text;
    }
}
