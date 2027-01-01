using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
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
    private const int VK_ESCAPE = 0x1B;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    private readonly DispatcherTimer _intentAutoHideTimer;
    private readonly DispatcherTimer _messageAutoHideTimer;
    private readonly DispatcherTimer _cursorAutoHideTimer;
    private readonly DispatcherTimer _typewriterTimer;
    private readonly DispatcherTimer _circleOrbitTimer;
    private readonly DispatcherTimer _flightTimer;
    private readonly DispatcherTimer _topPillTimer;
    private readonly DispatcherTimer _escPollTimer;

    private readonly CursorTrailBuffer _trailBuffer = new(CursorTrailBuffer.DefaultMaxPoints);
    private readonly DoubleEscDetector _doubleEsc = new();
    private bool _escWasDown;

    private CursorArcFlight? _activeFlight;
    private Stopwatch? _flightSw;
    private bool _flightTriggerRipple;

    private Stopwatch? _topPillSw;
    private double _scanX = -88;

    private string _typewriterFullText = "";
    private int _typewriterIndex;
    private int _typewriterCharsPerTick = 1;
    private ScreenWriteCommand? _activeScreenCmd;
    private ScopeRect? _activeScopeRect;
    private PilotCursorCommand? _lastCursorCmd;
    private OverlayIntent? _activeIntent;
    private OverlayCursorOwner _cursorOwner = OverlayCursorOwner.None;
    private HwndSource? _hwndSource;
    private bool _displayEventsSubscribed;

    private double _cursorDipX = double.NaN;
    private double _cursorDipY = double.NaN;
    private bool _cursorPinnedByPilot;
    private string _activeCursorColorHex = "#38BDF8";

    private double _orbitCenterX;
    private double _orbitCenterY;
    private int _orbitStep;
    private const int OrbitTotalSteps = 36;

    public bool CaptureExcluded { get; private set; }
    public event Action? DoubleEscStopRequested;

    public OverlayWindow()
    {
        InitializeComponent();
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        _intentAutoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3200) };
        _intentAutoHideTimer.Tick += (_, _) => ClearIntentOnly();

        _messageAutoHideTimer = new DispatcherTimer();
        _messageAutoHideTimer.Tick += (_, _) => ClearScreenMessage();

        _cursorAutoHideTimer = new DispatcherTimer();
        _cursorAutoHideTimer.Tick += (_, _) => HidePilotCursor();

        _typewriterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        _typewriterTimer.Tick += OnTypewriterTick;

        _circleOrbitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(18) };
        _circleOrbitTimer.Tick += OnOrbitTick;

        _flightTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) }; // ~60 FPS
        _flightTimer.Tick += OnFlightTick;

        _topPillTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) }; // ~30 FPS
        _topPillTimer.Tick += OnTopPillTick;

        _escPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _escPollTimer.Tick += OnEscPollTick;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        CaptureExcluded = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        if (!_displayEventsSubscribed)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            _displayEventsSubscribed = true;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        // Defer until WPF finishes applying the DPI-change window rect and final TransformFromDevice scale.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RefreshVirtualScreenBounds);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        Dispatcher.BeginInvoke(RefreshVirtualScreenBounds);
    }

    public void RefreshVirtualScreenBounds()
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(RefreshVirtualScreenBounds);
            return;
        }

        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && vw > 0 && vh > 0)
        {
            // Apply physical virtual-screen bounds directly so live DPI scale changes never drift.
            SetWindowPos(hwnd, IntPtr.Zero, vx, vy, vw, vh, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
        else if (vw > 0 && vh > 0)
        {
            var (sx, sy) = GetDpiScale();
            Left = vx * sx;
            Top = vy * sy;
            Width = vw * sx;
            Height = vh * sy;
        }
        UpdateLayout();

        if (_activeScopeRect is { IsValid: true } scopeRect)
        {
            ApplyScopeBorder(scopeRect);
        }

        if (TopStatusPillBorder.Visibility == Visibility.Visible)
        {
            PositionTopStatusPill();
        }

        var (originX, originY) = GetWindowPhysicalOrigin();
        var (scaleX, scaleY) = GetDpiScale();
        double canvasW = ActualWidth > 0 ? ActualWidth : (vw > 0 ? vw * scaleX : Width);
        double canvasH = ActualHeight > 0 ? ActualHeight : (vh > 0 ? vh * scaleY : Height);

        // Reproject a still-visible TargetBox from _activeIntent regardless of cursor ownership.
        if (_activeIntent is { } visibleIntent && TargetBox.Visibility == Visibility.Visible)
        {
            var box = OverlayCoordinateMath.PhysicalRectToOverlayDip(
                visibleIntent.X, visibleIntent.Y, visibleIntent.Width, visibleIntent.Height,
                originX, originY, scaleX, scaleY,
                minWidth: 28, minHeight: 22);
            var accentHex = PilotOverlayTheme.AccentHex(visibleIntent.Mood);
            var accent = ParseWpfColor(accentHex, "#38BDF8");
            UpdateTargetLockBrackets(box.Width, box.Height, accent, new SolidColorBrush(accent));
            Canvas.SetLeft(TargetBox, box.X);
            Canvas.SetTop(TargetBox, box.Y);
        }

        if (_cursorOwner == OverlayCursorOwner.Pilot && _cursorPinnedByPilot && _lastCursorCmd is { } cursorCmd)
        {
            // Stop active flight/orbit animations so the next timer tick cannot overwrite the refreshed position.
            StopActiveCursorAnimations();
            var dipPt = OverlayCoordinateMath.PhysicalPointToOverlayDip(cursorCmd.X, cursorCmd.Y, originX, originY, scaleX, scaleY);
            var clamped = OverlayCoordinateMath.ClampToCanvas(dipPt.X, dipPt.Y, 20, 20, canvasW, canvasH, margin: 4);
            _cursorDipX = clamped.X;
            _cursorDipY = clamped.Y;
            Canvas.SetLeft(PilotCursorGroup, clamped.X);
            Canvas.SetTop(PilotCursorGroup, clamped.Y);
        }
        else if (_cursorOwner == OverlayCursorOwner.Intent && _activeIntent is { } intent)
        {
            StopActiveCursorAnimations();
            var box = OverlayCoordinateMath.PhysicalRectToOverlayDip(
                intent.X, intent.Y, intent.Width, intent.Height,
                originX, originY, scaleX, scaleY,
                minWidth: 28, minHeight: 22);

            if (PilotCursorGroup.Visibility == Visibility.Visible)
            {
                double endX = box.X + box.Width / 2.0;
                double endY = box.Y + box.Height / 2.0;
                _cursorDipX = endX;
                _cursorDipY = endY;
                Canvas.SetLeft(PilotCursorGroup, endX);
                Canvas.SetTop(PilotCursorGroup, endY);
            }
        }
        else if (_cursorOwner == OverlayCursorOwner.None && PilotCursorGroup.Visibility == Visibility.Visible)
        {
            // Reproject the default thinking cursor shown by ShowCursorThinking onto the updated primary WorkArea.
            StopActiveCursorAnimations();
            var primaryWa = GetMonitorWorkAreaInOverlayDip(0, 0, originX, originY, scaleX, scaleY);
            _cursorDipX = primaryWa.X + primaryWa.Width * 0.52;
            _cursorDipY = primaryWa.Y + primaryWa.Height * 0.34;
            Canvas.SetLeft(PilotCursorGroup, _cursorDipX);
            Canvas.SetTop(PilotCursorGroup, _cursorDipY);
        }

        if (_activeScreenCmd is not null && ScreenMessageBorder.Visibility == Visibility.Visible)
        {
            PositionScreenMessage(_activeScreenCmd);
        }
    }

    private void StopActiveCursorAnimations()
    {
        _flightTimer.Stop();
        _activeFlight = null;
        _flightSw = null;
        _circleOrbitTimer.Stop();
        _trailBuffer.Clear();
        CursorTrailCanvas.Children.Clear();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_displayEventsSubscribed)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _displayEventsSubscribed = false;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;

        _intentAutoHideTimer.Stop();
        _messageAutoHideTimer.Stop();
        _cursorAutoHideTimer.Stop();
        _typewriterTimer.Stop();
        _circleOrbitTimer.Stop();
        _flightTimer.Stop();
        _topPillTimer.Stop();
        _escPollTimer.Stop();
        base.OnClosed(e);
    }

    private (int OriginX, int OriginY) GetWindowPhysicalOrigin()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var rect))
            return (rect.Left, rect.Top);
        return (GetSystemMetrics(SM_XVIRTUALSCREEN), GetSystemMetrics(SM_YVIRTUALSCREEN));
    }

    private OverlayDipRect GetMonitorWorkAreaInOverlayDip(int? refPhysX, int? refPhysY, int windowPhysOriginX, int windowPhysOriginY, double scaleX, double scaleY)
    {
        if (refPhysX.HasValue && refPhysY.HasValue)
        {
            var pt = new POINT { X = refPhysX.Value, Y = refPhysY.Value };
            var hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(hMon, ref mi))
                {
                    return OverlayCoordinateMath.PhysicalRectToOverlayDip(
                        mi.rcWork.Left,
                        mi.rcWork.Top,
                        mi.rcWork.Right - mi.rcWork.Left,
                        mi.rcWork.Bottom - mi.rcWork.Top,
                        windowPhysOriginX,
                        windowPhysOriginY,
                        scaleX,
                        scaleY);
                }
            }
        }

        var wa = SystemParameters.WorkArea;
        return new OverlayDipRect(wa.Left - Left, wa.Top - Top, wa.Width, wa.Height);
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

    public void MarkSyntheticEscSent() => _doubleEsc.MarkSyntheticEscSent(DateTimeOffset.UtcNow);

    public void SetDoubleEscWatch(bool active)
    {
        Dispatcher.Invoke(() =>
        {
            _doubleEsc.Reset();
            _escWasDown = false;
            if (active) _escPollTimer.Start();
            else _escPollTimer.Stop();
        });
    }

    private void OnEscPollTick(object? sender, EventArgs e)
    {
        bool isDown = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;
        if (isDown && !_escWasDown)
        {
            if (_doubleEsc.RecordEscPress(DateTimeOffset.UtcNow))
            {
                DoubleEscStopRequested?.Invoke();
            }
        }
        _escWasDown = isDown;
    }

    public void ShowTopStatus(string statusText, CursorMood mood, int stepNumber = 0, bool showEscHint = true)
    {
        Dispatcher.Invoke(() =>
        {
            if (!IsVisible) Show();
            var accentHex = PilotOverlayTheme.AccentHex(mood);
            var accent = ParseWpfColor(accentHex, "#38BDF8");
            var brush = new SolidColorBrush(accent);

            TopStatusPillBorder.BorderBrush = brush;
            TopPillShadow.Color = accent;
            TopPillReticle.Stroke = brush;
            TopPillDot.Fill = brush;
            TopPillStepText.Foreground = brush;
            TopPillScanStop.Color = accent;

            TopPillStepText.Text = stepNumber > 0 ? $"{stepNumber:D2}" : "";
            TopPillStepText.Visibility = stepNumber > 0 ? Visibility.Visible : Visibility.Collapsed;
            TopPillStatusText.Text = statusText;
            TopPillEscBadge.Visibility = showEscHint ? Visibility.Visible : Visibility.Collapsed;

            PositionTopStatusPill();

            if (TopStatusPillBorder.Visibility != Visibility.Visible)
            {
                TopStatusPillBorder.Visibility = Visibility.Visible;
                _topPillSw = Stopwatch.StartNew();
                _scanX = -88;
                _topPillTimer.Start();
            }
        });
    }

    public void HideTopStatus()
    {
        Dispatcher.Invoke(() =>
        {
            _topPillTimer.Stop();
            _topPillSw = null;
            TopStatusPillBorder.Visibility = Visibility.Collapsed;
        });
    }

    private void PositionTopStatusPill()
    {
        var (originX, originY) = GetWindowPhysicalOrigin();
        var (scaleX, scaleY) = GetDpiScale();
        var wa = GetMonitorWorkAreaInOverlayDip(0, 0, originX, originY, scaleX, scaleY);
        double leftPos = wa.X + (wa.Width - TopStatusPillBorder.Width) / 2.0;
        double topPos = wa.Y + 14;
        Canvas.SetLeft(TopStatusPillBorder, Math.Max(8, leftPos));
        Canvas.SetTop(TopStatusPillBorder, Math.Max(8, topPos));
    }

    private void OnTopPillTick(object? sender, EventArgs e)
    {
        TopPillReticleRotate.Angle = (TopPillReticleRotate.Angle + 4.5) % 360.0;
        _scanX += 7.5;
        if (_scanX > TopStatusPillBorder.Width + 20) _scanX = -88;
        Canvas.SetLeft(TopPillScanBar, _scanX);

        if (_topPillSw is not null)
        {
            TopPillTimerText.Text = $"{_topPillSw.Elapsed.TotalSeconds:0.0}s";
        }
    }

    public void ShowCursorThinking(string message = "looking / reading screen", CursorMood mood = CursorMood.Thinking)
    {
        Dispatcher.Invoke(() =>
        {
            if (!IsVisible) Show();
            var accentHex = PilotOverlayTheme.AccentHex(mood);
            var shape = CursorMorphResolver.Resolve(controlType: null, verb: null, mood);
            ApplyCursorAppearance(accentHex, shape, showThinkingRing: true);
            SetCommentaryChip(0, mood == CursorMood.Vision ? "vision" : "", message, accentHex, showCaret: false);

            if (double.IsNaN(_cursorDipX) || double.IsNaN(_cursorDipY))
            {
                var (originX, originY) = GetWindowPhysicalOrigin();
                var (scaleX, scaleY) = GetDpiScale();
                var wa = GetMonitorWorkAreaInOverlayDip(0, 0, originX, originY, scaleX, scaleY);
                _cursorDipX = wa.X + wa.Width * 0.52;
                _cursorDipY = wa.Y + wa.Height * 0.34;
                Canvas.SetLeft(PilotCursorGroup, _cursorDipX);
                Canvas.SetTop(PilotCursorGroup, _cursorDipY);
            }

            PilotCursorGroup.Visibility = Visibility.Visible;
            ShowTopStatus(message, mood, stepNumber: 0, showEscHint: true);
        });
    }

    public void TriggerCursorErrorShake()
    {
        Dispatcher.Invoke(() =>
        {
            if (PilotCursorGroup.Visibility != Visibility.Visible) return;
            var anim = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(320) };
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(-8, KeyTime.FromPercent(0.15)));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(8, KeyTime.FromPercent(0.35)));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(-6, KeyTime.FromPercent(0.55)));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(5, KeyTime.FromPercent(0.75)));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1.0)));
            CursorShakeTransform.BeginAnimation(TranslateTransform.XProperty, anim);
        });
    }

    public void ShowIntent(OverlayIntent intent)
    {
        if (!IsVisible) Show();
        // Intent takes ownership of the cursor; invalidate any superseded pilot_cursor target.
        _activeIntent = intent;
        _cursorOwner = OverlayCursorOwner.Intent;
        _cursorPinnedByPilot = false;
        _lastCursorCmd = null;

        var (originX, originY) = GetWindowPhysicalOrigin();
        var (scaleX, scaleY) = GetDpiScale();
        var box = OverlayCoordinateMath.PhysicalRectToOverlayDip(
            intent.X, intent.Y, intent.Width, intent.Height,
            originX, originY, scaleX, scaleY,
            minWidth: 28, minHeight: 22);

        var relX = box.X;
        var relY = box.Y;
        var dipW = box.Width;
        var dipH = box.Height;

        var accentHex = PilotOverlayTheme.AccentHex(intent.Mood);
        var accent = ParseWpfColor(accentHex, "#38BDF8");
        var accentBrush = new SolidColorBrush(accent);

        UpdateTargetLockBrackets(dipW, dipH, accent, accentBrush);
        Canvas.SetLeft(TargetBox, relX);
        Canvas.SetTop(TargetBox, relY);
        TargetBox.Visibility = Visibility.Visible;

        var lockEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        TargetLockScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.35, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = lockEase });
        TargetLockScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.35, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = lockEase });

        var shape = CursorMorphResolver.Resolve(intent.ControlType, intent.Verb, intent.Mood);
        bool isTyping = !string.IsNullOrWhiteSpace(intent.LiveTypedText) ||
                        string.Equals(intent.Verb, "type", StringComparison.OrdinalIgnoreCase);

        double endX = relX + dipW / 2.0;
        double endY = relY + dipH / 2.0;

        ApplyCursorAppearance(accentHex, shape, showThinkingRing: intent.Mood is CursorMood.Thinking or CursorMood.Vision);
        SetCommentaryChip(intent.StepNumber, intent.Verb, intent.Label, accentHex, showCaret: isTyping);
        StartArcFlight(endX, endY, speedOverrideMs: null, triggerRipple: true);

        string pillText = string.IsNullOrWhiteSpace(intent.Verb)
            ? intent.Label
            : $"{intent.Verb} \"{intent.Label}\"";
        ShowTopStatus(pillText, intent.Mood, intent.StepNumber, showEscHint: true);

        _intentAutoHideTimer.Stop();
        _intentAutoHideTimer.Start();
    }

    /// <summary>
    /// Lightweight per-step snap + click ripple for pace="burst" mouse sequences
    /// without queuing 200ms arc-flight animations that would trail behind 20ms clicks.
    /// </summary>
    public void ShowBurstStepPulse(MouseBurstPulse pulse)
    {
        if (!IsVisible) Show();
        StopActiveCursorAnimations();

        var (originX, originY) = GetWindowPhysicalOrigin();
        var (scaleX, scaleY) = GetDpiScale();
        var box = OverlayCoordinateMath.PhysicalRectToOverlayDip(
            pulse.ScreenX - 18, pulse.ScreenY - 18, 36, 36,
            originX, originY, scaleX, scaleY,
            minWidth: 28, minHeight: 22);

        var accentHex = PilotOverlayTheme.AccentHex(CursorMood.Acting);
        var accent = ParseWpfColor(accentHex, "#38BDF8");
        var accentBrush = new SolidColorBrush(accent);

        UpdateTargetLockBrackets(box.Width, box.Height, accent, accentBrush);
        Canvas.SetLeft(TargetBox, box.X);
        Canvas.SetTop(TargetBox, box.Y);
        TargetBox.Visibility = Visibility.Visible;

        double centerX = box.X + box.Width / 2.0;
        double centerY = box.Y + box.Height / 2.0;
        _cursorDipX = centerX;
        _cursorDipY = centerY;

        ApplyCursorAppearance(accentHex, CursorShape.Arrow, showThinkingRing: false);
        SetCommentaryChip(pulse.StepIndex, pulse.Verb, $"burst {pulse.StepIndex}/{pulse.TotalSteps}", accentHex, showCaret: false);

        Canvas.SetLeft(PilotCursorGroup, centerX);
        Canvas.SetTop(PilotCursorGroup, centerY);
        PilotCursorGroup.Visibility = Visibility.Visible;

        TriggerClickRipple();

        _intentAutoHideTimer.Stop();
        _intentAutoHideTimer.Start();
    }

    private void UpdateTargetLockBrackets(double w, double h, System.Windows.Media.Color accent, SolidColorBrush brush)
    {
        TargetBox.Width = w;
        TargetBox.Height = h;
        TargetBoxFill.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, accent.R, accent.G, accent.B));
        TargetBoxGlow.Color = accent;

        double len = Math.Clamp(Math.Min(w, h) * 0.28, 8, 22);

        BracketTL.Stroke = brush;
        BracketTR.Stroke = brush;
        BracketBL.Stroke = brush;
        BracketBR.Stroke = brush;

        BracketTL.Data = Geometry.Parse($"M 0,{len:F1} L 0,0 L {len:F1},0");
        BracketTR.Data = Geometry.Parse($"M {w - len:F1},0 L {w:F1},0 L {w:F1},{len:F1}");
        BracketBL.Data = Geometry.Parse($"M 0,{h - len:F1} L 0,{h:F1} L {len:F1},{h:F1}");
        BracketBR.Data = Geometry.Parse($"M {w - len:F1},{h:F1} L {w:F1},{h:F1} L {w:F1},{h - len:F1}");
    }

    private void ApplyCursorAppearance(string colorHex, CursorShape shape, bool showThinkingRing)
    {
        _activeCursorColorHex = colorHex;
        var accent = ParseWpfColor(colorHex, "#38BDF8");
        var brush = new SolidColorBrush(accent);

        GhostCursor.Fill = brush;
        CursorGlow.Color = accent;
        IBeamCursor.Stroke = brush;
        HandCursor.Fill = brush;
        EyeOutline.Stroke = brush;
        EyePupil.Fill = brush;
        ThinkingGlyph.Fill = brush;
        CursorRipple.Stroke = brush;
        CursorRipple.Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, accent.R, accent.G, accent.B));
        ThinkingRing.Stroke = brush;

        GhostCursor.Visibility = shape == CursorShape.Arrow ? Visibility.Visible : Visibility.Collapsed;
        IBeamCursor.Visibility = shape == CursorShape.IBeam ? Visibility.Visible : Visibility.Collapsed;
        HandCursor.Visibility = shape == CursorShape.Hand ? Visibility.Visible : Visibility.Collapsed;
        EyeCursor.Visibility = shape == CursorShape.Eye ? Visibility.Visible : Visibility.Collapsed;
        ThinkingCursor.Visibility = shape == CursorShape.Thinking ? Visibility.Visible : Visibility.Collapsed;

        if (showThinkingRing)
        {
            ThinkingRing.Visibility = Visibility.Visible;
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(1400))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            ThinkingRingRotate.BeginAnimation(RotateTransform.AngleProperty, spin);
        }
        else
        {
            ThinkingRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            ThinkingRing.Visibility = Visibility.Collapsed;
        }
    }

    private void SetCommentaryChip(int stepNumber, string verb, string? text, string accentHex, bool showCaret)
    {
        var accent = ParseWpfColor(accentHex, "#38BDF8");
        var brush = new SolidColorBrush(accent);
        CursorChipAccentBar.Background = brush;
        CursorVerbText.Foreground = brush;

        if (stepNumber > 0)
        {
            CursorStepText.Text = $"{stepNumber:D2}";
            CursorStepText.Visibility = Visibility.Visible;
        }
        else
        {
            CursorStepText.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(verb))
        {
            CursorVerbText.Text = verb;
            CursorVerbText.Visibility = Visibility.Visible;
        }
        else
        {
            CursorVerbText.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(text) || !string.IsNullOrWhiteSpace(verb))
        {
            var body = text ?? "";
            CursorTagText.Text = showCaret ? $"{body}▌" : body;
            CursorTagBorder.Visibility = Visibility.Visible;
        }
        else
        {
            CursorTagBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void StartArcFlight(double endX, double endY, int? speedOverrideMs, bool triggerRipple)
    {
        _flightTimer.Stop();
        PilotCursorGroup.BeginAnimation(Canvas.LeftProperty, null);
        PilotCursorGroup.BeginAnimation(Canvas.TopProperty, null);
        PilotCursorGroup.Visibility = Visibility.Visible;

        double startX = double.IsNaN(_cursorDipX) ? Math.Max(16, endX - 130) : _cursorDipX;
        double startY = double.IsNaN(_cursorDipY) ? Math.Max(16, endY - 85) : _cursorDipY;

        _trailBuffer.Clear();
        CursorTrailCanvas.Children.Clear();
        _activeFlight = new CursorArcFlight(new CursorPoint(startX, startY), new CursorPoint(endX, endY), speedOverrideMs);
        _flightSw = Stopwatch.StartNew();
        _flightTriggerRipple = triggerRipple;
        _flightTimer.Start();
    }

    private void OnFlightTick(object? sender, EventArgs e)
    {
        if (_activeFlight is null || _flightSw is null)
        {
            _flightTimer.Stop();
            return;
        }

        double progress = _flightSw.Elapsed.TotalMilliseconds / Math.Max(1, _activeFlight.DurationMs);
        var pt = _activeFlight.Sample(progress);
        _cursorDipX = pt.X;
        _cursorDipY = pt.Y;

        Canvas.SetLeft(PilotCursorGroup, pt.X);
        Canvas.SetTop(PilotCursorGroup, pt.Y);

        _trailBuffer.Add(pt);
        RenderCursorTrail();

        if (progress >= 1.0)
        {
            _flightTimer.Stop();
            CursorTrailCanvas.Children.Clear();
            _trailBuffer.Clear();
            if (_flightTriggerRipple)
                TriggerClickRipple();
        }
    }

    private void RenderCursorTrail()
    {
        CursorTrailCanvas.Children.Clear();
        var pts = _trailBuffer.Snapshot();
        if (pts.Count < 2) return;

        var accent = ParseWpfColor(_activeCursorColorHex, "#38BDF8");
        for (int i = 0; i < pts.Count - 1; i++)
        {
            double frac = (double)(i + 1) / pts.Count;
            double diameter = 2.5 + frac * 4.5;
            byte alpha = (byte)Math.Clamp((int)(frac * 150), 12, 160);

            var dot = new Ellipse
            {
                Width = diameter,
                Height = diameter,
                Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, accent.R, accent.G, accent.B))
            };
            Canvas.SetLeft(dot, pts[i].X - diameter / 2.0);
            Canvas.SetTop(dot, pts[i].Y - diameter / 2.0);
            CursorTrailCanvas.Children.Add(dot);
        }
    }

    private void TriggerClickRipple()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var rDur = TimeSpan.FromMilliseconds(450);
        CursorRippleScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.35, 1.85, rDur) { EasingFunction = ease });
        CursorRippleScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.35, 1.85, rDur) { EasingFunction = ease });
        CursorRipple.BeginAnimation(OpacityProperty, new DoubleAnimation(0.95, 0.0, rDur) { EasingFunction = ease });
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

            // Reset explicit geometry so switching between circle/square and rectangle/pill never retains stale dimensions
            ScreenMessageBorder.Width = double.NaN;
            ScreenMessageBorder.Height = double.NaN;
            ScreenMessageBorder.MinWidth = 0;
            ScreenMessageBorder.MinHeight = 0;
            ScreenMessageBorder.VerticalAlignment = VerticalAlignment.Top;
            ScreenMessageText.VerticalAlignment = VerticalAlignment.Center;

            bool isMultiLine = cmd.Text.Contains('\n') || cmd.Text.Length > 52 || !string.IsNullOrWhiteSpace(cmd.Title);
            if (cmd.Style == "minimal")
            {
                ScreenMessageBorder.CornerRadius = new CornerRadius(10);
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
            else if (cmd.Style == "rectangle")
            {
                ScreenMessageBorder.CornerRadius = new CornerRadius(8);
                ScreenMessageBorder.Padding = new Thickness(20, 14, 20, 14);
                ScreenMessageBorder.MaxWidth = 520;
                ScreenMessageText.TextAlignment = isArabic ? TextAlignment.Right : TextAlignment.Left;
                ScreenMessageText.Effect = null;
            }
            else if (cmd.Style == "square")
            {
                double side = Math.Clamp(160 + cmd.Text.Length * 1.15, 200, 340);
                ScreenMessageBorder.Width = side;
                ScreenMessageBorder.Height = side;
                ScreenMessageBorder.MaxWidth = side;
                ScreenMessageBorder.CornerRadius = new CornerRadius(8);
                ScreenMessageBorder.Padding = new Thickness(18, 16, 18, 16);
                ScreenMessageText.TextAlignment = TextAlignment.Center;
                ScreenMessageText.Effect = null;
            }
            else if (cmd.Style == "circle")
            {
                double diameter = Math.Clamp(170 + cmd.Text.Length * 1.25, 200, 340);
                ScreenMessageBorder.Width = diameter;
                ScreenMessageBorder.Height = diameter;
                ScreenMessageBorder.MaxWidth = diameter;
                ScreenMessageBorder.CornerRadius = new CornerRadius(diameter / 2.0);
                ScreenMessageBorder.Padding = new Thickness(24, 20, 24, 20);
                ScreenMessageText.TextAlignment = TextAlignment.Center;
                ScreenMessageText.Effect = null;
            }
            else if (cmd.Style == "card")
            {
                ScreenMessageBorder.CornerRadius = new CornerRadius(20);
                ScreenMessageBorder.Padding = new Thickness(24, 18, 24, 18);
                ScreenMessageBorder.MaxWidth = 760;
                ScreenMessageText.TextAlignment = isArabic ? TextAlignment.Right : TextAlignment.Left;
                ScreenMessageText.Effect = null;
            }
            else if (cmd.Style == "subtitle")
            {
                ScreenMessageBorder.CornerRadius = new CornerRadius(16);
                ScreenMessageBorder.Padding = new Thickness(30, 12, 30, 12);
                ScreenMessageBorder.MaxWidth = 1020;
                ScreenMessageText.TextAlignment = TextAlignment.Center;
                ScreenMessageText.Effect = null;
            }
            else
            {
                double padH = Math.Clamp(cmd.FontSize * 1.05, 22, 54);
                double padV = Math.Clamp(cmd.FontSize * 0.40, 10, 24);
                ScreenMessageBorder.CornerRadius = new CornerRadius(isMultiLine ? 28 : 999);
                ScreenMessageBorder.Padding = new Thickness(padH, padV, padH, padV);
                ScreenMessageBorder.MaxWidth = 1020;
                ScreenMessageText.TextAlignment = TextAlignment.Center;
                ScreenMessageText.Effect = null;
            }

            ScreenMessageText.Text = cmd.Text;
            ScreenMessageBorder.Visibility = Visibility.Visible;
            ScreenMessageBorder.Opacity = 0;
            UpdateLayout();
            PositionScreenMessage(cmd);

            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ScreenMessageBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
            ScreenMessageScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
            ScreenMessageScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.94, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });

            if (cmd.Typewriter && cmd.Text.Length > 1)
            {
                _typewriterFullText = cmd.Text;
                _typewriterIndex = 0;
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
        var (originX, originY) = GetWindowPhysicalOrigin();
        var (scaleX, scaleY) = GetDpiScale();

        int? refPhysX = cmd.X ?? _lastCursorCmd?.X;
        int? refPhysY = cmd.Y ?? _lastCursorCmd?.Y;
        var wa = GetMonitorWorkAreaInOverlayDip(refPhysX, refPhysY, originX, originY, scaleX, scaleY);
        double waLeft = wa.X;
        double waTop = wa.Y;
        double waW = wa.Width;
        double waH = wa.Height;

        double w = ScreenMessageBorder.ActualWidth > 0 ? ScreenMessageBorder.ActualWidth : 360;
        double h = ScreenMessageBorder.ActualHeight > 0 ? ScreenMessageBorder.ActualHeight : 88;
        const double margin = 36;

        double leftPos;
        double topPos;

        if (cmd.X.HasValue && cmd.Y.HasValue)
        {
            var pt = OverlayCoordinateMath.PhysicalPointToOverlayDip(cmd.X.Value, cmd.Y.Value, originX, originY, scaleX, scaleY);
            leftPos = pt.X - (w / 2.0);
            topPos = pt.Y - (h / 2.0);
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
                _ => (waLeft + (waW - w) / 2.0, waTop + Math.Max(110, waH * 0.24))
            };
        }

        var clamped = OverlayCoordinateMath.ClampToCanvas(leftPos, topPos, w, h, Width, Height, margin: 12);
        Canvas.SetLeft(ScreenMessageBorder, clamped.X);
        Canvas.SetTop(ScreenMessageBorder, clamped.Y);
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
            var (originX, originY) = GetWindowPhysicalOrigin();
            var (scaleX, scaleY) = GetDpiScale();
            var dipPt = OverlayCoordinateMath.PhysicalPointToOverlayDip(cmd.X, cmd.Y, originX, originY, scaleX, scaleY);
            var clamped = OverlayCoordinateMath.ClampToCanvas(dipPt.X, dipPt.Y, 20, 20, Width, Height, margin: 4);
            double targetDipX = clamped.X;
            double targetDipY = clamped.Y;

            // Keep _activeIntent intact so a still-visible TargetBox still repositions on display changes.
            _cursorOwner = OverlayCursorOwner.Pilot;
            _lastCursorCmd = cmd;
            _cursorPinnedByPilot = true;
            bool ripple = cmd.Action is "point" or "click" or "circle";
            ApplyCursorAppearance(cmd.Color, CursorShape.Arrow, showThinkingRing: false);
            SetCommentaryChip(0, "", cmd.Label, cmd.Color, showCaret: false);
            StartArcFlight(targetDipX, targetDipY, speedOverrideMs: cmd.SpeedMs, triggerRipple: ripple);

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

    private void OnOrbitTick(object? sender, EventArgs e)
    {
        _orbitStep++;
        if (_orbitStep > OrbitTotalSteps)
        {
            _circleOrbitTimer.Stop();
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
        Canvas.SetLeft(PilotCursorGroup, x);
        Canvas.SetTop(PilotCursorGroup, y);
        _cursorDipX = x;
        _cursorDipY = y;
    }

    public void HidePilotCursor()
    {
        Dispatcher.Invoke(() =>
        {
            _flightTimer.Stop();
            _circleOrbitTimer.Stop();
            _cursorAutoHideTimer.Stop();
            _cursorPinnedByPilot = false;
            _lastCursorCmd = null;
            if (_cursorOwner == OverlayCursorOwner.Pilot)
                _cursorOwner = OverlayCursorOwner.None;
            _trailBuffer.Clear();
            CursorTrailCanvas.Children.Clear();
            ThinkingRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            ThinkingRing.Visibility = Visibility.Collapsed;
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
                _activeScopeRect = null;
                ScopeBorder.Visibility = Visibility.Collapsed;
                return;
            }

            _activeScopeRect = r;
            if (!IsVisible) Show();
            ApplyScopeBorder(r);
        });
    }

    private void ApplyScopeBorder(ScopeRect r)
    {
        var (originX, originY) = GetWindowPhysicalOrigin();
        var (scaleX, scaleY) = GetDpiScale();
        var dipRect = OverlayCoordinateMath.PhysicalRectToOverlayDip(
            r.X, r.Y, r.Width, r.Height,
            originX, originY, scaleX, scaleY,
            minWidth: 32, minHeight: 28);

        Canvas.SetLeft(ScopeBorder, dipRect.X);
        Canvas.SetTop(ScopeBorder, dipRect.Y);
        ScopeBorder.Width = dipRect.Width;
        ScopeBorder.Height = dipRect.Height;
        ScopeBorder.Visibility = Visibility.Visible;
    }

    private void ClearIntentOnly()
    {
        _intentAutoHideTimer.Stop();
        _activeIntent = null;
        TargetBox.Visibility = Visibility.Collapsed;
        IntentBadge.Visibility = Visibility.Collapsed;
        if (_cursorOwner == OverlayCursorOwner.Intent)
            _cursorOwner = OverlayCursorOwner.None;
        if (!_cursorPinnedByPilot)
        {
            _flightTimer.Stop();
            _trailBuffer.Clear();
            CursorTrailCanvas.Children.Clear();
            ThinkingRingRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            ThinkingRing.Visibility = Visibility.Collapsed;
            PilotCursorGroup.Visibility = Visibility.Collapsed;
            CursorTagBorder.Visibility = Visibility.Collapsed;
        }
    }

    public void ClearIntent()
    {
        Dispatcher.Invoke(ClearIntentOnly);
    }

    public void ClearAllVisuals()
    {
        Dispatcher.Invoke(() =>
        {
            SetDoubleEscWatch(false);
            HideTopStatus();
            ClearIntentOnly();
            ClearScreenMessage(includeCursor: true);
        });
    }
}
