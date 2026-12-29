using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using DesktopPilot.Core.Mcp;
using Microsoft.Web.WebView2.Core;

namespace DesktopPilot.App.UI;

/// <summary>
/// Optional Full-Page Neural Orb HUD powered by Edge WebView2 + WebGL2.
/// Never initialized unless the user explicitly opens it (click ◎ HUD or /hud).
/// Automatically shrinks to a non-activating 360x250 corner view while Pilot acts on screen,
/// even if the HUD was maximized, so target apps like Brave are never covered or robbed of focus.
/// </summary>
public partial class HudWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private bool _webReady;
    private string? _pendingStateJson;
    private bool _isCompactCorner;
    private Rect _restoreBounds;
    private WindowState _restoreWindowState = WindowState.Normal;
    private TaskCompletionSource<ApprovalDecision>? _pendingApproval;

    public event Func<string, Task>? PromptSubmitted;
    public event Func<string, Task>? ModelChanged;
    public event Func<Task>? NewSessionRequested;
    public event Func<Task>? QuotaRefreshRequested;
    public event Action? MemoryViewerRequested;
    public event Action? StopRequested;
    public event Action? ClearOverlayRequested;
    public event Action? PttToggleRequested;
    public event Action? HandsFreeToggleRequested;
    public event Action<bool?>? VisualFallbackToggled;
    public event Action? FocusToggled;
    public event Action? SensitiveToggleRequested;
    public event Action? AutoAllowToggleRequested;
    public event Action<bool>? AdhdModeChanged;
    public event Action<string>? AccentHexChanged;
    public event Action<bool>? HudActiveChanged;

    public HudWindow()
    {
        InitializeComponent();
        Loaded += OnLoadedAsync;
        IsVisibleChanged += (_, _) => HudActiveChanged?.Invoke(IsVisible);
        Closed += (_, _) =>
        {
            _pendingApproval?.TrySetResult(ApprovalDecision.Deny);
            HudActiveChanged?.Invoke(false);
        };
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        if (_webReady) return;
        try
        {
            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AntigravityDesktopPilot",
                "webview2-hud");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await HudWebView.EnsureCoreWebView2Async(env);

            HudWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            HudWebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            HudWebView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;

            var htmlPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Hud", "hud.html");
            if (File.Exists(htmlPath))
                HudWebView.Source = new Uri(htmlPath);
            else
                HudWebView.NavigateToString("<html><body style='background:#070B14;color:#38BDF8;font-family:Segoe UI;padding:24px;'>HUD asset missing.</body></html>");
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"WebView2 HUD could not initialize ({ex.Message}). You can continue using the compact floating orb.",
                "Antigravity Desktop Pilot",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Close();
        }
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var raw = e.TryGetWebMessageAsString();
            var node = JsonNode.Parse(raw) as JsonObject;
            var type = node?["type"]?.GetValue<string?>() ?? "";
            switch (type)
            {
                case "ready":
                    _webReady = true;
                    if (!string.IsNullOrEmpty(_pendingStateJson))
                        PushStateJson(_pendingStateJson);
                    break;
                case "prompt":
                    var txt = node?["text"]?.GetValue<string?>();
                    if (!string.IsNullOrWhiteSpace(txt))
                        _ = PromptSubmitted?.Invoke(txt);
                    break;
                case "set_model":
                    var modelId = node?["model"]?.GetValue<string?>();
                    if (!string.IsNullOrWhiteSpace(modelId))
                        _ = ModelChanged?.Invoke(modelId);
                    break;
                case "new_session":
                    _ = NewSessionRequested?.Invoke();
                    break;
                case "open_memory":
                    MemoryViewerRequested?.Invoke();
                    break;
                case "refresh_quota":
                    _ = QuotaRefreshRequested?.Invoke();
                    break;
                case "stop":
                    StopRequested?.Invoke();
                    break;
                case "clear_overlay":
                    ClearOverlayRequested?.Invoke();
                    break;
                case "ptt":
                    PttToggleRequested?.Invoke();
                    break;
                case "toggle_handsfree":
                    HandsFreeToggleRequested?.Invoke();
                    break;
                case "toggle_visual":
                    VisualFallbackToggled?.Invoke(node?["enabled"]?.GetValue<bool?>());
                    break;
                case "toggle_focus":
                    FocusToggled?.Invoke();
                    break;
                case "toggle_sensitive":
                    SensitiveToggleRequested?.Invoke();
                    break;
                case "toggle_auto":
                    AutoAllowToggleRequested?.Invoke();
                    break;
                case "set_adhd":
                    if (node?["enabled"]?.GetValue<bool?>() is bool adhd)
                        AdhdModeChanged?.Invoke(adhd);
                    break;
                case "set_accent":
                    var hex = node?["hex"]?.GetValue<string?>();
                    if (!string.IsNullOrWhiteSpace(hex))
                        AccentHexChanged?.Invoke(hex);
                    break;
                case "approval_decision":
                    var decisionStr = node?["decision"]?.GetValue<string?>() ?? "deny";
                    var decision = decisionStr switch
                    {
                        "allow" => ApprovalDecision.AllowOnce,
                        "task" => ApprovalDecision.AllowForTask,
                        "session" => ApprovalDecision.AllowSession,
                        _ => ApprovalDecision.Deny
                    };
                    _pendingApproval?.TrySetResult(decision);
                    _pendingApproval = null;
                    break;
                case "collapse":
                    SetCornerAutoShrink(false);
                    Hide();
                    break;
            }
        }
        catch
        {
            // Ignore malformed messages from WebView2
        }
    }

    public Task<ApprovalDecision> RequestApprovalDecisionAsync(string reason, bool allowTaskOption, bool isSensitive)
    {
        var tcs = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.Invoke(() =>
        {
            _pendingApproval = tcs;
            SetCornerAutoShrink(false);
            if (!IsVisible) Show();
            Activate();
            PushState(new
            {
                approval = new
                {
                    visible = true,
                    reason,
                    allowTask = allowTaskOption,
                    allowSession = !isSensitive
                }
            });
        });
        return tcs.Task;
    }

    public void ClearApprovalBanner()
    {
        PushState(new { approval = new { visible = false } });
    }

    public void PushState(object statePayload)
    {
        var json = JsonSerializer.Serialize(statePayload);
        Dispatcher.BeginInvoke(() => PushStateJson(json));
    }

    private void PushStateJson(string json)
    {
        _pendingStateJson = json;
        if (!_webReady || HudWebView.CoreWebView2 is null) return;
        _ = HudWebView.CoreWebView2.ExecuteScriptAsync($"window.applyHudUpdate({json});");
    }

    private void SetNoActivateStyle(bool enable)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        int next = enable ? (exStyle | WS_EX_NOACTIVATE) : (exStyle & ~WS_EX_NOACTIVATE);
        SetWindowLong(hwnd, GWL_EXSTYLE, next);
    }

    public void SetCornerAutoShrink(bool compact)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible) return;
            if (compact && !_isCompactCorner)
            {
                _restoreWindowState = WindowState;
                if (WindowState == WindowState.Maximized)
                {
                    _restoreBounds = RestoreBounds;
                    WindowState = WindowState.Normal;
                }
                else
                {
                    _restoreBounds = new Rect(Left, Top, Width, Height);
                }

                _isCompactCorner = true;
                SetNoActivateStyle(true);
                Topmost = true;
                var wa = SystemParameters.WorkArea;
                Width = 360;
                Height = 250;
                Left = Math.Max(wa.Left + 8, wa.Right - Width - 92); // Leaves room for bottom-right docked orb!
                Top = Math.Max(wa.Top + 8, wa.Bottom - Height - 16);
                PushState(new { compact = true });
            }
            else if (!compact && _isCompactCorner)
            {
                _isCompactCorner = false;
                Topmost = false;
                SetNoActivateStyle(false);
                if (_restoreBounds.Width > 300 && _restoreBounds.Height > 200)
                {
                    Left = _restoreBounds.Left;
                    Top = _restoreBounds.Top;
                    Width = _restoreBounds.Width;
                    Height = _restoreBounds.Height;
                }
                if (_restoreWindowState == WindowState.Maximized)
                    WindowState = WindowState.Maximized;
                PushState(new { compact = false });
            }
        });
    }
}
