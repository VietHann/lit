using System.Text;
using LiteLogin.Models;
using LiteLogin.Services;
using LiteLogin.UI;

namespace LiteLogin.Forms;

public sealed class BulkProxyUpdateForm : Form
{
    private readonly StorageService _storage;
    private readonly IReadOnlyList<BrowserProfile> _targets;

    private ComboBox _cboMode = null!;
    private ComboBox _cboProtocol = null!;
    private TextBox _txtProxyLines = null!;
    private CheckBox _chkWrapAround = null!;
    private CheckBox _chkAutoCheckGeo = null!;
    private CheckBox _chkSaveToPool = null!;
    private DataGridView _gridPreview = null!;
    private Label _lblStatus = null!;
    private Button _btnTestLive = null!;
    private Button _btnApply = null!;

    public int UpdatedCount { get; private set; }

    public BulkProxyUpdateForm(StorageService storage, IReadOnlyList<BrowserProfile> targets)
    {
        _storage = storage;
        _targets = targets;

        InitializeUi();
        PopulateInitialValues();
        RebuildPreviewGrid();
    }

    private void InitializeUi()
    {
        Text = _targets.Count == 1
            ? $"↻ Cập nhật Proxy — [{_targets[0].ApiId}] {_targets[0].Name}"
            : $"↻ Cập nhật Proxy đồng loạt ({_targets.Count} hồ sơ đã chọn)";
        Size = new Size(860, 650);
        MinimumSize = new Size(780, 580);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = UiTheme.WorkspaceBg;
        Font = UiTheme.FontRegular;

        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 62,
            BackColor = Color.White,
            Padding = new Padding(18, 10, 18, 8)
        };
        header.Paint += (_, e) =>
        {
            using var pen = new Pen(UiTheme.BorderColor);
            e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
        };

        var namesPreview = string.Join(", ", _targets.Take(5).Select(p => $"[{p.ApiId}] {p.Name}"));
        if (_targets.Count > 5) namesPreview += $" ... (+{_targets.Count - 5} hồ sơ khác)";

        header.Controls.Add(new Label
        {
            Text = $"↻ Cập nhật Proxy cho {_targets.Count} hồ sơ (Chuẩn GenLogin)",
            Location = new Point(18, 9),
            AutoSize = true,
            Font = UiTheme.FontTitle,
            ForeColor = UiTheme.TextPrimary
        });
        header.Controls.Add(new Label
        {
            Text = $"Hồ sơ mục tiêu: {namesPreview}",
            Location = new Point(20, 36),
            Size = new Size(805, 20),
            Font = UiTheme.FontSmall,
            ForeColor = UiTheme.TextMuted
        });

