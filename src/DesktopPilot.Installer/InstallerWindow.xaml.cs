using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DesktopPilot.App.Native;
using DesktopPilot.Core.Voice;

namespace DesktopPilot.Installer;

public partial class InstallerWindow : Window
{
    private CancellationTokenSource? _installCts;
    private CancellationTokenSource? _previewCts;
    private readonly Win32RamAudioPlayer _previewPlayer = new();
    private readonly EdgeNeuralTtsProvider _edgePreview = new();
    private readonly VoicePreviewService _previewService = new();
    private bool _isInstalling;
    private bool _openedAgySiteOnce;
    private int _stepIndex = 1;
    private string _installedDir = InstallerEngine.DefaultInstallDir;

    public InstallerWindow()
    {
        InitializeComponent();
        InstallDirBox.Text = InstallerEngine.DefaultInstallDir;
        AutoUpdateCheck.IsChecked = InstallerEngine.ReadExistingAutoUpdatePreference(defaultValue: true);
        StartupShortcutCheck.IsChecked = InstallerEngine.IsStartupShortcutPresent();

        PopulateVoiceControls();
        ShowStep(1);

        var ver = typeof(InstallerWindow).Assembly.GetName().Version;
        if (ver is not null)
            VersionSubtitle.Text = $"Windows UIA-First AI Companion · Setup v{ver.Major}.{ver.Minor}.{ver.Build}";

        Loaded += (_, _) => CheckAntigravityStatus(autoOpenIfMissing: true);
        Closed += (_, _) =>
        {
            try { _previewCts?.Cancel(); } catch { }
            _previewCts?.Dispose();
            _previewPlayer.Dispose();
            _previewService.Dispose();
        };
    }

    private void PopulateVoiceControls()
    {
        // Step 2: Arabic providers (Kokoro is visibly tagged & disabled as English Only)
        ArabicProviderCombo.Items.Clear();
        foreach (var p in VoiceModelCatalog.TtsProviders)
        {
            var item = new ComboBoxItem
            {
                Tag = p.Id,
                Content = p.SupportsArabic ? p.DisplayName : $"{p.DisplayName} [{p.ArabicDisabledTag}]",
                IsEnabled = p.SupportsArabic,
                IsSelected = string.Equals(p.Id, VoiceModelCatalog.DefaultArabicTtsProviderId, StringComparison.OrdinalIgnoreCase)
            };
            ArabicProviderCombo.Items.Add(item);
        }

        // Step 2: English providers
        EnglishProviderCombo.Items.Clear();
        foreach (var p in VoiceModelCatalog.TtsProviders)
        {
            var item = new ComboBoxItem
            {
                Tag = p.Id,
                Content = p.DisplayName,
                IsEnabled = p.SupportsEnglish,
                IsSelected = string.Equals(p.Id, VoiceModelCatalog.DefaultEnglishTtsProviderId, StringComparison.OrdinalIgnoreCase)
            };
            EnglishProviderCombo.Items.Add(item);
        }

        RefreshVoicesForCombo(ArabicProviderCombo, ArabicVoiceCombo, "ar", VoiceModelCatalog.DefaultArabicVoiceId);
        RefreshVoicesForCombo(EnglishProviderCombo, EnglishVoiceCombo, "en", VoiceModelCatalog.DefaultEnglishVoiceId);

        // Step 3: STT Tiers
        SttTierCombo.Items.Clear();
        foreach (var tier in VoiceModelCatalog.SttTiers)
        {
            var sizeLabel = tier.SizeBytes > 0 ? $" ({VoiceModelCatalog.FormatBytes(tier.SizeBytes)})" : "";
            var badge = !string.IsNullOrWhiteSpace(tier.Badge) ? $" · {tier.Badge}" : "";
            var item = new ComboBoxItem
            {
                Tag = tier.Id,
                Content = $"{tier.DisplayName}{sizeLabel}{badge}",
                IsSelected = tier.IsRecommended
            };
            SttTierCombo.Items.Add(item);
        }
        UpdateSttDescription();
    }

    private static string GetSelectedTag(System.Windows.Controls.ComboBox combo, string fallback) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private static void RefreshVoicesForCombo(System.Windows.Controls.ComboBox providerCombo, System.Windows.Controls.ComboBox voiceCombo, string lang, string defaultVoiceId)
    {
        var providerId = GetSelectedTag(providerCombo, VoiceModelCatalog.TtsProviderEdge);
        voiceCombo.Items.Clear();
        var voices = VoiceModelCatalog.GetVoicesForLanguage(providerId, lang);
        foreach (var v in voices)
        {
            voiceCombo.Items.Add(new ComboBoxItem
            {
                Tag = v.VoiceId,
                Content = v.DisplayName,
                IsSelected = string.Equals(v.VoiceId, defaultVoiceId, StringComparison.OrdinalIgnoreCase)
            });
        }
        if (voiceCombo.SelectedIndex < 0 && voiceCombo.Items.Count > 0)
            voiceCombo.SelectedIndex = 0;
    }

