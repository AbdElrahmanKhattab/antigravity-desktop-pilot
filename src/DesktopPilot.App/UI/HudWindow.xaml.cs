using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace DesktopPilot.App.UI;

/// <summary>
/// Optional Full-Page Neural Orb HUD powered by Edge WebView2 + WebGL2.
/// Never initialized unless the user explicitly opens it (click ◎ or /hud).
/// Automatically shrinks to a 400x290 Topmost corner view while Pilot acts on screen.
/// </summary>
public partial class HudWindow : Window
{
    private bool _webReady;
    private string? _pendingStateJson;
    private bool _isCompactCorner;
    private Rect _restoreBounds;

    public event Func<string, Task>? PromptSubmitted;
    public event Action? StopRequested;
    public event Action? PttToggleRequested;
    public event Action<bool?>? VisualFallbackToggled;
    public event Action? FocusToggled;
    public event Action? SensitiveToggleRequested;
    public event Action? AutoAllowToggleRequested;
    public event Action<bool>? AdhdModeChanged;
    public event Action<string>? AccentHexChanged;

    public HudWindow()
    {
        InitializeComponent();
        Loaded += OnLoadedAsync;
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
                case "stop":
                    StopRequested?.Invoke();
                    break;
                case "ptt":
                    PttToggleRequested?.Invoke();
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
                case "collapse":
                    Hide();
                    break;
            }
        }
        catch
        {
            // Ignore malformed messages from WebView2
        }
    }

    public void PushState(object statePayload)
    {
        var json = JsonSerializer.Serialize(statePayload);
        Dispatcher.Invoke(() => PushStateJson(json));
    }

    private void PushStateJson(string json)
    {
        _pendingStateJson = json;
        if (!_webReady || HudWebView.CoreWebView2 is null) return;
        _ = HudWebView.CoreWebView2.ExecuteScriptAsync($"window.applyHudUpdate({json});");
    }

    public void SetCornerAutoShrink(bool compact)
    {
        Dispatcher.Invoke(() =>
        {
            if (!IsVisible) return;
            if (compact && !_isCompactCorner)
            {
                _restoreBounds = new Rect(Left, Top, Width, Height);
                _isCompactCorner = true;
                Topmost = true;
                var wa = SystemParameters.WorkArea;
                Width = 400;
                Height = 290;
                Left = wa.Right - Width - 16;
                Top = wa.Bottom - Height - 16;
                PushState(new { compact = true });
            }
            else if (!compact && _isCompactCorner)
            {
                _isCompactCorner = false;
                Topmost = false;
                if (_restoreBounds.Width > 300 && _restoreBounds.Height > 200)
                {
                    Left = _restoreBounds.Left;
                    Top = _restoreBounds.Top;
                    Width = _restoreBounds.Width;
                    Height = _restoreBounds.Height;
                }
                PushState(new { compact = false });
            }
        });
    }
}
