using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DesktopPilot.Installer;

public partial class InstallerWindow : Window
{
    private CancellationTokenSource? _installCts;
    private bool _isInstalling;
    private bool _openedAgySiteOnce;
    private string _installedDir = InstallerEngine.DefaultInstallDir;

    public InstallerWindow()
    {
        InitializeComponent();
        InstallDirBox.Text = InstallerEngine.DefaultInstallDir;
        AutoUpdateCheck.IsChecked = InstallerEngine.ReadExistingAutoUpdatePreference(defaultValue: true);
        StartupShortcutCheck.IsChecked = InstallerEngine.IsStartupShortcutPresent();

        var ver = typeof(InstallerWindow).Assembly.GetName().Version;
        if (ver is not null)
        {
            VersionSubtitle.Text = $"Windows UIA-First AI Companion · Setup v{ver.Major}.{ver.Minor}.{ver.Build}";
        }

        Loaded += (_, _) => CheckAntigravityStatus(autoOpenIfMissing: true);
    }

    private void CheckAntigravityStatus(bool autoOpenIfMissing)
    {
        var agyPath = InstallerEngine.FindAgyPath();
        if (!string.IsNullOrWhiteSpace(agyPath))
        {
            AgyCard.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#0D211B"));
            AgyCard.BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#10B981"));
            AgyStatusTitle.Text = "✓ Google Antigravity CLI Detected";
            AgyStatusTitle.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#6EE7B7"));
            AgyStatusDetail.Text = agyPath;
            DownloadAgyBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            AgyCard.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#261B0A"));
            AgyCard.BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F59E0B"));
            AgyStatusTitle.Text = "⚠ Google Antigravity CLI Not Found";
            AgyStatusTitle.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#FDE68A"));
            AgyStatusDetail.Text = "Antigravity Desktop Pilot uses your Google Antigravity login (zero API keys). Please download & sign in to Antigravity — the download website has been opened for you.";
            DownloadAgyBtn.Visibility = Visibility.Visible;

            if (autoOpenIfMissing && !_openedAgySiteOnce)
            {
                _openedAgySiteOnce = true;
                OpenAntigravityWebsite();
            }
        }
    }

    private static void OpenAntigravityWebsite()
    {
        try
        {
            Process.Start(new ProcessStartInfo(InstallerEngine.AntigravityDownloadUrl) { UseShellExecute = true });
        }
        catch { }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            _installCts?.Cancel();
            return;
        }
        Close();
    }

    private void DownloadAgyBtn_Click(object sender, RoutedEventArgs e) => OpenAntigravityWebsite();

    private void RecheckAgyBtn_Click(object sender, RoutedEventArgs e) => CheckAntigravityStatus(autoOpenIfMissing: false);

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select Antigravity Desktop Pilot installation folder",
            SelectedPath = Directory.Exists(InstallDirBox.Text) ? InstallDirBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            var chosen = dialog.SelectedPath;
            if (!chosen.EndsWith("AntigravityDesktopPilot", StringComparison.OrdinalIgnoreCase))
                chosen = Path.Combine(chosen, "AntigravityDesktopPilot");
            InstallDirBox.Text = chosen;
        }
    }

    private async void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        ErrorPanel.Visibility = Visibility.Collapsed;

        var targetDir = InstallDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            ShowError("Please select a valid installation folder.");
            return;
        }

        _installedDir = targetDir;
        var opts = new InstallOptions(
            InstallDirectory: targetDir,
            DownloadWhisperVoice: WhisperCheck.IsChecked == true,
            CreateDesktopShortcut: DesktopShortcutCheck.IsChecked == true,
            CreateStartMenuShortcut: StartMenuShortcutCheck.IsChecked == true,
            LaunchAfterInstall: LaunchAfterCheck.IsChecked == true,
            EnableAutoUpdateCheck: AutoUpdateCheck.IsChecked == true,
            StartWithWindows: StartupShortcutCheck.IsChecked == true);

        _isInstalling = true;
        _installCts = new CancellationTokenSource();
        ConfigPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        InstallBtn.IsEnabled = false;
        RecheckAgyBtn.IsEnabled = false;
        CancelBtn.Content = "Cancel Install";

        var progress = new Progress<InstallProgress>(p =>
        {
            InstallProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            ProgressPercentText.Text = $"{p.Percent:0}%";
            ProgressStatusText.Text = p.Status;
            ProgressDetailText.Text = p.Detail;
        });

        try
        {
            await InstallerEngine.RunInstallAsync(opts, progress, _installCts.Token);

            ProgressPanel.Visibility = Visibility.Collapsed;
            FinishPanel.Visibility = Visibility.Visible;
            InstallBtn.Visibility = Visibility.Collapsed;
            CancelBtn.Visibility = Visibility.Collapsed;
            OpenFolderBtn.Visibility = Visibility.Visible;
            FinishBtn.Visibility = Visibility.Visible;

            bool hasAgy = !string.IsNullOrWhiteSpace(InstallerEngine.FindAgyPath());
            FinishSummaryText.Text =
                $"Installed to: {targetDir}\n" +
                $"Voice Model: {(opts.DownloadWhisperVoice ? "Installed (Offline Arabic + English)" : "Skipped (re-run Setup anytime to add)")}\n" +
                $"Auto-Update Check: {(opts.EnableAutoUpdateCheck ? "Enabled on launch (GitHub Releases, read-only)" : "Disabled")}\n" +
                $"Start with Windows: {(opts.StartWithWindows ? "Enabled (per-user Startup shortcut)" : "Disabled")}\n" +
                (hasAgy
                    ? "Google Antigravity CLI is ready."
                    : "Reminder: Finish installing & signing in to Google Antigravity before launching Desktop Pilot.");
            FinishBtn.Content = (opts.LaunchAfterInstall && hasAgy) ? "Launch & Finish" : "Finish";
        }
        catch (OperationCanceledException)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            ConfigPanel.Visibility = Visibility.Visible;
            InstallBtn.IsEnabled = true;
            RecheckAgyBtn.IsEnabled = true;
            CancelBtn.Content = "Cancel";
            ShowError("Installation was cancelled.");
        }
        catch (Exception ex)
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            ConfigPanel.Visibility = Visibility.Visible;
            InstallBtn.IsEnabled = true;
            RecheckAgyBtn.IsEnabled = true;
            CancelBtn.Content = "Cancel";
            ShowError($"Installation failed: {ex.Message}");
        }
        finally
        {
            _isInstalling = false;
            _installCts?.Dispose();
            _installCts = null;
        }
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
            _installCts?.Cancel();
        else
            Close();
    }

    private void OpenFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Directory.Exists(_installedDir))
                Process.Start(new ProcessStartInfo("explorer.exe", _installedDir) { UseShellExecute = true });
        }
        catch { }
    }

    private void FinishBtn_Click(object sender, RoutedEventArgs e)
    {
        bool hasAgy = !string.IsNullOrWhiteSpace(InstallerEngine.FindAgyPath());
        var exe = Path.Combine(_installedDir, "DesktopPilot.App.exe");
        if (LaunchAfterCheck.IsChecked == true && hasAgy && File.Exists(exe))
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe)
                {
                    WorkingDirectory = _installedDir,
                    UseShellExecute = true
                });
            }
            catch { }
        }
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }
}
