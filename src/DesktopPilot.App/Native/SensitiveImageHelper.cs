using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;

namespace DesktopPilot.App.Native;

public sealed record SelectableWindowInfo(long Hwnd, string Title, string ProcessName, ScopeRect Rect);

public static class SensitiveImageHelper
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    public static byte[]? CropToScopeInRam(byte[] imageBytes, ScopeRect windowRect, ScopeRect scopeRect)
    {
        if (imageBytes.Length == 0 || !windowRect.IsValid || !scopeRect.IsValid) return null;

        try
        {
            using var src = VisionGridStamper.DecodeImageToBitmap(imageBytes);
            if (src is null) return null;

            int relX = scopeRect.X - windowRect.X;
            int relY = scopeRect.Y - windowRect.Y;

            int x1 = Math.Clamp(relX, 0, src.Width);
            int y1 = Math.Clamp(relY, 0, src.Height);
            int x2 = Math.Clamp(relX + scopeRect.Width, 0, src.Width);
            int y2 = Math.Clamp(relY + scopeRect.Height, 0, src.Height);
            int cw = x2 - x1;
            int ch = y2 - y1;
            if (cw <= 0 || ch <= 0) return null;

            using var cropped = src.Clone(new Rectangle(x1, y1, cw, ch), src.PixelFormat);
            using var outMs = new MemoryStream();
            cropped.Save(outMs, ImageFormat.Png);
            return outMs.ToArray();
        }
        catch
        {
            return null;
        }
    }

    public static SelectableWindowInfo? GetForegroundSelectableWindow()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return null;
        return TryDescribeWindow(fg);
    }

    public static SelectableWindowInfo? GetWindowAtScreenPoint(int x, int y)
    {
        var hit = WindowFromPoint(new POINT { X = x, Y = y });
        if (hit == IntPtr.Zero) return null;
        var root = GetAncestor(hit, 2); // GA_ROOT
        return TryDescribeWindow(root != IntPtr.Zero ? root : hit);
    }

    public static IReadOnlyList<SelectableWindowInfo> EnumerateSelectableWindows()
    {
        var list = new List<SelectableWindowInfo>();
        var ownPid = (uint)Environment.ProcessId;

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == ownPid) return true;

            var info = TryDescribeWindow(hwnd);
            if (info is not null) list.Add(info);
            return true;
        }, IntPtr.Zero);

        return list;
    }

    private static SelectableWindowInfo? TryDescribeWindow(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return null;

        var sb = new StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        var title = sb.ToString().Trim();
        if (string.IsNullOrWhiteSpace(title)) return null;

        var rectTuple = WindowFocusHelper.TryGetWindowRect(hwnd.ToInt64());
        if (rectTuple is not { W: > 20, H: > 20 } r) return null;

        string procName = "";
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            using var p = Process.GetProcessById((int)pid);
            procName = p.ProcessName;
        }
        catch { }

        if (SafetyPolicy.IsSensitiveWindow(title, procName)) return null;

        return new SelectableWindowInfo(hwnd.ToInt64(), title, procName, new ScopeRect(r.X, r.Y, r.W, r.H));
    }
}
