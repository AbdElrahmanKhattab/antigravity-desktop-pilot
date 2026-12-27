using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DesktopPilot.App.Native;
using DesktopPilot.Core.Privacy;

namespace DesktopPilot.App.UI;

public partial class RegionPickerOverlay : Window
{
    private readonly bool _hoverPickMode;
    private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private System.Windows.Point _dragStartDip;
    private bool _dragging;
    private SelectableWindowInfo? _hoveredWin;

    public ScopeRect? PickedRect { get; private set; }
    public SelectableWindowInfo? PickedWindow { get; private set; }

    public RegionPickerOverlay(bool hoverPickMode)
    {
        _hoverPickMode = hoverPickMode;
        InitializeComponent();
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        Closed += (_, _) => _tcs.TrySetResult(false);

        if (_hoverPickMode)
        {
            Cursor = System.Windows.Input.Cursors.Hand;
            HintText.Text = "Hover over the target window/panel and click to lock it · Press Esc to cancel";
        }
    }

    public Task<bool> ShowAndPickAsync()
    {
        Show();
        Activate();
        return _tcs.Task;
    }

    private (double sx, double sy) GetDpiScale()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget is not null)
        {
            var m = source.CompositionTarget.TransformToDevice;
            return (m.M11, m.M22);
        }
        return (1.0, 1.0);
    }

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            PickedRect = null;
            _tcs.TrySetResult(false);
            Close();
        }
    }

    private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_hoverPickMode)
        {
            var pt = e.GetPosition(PickerCanvas);
            var (sx, sy) = GetDpiScale();
            int px = (int)Math.Round((Left + pt.X) * sx);
            int py = (int)Math.Round((Top + pt.Y) * sy);
            Hide();
            var win = SensitiveImageHelper.GetWindowAtScreenPoint(px, py) ?? _hoveredWin;
            if (win is not null)
            {
                PickedWindow = win;
                PickedRect = win.Rect;
                _tcs.TrySetResult(true);
            }
            else
            {
                _tcs.TrySetResult(false);
            }
            Close();
            return;
        }

        _dragStartDip = e.GetPosition(PickerCanvas);
        _dragging = true;
        PickerCanvas.CaptureMouse();
        SelectionRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionRect, _dragStartDip.X);
        Canvas.SetTop(SelectionRect, _dragStartDip.Y);
        SelectionRect.Width = 1;
        SelectionRect.Height = 1;
    }

    private void Canvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var cur = e.GetPosition(PickerCanvas);
        if (_hoverPickMode)
        {
            var (sx, sy) = GetDpiScale();
            int px = (int)Math.Round((Left + cur.X) * sx);
            int py = (int)Math.Round((Top + cur.Y) * sy);
            var win = SensitiveImageHelper.GetWindowAtScreenPoint(px, py);
            if (win is not null && win.Hwnd != _hoveredWin?.Hwnd)
            {
                _hoveredWin = win;
                SelectionRect.Visibility = Visibility.Visible;
                Canvas.SetLeft(SelectionRect, (win.Rect.X / sx) - Left);
                Canvas.SetTop(SelectionRect, (win.Rect.Y / sy) - Top);
                SelectionRect.Width = Math.Max(20, win.Rect.Width / sx);
                SelectionRect.Height = Math.Max(20, win.Rect.Height / sy);
                HintText.Text = $"Click to pick: {win.Title} ({win.ProcessName}) · Esc to cancel";
            }
            return;
        }

        if (!_dragging) return;
        double x = Math.Min(_dragStartDip.X, cur.X);
        double y = Math.Min(_dragStartDip.Y, cur.Y);
        double w = Math.Abs(cur.X - _dragStartDip.X);
        double h = Math.Abs(cur.Y - _dragStartDip.Y);
        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = Math.Max(1, w);
        SelectionRect.Height = Math.Max(1, h);
    }

    private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_hoverPickMode || !_dragging) return;
        _dragging = false;
        if (PickerCanvas.IsMouseCaptured) PickerCanvas.ReleaseMouseCapture();

        var cur = e.GetPosition(PickerCanvas);
        double dipX = Math.Min(_dragStartDip.X, cur.X) + Left;
        double dipY = Math.Min(_dragStartDip.Y, cur.Y) + Top;
        double dipW = Math.Abs(cur.X - _dragStartDip.X);
        double dipH = Math.Abs(cur.Y - _dragStartDip.Y);

        if (dipW < 24 || dipH < 24)
        {
            PickedRect = null;
            _tcs.TrySetResult(false);
            Close();
            return;
        }

        var (sx, sy) = GetDpiScale();
        PickedRect = new ScopeRect(
            (int)Math.Round(dipX * sx),
            (int)Math.Round(dipY * sy),
            (int)Math.Round(dipW * sx),
            (int)Math.Round(dipH * sy));
        _tcs.TrySetResult(true);
        Close();
    }
}
