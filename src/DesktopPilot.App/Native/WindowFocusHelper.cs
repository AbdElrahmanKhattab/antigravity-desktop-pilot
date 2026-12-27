using System.Runtime.InteropServices;

namespace DesktopPilot.App.Native;

public static class WindowFocusHelper
{
    private const int SW_RESTORE = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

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
        SetForegroundWindow(hwnd);
    }
}
