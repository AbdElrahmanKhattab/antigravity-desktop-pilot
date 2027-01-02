using System.Diagnostics;
using System.Drawing;
using System.IO;
using DesktopPilot.Core.Audit;
using WinForms = System.Windows.Forms;

namespace DesktopPilot.App.UI;

public sealed class TrayController : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly Icon? _ownedIcon;
    private readonly WinForms.ToolStripMenuItem _visualItem;
    private readonly WinForms.ToolStripMenuItem _focusItem;
    private readonly WinForms.ToolStripMenuItem _toastsItem;
    private readonly WinForms.ToolStripMenuItem _autoAllowItem;
    private readonly WinForms.ToolStripMenuItem _autoUpdateItem;
    private readonly WinForms.ToolStripMenuItem _startWithWindowsItem;

    public event Action? TogglePillRequested;
    public event Action? EmergencyStopRequested;
    public event Action? NewSessionRequested;
    public event Action? ToggleVisualFallbackRequested;
    public event Action? ToggleBringToFrontRequested;
    public event Action? ToggleToastsRequested;
    public event Action? ToggleAutoAllowRequested;
    public event Action? ToggleAutoUpdateCheckRequested;
    public event Action? ToggleStartWithWindowsRequested;
    public event Action? CheckForUpdatesNowRequested;
    public event Action? MemoryViewerRequested;
    public event Action? SettingsRequested;
    public event Action? SensitiveSessionRequested;
    public event Action? ExitRequested;

    public TrayController(AuditLogger audit, string? memoryDir = null)
    {
        _ownedIcon = LoadTrayIcon();
        _icon = new WinForms.NotifyIcon
        {
            Text = "Antigravity Desktop Pilot",
            Icon = _ownedIcon ?? SystemIcons.Application,
            Visible = true
        };

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Toggle Pill", null, (_, _) => TogglePillRequested?.Invoke());
        menu.Items.Add("New Session", null, (_, _) => NewSessionRequested?.Invoke());
        menu.Items.Add("Sensitive Session (Privacy Mode)", null, (_, _) => SensitiveSessionRequested?.Invoke());
        menu.Items.Add("Memory Viewer", null, (_, _) => MemoryViewerRequested?.Invoke());
        menu.Items.Add("Settings (Voice & Models)…", null, (_, _) => SettingsRequested?.Invoke());
        menu.Items.Add(new WinForms.ToolStripSeparator());

        _visualItem = new WinForms.ToolStripMenuItem("Visual Fallback (Guarded)") { CheckOnClick = false };
        _visualItem.Click += (_, _) => ToggleVisualFallbackRequested?.Invoke();
        menu.Items.Add(_visualItem);

        _focusItem = new WinForms.ToolStripMenuItem("Bring Launched Apps to Front") { CheckOnClick = false };
        _focusItem.Click += (_, _) => ToggleBringToFrontRequested?.Invoke();
        menu.Items.Add(_focusItem);

        _toastsItem = new WinForms.ToolStripMenuItem("Windows Toast Notifications") { CheckOnClick = false };
        _toastsItem.Click += (_, _) => ToggleToastsRequested?.Invoke();
        menu.Items.Add(_toastsItem);

        _autoAllowItem = new WinForms.ToolStripMenuItem("Auto-Allow This Session (No Prompts)") { CheckOnClick = false };
        _autoAllowItem.Click += (_, _) => ToggleAutoAllowRequested?.Invoke();
        menu.Items.Add(_autoAllowItem);

        menu.Items.Add(new WinForms.ToolStripSeparator());

        _autoUpdateItem = new WinForms.ToolStripMenuItem("Check for Updates on Launch") { CheckOnClick = false };
        _autoUpdateItem.Click += (_, _) => ToggleAutoUpdateCheckRequested?.Invoke();
        menu.Items.Add(_autoUpdateItem);

        _startWithWindowsItem = new WinForms.ToolStripMenuItem("Start with Windows") { CheckOnClick = false };
        _startWithWindowsItem.Click += (_, _) => ToggleStartWithWindowsRequested?.Invoke();
        menu.Items.Add(_startWithWindowsItem);

        menu.Items.Add("Check for Updates Now", null, (_, _) => CheckForUpdatesNowRequested?.Invoke());

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Emergency Stop (Ctrl+Alt+F12)", null, (_, _) => EmergencyStopRequested?.Invoke());
        menu.Items.Add("Open Audit Logs", null, (_, _) =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", audit.LogDirectory) { UseShellExecute = true });
        });
        if (!string.IsNullOrWhiteSpace(memoryDir))
        {
            menu.Items.Add("Open App Memory", null, (_, _) =>
            {
                Process.Start(new ProcessStartInfo("explorer.exe", memoryDir) { UseShellExecute = true });
            });
        }
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());

        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => TogglePillRequested?.Invoke();
    }

    public void SyncToggleStates(
        bool visualFallback,
        bool bringLaunchedToFront,
        bool enableToasts,
        bool sessionAutoAllow = false,
        bool? autoUpdateCheck = null,
        bool? startWithWindows = null)
    {
        _visualItem.Checked = visualFallback;
        _focusItem.Checked = bringLaunchedToFront;
        _toastsItem.Checked = enableToasts;
        _autoAllowItem.Checked = sessionAutoAllow;
        if (autoUpdateCheck.HasValue)
            _autoUpdateItem.Checked = autoUpdateCheck.Value;
        if (startWithWindows.HasValue)
            _startWithWindowsItem.Checked = startWithWindows.Value;
    }

    public void ShowBalloon(string title, string text)
    {
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = text;
        _icon.ShowBalloonTip(3000);
    }

    private static Icon? LoadTrayIcon()
    {
        try
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, "assets", "antigravity-desktop-pilot.ico");
            if (File.Exists(bundled))
                return new Icon(bundled, WinForms.SystemInformation.SmallIconSize);

            if (Environment.ProcessPath is { Length: > 0 } exePath && File.Exists(exePath))
                return Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _ownedIcon?.Dispose();
    }
}
