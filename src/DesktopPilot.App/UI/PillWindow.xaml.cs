using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Mcp;

namespace DesktopPilot.App.UI;

public partial class PillWindow : Window
{
    private TaskCompletionSource<ApprovalDecision>? _pendingApproval;
    private bool _requireExplicitApprovalClick;
    private System.Windows.Point _orbDragStart;
    private bool _orbDragging;
    private bool _visualFallbackEnabled = true;
    private bool _isSensitiveActive;
    private bool _hudDockActive;
    private double? _savedLeftBeforeHud;
    private double? _savedTopBeforeHud;
    private bool _suppressModelEvent;
    private bool _suppressLocationTracking;
    private bool _wasOnSecondaryMonitor;
    private int _lastScreenCount;
    private bool _displayEventsSubscribed;
    private double? _initialLeft;
    private double? _initialTop;
    private string? _pendingUpdateTag;
    private string? _pendingUpdateUrl;
    private bool _updateBannerDismissed;
    private readonly List<string> _promptHistory = new();
    private int _historyIndex = -1;

    public event Func<string, Task>? PromptSubmitted;
    public event Func<string, Task>? ModelChanged;
    public event Action? StopRequested;
    public event Action? PttToggleRequested;
    public event Func<Task>? NewSessionRequested;
    public event Action<bool>? VisualFallbackToggled;
    public event Action? MemoryViewerRequested;
    public event Func<Task>? QuotaRefreshRequested;
    public event Action? SensitiveSessionRequested;
    public event Func<Task>? EndSensitiveSessionRequested;
    public event Action? AutoAllowToggleRequested;
    public event Action? HudToggleRequested;
    public event Action? TtsCycleRequested;
    public event Action? SettingsRequested;
    public event Action<double, double>? PositionChanged;
    public event Action<string>? UpdateReleaseOpenRequested;

