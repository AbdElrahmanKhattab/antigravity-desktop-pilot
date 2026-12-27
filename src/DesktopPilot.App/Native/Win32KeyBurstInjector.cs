using System.Runtime.InteropServices;
using DesktopPilot.Core.Mcp;

namespace DesktopPilot.App.Native;

public sealed class Win32KeyBurstInjector : IKeyBurstInjector
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private static readonly Dictionary<string, (ushort Vk, bool Extended)> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["up"] = (0x26, true),
        ["down"] = (0x28, true),
        ["left"] = (0x25, true),
        ["right"] = (0x27, true),
        ["space"] = (0x20, false),
        ["tab"] = (0x09, false),
        ["pageup"] = (0x21, true),
        ["pagedown"] = (0x22, true),
        ["home"] = (0x24, true),
        ["end"] = (0x23, true),
        ["w"] = (0x57, false),
        ["a"] = (0x41, false),
        ["s"] = (0x53, false),
        ["d"] = (0x44, false)
    };

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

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

            if (!KeyMap.TryGetValue(rawKey.Trim(), out var mapped))
                return new KeyBurstResult(sent, false, false, $"Key '{rawKey}' is not in AllowedBurstKeys.");

            uint extFlag = mapped.Extended ? KEYEVENTF_EXTENDEDKEY : 0;
            var inputs = new INPUT[2];
            inputs[0] = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = mapped.Vk, dwFlags = extFlag } }
            };
            inputs[1] = new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new InputUnion { ki = new KEYBDINPUT { wVk = mapped.Vk, dwFlags = extFlag | KEYEVENTF_KEYUP } }
            };

            uint inserted = SendInput(2, inputs, inputSize);
            if (inserted == 0)
                return new KeyBurstResult(sent, false, false, $"SendInput failed (Win32 error {Marshal.GetLastWin32Error()}).");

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
