using System.Windows;
using System.Windows.Controls;
using DesktopPilot.App.Native;
using DesktopPilot.Core.Privacy;

namespace DesktopPilot.App.UI;

public partial class SensitiveSetupWindow : Window
{
    private readonly TaskCompletionSource<SensitiveScope?> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IReadOnlyList<SelectableWindowInfo> _windows = Array.Empty<SelectableWindowInfo>();
    private SelectableWindowInfo? _selectedWindow;
    private ScopeRect? _selectedRect;

    public SensitiveScope? ResultScope { get; private set; }

    public SensitiveSetupWindow()
    {
        InitializeComponent();
        Closed += (_, _) => _tcs.TrySetResult(null);
        LoadWindows();
    }

    public Task<SensitiveScope?> ShowAndConfigureAsync()
    {
        Show();
        Activate();
        return _tcs.Task;
    }

    private void LoadWindows(long? preferHwnd = null)
    {
        _windows = SensitiveImageHelper.EnumerateSelectableWindows();
        WindowCombo.ItemsSource = _windows.Select(w => $"{w.Title} ({w.ProcessName})").ToList();

        if (_windows.Count == 0)
        {
            _selectedWindow = null;
            _selectedRect = null;
            UpdatePreview();
            return;
        }

        int idx = 0;
        if (preferHwnd.HasValue)
        {
            for (int i = 0; i < _windows.Count; i++)
            {
                if (_windows[i].Hwnd == preferHwnd.Value) { idx = i; break; }
            }
        }
        WindowCombo.SelectedIndex = idx;
    }

    private void WindowCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int idx = WindowCombo.SelectedIndex;
        if (idx < 0 || idx >= _windows.Count) return;
        _selectedWindow = _windows[idx];
        _selectedRect = _selectedWindow.Rect;
        UpdatePreview();
    }

    private void RefreshWindows_Click(object sender, RoutedEventArgs e) => LoadWindows(_selectedWindow?.Hwnd);

    private async void HoverPick_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        try
        {
            var picker = new RegionPickerOverlay(hoverPickMode: true);
            if (await picker.ShowAndPickAsync() && picker.PickedWindow is { } win)
            {
                LoadWindows(win.Hwnd);
                _selectedWindow = win;
                _selectedRect = win.Rect;
                UpdatePreview();
            }
        }
        finally
        {
            Show();
            Activate();
        }
    }

    private async void DrawRect_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedWindow is null)
        {
            ErrorText.Text = "Select a target window first.";
            return;
        }

        Hide();
        try
        {
            var picker = new RegionPickerOverlay(hoverPickMode: false);
            if (await picker.ShowAndPickAsync() && picker.PickedRect is { IsValid: true } rect)
            {
                _selectedRect = rect;
                ErrorText.Text = "";
                UpdatePreview();
            }
        }
        finally
        {
            Show();
            Activate();
        }
    }

    private void UseFullWindow_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedWindow is null) return;
        _selectedRect = _selectedWindow.Rect;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        if (_selectedWindow is null || _selectedRect is not { IsValid: true } r)
        {
            ScopePreviewText.Text = "No region selected yet.";
            return;
        }
        ScopePreviewText.Text = $"Window: {_selectedWindow.Title} (hwnd={_selectedWindow.Hwnd})\nRegion: X={r.X}, Y={r.Y}, W={r.Width}, H={r.Height}";
    }

    private static IReadOnlyList<string> ParseCsv(string raw) =>
        raw.Split([',', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Where(s => s.Length > 0)
           .ToList();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        ResultScope = null;
        _tcs.TrySetResult(null);
        Close();
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedWindow is null || _selectedRect is not { IsValid: true } r)
        {
            ErrorText.Text = "Please select a window and region before starting.";
            return;
        }

        ResultScope = new SensitiveScope
        {
            Hwnd = _selectedWindow.Hwnd,
            ProcessName = _selectedWindow.ProcessName,
            Rect = r,
            InitialWindowRect = _selectedWindow.Rect,
            AllowImages = AllowImagesCheck.IsChecked == true,
            RedactionOptions = new RedactionOptions
            {
                RedactPhones = ChkPhones.IsChecked == true,
                RedactEmails = ChkEmails.IsChecked == true,
                RedactUrls = ChkUrls.IsChecked == true,
                RedactCards = ChkCards.IsChecked == true,
                RedactWindowTitle = ChkTitle.IsChecked == true,
                RedactSidebar = ChkSidebar.IsChecked == true,
                RedactPrompts = ChkPrompts.IsChecked == true,
                CustomTerms = ParseCsv(CustomTermsBox.Text),
                AllowTerms = ParseCsv(AllowTermsBox.Text)
            }
        };

        _tcs.TrySetResult(ResultScope);
        Close();
    }
}
