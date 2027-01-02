using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using DesktopPilot.App.Native;
using DesktopPilot.Core.Settings;
using DesktopPilot.Core.Voice;

namespace DesktopPilot.App.UI;

public partial class SettingsWindow : Window
{
    private readonly UserPreferences _initialPrefs;
    private readonly VoiceOutputCoordinator? _tts;
    private readonly Func<string> _backendSupplier;
    private readonly ModelDownloadService _downloader = new();
    private readonly VoicePreviewService _previewService = new();
    private readonly Win32RamAudioPlayer _previewPlayer = new();
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _previewCts;
    private bool _isDownloading;

    public event Func<UserPreferences, Task>? PreferencesApplied;

    public SettingsWindow(
        UserPreferences currentPrefs,
        VoiceOutputCoordinator? tts,
        Func<string>? backendSupplier = null)
    {
        InitializeComponent();
        _initialPrefs = currentPrefs;
        _tts = tts;
        _backendSupplier = backendSupplier ?? (() => "Whisper.net");

        LoadFromPreferences(currentPrefs);
        RefreshDiskUsageAndStatus();

        Closed += (_, _) =>
        {
            try { _downloadCts?.Cancel(); } catch { }
            try { _previewCts?.Cancel(); } catch { }
            _downloadCts?.Dispose();
            _previewCts?.Dispose();
            _downloader.Dispose();
            _previewService.Dispose();
            _previewPlayer.Dispose();
        };
    }

    private void LoadFromPreferences(UserPreferences p)
    {
        SttBackendText.Text = $"Active STT Engine: {_backendSupplier()}";
        PopulateSttTiers(p.SelectedSttModelId);
        SelectByTag(SttLangModeCombo, p.SttLanguageMode);
        WakeWordsBox.Text = p.WakeWords;
        HeadphonesBargeInCheck.IsChecked = p.AllowVoiceBargeInWhileSpeaking;

        SelectByTag(TtsActivationCombo, p.TtsActivationMode);
        SelectByTag(TtsReplyLangCombo, p.TtsReplyLanguage);
        SelectByTag(TtsStyleCombo, p.TtsStyle);
        SpeechRateSlider.Value = VoiceModelCatalog.ClampSpeechRate(p.TtsSpeechRate);
        SpeechRateLabel.Text = $"{SpeechRateSlider.Value:0.00}×";

        ArabicProviderCombo.Items.Clear();
        foreach (var prov in VoiceModelCatalog.TtsProviders)
        {
            ArabicProviderCombo.Items.Add(new ComboBoxItem
            {
                Tag = prov.Id,
                Content = prov.SupportsArabic ? prov.DisplayName : $"{prov.DisplayName} [{prov.ArabicDisabledTag}]",
                IsEnabled = prov.SupportsArabic,
                IsSelected = string.Equals(prov.Id, p.ArabicTtsProviderId, StringComparison.OrdinalIgnoreCase)
            });
        }

        EnglishProviderCombo.Items.Clear();
        foreach (var prov in VoiceModelCatalog.TtsProviders)
        {
            EnglishProviderCombo.Items.Add(new ComboBoxItem
            {
                Tag = prov.Id,
                Content = prov.DisplayName,
                IsEnabled = prov.SupportsEnglish,
                IsSelected = string.Equals(prov.Id, p.EnglishTtsProviderId, StringComparison.OrdinalIgnoreCase)
            });
        }

        RefreshVoices(ArabicProviderCombo, ArabicVoiceCombo, "ar", p.ArabicVoiceId);
        RefreshVoices(EnglishProviderCombo, EnglishVoiceCombo, "en", p.EnglishVoiceId);

        AdhdModeCheck.IsChecked = p.AdhdModeEnabled;
        VisualFallbackCheck.IsChecked = p.VisualFallbackEnabled;
        BringToFrontCheck.IsChecked = p.BringLaunchedAppsToFront;
        ToastsCheck.IsChecked = p.EnableWindowsToasts;
        AutoUpdateCheck.IsChecked = p.EnableAutoUpdateCheck;

        UpdateOfflineVoiceInstallButtons();
    }

