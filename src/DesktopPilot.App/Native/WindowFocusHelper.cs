using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DesktopPilot.Core.Safety;

namespace DesktopPilot.App.Native;

public static class WindowFocusHelper
{
    private const int SW_RESTORE = 9;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int DWMWA_CLOAKED = 14;

    private static readonly HashSet<string> ShellWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow"
    };

    private static readonly HashSet<string> IgnoredShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "shellexperiencehost", "startmenuexperiencehost",
        "searchhost", "searchapp", "textinputhost", "applicationframehost",
        "lockapp", "dwm"
    };

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public static (int X, int Y, int W, int H)? TryGetWindowRect(long hwndValue)
    {
        if (hwndValue <= 0) return null;
        var hwnd = new IntPtr(hwndValue);
        if (!IsWindow(hwnd) || !GetWindowRect(hwnd, out var rect)) return null;
        int w = rect.Right - rect.Left;
        int h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0) return null;
        return (rect.Left, rect.Top, w, h);
    }

    public static void BringToFront(long hwndValue)
    {
        if (hwndValue <= 0) return;
        var hwnd = new IntPtr(hwndValue);
        if (!IsWindow(hwnd)) return;

        if (IsIconic(hwnd))
            ShowWindow(hwnd, SW_RESTORE);

        BringWindowToTop(hwnd);
        if (SetForegroundWindow(hwnd) && GetForegroundWindow() == hwnd)
            return;

        // Fallback when Windows foreground lock rejects direct SetForegroundWindow from a background thread
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == hwnd) return;
        uint curTid = GetCurrentThreadId();
        uint fgTid = GetWindowThreadProcessId(fg, out _);
        uint targetTid = GetWindowThreadProcessId(hwnd, out _);

        bool attachedFg = fgTid != 0 && fgTid != curTid && AttachThreadInput(curTid, fgTid, true);
        bool attachedTarget = targetTid != 0 && targetTid != curTid && targetTid != fgTid && AttachThreadInput(curTid, targetTid, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
            if (attachedFg) AttachThreadInput(curTid, fgTid, false);
        }
    }

    public static string? TryGetProcessNameByHwnd(long hwndValue)
    {
        if (hwndValue <= 0) return null;
        var hwnd = new IntPtr(hwndValue);
        if (!IsWindow(hwnd)) return null;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return null;

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            var procName = proc.ProcessName;
            if (string.IsNullOrWhiteSpace(procName) || IgnoredShellProcesses.Contains(procName))
                return null;

            var titleSb = new StringBuilder(256);
            GetWindowText(hwnd, titleSb, titleSb.Capacity);
            if (SafetyPolicy.IsSensitiveWindow(titleSb.ToString(), procName))
                return null;

            return procName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Walks Z-order (top to bottom) skipping DesktopPilot's own PID, invisible/minimized/cloaked/tool windows,
    /// shell/tray hosts, and sensitive windows to resolve the real topmost external application process name
    /// (e.g. "blender", "fl64", "brave") even while PillWindow or HudWindow currently has focus.
    /// </summary>
    public static string? TryGetTopExternalProcessName()
    {
        uint ownPid = (uint)Environment.ProcessId;
        string? resolved = null;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                return true;

            int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0)
                return true;

            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (!GetWindowRect(hwnd, out var rect) || (rect.Right - rect.Left) < 60 || (rect.Bottom - rect.Top) < 60)
                return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == ownPid)
                return true;

            var clsSb = new StringBuilder(64);
            GetClassName(hwnd, clsSb, clsSb.Capacity);
            if (ShellWindowClasses.Contains(clsSb.ToString()))
                return true;

            var titleSb = new StringBuilder(256);
            GetWindowText(hwnd, titleSb, titleSb.Capacity);
            var title = titleSb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title))
                return true;

            string procName;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(procName) || IgnoredShellProcesses.Contains(procName))
                return true;

            if (SafetyPolicy.IsSensitiveWindow(title, procName))
                return true;

            resolved = procName;
            return false; // stop at the first (topmost) external window
        }, IntPtr.Zero);

        return resolved;
    }
}
