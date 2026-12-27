using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DesktopPilot.App.Native;

public sealed class HotkeyManager : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_SPACE = 0x20;
    private const uint VK_F9 = 0x78;
    private const uint VK_F12 = 0x7B;

    private const int ToggleId = 9101;
    private const int StopId = 9102;
    private const int PttId = 9103;
    private const uint VK_F10 = 0x79;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly IntPtr _hwnd;
    private readonly HwndSource _source;
    private bool _toggleRegistered;
    private bool _stopRegistered;
    private bool _pttRegistered;

    public string ActiveToggleHotkey { get; private set; } = "Unavailable";
    public string ActiveStopHotkey { get; private set; } = "Unavailable";
    public string ActivePttHotkey { get; private set; } = "Unavailable";

    public event Action? TogglePressed;
    public event Action? EmergencyStopPressed;
    public event Action? PttPressed;

    public HotkeyManager(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd) ?? throw new InvalidOperationException("Invalid HWND for HotkeyManager.");
        _source.AddHook(WndProc);
        RegisterDefaults();
    }

    private void RegisterDefaults()
    {
        (string Label, uint Mods, uint Vk)[] toggleCandidates =
        [
            ("Ctrl+Shift+Space", MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, VK_SPACE),
            ("Alt+Shift+Space", MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_SPACE),
            ("Ctrl+Alt+V", MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)'V'),
            ("Alt+F9", MOD_ALT | MOD_NOREPEAT, VK_F9)
        ];

        foreach (var (label, mods, vk) in toggleCandidates)
        {
            if (RegisterHotKey(_hwnd, ToggleId, mods, vk))
            {
                _toggleRegistered = true;
                ActiveToggleHotkey = label;
                break;
            }
        }

        if (RegisterHotKey(_hwnd, StopId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_F12))
        {
            _stopRegistered = true;
            ActiveStopHotkey = "Ctrl+Alt+F12";
        }

        (string Label, uint Mods, uint Vk)[] pttCandidates =
        [
            ("Alt+Shift+Space", MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_SPACE),
            ("Ctrl+Alt+V", MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)'V'),
            ("Alt+F9", MOD_ALT | MOD_NOREPEAT, VK_F9),
            ("Alt+F10", MOD_ALT | MOD_NOREPEAT, VK_F10)
        ];

        foreach (var (label, mods, vk) in pttCandidates)
        {
            if (label == ActiveToggleHotkey) continue;
            if (RegisterHotKey(_hwnd, PttId, mods, vk))
            {
                _pttRegistered = true;
                ActivePttHotkey = label;
                break;
            }
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == ToggleId)
            {
                TogglePressed?.Invoke();
                handled = true;
            }
            else if (id == StopId)
            {
                EmergencyStopPressed?.Invoke();
                handled = true;
            }
            else if (id == PttId)
            {
                PttPressed?.Invoke();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        _source.RemoveHook(WndProc);
        if (_toggleRegistered) UnregisterHotKey(_hwnd, ToggleId);
        if (_stopRegistered) UnregisterHotKey(_hwnd, StopId);
        if (_pttRegistered) UnregisterHotKey(_hwnd, PttId);
    }
}
