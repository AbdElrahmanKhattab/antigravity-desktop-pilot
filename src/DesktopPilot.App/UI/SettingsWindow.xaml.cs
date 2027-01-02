using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
    private readonly Dictionary<string, Border> _sttCards = new(StringComparer.OrdinalIgnoreCase);
    private string _selectedSttModelId = VoiceModelCatalog.DefaultSttModelId;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _previewCts;
    private System.Windows.Controls.Button? _activePreviewBtn;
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

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
            Close();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageVoice is null || PageModels is null || PageHandsFree is null || PageGeneral is null)
            return;

        PageVoice.Visibility = NavVoice.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageModels.Visibility = NavModels.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageHandsFree.Visibility = NavHandsFree.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageGeneral.Visibility = NavGeneral.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavVoice.IsChecked == true)
        {
            SectionTitle.Text = "Speaking Voice";
            SectionSubtitle.Text = "Mix & match Arabic and English voices with instant offline previews";
        }
        else if (NavModels.IsChecked == true)
        {
            SectionTitle.Text = "Transcriber & Models";
            SectionSubtitle.Text = "Local Whisper.net models stored persistently across updates";
        }
        else if (NavHandsFree.IsChecked == true)
        {
            SectionTitle.Text = "Hands-Free & Steering";
            SectionSubtitle.Text = "Wake words, Echo Guard, and mid-task live voice steering";
        }
        else
        {
            SectionTitle.Text = "General";
            SectionSubtitle.Text = "Assistant output style, window focus, notifications, and updates";
        }
    }

    private void LoadFromPreferences(UserPreferences p)
    {
        SttBackendText.Text = $"Active engine: {_backendSupplier()}";
        _selectedSttModelId = VoiceModelCatalog.FindSttTier(p.SelectedSttModelId)?.Id ?? VoiceModelCatalog.DefaultSttModelId;
        BuildSttTierCards();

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

    private void BuildSttTierCards()
    {
        SttTierCardsHost.Children.Clear();
        _sttCards.Clear();

        foreach (var tier in VoiceModelCatalog.SttTiers)
        {
            bool installed = !tier.IsNoneOption && IsSttTierInstalled(tier.Id);
            bool selected = string.Equals(tier.Id, _selectedSttModelId, StringComparison.OrdinalIgnoreCase);

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(13, 10, 13, 10),
                Margin = new Thickness(0, 0, 0, 7),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = tier.Id
            };
            ApplyCardVisualState(card, selected);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel();
            var titleRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock
            {
                Text = tier.DisplayName,
                Foreground = BrushFrom("#F8FAFC"),
                FontSize = 12.6,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (!string.IsNullOrWhiteSpace(tier.Badge))
            {
                titleRow.Children.Add(MakePill(
                    tier.Badge,
                    tier.IsRecommended ? "#0E2D4A" : "#151F33",
                    tier.IsRecommended ? "#38BDF8" : "#94A3B8"));
            }

            if (installed)
                titleRow.Children.Add(MakePill("Installed ✓", "#0D2922", "#34D399"));

            left.Children.Add(titleRow);
            left.Children.Add(new TextBlock
            {
                Text = tier.Description,
                Foreground = BrushFrom("#94A3B8"),
                FontSize = 11.2,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 10, 0)
            });

            var right = new TextBlock
            {
                Text = tier.SizeBytes > 0 ? VoiceModelCatalog.FormatBytes(tier.SizeBytes) : "0 MB",
                Foreground = BrushFrom("#7DD3FC"),
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(right, 1);

            grid.Children.Add(left);
            grid.Children.Add(right);
            card.Child = grid;

            var capturedId = tier.Id;
            card.MouseLeftButtonDown += (_, _) =>
            {
                _selectedSttModelId = capturedId;
                foreach (var kv in _sttCards)
                    ApplyCardVisualState(kv.Value, string.Equals(kv.Key, _selectedSttModelId, StringComparison.OrdinalIgnoreCase));
                UpdateSttActionButtons();
            };

            _sttCards[tier.Id] = card;
            SttTierCardsHost.Children.Add(card);
        }

        UpdateSttActionButtons();
    }

    private static Border MakePill(string text, string bgHex, string fgHex) =>
        new()
        {
            Background = BrushFrom(bgHex),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 1.5, 6, 1.5),
            Margin = new Thickness(7, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                Foreground = BrushFrom(fgHex),
                FontSize = 10.3,
                FontWeight = FontWeights.SemiBold
            }
        };

    private static void ApplyCardVisualState(Border card, bool selected)
    {
        card.Background = BrushFrom(selected ? "#112238" : "#0B1220");
        card.BorderBrush = BrushFrom(selected ? "#38BDF8" : "#1B2840");
    }

    private static SolidColorBrush BrushFrom(string hex) =>
        new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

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
        SidebarDiskBadge.Text = VoiceModelCatalog.FormatBytes(bytes);

        double fillFrac = Math.Clamp(bytes / (2.0 * 1024 * 1024 * 1024), 0.06, 1.0);
        StorageFillBar.Width = Math.Round(172 * fillFrac);

        try
        {
            var root = Path.GetPathRoot(VoiceModelCatalog.DefaultModelsRoot) ?? "C:\\";
            var drive = new DriveInfo(root);
            long free = drive.AvailableFreeSpace;
            SidebarFreeSpaceText.Text = $"{root.TrimEnd('\\')} free: {VoiceModelCatalog.FormatBytes(free)}";
            SidebarFreeSpaceText.Foreground = BrushFrom(free < 700_000_000L ? "#F59E0B" : "#64748B");
        }
        catch
        {
            SidebarFreeSpaceText.Text = "Persistent across updates";
        }

        UpdateSttActionButtons();
        UpdateOfflineVoiceInstallButtons();
    }

    private void UpdateSttActionButtons()
    {
        if (SttStatusText is null) return;
        var tier = VoiceModelCatalog.FindSttTier(_selectedSttModelId);
        if (tier is null || tier.IsNoneOption)
        {
            SttStatusText.Text = "Text-only mode selected. No local speech recognition model will be loaded.";
            DownloadSttBtn.IsEnabled = false;
            DownloadSttBtn.Content = "Download Model";
            DeleteSttBtn.IsEnabled = false;
            return;
        }

        var appDataPath = VoiceModelCatalog.GetSttModelPath(tier.Id);
        bool inAppData = File.Exists(appDataPath);
        bool installed = IsSttTierInstalled(tier.Id);
        SttStatusText.Text = installed
            ? $"✓ Ready ({VoiceModelCatalog.FormatBytes(tier.SizeBytes)}) · {tier.Description}"
            : $"Not downloaded yet ({VoiceModelCatalog.FormatBytes(tier.SizeBytes)}) · SHA-256 verified on download.";
        DownloadSttBtn.IsEnabled = !_isDownloading && !inAppData;
        DownloadSttBtn.Content = inAppData ? "Installed ✓" : $"Download ({VoiceModelCatalog.FormatBytes(tier.SizeBytes)})";
        DeleteSttBtn.IsEnabled = !_isDownloading && inAppData;
    }

    private void UpdateOfflineVoiceInstallButtons()
    {
        UpdateSingleVoiceInstallBtn(ArabicProviderCombo, ArabicVoiceCombo, DownloadArabicVoiceBtn, ArabicVoiceStatusText);
        UpdateSingleVoiceInstallBtn(EnglishProviderCombo, EnglishVoiceCombo, DownloadEnglishVoiceBtn, EnglishVoiceStatusText);
    }

    private void UpdateSingleVoiceInstallBtn(
        System.Windows.Controls.ComboBox provCombo,
        System.Windows.Controls.ComboBox voiceCombo,
        System.Windows.Controls.Button btn,
        TextBlock? statusText)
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
            if (statusText is not null)
            {
                statusText.Text = ready
                    ? $"✓ Offline Piper voice ready ({vid})"
                    : "⚠ Not downloaded yet — click Install (~60 MB), otherwise Pilot falls back to Windows Built-in.";
                statusText.Foreground = BrushFrom(ready ? "#34D399" : "#F59E0B");
            }
        }
        else if (pid == VoiceModelCatalog.TtsProviderKokoro)
        {
            var kokoro = new KokoroTtsProvider();
            bool ready = kokoro.IsAvailableForVoice(vid);
            btn.Visibility = Visibility.Visible;
            btn.Content = ready ? "Installed ✓" : "Install (~119 MB)";
            btn.IsEnabled = !_isDownloading && !ready;
            if (statusText is not null)
            {
                statusText.Text = ready
                    ? $"✓ Offline Kokoro-82M pack ready ({vid})"
                    : "⚠ Not downloaded yet (or outdated v2 runtime) — click Install (~119 MB) to unlock all Kokoro English voices.";
                statusText.Foreground = BrushFrom(ready ? "#34D399" : "#F59E0B");
            }
        }
        else if (pid == VoiceModelCatalog.TtsProviderEdge)
        {
            btn.Visibility = Visibility.Collapsed;
            if (statusText is not null)
            {
                statusText.Text = "✓ Ready (Online Edge Neural · 0 MB · auto-switches offline during Sensitive Session)";
                statusText.Foreground = BrushFrom("#64748B");
            }
        }
        else
        {
            btn.Visibility = Visibility.Collapsed;
            if (statusText is not null)
            {
                statusText.Text = "✓ Ready (Windows Built-in offline fallback · 0 MB)";
                statusText.Foreground = BrushFrom("#64748B");
            }
        }
    }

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
        var tier = VoiceModelCatalog.FindSttTier(_selectedSttModelId);
        if (tier is null || tier.IsNoneOption) return;

        await RunTrackedDownloadAsync(async (progress, ct) =>
        {
            var dest = VoiceModelCatalog.GetSttModelPath(tier.Id);
            await _downloader.DownloadAndVerifyAsync(tier.ToArtifactSpec(), dest, progress, maxRetries: 2, ct: ct);
        }, BuildSttTierCards);
    }

    private void DeleteSttBtn_Click(object sender, RoutedEventArgs e)
    {
        var path = VoiceModelCatalog.GetSttModelPath(_selectedSttModelId);
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        long freed = ModelDownloadService.DeleteModelFile(path);
        FooterHint.Text = $"Deleted {Path.GetFileName(path)} — freed {VoiceModelCatalog.FormatBytes(freed)}.";
        BuildSttTierCards();
        RefreshDiskUsageAndStatus();
    }

    private async void DownloadArabicVoiceBtn_Click(object sender, RoutedEventArgs e)
    {
        var pid = GetSelectedTag(ArabicProviderCombo, "edge");
        if (pid == VoiceModelCatalog.TtsProviderPiper)
            await InstallPiperVoiceAsync(GetSelectedTag(ArabicVoiceCombo, ""));
    }

    private async void DownloadEnglishVoiceBtn_Click(object sender, RoutedEventArgs e)
    {
        var pid = GetSelectedTag(EnglishProviderCombo, "edge");
        if (pid == VoiceModelCatalog.TtsProviderPiper)
            await InstallPiperVoiceAsync(GetSelectedTag(EnglishVoiceCombo, ""));
        else if (pid == VoiceModelCatalog.TtsProviderKokoro)
            await InstallKokoroPackAsync();
    }

    private async Task InstallKokoroPackAsync()
    {
        if (_isDownloading) return;
        await RunTrackedDownloadAsync(async (progress, ct) =>
        {
            var kokoro = new KokoroTtsProvider();
            KokoroTtsProvider.CleanIncompatibleV2Runtimes();
            var runtimeDir = Path.Combine(VoiceModelCatalog.GetTtsDirectory(), "kokoro", "runtime");
            if (!File.Exists(kokoro.RuntimeExePath))
            {
                var rtArchive = Path.Combine(runtimeDir, VoiceModelCatalog.KokoroWindowsRuntimeArtifact.FileName);
                await _downloader.DownloadAndVerifyAsync(VoiceModelCatalog.KokoroWindowsRuntimeArtifact, rtArchive, progress, maxRetries: 2, ct: ct);
                progress.Report(new ModelDownloadProgress(0, 0, 0, 99, "Extracting Kokoro runtime…", VoiceModelCatalog.KokoroWindowsRuntimeArtifact.FileName));
                await ModelDownloadService.ExtractTarBz2Async(rtArchive, runtimeDir, ct);
                try { File.Delete(rtArchive); } catch { }
            }

            var modelDir = Path.Combine(VoiceModelCatalog.GetTtsDirectory(), "kokoro", "model");
            if (!File.Exists(Path.Combine(kokoro.ModelDir, "model.int8.onnx")))
            {
                var modelArchive = Path.Combine(modelDir, VoiceModelCatalog.KokoroEnglishModelArtifact.FileName);
                await _downloader.DownloadAndVerifyAsync(VoiceModelCatalog.KokoroEnglishModelArtifact, modelArchive, progress, maxRetries: 2, ct: ct);
                progress.Report(new ModelDownloadProgress(0, 0, 0, 99, "Extracting Kokoro-82M English voices…", VoiceModelCatalog.KokoroEnglishModelArtifact.FileName));
                await ModelDownloadService.ExtractTarBz2Async(modelArchive, modelDir, ct);
                try { File.Delete(modelArchive); } catch { }
            }
        }, UpdateOfflineVoiceInstallButtons);
    }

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
        await TogglePreviewAsync(PreviewArabicBtn, GetSelectedTag(ArabicProviderCombo, "edge"), GetSelectedTag(ArabicVoiceCombo, VoiceModelCatalog.DefaultArabicVoiceId));

    private async void PreviewEnglishBtn_Click(object sender, RoutedEventArgs e) =>
        await TogglePreviewAsync(PreviewEnglishBtn, GetSelectedTag(EnglishProviderCombo, "edge"), GetSelectedTag(EnglishVoiceCombo, VoiceModelCatalog.DefaultEnglishVoiceId));

    private async Task TogglePreviewAsync(System.Windows.Controls.Button triggerBtn, string providerId, string voiceId)
    {
        bool wasSamePlaying = ReferenceEquals(_activePreviewBtn, triggerBtn) && _previewCts is not null;
        StopActivePreview();
        if (wasSamePlaying)
            return;

        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _activePreviewBtn = triggerBtn;
        triggerBtn.Content = "■ Stop";
        bool preferLiveInstalledOffline =
            (string.Equals(providerId, VoiceModelCatalog.TtsProviderPiper, StringComparison.OrdinalIgnoreCase) && new PiperTtsProvider().IsAvailableForVoice(voiceId)) ||
            (string.Equals(providerId, VoiceModelCatalog.TtsProviderKokoro, StringComparison.OrdinalIgnoreCase) && new KokoroTtsProvider().IsAvailableForVoice(voiceId));

        ShowPreviewFeedback(preferLiveInstalledOffline
            ? $"Synthesizing live with installed {providerId} ({voiceId})…"
            : $"Playing {voiceId}…");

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
                preferLiveSynthesis: preferLiveInstalledOffline,
                ct: cts.Token);

            ShowPreviewFeedback(res.Played
                ? $"✓ Played {providerId}/{voiceId} ({FormatPreviewSource(res.Source)})."
                : (res.Message ?? "Preview clip unavailable."));
        }
        catch (OperationCanceledException)
        {
            PreviewFeedbackBanner.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            ShowPreviewFeedback($"Preview error: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
            {
                _previewCts.Dispose();
                _previewCts = null;
                _activePreviewBtn = null;
                triggerBtn.Content = "▶ Preview";
            }
        }
    }

    private void StopActivePreview()
    {
        try { _previewCts?.Cancel(); } catch { }
        _previewCts?.Dispose();
        _previewCts = null;
        if (_activePreviewBtn is not null)
        {
            _activePreviewBtn.Content = "▶ Preview";
            _activePreviewBtn = null;
        }
        _previewPlayer.Stop();
        _tts?.InterruptImmediately();
    }

    private void ShowPreviewFeedback(string message)
    {
        PreviewStatusText.Text = message;
        PreviewFeedbackBanner.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string FormatPreviewSource(string source) => source switch
    {
        "bundled_embedded_ram" or "bundled_local_ram" => "instant offline RAM preview",
        "live_ram" => "live RAM synthesis",
        "upstream_sample_ram" => "upstream sample in RAM",
        "preview_pack_ram" => "preview pack in RAM",
        _ => source
    };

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
        StopActivePreview();
        var updated = _initialPrefs with
        {
            SelectedSttModelId = _selectedSttModelId,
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