        var body = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16, 12, 16, 10),
            BackColor = UiTheme.WorkspaceBg
        };

        var card = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.White,
            Padding = new Padding(18)
        };
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(UiTheme.BorderColor);
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };

        int y = 14;
        var lblMode = new Label
        {
            Text = "Phương thức gán Proxy:",
            Location = new Point(18, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.TextPrimary
        };
        _cboMode = new ComboBox
        {
            Location = new Point(18, y + 21),
            Width = 505,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboMode.Items.AddRange(
        [
            "1. Dán danh sách Proxy (Mỗi dòng 1 Proxy -> gán lần lượt từng hồ sơ)",
            "2. Dùng chung 1 Proxy duy nhất cho tất cả hồ sơ đã chọn",
            "3. Lấy tự động từ Kho Proxy đã lưu (Chia lần lượt)",
            "4. Xoá Proxy — Chuyển về mạng gốc trực tiếp (Không dùng Proxy)"
        ]);
        _cboMode.SelectedIndex = 0;
        _cboMode.SelectedIndexChanged += (_, _) =>
        {
            UpdateControlsState();
            RebuildPreviewGrid();
        };

        var lblProto = new Label
        {
            Text = "Loại Proxy mặc định:",
            Location = new Point(540, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.TextPrimary
        };
        _cboProtocol = new ComboBox
        {
            Location = new Point(540, y + 21),
            Width = 250,
            DropDownStyle = ComboBoxStyle.DropDownList
        };
        _cboProtocol.Items.AddRange(
        [
            "HTTP Proxy (Tự nhận diện socks5://)",
            "SOCKS5 Proxy"
        ]);
        _cboProtocol.SelectedIndex = 0;
        _cboProtocol.SelectedIndexChanged += (_, _) => RebuildPreviewGrid();

        card.Controls.AddRange([lblMode, _cboMode, lblProto, _cboProtocol]);
        y += 58;

        var lblInput = new Label
        {
            Text = "Danh sách Proxy (Hỗ trợ ip:port:user:pass | ip:port | user:pass@ip:port | http://... | socks5://...):",
            Location = new Point(18, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.TextPrimary
        };
        _txtProxyLines = new TextBox
        {
            Location = new Point(18, y + 21),
            Size = new Size(772, 138),
            Multiline = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = UiTheme.FontMono,
            PlaceholderText =
                "Mỗi dòng 1 Proxy tương ứng với 1 hồ sơ:\r\n" +
                "103.15.22.88:8080:user1:pass1\r\n" +
                "socks5://45.77.12.99:1080:user2:pass2\r\n" +
                "118.70.11.22:3128"
        };
        _txtProxyLines.TextChanged += (_, _) => RebuildPreviewGrid();
        card.Controls.AddRange([lblInput, _txtProxyLines]);
        y += 166;

        _chkWrapAround = new CheckBox
        {
            Text = "Xoay vòng lặp lại từ dòng đầu nếu số dòng Proxy ít hơn số hồ sơ đã chọn",
            Location = new Point(18, y),
            AutoSize = true,
            Checked = true
        };
        _chkWrapAround.CheckedChanged += (_, _) => RebuildPreviewGrid();
        card.Controls.Add(_chkWrapAround);
        y += 25;

        _chkAutoCheckGeo = new CheckBox
        {
            Text = "Tự động kiểm tra kết nối Proxy & đồng bộ Múi giờ / Ngôn ngữ theo quốc gia IP ngay khi lưu (Khuyên dùng)",
            Location = new Point(18, y),
            AutoSize = true,
            Checked = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.Primary
        };
        card.Controls.Add(_chkAutoCheckGeo);
        y += 25;

        _chkSaveToPool = new CheckBox
        {
            Text = "Đồng thời lưu các Proxy mới này vào Kho Proxy để tái sử dụng",
            Location = new Point(18, y),
            AutoSize = true,
            Checked = false
        };
        card.Controls.Add(_chkSaveToPool);
        y += 30;

        var lblPrev = new Label
        {
            Text = "Xem trước phân bổ Proxy vào từng hồ sơ:",
            Location = new Point(18, y),
            AutoSize = true,
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.TextPrimary
        };
        card.Controls.Add(lblPrev);
        y += 20;

        _gridPreview = new DataGridView
        {
            Location = new Point(18, y),
            Size = new Size(772, 148),
            ReadOnly = true
        };
        UiTheme.StyleDataGridView(_gridPreview);
        _gridPreview.RowTemplate.Height = 32;
        _gridPreview.ColumnHeadersHeight = 32;
        _gridPreview.Columns.Add("ColId", "ID API");
        _gridPreview.Columns.Add("ColName", "Tên Hồ sơ");
        _gridPreview.Columns.Add("ColOld", "Proxy hiện tại");
        _gridPreview.Columns.Add("ColNew", "Proxy sau cập nhật");
        _gridPreview.Columns.Add("ColCheck", "Trạng thái kiểm tra");
        _gridPreview.Columns[0].Width = 75;
        _gridPreview.Columns[1].Width = 145;
        _gridPreview.Columns[2].Width = 175;
        _gridPreview.Columns[3].Width = 215;
        _gridPreview.Columns[4].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        card.Controls.Add(_gridPreview);

        var bottomBar = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = 56,
            BackColor = Color.White,
            Padding = new Padding(18, 10, 18, 10)
        };
        bottomBar.Paint += (_, e) =>
        {
            using var pen = new Pen(UiTheme.BorderColor);
            e.Graphics.DrawLine(pen, 0, 0, bottomBar.Width, 0);
        };

        _lblStatus = new Label
        {
            Location = new Point(18, 18),
            Size = new Size(390, 22),
            Font = UiTheme.FontSmallBold,
            ForeColor = UiTheme.TextMuted,
            Text = "Sẵn sàng cập nhật."
        };

        _btnTestLive = UiTheme.CreateSuccessButton("⚡ Kiểm tra thử Proxy", 168, 36);
        _btnTestLive.Location = new Point(420, 10);
        _btnTestLive.Click += async (_, _) => await TestPreviewProxiesAsync();

        var btnCancel = UiTheme.CreateSecondaryButton("Huỷ bỏ", 95, 36);
        btnCancel.Location = new Point(596, 10);
        btnCancel.Click += (_, _) => DialogResult = DialogResult.Cancel;

        _btnApply = UiTheme.CreatePrimaryButton("💾 Cập nhật Proxy", 142, 36);
        _btnApply.Location = new Point(698, 10);
        _btnApply.Click += async (_, _) => await ApplyProxyUpdatesAsync();

        bottomBar.Controls.AddRange([_lblStatus, _btnTestLive, btnCancel, _btnApply]);

        body.Controls.Add(card);
        Controls.Add(body);
        Controls.Add(bottomBar);
        Controls.Add(header);
    }

    private void PopulateInitialValues()
    {
        if (_targets.Count == 1 && _targets[0].Proxy.IsEnabled)
        {
            var cur = _targets[0].Proxy;
            _cboProtocol.SelectedIndex = cur.Protocol == ProxyProtocol.Socks5 ? 1 : 0;
            _txtProxyLines.Text = cur.ToRawFormat();
        }
        else if (_targets.Count > 1 && _targets.Any(t => t.Proxy.IsEnabled))
        {
            var sb = new StringBuilder();
            foreach (var t in _targets)
            {
                if (t.Proxy.IsEnabled)
                    sb.AppendLine(t.Proxy.ToRawFormat());
            }
            if (sb.Length > 0)
                _txtProxyLines.Text = sb.ToString().TrimEnd();
        }

        UpdateControlsState();
    }

    private void UpdateControlsState()
    {
        int mode = _cboMode.SelectedIndex;
        bool textMode = mode is 0 or 1;
        _txtProxyLines.Enabled = textMode;
        _cboProtocol.Enabled = textMode;
        _chkWrapAround.Enabled = mode == 0 && _targets.Count > 1;
        _chkSaveToPool.Enabled = textMode;
        _chkAutoCheckGeo.Enabled = mode != 3;
        _btnTestLive.Enabled = mode != 3;
    }

    private List<(BrowserProfile Profile, ProxyConfig? NewProxy, string Note)> BuildAssignments()
    {
        var list = new List<(BrowserProfile, ProxyConfig?, string)>(_targets.Count);
        int mode = _cboMode.SelectedIndex;
        var defaultProto = _cboProtocol.SelectedIndex == 1 ? ProxyProtocol.Socks5 : ProxyProtocol.Http;

        if (mode == 3)
        {
            // Clear proxy -> Direct
            foreach (var p in _targets)
                list.Add((p, new ProxyConfig { Protocol = ProxyProtocol.None }, "Chuyển về Direct"));
            return list;
        }

        if (mode == 2)
        {
            // From Saved Proxy Pool
            var pool = _storage.Db.SavedProxies;
            if (pool.Count == 0)
            {
                foreach (var p in _targets)
                    list.Add((p, null, "⚠ Kho Proxy đang trống"));
                return list;
            }

            for (int i = 0; i < _targets.Count; i++)
            {
                var sp = pool[i % pool.Count];
                list.Add((_targets[i], sp.Proxy.Clone(), $"Kho: {sp.Label}"));
            }
            return list;
        }

        var parsedProxies = new List<ProxyConfig>();
        var rawLines = _txtProxyLines.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in rawLines)
        {
            // Support GenLogin curly braces format {host}:{port}:{user}:{pass} or tab/pipe separators as well
            var normalized = raw.Replace("{", "").Replace("}", "").Replace('|', ':').Replace('\t', ':').Trim();
            if (ProxyConfig.TryParse(normalized, defaultProto, out var cfg))
                parsedProxies.Add(cfg);
        }

        if (parsedProxies.Count == 0)
        {
            foreach (var p in _targets)
                list.Add((p, null, "Chưa nhập Proxy hợp lệ"));
            return list;
        }

        if (mode == 1)
        {
            // Shared single proxy across all selected profiles
            var shared = parsedProxies[0];
            foreach (var p in _targets)
                list.Add((p, shared.Clone(), "Dùng chung dòng 1"));
            return list;
        }

        // Mode 0: 1-to-1 line mapping
        for (int i = 0; i < _targets.Count; i++)
        {
            if (i < parsedProxies.Count)
            {
                list.Add((_targets[i], parsedProxies[i].Clone(), $"Dòng #{i + 1}"));
            }
            else if (_chkWrapAround.Checked)
            {
                int wrapIdx = i % parsedProxies.Count;
                list.Add((_targets[i], parsedProxies[wrapIdx].Clone(), $"Xoay vòng dòng #{wrapIdx + 1}"));
            }
            else
            {
                list.Add((_targets[i], null, "Giữ nguyên (thiếu dòng)"));
            }
        }

        return list;
    }

    private void RebuildPreviewGrid()
    {
        if (_gridPreview == null) return;
        var assignments = BuildAssignments();
        _gridPreview.SuspendLayout();
        _gridPreview.Rows.Clear();

        int validCount = 0;
        foreach (var (prof, newProxy, note) in assignments)
        {
            string newDisplay;
            if (newProxy == null)
            {
                newDisplay = "(Giữ nguyên / Chưa nhập)";
            }
            else if (!newProxy.IsEnabled)
            {
                newDisplay = "Không dùng (Direct)";
                validCount++;
            }
            else
            {
                newDisplay = newProxy.ToDisplayString();
                validCount++;
            }

            int r = _gridPreview.Rows.Add(
                prof.ApiId,
                prof.Name,
                prof.Proxy.ToDisplayString(),
                newDisplay,
                note);
            _gridPreview.Rows[r].Tag = (prof, newProxy);
        }

        _gridPreview.ResumeLayout();
        if (_lblStatus != null)
        {
            _lblStatus.ForeColor = validCount > 0 ? UiTheme.SuccessText : UiTheme.TextMuted;
            _lblStatus.Text = validCount > 0
                ? $"✔ Sẵn sàng áp dụng cho {validCount}/{_targets.Count} hồ sơ."
                : "Hãy dán danh sách Proxy vào ô phía trên.";
        }
    }

    private async Task TestPreviewProxiesAsync()
    {
        var assignments = BuildAssignments();
        var activeRows = new List<(int RowIdx, ProxyConfig Proxy)>();
        for (int i = 0; i < assignments.Count; i++)
        {
            if (assignments[i].NewProxy is { IsEnabled: true } p)
                activeRows.Add((i, p));
        }

        if (activeRows.Count == 0)
        {
            MessageBox.Show(this, "Chưa có dòng Proxy hợp lệ nào để kiểm tra.", "Kiểm tra Proxy", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Cursor = Cursors.WaitCursor;
        _btnTestLive.Enabled = false;
        _lblStatus.ForeColor = UiTheme.Primary;
        _lblStatus.Text = $"⏳ Đang kiểm tra đồng loạt {activeRows.Count} Proxy...";

        int live = 0;
        try
        {
            await Parallel.ForEachAsync(activeRows, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (item, ct) =>
            {
                var check = await ProxyChecker.CheckAsync(item.Proxy, ct);
                if (check.Success)
                {
                    check.ApplyTo(item.Proxy);
                    Interlocked.Increment(ref live);
                }

                if (!IsDisposed && IsHandleCreated)
                {
                    BeginInvoke(() =>
                    {
                        if (item.RowIdx < _gridPreview.Rows.Count)
                        {
                            var row = _gridPreview.Rows[item.RowIdx];
                            if (check.Success)
                            {
                                var ispTag = check.IsDatacenterHosting ? "⚠VPS" : "✔ISP";
                                var cName = GeoLocaleHelper.GetCountryDisplayName(check.CountryCode, check.CountryName);
                                row.Cells[3].Value = item.Proxy.ToDisplayString();
                                row.Cells[4].Value = $"✔ [{check.CountryCode}] {cName} • {check.IpAddress} • {check.LatencyMs}ms • {ispTag}";
                                row.DefaultCellStyle.ForeColor = check.IsDatacenterHosting ? UiTheme.WarningText : UiTheme.SuccessText;
                            }
                            else
                            {
                                row.Cells[4].Value = $"✖ Lỗi: {check.ErrorMessage}";
                                row.DefaultCellStyle.ForeColor = UiTheme.DangerText;
                            }
                        }
                    });
                }
            });

            _lblStatus.ForeColor = live == activeRows.Count ? UiTheme.SuccessText : UiTheme.WarningText;
            _lblStatus.Text = $"Hoàn tất kiểm tra: {live}/{activeRows.Count} Proxy hoạt động tốt.";
        }
        finally
        {
            _btnTestLive.Enabled = true;
            Cursor = Cursors.Default;
        }
    }

    private async Task ApplyProxyUpdatesAsync()
    {
        var assignments = BuildAssignments().Where(x => x.NewProxy != null).ToList();
        if (assignments.Count == 0)
        {
            MessageBox.Show(this, "Vui lòng nhập ít nhất 1 dòng Proxy hợp lệ (hoặc chọn chế độ Xoá Proxy).", "Chưa có Proxy", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Cursor = Cursors.WaitCursor;
        _btnApply.Enabled = false;
        _btnTestLive.Enabled = false;

        try
        {
            if (_chkAutoCheckGeo.Checked && _cboMode.SelectedIndex != 3)
            {
                _lblStatus.ForeColor = UiTheme.Primary;
                _lblStatus.Text = "⏳ Đang kiểm tra IP & đồng bộ Múi giờ tự động...";

                var enabledList = assignments.Where(a => a.NewProxy!.IsEnabled).ToList();
                int failedCount = 0;
                await Parallel.ForEachAsync(enabledList, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (entry, ct) =>
                {
                    var check = await ProxyChecker.CheckAsync(entry.NewProxy!, ct);
                    if (check.Success)
                    {
                        check.ApplyTo(entry.NewProxy!);
                    }
                    else
                    {
                        Interlocked.Increment(ref failedCount);
                    }
                });

                if (failedCount > 0)
                {
                    var proceed = MessageBox.Show(
                        this,
                        $"Có {failedCount}/{enabledList.Count} Proxy hiện không phản hồi khi kiểm tra thử.\nBạn vẫn muốn lưu cấu hình Proxy này vào hồ sơ chứ?",
                        "Cảnh báo kết nối Proxy",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    if (proceed != DialogResult.Yes)
                        return;
                }
            }

            int updated = 0;
            foreach (var (prof, newProxy, _) in assignments)
            {
                prof.Proxy = newProxy!.Clone();
                // Clear rotation pool if user explicitly sets static/direct proxy
                if (prof.ProxyRotationPoolIds.Count > 0)
                    prof.ProxyRotationPoolIds.Clear();
                updated++;

                if (_chkSaveToPool.Checked && newProxy.IsEnabled)
                {
                    bool exists = _storage.Db.SavedProxies.Any(sp =>
                        sp.Proxy.Host.Equals(newProxy.Host, StringComparison.OrdinalIgnoreCase) &&
                        sp.Proxy.Port == newProxy.Port &&
                        sp.Proxy.Username.Equals(newProxy.Username, StringComparison.Ordinal));
                    if (!exists)
                    {
                        _storage.Db.SavedProxies.Add(new SavedProxyItem
                        {
                            Label = $"Proxy {newProxy.Host}:{newProxy.Port}",
                            Proxy = newProxy.Clone()
                        });
                    }
                }
            }

            _storage.Save();
            UpdatedCount = updated;
            DialogResult = DialogResult.OK;
        }
        finally
        {
            _btnApply.Enabled = true;
            _btnTestLive.Enabled = _cboMode.SelectedIndex != 3;
            Cursor = Cursors.Default;
        }
    }
}