    public PillWindow()
    {
        InitializeComponent();
        LocationChanged += OnWindowLocationChanged;
        Loaded += (_, _) =>
        {
            _lastScreenCount = System.Windows.Forms.Screen.AllScreens.Length;
            var (_, primaryWa) = GetConnectedWorkAreasInDip();
            if (_initialLeft.HasValue && _initialTop.HasValue)
            {
                _suppressLocationTracking = true;
                try
                {
                    Left = _initialLeft.Value;
                    Top = _initialTop.Value;
                }
                finally
                {
                    _suppressLocationTracking = false;
                }
                ClampToWorkArea(resetOffscreenToTopRight: true);
            }
            else
            {
                var topRight = PillWindowPlacement.TopRightOfWorkArea(primaryWa, ActualWidth > 0 ? ActualWidth : 72);
                SetPositionSilently(topRight.X, topRight.Y);
            }
            UpdateMonitorTracking();
            StartAnimations();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (!_displayEventsSubscribed)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _displayEventsSubscribed = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_displayEventsSubscribed)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _displayEventsSubscribed = false;
        }
        LocationChanged -= OnWindowLocationChanged;
        base.OnClosed(e);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, HandleDisplaySettingsChanged);
    }

    private void HandleDisplaySettingsChanged()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        int currentScreenCount = System.Windows.Forms.Screen.AllScreens.Length;
        bool monitorDisconnectedWhileOnSecondary = _wasOnSecondaryMonitor && currentScreenCount < _lastScreenCount;
        _lastScreenCount = currentScreenCount;

        if (_hudDockActive)
            return;

        var (_, primaryWa) = GetConnectedWorkAreasInDip();
        if (monitorDisconnectedWhileOnSecondary)
        {
            var topRight = PillWindowPlacement.TopRightOfWorkArea(primaryWa, ActualWidth > 0 ? ActualWidth : 72);
            SetPositionSilently(topRight.X, topRight.Y);
            _wasOnSecondaryMonitor = false;
            PositionChanged?.Invoke(Left, Top);
            return;
        }

        ClampToWorkArea(resetOffscreenToTopRight: true);
        UpdateMonitorTracking();
        PositionChanged?.Invoke(Left, Top);
    }

    private void OnWindowLocationChanged(object? sender, EventArgs e)
    {
        if (_suppressLocationTracking || !IsLoaded || _hudDockActive)
            return;
        UpdateMonitorTracking();
    }

    private void SetPositionSilently(double left, double top)
    {
        _suppressLocationTracking = true;
        try
        {
            Left = left;
            Top = top;
        }
        finally
        {
            _suppressLocationTracking = false;
        }
    }

    private (double ScaleX, double ScaleY) GetDpiScale()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            var m = source.CompositionTarget.TransformFromDevice;
            return (m.M11, m.M22);
        }
        return (1.0, 1.0);
    }

    private (List<OverlayDipRect> AllWorkAreas, OverlayDipRect PrimaryWorkArea) GetConnectedWorkAreasInDip()
    {
        var (scaleX, scaleY) = GetDpiScale();
        var all = new List<OverlayDipRect>();
        OverlayDipRect? primary = null;

        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            var wa = screen.WorkingArea;
            var dipWa = new OverlayDipRect(
                wa.Left * scaleX,
                wa.Top * scaleY,
                wa.Width * scaleX,
                wa.Height * scaleY);
            all.Add(dipWa);
            if (screen.Primary)
                primary = dipWa;
        }

        var fallbackPrimary = SystemParameters.WorkArea;
        var primaryWa = primary ?? new OverlayDipRect(fallbackPrimary.Left, fallbackPrimary.Top, fallbackPrimary.Width, fallbackPrimary.Height);
        if (all.Count == 0)
            all.Add(primaryWa);
        return (all, primaryWa);
    }

    private void UpdateMonitorTracking()
    {
        try
        {
            var (scaleX, scaleY) = GetDpiScale();
            double invX = scaleX > 0 ? 1.0 / scaleX : 1.0;
            double invY = scaleY > 0 ? 1.0 / scaleY : 1.0;
            double w = ActualWidth > 0 ? ActualWidth : 72;
            double h = ActualHeight > 0 ? ActualHeight : 72;
            int centerPhysX = (int)Math.Round((Left + w / 2.0) * invX);
            int centerPhysY = (int)Math.Round((Top + h / 2.0) * invY);
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(centerPhysX, centerPhysY));
            _wasOnSecondaryMonitor = !screen.Primary;
            _lastScreenCount = System.Windows.Forms.Screen.AllScreens.Length;
        }
        catch { }
    }

    public void SetInitialPosition(double? left, double? top)
    {
        _initialLeft = left;
        _initialTop = top;
    }

    public void SelectModelById(string modelId)
    {
        Dispatcher.Invoke(() =>
        {
            _suppressModelEvent = true;
            try
            {
                foreach (ComboBoxItem item in ModelBox.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), modelId, StringComparison.OrdinalIgnoreCase))
                    {
                        ModelBox.SelectedItem = item;
                        break;
                    }
                }
            }
            finally
            {
                _suppressModelEvent = false;
            }
        });
    }

    public void SetQuotaWarning(bool warn, string? tooltip = null)
    {
        Dispatcher.Invoke(() =>
        {
            NewBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(warn ? "#B45309" : "#1E293B"));
            NewBtn.ToolTip = tooltip ?? (warn ? "Context growing large — click + New to reset session" : "Start Fresh Session");
        });
    }

    private void StartAnimations()
    {
        var haloAnim = new DoubleAnimation(0.25, 0.8, TimeSpan.FromMilliseconds(1100))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever
        };
        CoreHalo.BeginAnimation(OpacityProperty, haloAnim);

        StartDotBounce(Dot1Trans, 0);
        StartDotBounce(Dot2Trans, 140);
        StartDotBounce(Dot3Trans, 280);
    }

    private static void StartDotBounce(TranslateTransform target, int delayMs)
    {
        var anim = new DoubleAnimation(0, -6, TimeSpan.FromMilliseconds(360))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        target.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    public void SetState(string label, string hexColor, bool readyForInput, bool isThinkingOrActing = false)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StateLabel.Text = label;
            var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hexColor);
            CoreDot.Fill = new SolidColorBrush(color);
            CoreHaloStop.Color = color;
            RingStop1.Color = color;
            OrbShadow.Color = color;
            SendBtn.IsEnabled = readyForInput;

            if (isThinkingOrActing)
            {
                IdleCore.Visibility = Visibility.Collapsed;
                ThinkingDots.Visibility = Visibility.Visible;
            }
            else
            {
                ThinkingDots.Visibility = Visibility.Collapsed;
                IdleCore.Visibility = Visibility.Visible;
            }
        });
    }

    public void SetThinkingMode()
    {
        Dispatcher.Invoke(() =>
        {
            ModalCard.Visibility = Visibility.Collapsed;
            SetState("Thinking…", "#818CF8", readyForInput: false, isThinkingOrActing: true);
        });
    }

    public void SetRecordingMode(bool isRecording)
    {
        Dispatcher.Invoke(() =>
        {
            if (isRecording)
            {
                ModalCard.Visibility = Visibility.Collapsed;
                SetState("Listening…", "#F43F5E", readyForInput: false, isThinkingOrActing: false);
                MicBtn.Content = "⏹";
                MicBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E11D48"));
            }
            else
            {
                MicBtn.Content = "🎙";
                MicBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1E293B"));
            }
        });
    }

    private void MicBtn_Click(object sender, RoutedEventArgs e) => PttToggleRequested?.Invoke();
    private void HudBtn_Click(object sender, RoutedEventArgs e) => HudToggleRequested?.Invoke();

    public void SetBusyMode(bool busy)
    {
        Dispatcher.Invoke(() =>
        {
            SendBtn.IsEnabled = true;
            SendBtn.Content = busy ? "↻" : "➤";
            SendBtn.ToolTip = busy ? "Steer / Interrupt current turn" : "Send prompt";
        });
    }

    public void SetVisualFallbackState(bool enabled)
    {
        Dispatcher.Invoke(() =>
        {
            _visualFallbackEnabled = enabled;
            VisualBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(enabled ? "#0E7490" : "#1E293B"));
            VisualBtn.ToolTip = enabled ? "Visual Fallback: ON (UIA + bounded screenshot)" : "Visual Fallback: OFF (strict UIA-only)";
        });
    }

    public void SetThought(string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var trimmed = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (string.IsNullOrEmpty(trimmed)) return;
            ThoughtText.Text = $"💭 {trimmed}";
            ThoughtText.Visibility = Visibility.Visible;
        });
    }

    public void ClearThought()
    {
        Dispatcher.Invoke(() =>
        {
            ThoughtText.Text = "";
            ThoughtText.Visibility = Visibility.Collapsed;
        });
    }

    public void ShowModal(bool focusInput = false)
    {
        Dispatcher.Invoke(() =>
        {
            if (_hudDockActive) return;
            ModalCard.Visibility = Visibility.Visible;
            if (!IsVisible) Show();
            UpdateLayout();
            ClampToWorkArea();
            if (focusInput)
            {
                Activate();
                PromptBox.Focus();
            }
        });
    }

    private void ClampToWorkArea(bool resetOffscreenToTopRight = false)
    {
        var (allWorkAreas, primaryWa) = GetConnectedWorkAreasInDip();
        var resolved = PillWindowPlacement.ResolveClampedPosition(
            Left,
            Top,
            ActualWidth,
            ActualHeight,
            allWorkAreas,
            primaryWa,
            resetOffscreenToTopRight: resetOffscreenToTopRight,
            margin: 8.0);
        SetPositionSilently(resolved.X, resolved.Y);
        UpdateMonitorTracking();
    }

    public void SetHudDockMode(bool hudOpen)
    {
        Dispatcher.Invoke(() =>
        {
            if (hudOpen)
            {
                if (!_hudDockActive)
                {
                    _savedLeftBeforeHud = Left;
                    _savedTopBeforeHud = Top;
                    _hudDockActive = true;
                }
                ModalCard.Visibility = Visibility.Collapsed;
                UpdateLayout();
                var (allWorkAreas, primaryWa) = GetConnectedWorkAreasInDip();
                var target = PillWindowPlacement.ResolveClampedPosition(
                    Left, Top, ActualWidth > 0 ? ActualWidth : 72, ActualHeight > 0 ? ActualHeight : 72,
                    allWorkAreas, primaryWa);
                var dockMonitor = allWorkAreas.FirstOrDefault(m =>
                    target.X >= m.X && target.X <= m.Right && target.Y >= m.Y && target.Y <= m.Bottom);
                var wa = dockMonitor.Width > 0 ? dockMonitor : primaryWa;
                SetPositionSilently(
                    Math.Max(wa.X + 8, wa.Right - 78),
                    Math.Max(wa.Y + 8, wa.Bottom - 78));
            }
            else if (_hudDockActive)
            {
                _hudDockActive = false;
                if (_savedLeftBeforeHud.HasValue && _savedTopBeforeHud.HasValue)
                {
                    Left = _savedLeftBeforeHud.Value;
                    Top = _savedTopBeforeHud.Value;
                    ClampToWorkArea();
                }
            }
        });
    }

    public void CollapseToCircle()
    {
        Dispatcher.Invoke(() => ModalCard.Visibility = Visibility.Collapsed);
    }

    public void ToggleModal()
    {
        Dispatcher.Invoke(() =>
        {
            if (_hudDockActive)
            {
                HudToggleRequested?.Invoke();
                return;
            }
            if (ModalCard.Visibility == Visibility.Visible) CollapseToCircle();
            else ShowModal(focusInput: true);
        });
    }

    public void SetFooter(string text)
    {
        Dispatcher.Invoke(() => FooterText.Text = text);
    }

    public void SetOutput(string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            OutputText.FlowDirection = ContainsArabic(text)
                ? System.Windows.FlowDirection.RightToLeft
                : System.Windows.FlowDirection.LeftToRight;
            OutputText.Text = text;
        });
    }

    public void ClearStepChips()
    {
        Dispatcher.Invoke(() =>
        {
            StepsPanel.Children.Clear();
            StepsPanel.Visibility = Visibility.Collapsed;
        });
    }

    public void AddStepChip(string label)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StepsPanel.Visibility = Visibility.Visible;
            var chip = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 56, 189, 248)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(110, 56, 189, 248)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(7, 2, 7, 2),
                Margin = new Thickness(0, 0, 5, 4),
                Child = new TextBlock
                {
                    Text = $"● {label}",
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(125, 211, 252)),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold
                }
            };
            StepsPanel.Children.Add(chip);
            while (StepsPanel.Children.Count > 10)
                StepsPanel.Children.RemoveAt(0);
        });
    }

    public async Task<bool> RequestApprovalAsync(string reason) =>
        await RequestApprovalDecisionAsync(reason, allowTaskOption: false) != ApprovalDecision.Deny;

    public Task<ApprovalDecision> RequestApprovalDecisionAsync(string reason, bool allowTaskOption)
    {
        var tcs = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.Invoke(() =>
        {
            _requireExplicitApprovalClick = false;
            _pendingApproval = tcs;
            ApprovalText.Text = reason;
            AllowTaskBtn.Visibility = allowTaskOption ? Visibility.Visible : Visibility.Collapsed;
            AllowSessionBtn.Visibility = _isSensitiveActive ? Visibility.Collapsed : Visibility.Visible;
            ApprovalBar.Visibility = Visibility.Visible;
            SetState("Approval Needed", "#F59E0B", readyForInput: false, isThinkingOrActing: false);
            ShowModal(focusInput: false);
            Activate();
        });
        return tcs.Task;
    }

    public async Task<bool> RequestSensitiveActionAsync(string reason, int timeoutSeconds = 20)
    {
        var tcs = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.Invoke(() =>
        {
            _requireExplicitApprovalClick = true;
            _pendingApproval = tcs;
            ApprovalText.Text = reason;
            AllowTaskBtn.Visibility = Visibility.Collapsed;
            AllowSessionBtn.Visibility = Visibility.Collapsed;
            ApprovalBar.Visibility = Visibility.Visible;
            SetState("Scope Gate", "#A855F7", readyForInput: false, isThinkingOrActing: false);
            ShowModal(focusInput: false);
            Activate();
        });

        var completed = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds)));
        if (completed != tcs.Task)
        {
            Dispatcher.Invoke(() =>
            {
                ApprovalBar.Visibility = Visibility.Collapsed;
                _pendingApproval?.TrySetResult(ApprovalDecision.Deny);
                _pendingApproval = null;
                _requireExplicitApprovalClick = false;
            });
            return false;
        }
        return await tcs.Task != ApprovalDecision.Deny;
    }

    public void SetSensitiveMode(bool active)
    {
        Dispatcher.Invoke(() =>
        {
            _isSensitiveActive = active;
            SensitiveBanner.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            CopyBtn.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
            AutoAllowBtn.IsEnabled = !active;
            if (active)
            {
                SetAutoAllowState(false);
                UpdateBanner.Visibility = Visibility.Collapsed;
            }
            else if (!_updateBannerDismissed && !string.IsNullOrWhiteSpace(_pendingUpdateUrl) && !string.IsNullOrWhiteSpace(_pendingUpdateTag))
            {
                UpdateBannerText.Text = $"⬆ Update {_pendingUpdateTag} available on GitHub Releases";
                UpdateBanner.Visibility = Visibility.Visible;
            }
            SensitiveBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(active ? "#7E22CE" : "#1E293B"));
            SensitiveBtn.ToolTip = active ? "Sensitive Session Active (click End in banner to exit)" : "Start Sensitive Session (Scoped Privacy Mode)";
        });
    }

    public void ShowUpdateBanner(string releaseTag, string releaseUrl)
    {
        if (string.IsNullOrWhiteSpace(releaseTag) || string.IsNullOrWhiteSpace(releaseUrl))
            return;

        Dispatcher.BeginInvoke(() =>
        {
            _pendingUpdateTag = releaseTag.Trim();
            _pendingUpdateUrl = releaseUrl.Trim();
            _updateBannerDismissed = false;

            if (_isSensitiveActive)
            {
                UpdateBanner.Visibility = Visibility.Collapsed;
                return;
            }

            UpdateBannerText.Text = $"⬆ Update {_pendingUpdateTag} available on GitHub Releases";
            UpdateBanner.Visibility = Visibility.Visible;
        });
    }

    public void HideUpdateBanner()
    {
        Dispatcher.BeginInvoke(() =>
        {
            _updateBannerDismissed = true;
            UpdateBanner.Visibility = Visibility.Collapsed;
        });
    }

    private void OpenUpdateReleaseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_pendingUpdateUrl))
            UpdateReleaseOpenRequested?.Invoke(_pendingUpdateUrl);
    }

    private void DismissUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        _updateBannerDismissed = true;
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    public void SetAutoAllowState(bool enabled)
    {
        Dispatcher.Invoke(() =>
        {
            AutoAllowBanner.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            AutoAllowBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(enabled ? "#D97706" : "#1E293B"));
            AutoAllowBtn.ToolTip = enabled
                ? "Session Auto-Allow: ON (skipping permission prompts until Reset, E-Stop, or Exit)"
                : "Session Auto-Allow: OFF (click to skip permission prompts for this session)";
        });
    }

    public async Task ToggleQuotaPanelAsync()
    {
        bool opened = false;
        Dispatcher.Invoke(() =>
        {
            if (QuotaPanel.Visibility == Visibility.Visible)
            {
                QuotaPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                QuotaPanel.Visibility = Visibility.Visible;
                ModalCard.Visibility = Visibility.Visible;
                UpdateLayout();
                ClampToWorkArea();
                opened = true;
            }
        });
        if (opened && QuotaRefreshRequested is not null)
            await QuotaRefreshRequested.Invoke();
    }

    public void RenderPreviewPng(string outputPath)
    {
        Dispatcher.Invoke(() =>
        {
            UpdateLayout();
            var w = Math.Max(1, (int)Math.Ceiling(RootStack.ActualWidth + 20));
            var h = Math.Max(1, (int)Math.Ceiling(RootStack.ActualHeight + 20));
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(RootStack);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(outputPath);
            enc.Save(fs);
        });
    }

    private void Orb_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _orbDragStart = e.GetPosition(this);
        _orbDragging = false;
        OrbContainer.CaptureMouse();
    }

    private void Orb_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && OrbContainer.IsMouseCaptured)
        {
            var pos = e.GetPosition(this);
            if ((pos - _orbDragStart).Length > 4)
            {
                _orbDragging = true;
                OrbContainer.ReleaseMouseCapture();
                DragMove();
                ClampToWorkArea();
                PositionChanged?.Invoke(Left, Top);
            }
        }
    }

    private void Orb_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (OrbContainer.IsMouseCaptured) OrbContainer.ReleaseMouseCapture();
        if (!_orbDragging) ToggleModal();
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e) => CollapseToCircle();

    private void MemoryBtn_Click(object sender, RoutedEventArgs e) => MemoryViewerRequested?.Invoke();

    private void SensitiveBtn_Click(object sender, RoutedEventArgs e) => SensitiveSessionRequested?.Invoke();

    private void AutoAllowBtn_Click(object sender, RoutedEventArgs e) => AutoAllowToggleRequested?.Invoke();

    private async void EndSensitiveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (EndSensitiveSessionRequested is not null) await EndSensitiveSessionRequested.Invoke();
    }

    private async void QuotaBtn_Click(object sender, RoutedEventArgs e)
    {
        if (QuotaPanel.Visibility == Visibility.Visible)
        {
            QuotaPanel.Visibility = Visibility.Collapsed;
            return;
        }
        QuotaPanel.Visibility = Visibility.Visible;
        UpdateLayout();
        ClampToWorkArea();
        if (QuotaRefreshRequested is not null) await QuotaRefreshRequested.Invoke();
    }

    private async void QuotaRefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        if (QuotaRefreshRequested is not null) await QuotaRefreshRequested.Invoke();
    }

    public void UpdateSessionQuota(SessionQuotaTracker tracker, string activeModel, long warningThreshold)
    {
        Dispatcher.Invoke(() =>
        {
            var health = tracker.GetContextHealth(warningThreshold);
            QuotaHealthText.Text = health;
            (string bgHex, string fgHex) = health switch
            {
                "Reset Recommended" => ("#7F1D1D", "#FCA5A5"),
                "Growing" => ("#78350F", "#FDE68A"),
                _ => ("#14532D", "#86EFAC")
            };
            QuotaHealthBadge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(bgHex));
            QuotaHealthText.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(fgHex));

            double cachePct = tracker.SessionInputTokens > 0
                ? (tracker.SessionCachedReadTokens * 100.0 / tracker.SessionInputTokens)
                : 0.0;

            SessionStatsText.Text =
                $"Model: {activeModel}\n" +
                $"This Session ({tracker.SessionTurns} turns): {tracker.SessionTotalTokens:N0} total\n" +
                $"  In: {tracker.SessionInputTokens:N0} | Cached: {tracker.SessionCachedReadTokens:N0} ({cachePct:0}%)\n" +
                $"  Out: {tracker.SessionOutputTokens:N0} | Thought: {tracker.SessionThoughtTokens:N0}\n" +
                $"Today ({tracker.DailyTurns} turns): {tracker.DailyTotalTokens:N0} total";
        });
    }

    public void SetAccountQuotaLoading()
    {
        Dispatcher.Invoke(() =>
        {
            OtherQuotaText.Text = "Refreshing live Gemini account quota…";
        });
    }

    public void UpdateAccountQuota(AccountUsageSnapshot snapshot)
    {
        Dispatcher.Invoke(() =>
        {
            if (!string.IsNullOrWhiteSpace(snapshot.Error))
            {
                OtherQuotaText.Text = $"Quota unavailable: {snapshot.Error}";
                return;
            }

            var gemini = snapshot.Groups.FirstOrDefault(g => g.Name.Contains("Gemini", StringComparison.OrdinalIgnoreCase));
            var b5h = gemini?.Buckets.FirstOrDefault(b => b.Window == "5h" || b.Id.Contains("5h", StringComparison.OrdinalIgnoreCase));
            var bWk = gemini?.Buckets.FirstOrDefault(b => b.Window == "weekly" || b.Id.Contains("weekly", StringComparison.OrdinalIgnoreCase));

            if (b5h is not null)
            {
                double pct = Math.Clamp(b5h.RemainingFraction * 100.0, 0, 100);
                Gemini5hBar.Value = pct;
                Gemini5hPct.Text = $"{pct:0.#}%";
                Gemini5hReset.Text = !string.IsNullOrWhiteSpace(b5h.Description) ? b5h.Description : (b5h.ResetTime ?? "");
            }

            if (bWk is not null)
            {
                double pct = Math.Clamp(bWk.RemainingFraction * 100.0, 0, 100);
                GeminiWeeklyBar.Value = pct;
                GeminiWeeklyPct.Text = $"{pct:0.#}%";
                GeminiWeeklyReset.Text = !string.IsNullOrWhiteSpace(bWk.Description) ? bWk.Description : (bWk.ResetTime ?? "");
            }

            var others = snapshot.Groups.Where(g => g != gemini).ToList();
            if (others.Count > 0)
            {
                var parts = others.Select(g =>
                {
                    var b = g.Buckets.FirstOrDefault();
                    return b is not null ? $"{g.Name}: {b.RemainingFraction * 100.0:0.#}%" : g.Name;
                });
                OtherQuotaText.Text = string.Join("  |  ", parts) + $"  (Updated {snapshot.FetchedAtUtc.ToLocalTime():HH:mm})";
            }
            else
            {
                OtherQuotaText.Text = $"Updated {snapshot.FetchedAtUtc.ToLocalTime():HH:mm}";
            }
        });
    }

    public void UpdateTaskDelta(double? delta5h, double? deltaWeekly, long durationMs)
    {
        Dispatcher.Invoke(() =>
        {
            var sec = durationMs / 1000.0;
            if (delta5h.HasValue || deltaWeekly.HasValue)
            {
                LastTaskDeltaText.Text = $"Last Task ({sec:0.1}s): Used {delta5h ?? 0:0.##}% of 5-hour | {deltaWeekly ?? 0:0.##}% of Weekly";
            }
            else
            {
                LastTaskDeltaText.Text = $"Last Task ({sec:0.1}s): Quota delta unavailable";
            }
        });
    }

    public void UpdateModelAnalytics(IReadOnlyList<ModelAnalyticsSummary> summaries)
    {
        Dispatcher.Invoke(() =>
        {
            if (summaries.Count == 0)
            {
                ModelAnalyticsText.Text = "No completed tasks logged yet.";
                return;
            }

            var lines = summaries.Select(s =>
                $"{s.ModelId}: {s.TaskCount}t | {s.AvgDurationSec:0.1}s | 5h -{s.AvgDelta5hPercent:0.##}% | Wk -{s.AvgDeltaWeeklyPercent:0.##}% | {s.AvgTotalTokens:0} tok");
            ModelAnalyticsText.Text = string.Join("\n", lines);
        });
    }

    private void VisualBtn_Click(object sender, RoutedEventArgs e)
    {
        SetVisualFallbackState(!_visualFallbackEnabled);
        VisualFallbackToggled?.Invoke(_visualFallbackEnabled);
    }

    private async void NewBtn_Click(object sender, RoutedEventArgs e)
    {
        if (NewSessionRequested is not null) await NewSessionRequested.Invoke();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (ApprovalBar.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Enter && !_requireExplicitApprovalClick)
            {
                e.Handled = true;
                AllowBtn_Click(this, new RoutedEventArgs());
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                DenyBtn_Click(this, new RoutedEventArgs());
            }
        }
    }

    private void AllowBtn_Click(object sender, RoutedEventArgs e)
    {
        ApprovalBar.Visibility = Visibility.Collapsed;
        AllowTaskBtn.Visibility = Visibility.Collapsed;
        AllowSessionBtn.Visibility = Visibility.Collapsed;
        _pendingApproval?.TrySetResult(ApprovalDecision.AllowOnce);
        _pendingApproval = null;
    }

    private void AllowTaskBtn_Click(object sender, RoutedEventArgs e)
    {
        ApprovalBar.Visibility = Visibility.Collapsed;
        AllowTaskBtn.Visibility = Visibility.Collapsed;
        AllowSessionBtn.Visibility = Visibility.Collapsed;
        _pendingApproval?.TrySetResult(ApprovalDecision.AllowForTask);
        _pendingApproval = null;
    }

    private void AllowSessionBtn_Click(object sender, RoutedEventArgs e)
    {
        ApprovalBar.Visibility = Visibility.Collapsed;
        AllowTaskBtn.Visibility = Visibility.Collapsed;
        AllowSessionBtn.Visibility = Visibility.Collapsed;
        _pendingApproval?.TrySetResult(ApprovalDecision.AllowSession);
        _pendingApproval = null;
    }

    private void DenyBtn_Click(object sender, RoutedEventArgs e)
    {
        ApprovalBar.Visibility = Visibility.Collapsed;
        AllowTaskBtn.Visibility = Visibility.Collapsed;
        AllowSessionBtn.Visibility = Visibility.Collapsed;
        _pendingApproval?.TrySetResult(ApprovalDecision.Deny);
        _pendingApproval = null;
    }

    private async void CopyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isSensitiveActive || string.IsNullOrWhiteSpace(OutputText.Text)) return;
        try
        {
            System.Windows.Clipboard.SetText(OutputText.Text);
            CopyBtn.Content = "✓";
            await Task.Delay(1200);
            CopyBtn.Content = "📋";
        }
        catch { }
    }

    private async void SendBtn_Click(object sender, RoutedEventArgs e) => await SubmitAsync();

    private async void PromptBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SendBtn.IsEnabled)
        {
            e.Handled = true;
            await SubmitAsync();
        }
        else if (e.Key == Key.Up && !_isSensitiveActive && _promptHistory.Count > 0)
        {
            e.Handled = true;
            if (_historyIndex < 0) _historyIndex = _promptHistory.Count - 1;
            else if (_historyIndex > 0) _historyIndex--;
            PromptBox.Text = _promptHistory[_historyIndex];
            PromptBox.CaretIndex = PromptBox.Text.Length;
        }
        else if (e.Key == Key.Down && !_isSensitiveActive && _promptHistory.Count > 0 && _historyIndex >= 0)
        {
            e.Handled = true;
            if (_historyIndex < _promptHistory.Count - 1)
            {
                _historyIndex++;
                PromptBox.Text = _promptHistory[_historyIndex];
                PromptBox.CaretIndex = PromptBox.Text.Length;
            }
            else
            {
                _historyIndex = -1;
                PromptBox.Clear();
            }
        }
    }

    private async Task SubmitAsync()
    {
        var text = PromptBox.Text.Trim();
        if (string.IsNullOrEmpty(text) || PromptSubmitted is null) return;
        if (!_isSensitiveActive && (_promptHistory.Count == 0 || !string.Equals(_promptHistory[^1], text, StringComparison.Ordinal)))
        {
            _promptHistory.Add(text);
            if (_promptHistory.Count > 50) _promptHistory.RemoveAt(0);
        }
        _historyIndex = -1;
        PromptBox.Clear();
        await PromptSubmitted.Invoke(text);
    }

    private void PromptBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        PlaceholderText.Visibility = string.IsNullOrEmpty(PromptBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        PromptBox.FlowDirection = ContainsArabic(PromptBox.Text)
            ? System.Windows.FlowDirection.RightToLeft
            : System.Windows.FlowDirection.LeftToRight;
    }

    private async void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressModelEvent || ModelChanged is null) return;
        if (ModelBox.SelectedItem is ComboBoxItem item && item.Tag is string modelId)
        {
            await ModelChanged.Invoke(modelId);
        }
    }

    private void StopBtn_Click(object sender, RoutedEventArgs e) => StopRequested?.Invoke();

    private void TtsBtn_Click(object sender, RoutedEventArgs e) => TtsCycleRequested?.Invoke();

    private void SettingsBtn_Click(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke();

    public void SetTtsModeState(string mode)
    {
        Dispatcher.BeginInvoke(() =>
        {
            switch (mode)
            {
                case "always":
                    TtsBtn.Content = "🔊";
                    TtsBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#15803D"));
                    TtsBtn.ToolTip = "Speaking Voice: ALWAYS SPEAK (click to cycle)";
                    break;
                case "muted":
                    TtsBtn.Content = "🔇";
                    TtsBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1E293B"));
                    TtsBtn.ToolTip = "Speaking Voice: MUTED (click to cycle)";
                    break;
                default:
                    TtsBtn.Content = "🔊";
                    TtsBtn.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#0E7490"));
                    TtsBtn.ToolTip = "Speaking Voice: SMART AUTO — Voice-Triggered (click to cycle)";
                    break;
            }
        });
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
            ClampToWorkArea();
            PositionChanged?.Invoke(Left, Top);
        }
    }

    private static bool ContainsArabic(string s) => s.Any(c => c is >= '\u0600' and <= '\u06FF');
}
