using System.Runtime.InteropServices;
using DesktopPilot.Core.Mcp;

namespace DesktopPilot.App.Native;

/// <summary>
/// Win32 SendInput(INPUT_MOUSE) burst injector for fast coordinate click/drag sequences
/// on a foreground window. Verifies IsStopped and foreground hwnd before every step and
/// always restores the user's hardware cursor position when done.
/// </summary>
public sealed class Win32MouseBurstInjector : IMouseBurstInjector
{
    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const int ButtonHoldMs = 15;
    private const int DoubleClickGapMs = 35;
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

        int clampedPace = Math.Clamp(paceMs, 10, 60);
        bool hadSavedCursor = GetCursorPos(out var savedCursor);
        bool leftButtonHeld = false;

        try
        {
            WindowFocusHelper.BringToFront(targetHwnd);
            await Task.Delay(45, ct);

            int executed = 0;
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
                    _ => "click"
                };

                onStepExecuted?.Invoke(new MouseBurstPulse(step.ScreenX, step.ScreenY, i + 1, steps.Count, verb));

                if (!TryMoveAbsolute(step.ScreenX, step.ScreenY, inputSize, out var moveErr))
                    return new MouseBurstResult(executed, i, false, false, moveErr);

                switch (step.Kind)
                {
                    case MouseBurstKind.Click:
                        if (!TrySendMouseFlag(MOUSEEVENTF_LEFTDOWN, inputSize, out var cdErr))
                            return new MouseBurstResult(executed, i, false, false, cdErr);
                        leftButtonHeld = true;
                        await Task.Delay(ButtonHoldMs, ct);
                        if (!TrySendMouseFlag(MOUSEEVENTF_LEFTUP, inputSize, out var cuErr))
                            return new MouseBurstResult(executed, i, false, false, cuErr);
                        leftButtonHeld = false;
                        break;

                    case MouseBurstKind.DoubleClick:
                        for (int clickNum = 0; clickNum < 2; clickNum++)
                        {
                            if (!TrySendMouseFlag(MOUSEEVENTF_LEFTDOWN, inputSize, out var dcdErr))
                                return new MouseBurstResult(executed, i, false, false, dcdErr);
                            leftButtonHeld = true;
                            await Task.Delay(ButtonHoldMs, ct);
                            if (!TrySendMouseFlag(MOUSEEVENTF_LEFTUP, inputSize, out var dcuErr))
                                return new MouseBurstResult(executed, i, false, false, dcuErr);
                            leftButtonHeld = false;
                            if (clickNum == 0)
                                await Task.Delay(DoubleClickGapMs, ct);
                        }
                        break;

                    case MouseBurstKind.RightClick:
                        if (!TrySendMouseFlag(MOUSEEVENTF_RIGHTDOWN, inputSize, out var rdErr))
                            return new MouseBurstResult(executed, i, false, false, rdErr);
                        await Task.Delay(ButtonHoldMs, ct);
                        if (!TrySendMouseFlag(MOUSEEVENTF_RIGHTUP, inputSize, out var ruErr))
                            return new MouseBurstResult(executed, i, false, false, ruErr);
                        break;

                    case MouseBurstKind.Drag:
                        if (!step.ToScreenX.HasValue || !step.ToScreenY.HasValue)
                            return new MouseBurstResult(executed, i, false, false, "Drag step requires ToScreenX and ToScreenY.");

                        if (!TrySendMouseFlag(MOUSEEVENTF_LEFTDOWN, inputSize, out var drdErr))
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
                            if (!TryMoveAbsolute(ix, iy, inputSize, out var dmErr))
                                return new MouseBurstResult(executed, i, false, false, dmErr);
                            await Task.Delay(10, ct);
                        }

                        await Task.Delay(ButtonHoldMs, ct);
                        if (!TrySendMouseFlag(MOUSEEVENTF_LEFTUP, inputSize, out var druErr))
                            return new MouseBurstResult(executed, i, false, false, druErr);
                        leftButtonHeld = false;
                        break;
                }

                executed++;

                if (i < steps.Count - 1)
                    await Task.Delay(clampedPace, ct);
            }

            return new MouseBurstResult(executed, null, false, false);
        }
        finally
        {
            if (leftButtonHeld)
            {
                try { TrySendMouseFlag(MOUSEEVENTF_LEFTUP, Marshal.SizeOf<INPUT>(), out _); } catch { }
            }
            if (hadSavedCursor)
            {
                try { SetCursorPos(savedCursor.X, savedCursor.Y); } catch { }
            }
        }
    }

    private static bool TryMoveAbsolute(int screenX, int screenY, int inputSize, out string? error)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        int normX = Math.Clamp((int)Math.Round(((screenX - vx) * 65535.0) / (vw - 1)), 0, 65535);
        int normY = Math.Clamp((int)Math.Round(((screenY - vy) * 65535.0) / (vh - 1)), 0, 65535);

        var moveInput = new INPUT[]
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
                        dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                    }
                }
            }
        };

        if (SendInput(1, moveInput, inputSize) == 0)
        {
            error = $"SendInput mouse move failed (Win32 error {Marshal.GetLastWin32Error()}).";
            return false;
        }
        error = null;
        return true;
    }

    private static bool TrySendMouseFlag(uint flag, int inputSize, out string? error)
    {
        var input = new INPUT[]
        {
            new()
            {
                type = INPUT_MOUSE,
                u = new InputUnion
                {
                    mi = new MOUSEINPUT { dwFlags = flag }
                }
            }
        };
        if (SendInput(1, input, inputSize) == 0)
        {
            error = $"SendInput mouse event 0x{flag:X} failed (Win32 error {Marshal.GetLastWin32Error()}).";
            return false;
        }
        error = null;
        return true;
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