    private void PopulateSttTiers(string selectedId)
    {
        SttTierCombo.Items.Clear();
        foreach (var tier in VoiceModelCatalog.SttTiers)
        {
            bool installed = !tier.IsNoneOption && IsSttTierInstalled(tier.Id);
            var state = tier.IsNoneOption ? "" : (installed ? " [Installed ✓]" : " [Not Downloaded]");
            var size = tier.SizeBytes > 0 ? $" · {VoiceModelCatalog.FormatBytes(tier.SizeBytes)}" : "";
            var badge = !string.IsNullOrWhiteSpace(tier.Badge) ? $" · {tier.Badge}" : "";
            SttTierCombo.Items.Add(new ComboBoxItem
            {
                Tag = tier.Id,
                Content = $"{tier.DisplayName}{size}{badge}{state}",
                IsSelected = string.Equals(tier.Id, selectedId, StringComparison.OrdinalIgnoreCase)
            });
        }
        if (SttTierCombo.SelectedIndex < 0 && SttTierCombo.Items.Count > 0)
            SttTierCombo.SelectedIndex = 0;
        UpdateSttActionButtons();
    }

    private static bool IsSttTierInstalled(string tierId)
    {
        var (path, tier) = VoiceModelCatalog.ResolveBestAvailableSttModel(tierId, appBaseDir: AppContext.BaseDirectory);
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path) && string.Equals(tier?.Id, tierId, StringComparison.OrdinalIgnoreCase);
    }

    private static void SelectByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string GetSelectedTag(System.Windows.Controls.ComboBox combo, string fallback) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private static void RefreshVoices(System.Windows.Controls.ComboBox provCombo, System.Windows.Controls.ComboBox voiceCombo, string lang, string defaultVoiceId)
    {
        var pid = GetSelectedTag(provCombo, VoiceModelCatalog.TtsProviderEdge);
        voiceCombo.Items.Clear();
        foreach (var v in VoiceModelCatalog.GetVoicesForLanguage(pid, lang))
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

    private void RefreshDiskUsageAndStatus()
    {
        long bytes = ModelDownloadService.GetInstalledModelsDiskUsageBytes();
        DiskUsageText.Text = $"Models folder: {VoiceModelCatalog.DefaultModelsRoot}  ·  Disk used: {VoiceModelCatalog.FormatBytes(bytes)}";
        UpdateSttActionButtons();
        UpdateOfflineVoiceInstallButtons();
    }

    private void UpdateSttActionButtons()
    {
        if (SttStatusText is null) return;
        var tierId = GetSelectedTag(SttTierCombo, VoiceModelCatalog.DefaultSttModelId);
        var tier = VoiceModelCatalog.FindSttTier(tierId);
        if (tier is null || tier.IsNoneOption)
        {
            SttStatusText.Text = "Voice transcription disabled (text-only mode).";
            DownloadSttBtn.IsEnabled = false;
            DeleteSttBtn.IsEnabled = false;
            return;
        }

        var appDataPath = VoiceModelCatalog.GetSttModelPath(tier.Id);
        bool inAppData = File.Exists(appDataPath);
        bool installed = IsSttTierInstalled(tier.Id);
        SttStatusText.Text = installed
            ? $"✓ Installed ({VoiceModelCatalog.FormatBytes(tier.SizeBytes)}) — {tier.Description}"
            : $"Not downloaded ({VoiceModelCatalog.FormatBytes(tier.SizeBytes)}) — {tier.Description}";
        DownloadSttBtn.IsEnabled = !_isDownloading && !inAppData;
        DownloadSttBtn.Content = inAppData ? "Installed ✓" : "Download";
        DeleteSttBtn.IsEnabled = !_isDownloading && inAppData;
    }

    private void UpdateOfflineVoiceInstallButtons()
    {
        UpdateSingleVoiceInstallBtn(ArabicProviderCombo, ArabicVoiceCombo, DownloadArabicVoiceBtn);
        UpdateSingleVoiceInstallBtn(EnglishProviderCombo, EnglishVoiceCombo, DownloadEnglishVoiceBtn);
    }

    private void UpdateSingleVoiceInstallBtn(System.Windows.Controls.ComboBox provCombo, System.Windows.Controls.ComboBox voiceCombo, System.Windows.Controls.Button btn)
    {
        if (btn is null) return;
        var pid = GetSelectedTag(provCombo, "edge");
        var vid = GetSelectedTag(voiceCombo, "");
        if (pid == VoiceModelCatalog.TtsProviderPiper)
        {
            var piper = new PiperTtsProvider();
            bool ready = piper.IsAvailableForVoice(vid);
            btn.Visibility = Visibility.Visible;
            btn.Content = ready ? "Installed ✓" : "Install (~60 MB)";
            btn.IsEnabled = !_isDownloading && !ready;
        }
        else
        {
            btn.Visibility = Visibility.Collapsed;
        }
    }

    private void SttTierCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSttActionButtons();

    private void ArabicProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshVoices(ArabicProviderCombo, ArabicVoiceCombo, "ar", _initialPrefs.ArabicVoiceId);
        UpdateOfflineVoiceInstallButtons();
    }

    private void EnglishProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshVoices(EnglishProviderCombo, EnglishVoiceCombo, "en", _initialPrefs.EnglishVoiceId);
        UpdateOfflineVoiceInstallButtons();
    }

    private void VoiceSelection_Changed(object sender, SelectionChangedEventArgs e) => UpdateOfflineVoiceInstallButtons();

    private void SpeechRateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SpeechRateLabel is not null)
            SpeechRateLabel.Text = $"{SpeechRateSlider.Value:0.00}×";
    }

    private async void DownloadSttBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloading) return;
        var tierId = GetSelectedTag(SttTierCombo, VoiceModelCatalog.DefaultSttModelId);
        var tier = VoiceModelCatalog.FindSttTier(tierId);
        if (tier is null || tier.IsNoneOption) return;

        await RunTrackedDownloadAsync(async (progress, ct) =>
        {
            var dest = VoiceModelCatalog.GetSttModelPath(tier.Id);
            await _downloader.DownloadAndVerifyAsync(tier.ToArtifactSpec(), dest, progress, maxRetries: 2, ct: ct);
        }, () => PopulateSttTiers(tier.Id));
    }

    private void DeleteSttBtn_Click(object sender, RoutedEventArgs e)
    {
        var tierId = GetSelectedTag(SttTierCombo, VoiceModelCatalog.DefaultSttModelId);
        var path = VoiceModelCatalog.GetSttModelPath(tierId);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        long freed = ModelDownloadService.DeleteModelFile(path);
        FooterHint.Text = $"Deleted {Path.GetFileName(path)} — freed {VoiceModelCatalog.FormatBytes(freed)}.";
        PopulateSttTiers(tierId);
        RefreshDiskUsageAndStatus();
    }

    private async void DownloadArabicVoiceBtn_Click(object sender, RoutedEventArgs e) =>
        await InstallPiperVoiceAsync(GetSelectedTag(ArabicVoiceCombo, ""));

    private async void DownloadEnglishVoiceBtn_Click(object sender, RoutedEventArgs e) =>
        await InstallPiperVoiceAsync(GetSelectedTag(EnglishVoiceCombo, ""));

    private async Task InstallPiperVoiceAsync(string voiceId)
    {
        if (_isDownloading) return;
        var desc = VoiceModelCatalog.FindTtsVoice(VoiceModelCatalog.TtsProviderPiper, voiceId);
        if (desc is null) return;

        await RunTrackedDownloadAsync(async (progress, ct) =>
        {
            var runtimeDir = Path.Combine(VoiceModelCatalog.GetTtsDirectory(), "piper", "runtime");
            var piperExe = PiperTtsProvider.FindPiperExe(VoiceModelCatalog.DefaultModelsRoot);
            if (!File.Exists(piperExe))
            {
                var zipPath = Path.Combine(runtimeDir, VoiceModelCatalog.PiperWindowsRuntimeArtifact.FileName);
                await _downloader.DownloadAndVerifyAsync(VoiceModelCatalog.PiperWindowsRuntimeArtifact, zipPath, progress, maxRetries: 2, ct: ct);
                ZipFile.ExtractToDirectory(zipPath, runtimeDir, overwriteFiles: true);
                try { File.Delete(zipPath); } catch { }
            }

            foreach (var art in desc.Artifacts)
            {
                var dest = Path.Combine(VoiceModelCatalog.DefaultModelsRoot, art.RelativeSubDir, art.FileName);
                await _downloader.DownloadAndVerifyAsync(art, dest, progress, maxRetries: 2, ct: ct);
            }
        }, UpdateOfflineVoiceInstallButtons);
    }

    private async Task RunTrackedDownloadAsync(
        Func<IProgress<ModelDownloadProgress>, CancellationToken, Task> work,
        Action onFinishedUi)
    {
        _isDownloading = true;
        _downloadCts = new CancellationTokenSource();
        DownloadProgressPanel.Visibility = Visibility.Visible;
        DlProgressBar.Value = 0;
        DlStatusText.Text = "Starting download…";
        DlDetailText.Text = "";
        UpdateSttActionButtons();
        UpdateOfflineVoiceInstallButtons();

        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            DlProgressBar.Value = Math.Clamp(p.Percent, 0, 100);
            DlStatusText.Text = p.Status;
            DlDetailText.Text = p.Detail;
        });

        try
        {
            await work(progress, _downloadCts.Token);
            FooterHint.Text = "✓ Download verified with SHA-256 and ready to use.";
        }
        catch (OperationCanceledException)
        {
            FooterHint.Text = "Download cancelled (partial file cleaned up).";
        }
        catch (Exception ex)
        {
            FooterHint.Text = $"Download failed: {ex.Message}";
        }
        finally
        {
            _isDownloading = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
            DownloadProgressPanel.Visibility = Visibility.Collapsed;
            onFinishedUi();
            RefreshDiskUsageAndStatus();
        }
    }

    private void CancelDownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        try { _downloadCts?.Cancel(); } catch { }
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
        _tts?.InterruptImmediately();

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        PreviewStatusText.Text = $"Previewing {voiceId} in RAM…";

        try
        {
            var res = await _previewService.PreviewVoiceAsync(
                providerId,
                voiceId,
                SpeechRateSlider.Value,
                _previewPlayer,
                liveSynthesizeAndPlay: _tts is not null
                    ? (pid, vid, rate, txt, ct) => _tts.PreviewVoiceAsync(pid, vid, rate, txt, ct)
                    : null,
                ct: cts.Token);

            PreviewStatusText.Text = res.Played
                ? $"✓ Played preview ({res.Source})."
                : (res.Message ?? "Preview unavailable before installing this voice.");
        }
        catch (OperationCanceledException)
        {
            PreviewStatusText.Text = "";
        }
        catch (Exception ex)
        {
            PreviewStatusText.Text = $"Preview error: {ex.Message}";
        }
    }

    private void OpenModelsFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(VoiceModelCatalog.DefaultModelsRoot);
            Process.Start(new ProcessStartInfo("explorer.exe", VoiceModelCatalog.DefaultModelsRoot) { UseShellExecute = true });
        }
        catch { }
    }

    private async void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        var updated = _initialPrefs with
        {
            SelectedSttModelId = GetSelectedTag(SttTierCombo, VoiceModelCatalog.DefaultSttModelId),
            SttLanguageMode = GetSelectedTag(SttLangModeCombo, VoiceModelCatalog.SttModeMixed),
            WakeWords = string.IsNullOrWhiteSpace(WakeWordsBox.Text) ? _initialPrefs.WakeWords : WakeWordsBox.Text.Trim(),
            AllowVoiceBargeInWhileSpeaking = HeadphonesBargeInCheck.IsChecked == true,
            TtsActivationMode = GetSelectedTag(TtsActivationCombo, VoiceModelCatalog.TtsActivationVoiceOnly),
            TtsReplyLanguage = GetSelectedTag(TtsReplyLangCombo, VoiceModelCatalog.TtsReplyMatch),
            TtsStyle = GetSelectedTag(TtsStyleCombo, VoiceModelCatalog.TtsStyleConcise),
            ArabicTtsProviderId = GetSelectedTag(ArabicProviderCombo, VoiceModelCatalog.DefaultArabicTtsProviderId),
            ArabicVoiceId = GetSelectedTag(ArabicVoiceCombo, VoiceModelCatalog.DefaultArabicVoiceId),
            EnglishTtsProviderId = GetSelectedTag(EnglishProviderCombo, VoiceModelCatalog.DefaultEnglishTtsProviderId),
            EnglishVoiceId = GetSelectedTag(EnglishVoiceCombo, VoiceModelCatalog.DefaultEnglishVoiceId),
            TtsSpeechRate = VoiceModelCatalog.ClampSpeechRate(SpeechRateSlider.Value),
            AdhdModeEnabled = AdhdModeCheck.IsChecked == true,
            VisualFallbackEnabled = VisualFallbackCheck.IsChecked == true,
            BringLaunchedAppsToFront = BringToFrontCheck.IsChecked == true,
            EnableWindowsToasts = ToastsCheck.IsChecked == true,
            EnableAutoUpdateCheck = AutoUpdateCheck.IsChecked == true
        };

        if (PreferencesApplied is not null)
            await PreferencesApplied.Invoke(updated);

        FooterHint.Text = "✓ Settings saved and applied.";
        Close();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}
