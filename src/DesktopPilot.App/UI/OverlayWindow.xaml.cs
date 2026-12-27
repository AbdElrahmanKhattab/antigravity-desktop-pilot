using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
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

    private readonly DispatcherTimer _autoHideTimer;

    public bool CaptureExcluded { get; private set; }

    public OverlayWindow()
    {
        InitializeComponent();
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2800) };
        _autoHideTimer.Tick += (_, _) => ClearIntent();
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

    public void ShowIntent(OverlayIntent intent)
    {
        if (!IsVisible) Show();

        double scaleX = 1.0, scaleY = 1.0;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            var m = source.CompositionTarget.TransformFromDevice;
            scaleX = m.M11;
            scaleY = m.M22;
        }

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

        GhostCursor.Visibility = Visibility.Visible;
        double startX = Canvas.GetLeft(GhostCursor);
        double startY = Canvas.GetTop(GhostCursor);
        if (double.IsNaN(startX) || double.IsNaN(startY))
        {
            startX = Math.Max(0, relX - 90);
            startY = Math.Max(0, relY - 60);
        }

        double endX = relX + dipW / 2.0;
        double endY = relY + dipH / 2.0;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var animX = new DoubleAnimation(startX, endX, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
        var animY = new DoubleAnimation(startY, endY, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease };
        GhostCursor.BeginAnimation(Canvas.LeftProperty, animX);
        GhostCursor.BeginAnimation(Canvas.TopProperty, animY);

        _autoHideTimer.Stop();
        _autoHideTimer.Start();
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
            double scaleX = 1.0, scaleY = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is not null)
            {
                var m = source.CompositionTarget.TransformFromDevice;
                scaleX = m.M11;
                scaleY = m.M22;
            }

            Canvas.SetLeft(ScopeBorder, (r.X * scaleX) - Left);
            Canvas.SetTop(ScopeBorder, (r.Y * scaleY) - Top);
            ScopeBorder.Width = Math.Max(32, r.Width * scaleX);
            ScopeBorder.Height = Math.Max(28, r.Height * scaleY);
            ScopeBorder.Visibility = Visibility.Visible;
        });
    }

    public void ClearIntent()
    {
        _autoHideTimer.Stop();
        TargetBox.Visibility = Visibility.Collapsed;
        IntentBadge.Visibility = Visibility.Collapsed;
        GhostCursor.Visibility = Visibility.Collapsed;
    }
}
