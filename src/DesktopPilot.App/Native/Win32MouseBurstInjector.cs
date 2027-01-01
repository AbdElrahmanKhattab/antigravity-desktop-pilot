using System.Runtime.InteropServices;
using DesktopPilot.Core.Mcp;

namespace DesktopPilot.App.Native;

/// <summary>
/// Win32 SendInput(INPUT_MOUSE) burst injector for fast coordinate click/drag/scroll sequences
/// on a foreground window. Uses atomic virtual-screen coordinates on move, down, and up events
/// with Chromium-safe hover/release settle intervals, checks IsStopped and foreground hwnd
/// before every step, and always restores the user's hardware cursor position when done.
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

    private const int WheelDelta = 120;
    private const int MoveSettleMs = 12;
    private const int ButtonHoldMs = 20;
    private const int DoubleClickGapMs = 35;
    private const int PostBurstSettleMs = 15;
    private const int DragInterpolatedSteps = 4;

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

                var step = steps[i];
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
                if (!TrySendPositionedMouseEvent(step.ScreenX, step.ScreenY, 0, 0, inputSize, out var moveErr))
                    return new MouseBurstResult(executed, i, false, false, moveErr);

                await Task.Delay(MoveSettleMs, ct);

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
                        break;

                    case MouseBurstKind.Scroll:
                        if (step.ScrollY != 0)
                        {
                            // Nexus scrollY > 0 means scroll DOWN; Win32 WHEEL uses negative mouseData for DOWN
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

                executed++;

                if (i < steps.Count - 1)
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
