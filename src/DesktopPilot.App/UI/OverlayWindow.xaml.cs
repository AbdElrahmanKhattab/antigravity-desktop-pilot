using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Privacy;

namespace DesktopPilot.App.UI;

public partial class OverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WM_NCHITTEST = 0x0084;
    private const int HTTRANSPARENT = -1;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private readonly DispatcherTimer _intentAutoHideTimer;
    private readonly DispatcherTimer _messageAutoHideTimer;
    private readonly DispatcherTimer _cursorAutoHideTimer;
    private readonly DispatcherTimer _typewriterTimer;
    private readonly DispatcherTimer _circleOrbitTimer;

    private string _typewriterFullText = "";
    private int _typewriterIndex;
    private int _typewriterCharsPerTick = 1;
    private ScreenWriteCommand? _activeScreenCmd;

    private double _cursorDipX = double.NaN;
    private double _cursorDipY = double.NaN;
    private bool _cursorPinnedByPilot;

    private double _orbitCenterX;
    private double _orbitCenterY;
    private int _orbitStep;
    private const int OrbitTotalSteps = 36;

    public bool CaptureExcluded { get; private set; }

    public OverlayWindow()
    {
        InitializeComponent();
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        _intentAutoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2800) };
        _intentAutoHideTimer.Tick += (_, _) => ClearIntentOnly();

        _messageAutoHideTimer = new DispatcherTimer();
        _messageAutoHideTimer.Tick += (_, _) => ClearScreenMessage();

        _cursorAutoHideTimer = new DispatcherTimer();
        _cursorAutoHideTimer.Tick += (_, _) => HidePilotCursor();

        _typewriterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        _typewriterTimer.Tick += OnTypewriterTick;

        _circleOrbitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(18) };
        _circleOrbitTimer.Tick += OnOrbitTick;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        CaptureExcluded = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return (IntPtr)HTTRANSPARENT;
        }
        return IntPtr.Zero;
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

    private static System.Windows.Media.Color ParseWpfColor(string hex, string fallbackHex)
    {
        try
        {
            return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(fallbackHex);
        }
    }

    public void ShowIntent(OverlayIntent intent)
    {
        if (!IsVisible) Show();
        var (scaleX, scaleY) = GetDpiScale();

        var relX = (intent.X * scaleX) - Left;
        var relY = (intent.Y * scaleY) - Top;
        var dipW = Math.Max(28, intent.Width * scaleX);
        var dipH = Math.Max(22, intent.Height * scaleY);

        TargetBox.Width = dipW;
        TargetBox.Height = dipH;
        Canvas.SetLeft(TargetBox, relX);
        Canvas.SetTop(TargetBox, relY);
        TargetBox.Visibility = Visibility.Visible;

        IntentText.Text = $"⚡ {intent.Label}";
        Canvas.SetLeft(IntentBadge, relX);
        Canvas.SetTop(IntentBadge, Math.Max(4, relY - 30));
        IntentBadge.Visibility = Visibility.Visible;

        double endX = relX + dipW / 2.0;
        double endY = relY + dipH / 2.0;
        AnimateCursorToDip(endX, endY, "#38BDF8", null, 240, triggerRipple: true);

        _intentAutoHideTimer.Stop();
        _intentAutoHideTimer.Start();
    }

    public void ShowScreenMessage(ScreenWriteCommand cmd)
    {
        Dispatcher.Invoke(() =>
        {
            if (!IsVisible) Show();
            _activeScreenCmd = cmd;
            _messageAutoHideTimer.Stop();
            _typewriterTimer.Stop();

            var textColor = ParseWpfColor(cmd.TextColor, "#F8FAFC");
            var bgColor = ParseWpfColor(cmd.BackgroundColor, "#F20A0A0C");
            bool isTransparentBg = bgColor.A == 0;

            ScreenMessageBorder.Background = new SolidColorBrush(bgColor);
            if (!string.IsNullOrWhiteSpace(cmd.BorderColor))
            {
                ScreenMessageBorder.BorderBrush = new SolidColorBrush(ParseWpfColor(cmd.BorderColor, "#38BDF8"));
                ScreenMessageBorder.BorderThickness = new Thickness(1.5);
            }
            else if (cmd.Style == "card")
            {
                ScreenMessageBorder.BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(95, textColor.R, textColor.G, textColor.B));
                ScreenMessageBorder.BorderThickness = new Thickness(1.2);
            }
            else
            {
                ScreenMessageBorder.BorderBrush = System.Windows.Media.Brushes.Transparent;
                ScreenMessageBorder.BorderThickness = new Thickness(0);
            }

            ScreenMessageShadow.Opacity = isTransparentBg ? 0.0 : 0.58;

            bool isArabic = OverlayColorParser.ContainsArabic(cmd.Text);
            ScreenMessageBorder.FlowDirection = isArabic ? System.Windows.FlowDirection.RightToLeft : System.Windows.FlowDirection.LeftToRight;

            ScreenMessageText.Foreground = new SolidColorBrush(textColor);
            ScreenMessageText.FontSize = cmd.FontSize;
            ScreenMessageText.LineHeight = Math.Round(cmd.FontSize * 1.28);

            if (!string.IsNullOrWhiteSpace(cmd.Title))
            {
                ScreenMessageTitle.Text = cmd.Title;
                ScreenMessageTitle.Foreground = new SolidColorBrush(
                    !string.IsNullOrWhiteSpace(cmd.BorderColor) ? ParseWpfColor(cmd.BorderColor, "#38BDF8") : textColor);
                ScreenMessageTitle.Visibility = Visibility.Visible;
            }
            else
            {
                ScreenMessageTitle.Visibility = Visibility.Collapsed;
            }

            bool isMultiLine = cmd.Text.Contains('\n') || cmd.Text.Length > 52 || !string.IsNullOrWhiteSpace(cmd.Title);
            if (cmd.Style == "minimal")
            {
                ScreenMessageBorder.CornerRadius = new CornerRadius(12);
                ScreenMessageBorder.Padding = new Thickness(16, 8, 16, 8);
                ScreenMessageBorder.MaxWidth = 1040;
                ScreenMessageText.TextAlignment = TextAlignment.Center;
                ScreenMessageText.Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 10,
                    ShadowDepth = 2,
                    Opacity = 0.9
                };
            }
            else if (cmd.Style == "card")
            {
                ScreenMessageBorder.CornerRadius = new CornerRadius(22);
                ScreenMessageBorder.Padding = new Thickness(28, 20, 28, 20);
                ScreenMessageBorder.MaxWidth = 820;
                ScreenMessageText.TextAlignment = TextAlignment.Left;
                ScreenMessageText.Effect = null;
            }
            else if (cmd.Style == "subtitle")
            {
                ScreenMessageBorder.CornerRadius = new CornerRadius(18);
                ScreenMessageBorder.Padding = new Thickness(32, 14, 32, 14);
                ScreenMessageBorder.MaxWidth = 1020;
                ScreenMessageText.TextAlignment = TextAlignment.Center;
                ScreenMessageText.Effect = null;
            }
            else // Skydive pill capsule
            {
                double padH = Math.Clamp(cmd.FontSize * 1.05, 24, 58);
                double padV = Math.Clamp(cmd.FontSize * 0.42, 12, 26);
                ScreenMessageBorder.CornerRadius = new CornerRadius(isMultiLine ? 30 : 999);
                ScreenMessageBorder.Padding = new Thickness(padH, padV, padH, padV);
                ScreenMessageBorder.MaxWidth = 1060;
                ScreenMessageText.TextAlignment = TextAlignment.Center;
                ScreenMessageText.Effect = null;
            }

            // Measure with full text first so the banner positions cleanly without jumping while typing
            ScreenMessageText.Text = cmd.Text;
            ScreenMessageBorder.Visibility = Visibility.Visible;
            ScreenMessageBorder.Opacity = 0;
            UpdateLayout();
            PositionScreenMessage(cmd);

            // Fade & crisp pop-in animation
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ScreenMessageBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
            ScreenMessageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            ScreenMessageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });

            if (cmd.Typewriter && cmd.Text.Length > 1)
            {
                _typewriterFullText = cmd.Text;
                _typewriterIndex = 0;
                // Keep total typewriter duration brisk (~0.5s for short phrases, ~1.8s max for long explanations)
                _typewriterCharsPerTick = Math.Max(1, (int)Math.Ceiling(cmd.Text.Length / 75.0));
                ScreenMessageText.Text = "▌";
                _typewriterTimer.Start();
            }
            else
            {
                _typewriterFullText = cmd.Text;
                _typewriterIndex = cmd.Text.Length;
                ScreenMessageText.Text = cmd.Text;
            }

            if (cmd.DurationMs > 0)
            {
                _messageAutoHideTimer.Interval = TimeSpan.FromMilliseconds(cmd.DurationMs);
                _messageAutoHideTimer.Start();
            }
        });
    }

    private void OnTypewriterTick(object? sender, EventArgs e)
    {
        _typewriterIndex = Math.Min(_typewriterFullText.Length, _typewriterIndex + _typewriterCharsPerTick);
        if (_typewriterIndex >= _typewriterFullText.Length)
        {
            ScreenMessageText.Text = _typewriterFullText;
            _typewriterTimer.Stop();
        }
        else
        {
            ScreenMessageText.Text = _typewriterFullText[.._typewriterIndex] + "▌";
        }
        if (_activeScreenCmd is not null)
        {
            UpdateLayout();
            PositionScreenMessage(_activeScreenCmd);
        }
    }

    private void PositionScreenMessage(ScreenWriteCommand cmd)
    {
        var (scaleX, scaleY) = GetDpiScale();
        var wa = SystemParameters.WorkArea;
        double waLeft = wa.Left - Left;
        double waTop = wa.Top - Top;
        double waW = wa.Width;
        double waH = wa.Height;

        double w = ScreenMessageBorder.ActualWidth > 0 ? ScreenMessageBorder.ActualWidth : 360;
        double h = ScreenMessageBorder.ActualHeight > 0 ? ScreenMessageBorder.ActualHeight : 88;
        const double margin = 36;

        double leftPos;
        double topPos;

        if (cmd.X.HasValue && cmd.Y.HasValue)
        {
            leftPos = (cmd.X.Value * scaleX) - Left - (w / 2.0);
            topPos = (cmd.Y.Value * scaleY) - Top - (h / 2.0);
        }
        else if (cmd.Position == "near_cursor" && !double.IsNaN(_cursorDipX) && !double.IsNaN(_cursorDipY))
        {
            leftPos = _cursorDipX + 26;
            topPos = _cursorDipY - (h / 2.0);
            if (leftPos + w > waLeft + waW - margin)
                leftPos = _cursorDipX - w - 26;
        }
        else
        {
            (leftPos, topPos) = cmd.Position switch
            {
                "center" => (waLeft + (waW - w) / 2.0, waTop + (waH - h) / 2.0),
                "top" => (waLeft + (waW - w) / 2.0, waTop + 76),
                "bottom" => (waLeft + (waW - w) / 2.0, waTop + waH - h - 54),
                "top_left" => (waLeft + margin, waTop + margin + 24),
                "top_right" => (waLeft + waW - w - margin, waTop + margin + 24),
                "bottom_left" => (waLeft + margin, waTop + waH - h - margin),
                "bottom_right" => (waLeft + waW - w - margin, waTop + waH - h - margin),
                _ => (waLeft + (waW - w) / 2.0, waTop + Math.Max(110, waH * 0.24)) // upper_center (Skydive default)
            };
        }

        // Clamp safely inside virtual screen bounds
        leftPos = Math.Clamp(leftPos, 12, Math.Max(12, Width - w - 12));
        topPos = Math.Clamp(topPos, 12, Math.Max(12, Height - h - 12));

        Canvas.SetLeft(ScreenMessageBorder, leftPos);
        Canvas.SetTop(ScreenMessageBorder, topPos);
    }

    public void ClearScreenMessage(bool includeCursor = false)
    {
        Dispatcher.Invoke(() =>
        {
            _messageAutoHideTimer.Stop();
            _typewriterTimer.Stop();
            _activeScreenCmd = null;
            ScreenMessageBorder.BeginAnimation(OpacityProperty, null);
            ScreenMessageBorder.Visibility = Visibility.Collapsed;
            ScreenMessageText.Text = "";
            if (includeCursor) HidePilotCursor();
        });
    }

    public void MovePilotCursor(PilotCursorCommand cmd)
    {
        Dispatcher.Invoke(() =>
        {
            _circleOrbitTimer.Stop();
            _cursorAutoHideTimer.Stop();

            if (cmd.Action == "hide")
            {
                HidePilotCursor();
                return;
            }

            if (!IsVisible) Show();
            var (scaleX, scaleY) = GetDpiScale();
            double targetDipX = Math.Clamp((cmd.X * scaleX) - Left, 4, Math.Max(4, Width - 24));
            double targetDipY = Math.Clamp((cmd.Y * scaleY) - Top, 4, Math.Max(4, Height - 24));

            _cursorPinnedByPilot = true;
            bool ripple = cmd.Action is "point" or "click" or "circle";
            AnimateCursorToDip(targetDipX, targetDipY, cmd.Color, cmd.Label, cmd.SpeedMs, triggerRipple: ripple);

            if (cmd.Action == "circle")
            {
                _orbitCenterX = targetDipX;
                _orbitCenterY = targetDipY;
                _orbitStep = 0;
                _circleOrbitTimer.Start();
            }

            if (cmd.DurationMs > 0)
            {
                _cursorAutoHideTimer.Interval = TimeSpan.FromMilliseconds(cmd.DurationMs);
                _cursorAutoHideTimer.Start();
            }
        });
    }

    private void AnimateCursorToDip(double endX, double endY, string colorHex, string? label, int speedMs, bool triggerRipple)
    {
        var accent = ParseWpfColor(colorHex, "#38BDF8");
        var accentBrush = new SolidColorBrush(accent);
        GhostCursor.Fill = accentBrush;
        CursorGlow.Color = accent;
        CursorRipple.Stroke = accentBrush;
        CursorRipple.Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, accent.R, accent.G, accent.B));
        CursorTagBorder.BorderBrush = accentBrush;

        if (!string.IsNullOrWhiteSpace(label))
        {
            CursorTagText.Text = label;
            CursorTagBorder.Visibility = Visibility.Visible;
        }
        else
        {
            CursorTagBorder.Visibility = Visibility.Collapsed;
        }

        PilotCursorGroup.Visibility = Visibility.Visible;
        double startX = double.IsNaN(_cursorDipX) ? Math.Max(16, endX - 120) : _cursorDipX;
        double startY = double.IsNaN(_cursorDipY) ? Math.Max(16, endY - 80) : _cursorDipY;
        _cursorDipX = endX;
        _cursorDipY = endY;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(Math.Clamp(speedMs, 80, 1500));
        PilotCursorGroup.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(startX, endX, dur) { EasingFunction = ease });
        PilotCursorGroup.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(startY, endY, dur) { EasingFunction = ease });

        if (triggerRipple)
        {
            var rDur = TimeSpan.FromMilliseconds(560);
            CursorRippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.35, 1.75, rDur) { EasingFunction = ease });
            CursorRippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.35, 1.75, rDur) { EasingFunction = ease });
            CursorRipple.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, 0.0, rDur) { EasingFunction = ease });
        }
    }

    private void OnOrbitTick(object? sender, EventArgs e)
    {
        _orbitStep++;
        if (_orbitStep > OrbitTotalSteps)
        {
            _circleOrbitTimer.Stop();
            PilotCursorGroup.BeginAnimation(Canvas.LeftProperty, null);
            PilotCursorGroup.BeginAnimation(Canvas.TopProperty, null);
            Canvas.SetLeft(PilotCursorGroup, _orbitCenterX);
            Canvas.SetTop(PilotCursorGroup, _orbitCenterY);
            _cursorDipX = _orbitCenterX;
            _cursorDipY = _orbitCenterY;
            return;
        }

        double angle = (2.0 * Math.PI * _orbitStep) / OrbitTotalSteps;
        const double radius = 26.0;
        double x = _orbitCenterX + Math.Cos(angle) * radius;
        double y = _orbitCenterY + Math.Sin(angle) * radius;
        PilotCursorGroup.BeginAnimation(Canvas.LeftProperty, null);
        PilotCursorGroup.BeginAnimation(Canvas.TopProperty, null);
        Canvas.SetLeft(PilotCursorGroup, x);
        Canvas.SetTop(PilotCursorGroup, y);
        _cursorDipX = x;
        _cursorDipY = y;
    }

    public void HidePilotCursor()
    {
        Dispatcher.Invoke(() =>
        {
            _circleOrbitTimer.Stop();
            _cursorAutoHideTimer.Stop();
            _cursorPinnedByPilot = false;
            PilotCursorGroup.Visibility = Visibility.Collapsed;
            CursorTagBorder.Visibility = Visibility.Collapsed;
        });
    }

    public void SetScopeBorder(ScopeRect? rect)
    {
        Dispatcher.Invoke(() =>
        {
            if (rect is not { IsValid: true } r)
            {
                ScopeBorder.Visibility = Visibility.Collapsed;
                return;
            }

            if (!IsVisible) Show();
            var (scaleX, scaleY) = GetDpiScale();

            Canvas.SetLeft(ScopeBorder, (r.X * scaleX) - Left);
            Canvas.SetTop(ScopeBorder, (r.Y * scaleY) - Top);
            ScopeBorder.Width = Math.Max(32, r.Width * scaleX);
            ScopeBorder.Height = Math.Max(28, r.Height * scaleY);
            ScopeBorder.Visibility = Visibility.Visible;
        });
    }

    private void ClearIntentOnly()
    {
        _intentAutoHideTimer.Stop();
        TargetBox.Visibility = Visibility.Collapsed;
        IntentBadge.Visibility = Visibility.Collapsed;
        if (!_cursorPinnedByPilot)
        {
            PilotCursorGroup.Visibility = Visibility.Collapsed;
            CursorTagBorder.Visibility = Visibility.Collapsed;
        }
    }

    public void ClearIntent()
    {
        Dispatcher.Invoke(() =>
        {
            ClearIntentOnly();
        });
    }

    public void ClearAllVisuals()
    {
        Dispatcher.Invoke(() =>
        {
            ClearIntentOnly();
            ClearScreenMessage(includeCursor: true);
        });
    }
}
