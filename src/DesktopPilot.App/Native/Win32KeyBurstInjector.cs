using System.Runtime.InteropServices;
using DesktopPilot.Core.Mcp;

namespace DesktopPilot.App.Native;

public sealed class Win32KeyBurstInjector : IKeyBurstInjector
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MAPVK_VK_TO_VSC = 0;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    public async Task<KeyBurstResult> SendBurstAsync(
        long targetHwnd,
        IReadOnlyList<string> keys,
        int delayMs,
        Func<bool> isStopped,
        CancellationToken ct = default)
    {
        if (targetHwnd <= 0 || keys.Count == 0)
            return new KeyBurstResult(0, false, false, "Invalid hwnd or empty keys.");

        int clampedDelay = Math.Clamp(delayMs, 40, 250);
        WindowFocusHelper.BringToFront(targetHwnd);
        NativeUiaHelper.TryEnsureDocumentFocus(targetHwnd);
        await Task.Delay(60, ct);

        int sent = 0;
        var targetPtr = new IntPtr(targetHwnd);
        int inputSize = Marshal.SizeOf<INPUT>();

        foreach (var rawKey in keys)
        {
            if (isStopped() || ct.IsCancellationRequested)
                return new KeyBurstResult(sent, false, true);

            if (GetForegroundWindow() != targetPtr)
                return new KeyBurstResult(sent, true, false);

            if (!KeyBurstKeyMap.TryResolve(rawKey, out var mapped))
                return new KeyBurstResult(sent, false, false, $"Key '{rawKey}' is not in AllowedBurstKeys.");

            ushort scanCode = (ushort)MapVirtualKeyW(mapped.VirtualKey, MAPVK_VK_TO_VSC);
            uint extFlag = mapped.IsExtended ? KEYEVENTF_EXTENDEDKEY : 0;

            var keyDown = new INPUT[]
            {
                new()
                {
                    type = INPUT_KEYBOARD,
                    u = new InputUnion { ki = new KEYBDINPUT { wVk = mapped.VirtualKey, wScan = scanCode, dwFlags = extFlag } }
                }
            };
            if (SendInput(1, keyDown, inputSize) == 0)
                return new KeyBurstResult(sent, false, false, $"SendInput keydown failed (Win32 error {Marshal.GetLastWin32Error()}).");

            await Task.Delay(KeyBurstKeyMap.RecommendedHoldMs, ct);

            var keyUp = new INPUT[]
            {
                new()
                {
                    type = INPUT_KEYBOARD,
                    u = new InputUnion { ki = new KEYBDINPUT { wVk = mapped.VirtualKey, wScan = scanCode, dwFlags = extFlag | KEYEVENTF_KEYUP } }
                }
            };
            if (SendInput(1, keyUp, inputSize) == 0)
                return new KeyBurstResult(sent, false, false, $"SendInput keyup failed (Win32 error {Marshal.GetLastWin32Error()}).");

            sent++;
            await Task.Delay(clampedDelay, ct);
        }

        return new KeyBurstResult(sent, false, false);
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
