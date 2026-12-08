using System.Drawing.Drawing2D;
using System.Reflection;

namespace LiteLogin.UI;

public static class UiTheme
{
    public static readonly Color SidebarBg = Color.FromArgb(15, 23, 42);        // #0F172A
    public static readonly Color SidebarHover = Color.FromArgb(30, 41, 59);     // #1E293B
    public static readonly Color SidebarActive = Color.FromArgb(37, 99, 235);   // #2563EB
    public static readonly Color SidebarText = Color.FromArgb(203, 213, 225);   // #CBD5E1

    public static readonly Color WorkspaceBg = Color.FromArgb(241, 245, 249);   // #F1F5F9
    public static readonly Color CardBg = Color.White;
    public static readonly Color BorderColor = Color.FromArgb(226, 232, 240);   // #E2E8F0

    public static readonly Color Primary = Color.FromArgb(37, 99, 235);         // #2563EB
    public static readonly Color PrimaryHover = Color.FromArgb(29, 78, 216);    // #1D4ED8
    public static readonly Color Success = Color.FromArgb(16, 185, 129);        // #10B981
    public static readonly Color SuccessSoft = Color.FromArgb(220, 252, 231);   // #DCFCE7
    public static readonly Color SuccessText = Color.FromArgb(21, 128, 61);     // #15803D

    public static readonly Color Danger = Color.FromArgb(239, 68, 68);          // #EF4444
    public static readonly Color DangerSoft = Color.FromArgb(254, 226, 226);    // #FEE2E2
    public static readonly Color DangerText = Color.FromArgb(185, 28, 28);      // #B91C1C

    public static readonly Color WarningSoft = Color.FromArgb(254, 243, 199);   // #FEF3C7
    public static readonly Color WarningText = Color.FromArgb(180, 83, 9);      // #B45309

    public static readonly Color TextPrimary = Color.FromArgb(15, 23, 42);      // #0F172A
    public static readonly Color TextMuted = Color.FromArgb(100, 116, 139);     // #64748B

    public static readonly Font FontRegular = new("Segoe UI", 9.5f, FontStyle.Regular);
    public static readonly Font FontBold = new("Segoe UI", 9.5f, FontStyle.Bold);
    public static readonly Font FontSmall = new("Segoe UI", 8.5f, FontStyle.Regular);
    public static readonly Font FontSmallBold = new("Segoe UI", 8.5f, FontStyle.Bold);
    public static readonly Font FontTitle = new("Segoe UI", 13f, FontStyle.Bold);
    public static readonly Font FontBrand = new("Segoe UI", 14.5f, FontStyle.Bold);
    public static readonly Font FontMono = new("Consolas", 9.2f, FontStyle.Regular);

    public static Button CreatePrimaryButton(string text, int width = 130, int height = 34)
    {
        var btn = new Button
        {
            Text = text,
            Size = new Size(width, height),
            FlatStyle = FlatStyle.Flat,
            BackColor = Primary,
            ForeColor = Color.White,
            Font = FontBold,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderSize = 0;
        btn.FlatAppearance.MouseOverBackColor = PrimaryHover;
        return btn;
    }

    public static Button CreateSuccessButton(string text, int width = 125, int height = 34)
    {
        var btn = new Button
        {
            Text = text,
            Size = new Size(width, height),
            FlatStyle = FlatStyle.Flat,
            BackColor = Success,
            ForeColor = Color.White,
            Font = FontBold,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderSize = 0;
        btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(5, 150, 105);
        return btn;
    }

    public static Button CreateDangerButton(string text, int width = 125, int height = 34)
    {
        var btn = new Button
        {
            Text = text,
            Size = new Size(width, height),
            FlatStyle = FlatStyle.Flat,
            BackColor = Danger,
            ForeColor = Color.White,
            Font = FontBold,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderSize = 0;
        btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(220, 38, 38);
        return btn;
    }

    public static Button CreateSecondaryButton(string text, int width = 130, int height = 34)
    {
        var btn = new Button
        {
            Text = text,
            Size = new Size(width, height),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.White,
            ForeColor = TextPrimary,
            Font = FontRegular,
            Cursor = Cursors.Hand
        };
        btn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        btn.FlatAppearance.BorderSize = 1;
        btn.FlatAppearance.MouseOverBackColor = Color.FromArgb(241, 245, 249);
        return btn;
    }

    public static void StyleDataGridView(DataGridView grid)
    {
        EnableDoubleBuffering(grid);
        grid.BackgroundColor = Color.White;
        grid.BorderStyle = BorderStyle.None;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.GridColor = BorderColor;
        grid.EnableHeadersVisualStyles = false;
        grid.RowHeadersVisible = false;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = true;
        grid.RowTemplate.Height = 42;

        grid.ColumnHeadersHeight = 40;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(248, 250, 252),
            ForeColor = Color.FromArgb(71, 85, 105),
            Font = FontSmallBold,
            SelectionBackColor = Color.FromArgb(248, 250, 252),
            SelectionForeColor = Color.FromArgb(71, 85, 105),
            Padding = new Padding(6, 0, 6, 0)
        };

        grid.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.White,
            ForeColor = TextPrimary,
            Font = FontRegular,
            SelectionBackColor = Color.FromArgb(239, 246, 255),
            SelectionForeColor = TextPrimary,
            Padding = new Padding(6, 0, 6, 0)
        };
    }

    public static void EnableDoubleBuffering(Control control)
    {
        typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(control, true, null);
    }

    public static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        if (d <= 0 || bounds.Width < d || bounds.Height < d)
        {
            path.AddRectangle(bounds);
            return path;
        }

        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
