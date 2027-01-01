using System.Diagnostics;
using System.Runtime.InteropServices;
using DesktopPilot.Core.Mcp;

namespace DesktopPilot.App.Native;

/// <summary>
/// Win32 SendInput(INPUT_MOUSE) burst injector for fast coordinate click/drag/scroll/wait/wait_change sequences
/// on a foreground window. Uses atomic virtual-screen coordinates on move, down, and up events,
/// supports sub-30ms local 1x1 BitBlt pixel-change triggers (zero cloud round-trip), detects user mouse takeover,
/// checks IsStopped and foreground hwnd before every step, and restores the user's cursor when done.
/// </summary>
public sealed class Win32MouseBurstInjector : IMouseBurstInjector
{
    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint SRCCOPY = 0x00CC0020;

    private const int WheelDelta = 120;
    private const int MoveSettleMs = 12;
    private const int ButtonHoldMs = 20;
    private const int DoubleClickGapMs = 35;
    private const int PostBurstSettleMs = 15;
    private const int DragInterpolatedSteps = 4;
    private const int UserTakeoverDriftPx = 80;
    private const int WaitPollMs = 25;
    private const int PixelWatchPollMs = 5;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr hdc, int nXPos, int nYPos);

    public async Task<MouseBurstResult> SendBurstAsync(
        long targetHwnd,
        IReadOnlyList<MouseBurstStep> steps,
        int paceMs,
        Func<bool> isStopped,
        Action<MouseBurstPulse>? onStepExecuted = null,
        CancellationToken ct = default)
    {
        if (targetHwnd <= 0 || steps.Count == 0)
            return new MouseBurstResult(0, 0, false, false, "Invalid hwnd or empty mouse burst steps.");

        int clampedPace = Math.Clamp(paceMs, 10, 150);
        bool hadSavedCursor = GetCursorPos(out var savedCursor);
        bool leftButtonHeld = false;
        int executed = 0;
        int? expectedCursorX = null;
        int? expectedCursorY = null;

        try
        {
            WindowFocusHelper.BringToFront(targetHwnd);
            await Task.Delay(45, ct);

            var targetPtr = new IntPtr(targetHwnd);
            int inputSize = Marshal.SizeOf<INPUT>();

            for (int i = 0; i < steps.Count; i++)
            {
                if (isStopped() || ct.IsCancellationRequested)
                    return new MouseBurstResult(executed, i, false, true, "estop");

                if (GetForegroundWindow() != targetPtr)
                    return new MouseBurstResult(executed, i, true, false, "focus_lost");

                // User mouse-takeover guard: if the user physically jerked the mouse away since our last pointer step, stop cleanly
                if (expectedCursorX.HasValue && expectedCursorY.HasValue && GetCursorPos(out var livePos))
                {
                    if (Math.Abs(livePos.X - expectedCursorX.Value) > UserTakeoverDriftPx ||
                        Math.Abs(livePos.Y - expectedCursorY.Value) > UserTakeoverDriftPx)
                    {
                        hadSavedCursor = false; // keep user's cursor where they moved it
                        return new MouseBurstResult(executed, i, false, false, "user_mouse_moved");
                    }
                }

                var step = steps[i];

                if (step.Kind == MouseBurstKind.Wait)
                {
                    int waitMs = Math.Clamp(step.DurationMs, 10, 5000);
                    var waitSw = Stopwatch.StartNew();
                    while (waitSw.ElapsedMilliseconds < waitMs)
                    {
                        if (isStopped() || ct.IsCancellationRequested)
                            return new MouseBurstResult(executed, i, false, true, "estop");
                        if (GetForegroundWindow() != targetPtr)
                            return new MouseBurstResult(executed, i, true, false, "focus_lost");
                        int slice = (int)Math.Min(WaitPollMs, Math.Max(1, waitMs - waitSw.ElapsedMilliseconds));
                        await Task.Delay(slice, ct);
                    }
                    executed++;
                    continue;
                }

                if (step.Kind == MouseBurstKind.WaitChange)
                {
                    onStepExecuted?.Invoke(new MouseBurstPulse(step.ScreenX, step.ScreenY, i + 1, steps.Count, "watch"));
                    var watchOutcome = await WaitForPixelChangeAsync(step, targetPtr, isStopped, ct);
                    if (watchOutcome is not null)
                    {
                        return new MouseBurstResult(
                            executed,
                            i,
                            AbortedByFocusChange: watchOutcome == "focus_lost",
                            AbortedByStop: watchOutcome == "estop",
                            Reason: watchOutcome);
                    }
                    executed++;
                    continue;
                }

                var verb = step.Kind switch
                {
                    MouseBurstKind.DoubleClick => "double-click",
                    MouseBurstKind.RightClick => "right-click",
                    MouseBurstKind.Drag => "drag",
                    MouseBurstKind.Scroll => "scroll",
                    _ => "click"
                };

                onStepExecuted?.Invoke(new MouseBurstPulse(step.ScreenX, step.ScreenY, i + 1, steps.Count, verb));

                // Move first and allow one compositor frame for Chromium/UIA hit-testing to settle on target pixel
                // (skip the 12ms hover wait ONLY when clicking the exact pixel already parked on right after WaitChange)
                bool fastReactionClick = i > 0 &&
                    steps[i - 1].Kind == MouseBurstKind.WaitChange &&
                    step.Kind == MouseBurstKind.Click &&
                    expectedCursorX == step.ScreenX &&
                    expectedCursorY == step.ScreenY;

                if (!fastReactionClick)
                {
                    if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, 0, 0, inputSize, out var moveErr))
                        return new MouseBurstResult(executed, i, false, false, moveErr);

                    await Task.Delay(MoveSettleMs, ct);
                }

                int finalStepX = step.ScreenX;
                int finalStepY = step.ScreenY;

                switch (step.Kind)
                {
                    case MouseBurstKind.Click:
                        if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_LEFTDOWN, 0, inputSize, out var cdErr))
                            return new MouseBurstResult(executed, i, false, false, cdErr);
                        leftButtonHeld = true;
                        await Task.Delay(ButtonHoldMs, ct);
                        if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_LEFTUP, 0, inputSize, out var cuErr))
                            return new MouseBurstResult(executed, i, false, false, cuErr);
                        leftButtonHeld = false;
                        break;

                    case MouseBurstKind.DoubleClick:
                        for (int clickNum = 0; clickNum < 2; clickNum++)
                        {
                            if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_LEFTDOWN, 0, inputSize, out var dcdErr))
                                return new MouseBurstResult(executed, i, false, false, dcdErr);
                            leftButtonHeld = true;
                            await Task.Delay(ButtonHoldMs, ct);
                            if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_LEFTUP, 0, inputSize, out var dcuErr))
                                return new MouseBurstResult(executed, i, false, false, dcuErr);
                            leftButtonHeld = false;
                            if (clickNum == 0)
                                await Task.Delay(DoubleClickGapMs, ct);
                        }
                        break;

                    case MouseBurstKind.RightClick:
                        if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_RIGHTDOWN, 0, inputSize, out var rdErr))
                            return new MouseBurstResult(executed, i, false, false, rdErr);
                        await Task.Delay(ButtonHoldMs, ct);
                        if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_RIGHTUP, 0, inputSize, out var ruErr))
                            return new MouseBurstResult(executed, i, false, false, ruErr);
                        break;

                    case MouseBurstKind.Drag:
                        if (!step.ToScreenX.HasValue || !step.ToScreenY.HasValue)
                            return new MouseBurstResult(executed, i, false, false, "Drag step requires ToScreenX and ToScreenY.");

                        if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_LEFTDOWN, 0, inputSize, out var drdErr))
                            return new MouseBurstResult(executed, i, false, false, drdErr);
                        leftButtonHeld = true;
                        await Task.Delay(20, ct);

                        for (int m = 1; m <= DragInterpolatedSteps; m++)
                        {
                            if (isStopped() || ct.IsCancellationRequested)
                                return new MouseBurstResult(executed, i, false, true, "estop");
                            if (GetForegroundWindow() != targetPtr)
                                return new MouseBurstResult(executed, i, true, false, "focus_lost");

                            double t = (double)m / DragInterpolatedSteps;
                            int ix = (int)Math.Round(step.ScreenX + (step.ToScreenX.Value - step.ScreenX) * t);
                            int iy = (int)Math.Round(step.ScreenY + (step.ToScreenY.Value - step.ScreenY) * t);
                            if (!TrySendPositionedMouseEvent(ix, iy, 0, 0, inputSize, out var dmErr))
                                return new MouseBurstResult(executed, i, false, false, dmErr);
                            await Task.Delay(12, ct);
                        }

                        await Task.Delay(ButtonHoldMs, ct);
                        if (!TrySendPositionedMouseEvent(step.ToScreenX.Value, step.ToScreenY.Value, MOUSEEVENTF_LEFTUP, 0, inputSize, out var druErr))
                            return new MouseBurstResult(executed, i, false, false, druErr);
                        leftButtonHeld = false;
                        finalStepX = step.ToScreenX.Value;
                        finalStepY = step.ToScreenY.Value;
                        break;

                    case MouseBurstKind.Scroll:
                        if (step.ScrollY != 0)
                        {
                            uint vData = unchecked((uint)(-step.ScrollY * WheelDelta));
                            if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_WHEEL, vData, inputSize, out var svErr))
                                return new MouseBurstResult(executed, i, false, false, svErr);
                        }
                        if (step.ScrollX != 0)
                        {
                            uint hData = unchecked((uint)(step.ScrollX * WheelDelta));
                            if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, MOUSEEVENTF_HWHEEL, hData, inputSize, out var shErr))
                                return new MouseBurstResult(executed, i, false, false, shErr);
                        }
                        break;
                }

                expectedCursorX = finalStepX;
                expectedCursorY = finalStepY;
                executed++;

                // Skip extra pace delay when the next step is itself Wait or WaitChange
                if (i < steps.Count - 1 && steps[i + 1].Kind is not (MouseBurstKind.Wait or MouseBurstKind.WaitChange))
                    await Task.Delay(clampedPace, ct);
            }

            if (executed > 0)
                await Task.Delay(PostBurstSettleMs, ct);

            return new MouseBurstResult(executed, null, false, false);
        }
        finally
        {
            if (leftButtonHeld)
            {
                try { TrySendMouseFlagOnly(MOUSEEVENTF_LEFTUP, Marshal.SizeOf<INPUT>()); } catch { }
            }
            if (hadSavedCursor)
            {
                try { SetCursorPos(savedCursor.X, savedCursor.Y); } catch { }
            }
        }
    }

    private static async Task<string?> WaitForPixelChangeAsync(
        MouseBurstStep step,
        IntPtr targetPtr,
        Func<bool> isStopped,
        CancellationToken ct)
    {
        int timeoutMs = Math.Clamp(step.TimeoutMs > 0 ? step.TimeoutMs : 10000, 200, 15000);
        int threshold = Math.Clamp(step.ColorDiffThreshold > 0 ? step.ColorDiffThreshold : 28, 5, 200);
        bool hasExpect = !string.IsNullOrWhiteSpace(step.ExpectColor);

        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return "wait_change_dc_failed";
        var memDc = CreateCompatibleDC(screenDc);
        var bmp = memDc != IntPtr.Zero ? CreateCompatibleBitmap(screenDc, 1, 1) : IntPtr.Zero;
        IntPtr oldObj = IntPtr.Zero;

        try
        {
            if (memDc == IntPtr.Zero || bmp == IntPtr.Zero)
                return "wait_change_gdi_failed";

            oldObj = SelectObject(memDc, bmp);

            if (!SamplePixel(screenDc, memDc, step.ScreenX, step.ScreenY, out byte r0, out byte g0, out byte b0))
                return "wait_change_sample_failed";

            if (hasExpect && PixelColorMatcher.MatchesExpectColor(r0, g0, b0, step.ExpectColor))
                return null;

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (isStopped() || ct.IsCancellationRequested)
                    return "estop";
                if (GetForegroundWindow() != targetPtr)
                    return "focus_lost";

                if (SamplePixel(screenDc, memDc, step.ScreenX, step.ScreenY, out byte r, out byte g, out byte b))
                {
                    if (hasExpect)
                    {
                        if (PixelColorMatcher.MatchesExpectColor(r, g, b, step.ExpectColor))
                            return null;
                    }
                    else if (PixelColorMatcher.ExceedsColorDiff(r0, g0, b0, r, g, b, threshold))
                    {
                        return null;
                    }
                }

                await Task.Delay(PixelWatchPollMs, ct);
            }

            return $"wait_change_timeout ({timeoutMs}ms)";
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static bool SamplePixel(IntPtr screenDc, IntPtr memDc, int x, int y, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (!BitBlt(memDc, 0, 0, 1, 1, screenDc, x, y, SRCCOPY))
            return false;
        uint colorRef = GetPixel(memDc, 0, 0);
        if (colorRef == 0xFFFFFFFF) return false;
        r = (byte)(colorRef & 0xFF);
        g = (byte)((colorRef >> 8) & 0xFF);
        b = (byte)((colorRef >> 16) & 0xFF);
        return true;
    }

    private static bool TrySendPositionedMouseEvent(int screenX, int screenY, uint extraFlags, uint mouseData, int inputSize, out string? error)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        int normX = Math.Clamp((int)Math.Round(((screenX - vx) * 65535.0) / (vw - 1)), 0, 65535);
        int normY = Math.Clamp((int)Math.Round(((screenY - vy) * 65535.0) / (vh - 1)), 0, 65535);

        var input = new INPUT[]
        {
            new()
            {
                type = INPUT_MOUSE,
                u = new InputUnion
                {
                    mi = new MOUSEINPUT
                    {
                        dx = normX,
                        dy = normY,
                        mouseData = mouseData,
                        dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK | extraFlags
                    }
                }
            }
        };

        if (SendInput(1, input, inputSize) == 0)
        {
            error = $"SendInput mouse event 0x{extraFlags:X} at ({screenX},{screenY}) failed (Win32 error {Marshal.GetLastWin32Error()}).";
            return false;
        }
        error = null;
        return true;
    }

    private static void TrySendMouseFlagOnly(uint flag, int inputSize)
    {
        var input = new INPUT[]
        {
            new()
            {
                type = INPUT_MOUSE,
                u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag } }
            }
        };
        SendInput(1, input, inputSize);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}
