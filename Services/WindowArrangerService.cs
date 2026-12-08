using System.Runtime.InteropServices;
using System.Text;

namespace LiteLogin.Services;

public static class WindowArrangerService
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;

    public static int ArrangeBrowserWindows(IReadOnlyCollection<int> targetPids, int requestedColumns = 0)
    {
        if (targetPids.Count == 0) return 0;

        var pidSet = targetPids.Select(p => (uint)p).ToHashSet();
        var windows = new List<IntPtr>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (GetWindowTextLength(hWnd) <= 0) return true;

            GetWindowThreadProcessId(hWnd, out var pid);
            if (!pidSet.Contains(pid)) return true;

            var sb = new StringBuilder(64);
            GetClassName(hWnd, sb, sb.Capacity);
            var cls = sb.ToString();
            if (cls.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal))
            {
                windows.Add(hWnd);
            }
            return true;
        }, IntPtr.Zero);

        if (windows.Count == 0) return 0;

        var workArea = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1040);
        int count = windows.Count;
        int cols = requestedColumns > 0
            ? Math.Min(requestedColumns, count)
            : (int)Math.Ceiling(Math.Sqrt(count));
        int rows = (int)Math.Ceiling(count / (double)cols);

        int cellW = Math.Max(360, workArea.Width / cols);
        int cellH = Math.Max(300, workArea.Height / rows);

        for (int i = 0; i < count; i++)
        {
            int r = i / cols;
            int c = i % cols;
            int x = workArea.Left + c * cellW;
            int y = workArea.Top + r * cellH;

            var hWnd = windows[i];
            ShowWindow(hWnd, SW_RESTORE);
            SetWindowPos(hWnd, IntPtr.Zero, x, y, cellW, cellH, SWP_NOZORDER);
            SetForegroundWindow(hWnd);
        }

        return count;
    }
}