    private void ArabicProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RefreshVoicesForCombo(ArabicProviderCombo, ArabicVoiceCombo, "ar", VoiceModelCatalog.DefaultArabicVoiceId);

    private void EnglishProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        RefreshVoicesForCombo(EnglishProviderCombo, EnglishVoiceCombo, "en", VoiceModelCatalog.DefaultEnglishVoiceId);

    private void SpeechRateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpeechRateLabel is not null)
            SpeechRateLabel.Text = $"{SpeechRateSlider.Value:0.00}×";
    }

    private void SttTierCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSttDescription();

    private void UpdateSttDescription()
    {
        if (SttTierDescText is null) return;
        var tier = VoiceModelCatalog.FindSttTier(GetSelectedTag(SttTierCombo, VoiceModelCatalog.DefaultSttModelId));
        SttTierDescText.Text = tier?.Description ?? "";
    }

    private void ShowStep(int step)
    {
        _stepIndex = Math.Clamp(step, 1, 3);
        Step1Panel.Visibility = _stepIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = _stepIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = _stepIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

        StyleBadge(StepBadge1, StepLabel1, _stepIndex == 1, _stepIndex > 1);
        StyleBadge(StepBadge2, StepLabel2, _stepIndex == 2, _stepIndex > 2);
        StyleBadge(StepBadge3, StepLabel3, _stepIndex == 3, false);

        BackBtn.Visibility = _stepIndex > 1 ? Visibility.Visible : Visibility.Collapsed;
        NextBtn.Visibility = _stepIndex < 3 ? Visibility.Visible : Visibility.Collapsed;
        InstallBtn.Visibility = _stepIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void StyleBadge(Border badge, TextBlock label, bool active, bool completed)
    {
        string bg = active ? "#0E2A47" : (completed ? "#0D211B" : "#111827");
        string border = active ? "#38BDF8" : (completed ? "#10B981" : "#1E293B");
        string fg = active ? "#38BDF8" : (completed ? "#6EE7B7" : "#94A3B8");
        badge.Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(bg));
        badge.BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(border));
        label.Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(fg));
    }

    private async void PreviewArabicBtn_Click(object sender, RoutedEventArgs e) =>
        await RunPreviewAsync(GetSelectedTag(ArabicProviderCombo, "edge"), GetSelectedTag(ArabicVoiceCombo, VoiceModelCatalog.DefaultArabicVoiceId));

    private async void PreviewEnglishBtn_Click(object sender, RoutedEventArgs e) =>
        await RunPreviewAsync(GetSelectedTag(EnglishProviderCombo, "edge"), GetSelectedTag(EnglishVoiceCombo, VoiceModelCatalog.DefaultEnglishVoiceId));

    private async Task RunPreviewAsync(string providerId, string voiceId)
    {
        try { _previewCts?.Cancel(); } catch { }
        _previewCts?.Dispose();
        _previewPlayer.Stop();

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        PreviewStatusText.Text = $"Previewing {voiceId} in RAM…";

        try
        {
            var result = await _previewService.PreviewVoiceAsync(
                providerId,
                voiceId,
                SpeechRateSlider.Value,
                _previewPlayer,
                liveSynthesizeAndPlay: async (pid, vid, rate, text, ct) =>
                {
                    if (!string.Equals(pid, VoiceModelCatalog.TtsProviderEdge, StringComparison.OrdinalIgnoreCase))
                        return false;
                    var payload = await _edgePreview.SynthesizeAsync(text, vid, rate, ct);
                    if (payload is null) return false;
                    await _previewPlayer.PlayAsync(payload, ct);
                    return true;
                },
                ct: cts.Token);

            PreviewStatusText.Text = result.Played
                ? $"✓ Played preview ({result.Source})."
                : (result.Message ?? "Preview unavailable before download.");
        }
        catch (OperationCanceledException)
        {
            PreviewStatusText.Text = "";
        }
        catch (Exception ex)
        {
            PreviewStatusText.Text = $"Preview failed: {ex.Message}";
        }
    }

    private void BackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isInstalling && _stepIndex > 1)
            ShowStep(_stepIndex - 1);
    }

    private void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        ErrorPanel.Visibility = Visibility.Collapsed;
        if (_stepIndex == 1 && string.IsNullOrWhiteSpace(InstallDirBox.Text.Trim()))
        {
            ShowError("Please select a valid installation folder.");
            return;
        }
        if (_stepIndex < 3)
            ShowStep(_stepIndex + 1);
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
        _previewPlayer.Stop();

        var targetDir = InstallDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            ShowError("Please select a valid installation folder.");
            return;
        }

        var sttId = GetSelectedTag(SttTierCombo, VoiceModelCatalog.DefaultSttModelId);
        bool downloadStt = !string.Equals(sttId, VoiceModelCatalog.NoneSttModelId, StringComparison.OrdinalIgnoreCase);

        _installedDir = targetDir;
        var opts = new InstallOptions(
            InstallDirectory: targetDir,
            DownloadWhisperVoice: downloadStt,
            CreateDesktopShortcut: DesktopShortcutCheck.IsChecked == true,
            CreateStartMenuShortcut: StartMenuShortcutCheck.IsChecked == true,
            LaunchAfterInstall: LaunchAfterCheck.IsChecked == true,
            EnableAutoUpdateCheck: AutoUpdateCheck.IsChecked == true,
            StartWithWindows: StartupShortcutCheck.IsChecked == true,
            SelectedSttModelId: sttId,
            SttLanguageMode: GetSelectedTag(SttLangModeCombo, VoiceModelCatalog.SttModeMixed),
            TtsActivationMode: GetSelectedTag(TtsActivationCombo, VoiceModelCatalog.TtsActivationVoiceOnly),
            ArabicTtsProviderId: GetSelectedTag(ArabicProviderCombo, VoiceModelCatalog.DefaultArabicTtsProviderId),
            ArabicVoiceId: GetSelectedTag(ArabicVoiceCombo, VoiceModelCatalog.DefaultArabicVoiceId),
            EnglishTtsProviderId: GetSelectedTag(EnglishProviderCombo, VoiceModelCatalog.DefaultEnglishTtsProviderId),
            EnglishVoiceId: GetSelectedTag(EnglishVoiceCombo, VoiceModelCatalog.DefaultEnglishVoiceId),
            TtsSpeechRate: SpeechRateSlider.Value,
            TtsReplyLanguage: GetSelectedTag(TtsReplyLangCombo, VoiceModelCatalog.TtsReplyMatch),
            TtsStyle: GetSelectedTag(TtsStyleCombo, VoiceModelCatalog.TtsStyleConcise));

        _isInstalling = true;
        _installCts = new CancellationTokenSource();
        Step1Panel.Visibility = Visibility.Collapsed;
        Step2Panel.Visibility = Visibility.Collapsed;
        Step3Panel.Visibility = Visibility.Collapsed;
        StepStrip.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        BackBtn.Visibility = Visibility.Collapsed;
        NextBtn.Visibility = Visibility.Collapsed;
        InstallBtn.IsEnabled = false;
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
                $"Transcriber (STT): {(downloadStt ? $"{sttId} ({opts.SttLanguageMode})" : "Skipped (add anytime in Settings)")}\n" +
                $"Speaking Voice (TTS): AR={opts.ArabicTtsProviderId}/{opts.ArabicVoiceId} · EN={opts.EnglishTtsProviderId}/{opts.EnglishVoiceId} ({opts.TtsActivationMode}, {opts.TtsSpeechRate:0.00}×)\n" +
                $"Auto-Update Check: {(opts.EnableAutoUpdateCheck ? "Enabled on launch" : "Disabled")} · Start with Windows: {(opts.StartWithWindows ? "Enabled" : "Disabled")}\n" +
                (hasAgy
                    ? "Google Antigravity CLI is ready."
                    : "Reminder: Finish installing & signing in to Google Antigravity before launching Desktop Pilot.");
            FinishBtn.Content = (opts.LaunchAfterInstall && hasAgy) ? "Launch & Finish" : "Finish";
        }
        catch (OperationCanceledException)
        {
            RestoreWizardAfterFailure();
            ShowError("Installation was cancelled.");
        }
        catch (Exception ex)
        {
            RestoreWizardAfterFailure();
            ShowError($"Installation failed: {ex.Message}");
        }
        finally
        {
            _isInstalling = false;
            _installCts?.Dispose();
            _installCts = null;
        }
    }

    private void RestoreWizardAfterFailure()
    {
        ProgressPanel.Visibility = Visibility.Collapsed;
        StepStrip.Visibility = Visibility.Visible;
        ShowStep(3);
        InstallBtn.IsEnabled = true;
        CancelBtn.Content = "Cancel";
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
