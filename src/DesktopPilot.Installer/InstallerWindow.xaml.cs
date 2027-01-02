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
    private System.Windows.Controls.Button? _activePreviewBtn;
    private readonly Win32RamAudioPlayer _previewPlayer = new();
    private readonly EdgeNeuralTtsProvider _edgePreview = new();
    private readonly VoicePreviewService _previewService = new(resourceAssembly: typeof(InstallerWindow).Assembly);
    private readonly Dictionary<string, Border> _sttCards = new(StringComparer.OrdinalIgnoreCase);
    private string _selectedSttModelId = VoiceModelCatalog.DefaultSttModelId;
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
        BuildSttTierCards();
        RefreshDiskSpaceIndicators();
        ShowStep(1);

        var ver = typeof(InstallerWindow).Assembly.GetName().Version;
        if (ver is not null)
            VersionBadgeText.Text = $"Setup Wizard · v{ver.Major}.{ver.Minor}.{ver.Build}";

        Loaded += (_, _) => CheckAntigravityStatus(autoOpenIfMissing: true);
        Closed += (_, _) =>
        {
            StopActivePreview();
            _previewPlayer.Dispose();
            _previewService.Dispose();
        };
    }

    private void PopulateVoiceControls()
    {
        ArabicProviderCombo.Items.Clear();
        foreach (var p in VoiceModelCatalog.TtsProviders)
        {
            ArabicProviderCombo.Items.Add(new ComboBoxItem
            {
                Tag = p.Id,
                Content = p.SupportsArabic ? p.DisplayName : $"{p.DisplayName} [{p.ArabicDisabledTag}]",
                IsEnabled = p.SupportsArabic,
                IsSelected = string.Equals(p.Id, VoiceModelCatalog.DefaultArabicTtsProviderId, StringComparison.OrdinalIgnoreCase)
            });
        }

        EnglishProviderCombo.Items.Clear();
        foreach (var p in VoiceModelCatalog.TtsProviders)
        {
            EnglishProviderCombo.Items.Add(new ComboBoxItem
            {
                Tag = p.Id,
                Content = p.DisplayName,
                IsEnabled = p.SupportsEnglish,
                IsSelected = string.Equals(p.Id, VoiceModelCatalog.DefaultEnglishTtsProviderId, StringComparison.OrdinalIgnoreCase)
            });
        }

        RefreshVoicesForCombo(ArabicProviderCombo, ArabicVoiceCombo, "ar", VoiceModelCatalog.DefaultArabicVoiceId);
        RefreshVoicesForCombo(EnglishProviderCombo, EnglishVoiceCombo, "en", VoiceModelCatalog.DefaultEnglishVoiceId);
    }

    private void BuildSttTierCards()
    {
        SttTierCardsHost.Children.Clear();
        _sttCards.Clear();

        foreach (var tier in VoiceModelCatalog.SttTiers)
        {
            bool alreadyOnDisk = !tier.IsNoneOption && File.Exists(VoiceModelCatalog.GetSttModelPath(tier.Id));
            bool selected = string.Equals(tier.Id, _selectedSttModelId, StringComparison.OrdinalIgnoreCase);

            var card = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(13, 9, 13, 9),
                Margin = new Thickness(0, 0, 0, 6),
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
                FontSize = 12.5,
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

            if (alreadyOnDisk)
                titleRow.Children.Add(MakePill("Already Installed ✓", "#0D2922", "#34D399"));

            left.Children.Add(titleRow);
            left.Children.Add(new TextBlock
            {
                Text = tier.Description,
                Foreground = BrushFrom("#94A3B8"),
                FontSize = 11.1,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2.5, 10, 0)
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
                UpdateSttDiskSpaceWarning();
            };

            _sttCards[tier.Id] = card;
            SttTierCardsHost.Children.Add(card);
        }

        UpdateSttDiskSpaceWarning();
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
                FontSize = 10.2,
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

    private void RefreshDiskSpaceIndicators()
    {
        UpdateInstallDriveSpace();
        UpdateSttDiskSpaceWarning();
    }

    private void UpdateInstallDriveSpace()
    {
        if (InstallDriveSpaceText is null) return;
        try
        {
            var path = InstallDirBox.Text.Trim();
            var root = Path.GetPathRoot(string.IsNullOrWhiteSpace(path) ? InstallerEngine.DefaultInstallDir : path);
            if (!string.IsNullOrWhiteSpace(root))
            {
                var drive = new DriveInfo(root);
                long free = drive.AvailableFreeSpace;
                bool low = free < 260_000_000L;
                InstallDriveSpaceText.Text = low
                    ? $"⚠ {root.TrimEnd('\\')} low space: {VoiceModelCatalog.FormatBytes(free)} free"
                    : $"{root.TrimEnd('\\')} {VoiceModelCatalog.FormatBytes(free)} free";
                InstallDriveSpaceText.Foreground = BrushFrom(low ? "#F59E0B" : "#34D399");
                return;
            }
        }
        catch { }
        InstallDriveSpaceText.Text = "";
    }

    private void UpdateSttDiskSpaceWarning()
    {
        if (ModelsDriveSpaceText is null || SttSpaceWarningBanner is null) return;
        try
        {
            var root = Path.GetPathRoot(VoiceModelCatalog.DefaultModelsRoot) ?? "C:\\";
            var drive = new DriveInfo(root);
            long free = drive.AvailableFreeSpace;
            ModelsDriveSpaceText.Text = $"{root.TrimEnd('\\')} {VoiceModelCatalog.FormatBytes(free)} free";

            var tier = VoiceModelCatalog.FindSttTier(_selectedSttModelId);
            bool alreadyExists = tier is not null && !tier.IsNoneOption && File.Exists(VoiceModelCatalog.GetSttModelPath(tier.Id));
            long needed = (tier is null || tier.IsNoneOption || alreadyExists) ? 0 : tier.SizeBytes + 80_000_000L;

            if (needed > 0 && free < needed)
            {
                ModelsDriveSpaceText.Foreground = BrushFrom("#F59E0B");
                SttSpaceWarningText.Text =
                    $"⚠ {root.TrimEnd('\\')} has {VoiceModelCatalog.FormatBytes(free)} free, but {tier!.DisplayName} needs ~{VoiceModelCatalog.FormatBytes(tier.SizeBytes)}. " +
                    "Free up space on that drive or select \"Skip for now\" and download the model later in Settings.";
                SttSpaceWarningBanner.Visibility = Visibility.Visible;
            }
            else
            {
                ModelsDriveSpaceText.Foreground = BrushFrom(free < 500_000_000L ? "#F59E0B" : "#64748B");
                SttSpaceWarningBanner.Visibility = Visibility.Collapsed;
            }
        }
        catch
        {
            SttSpaceWarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void InstallDirBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateInstallDriveSpace();

    private static string GetSelectedTag(System.Windows.Controls.ComboBox combo, string fallback) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private static void RefreshVoicesForCombo(System.Windows.Controls.ComboBox providerCombo, System.Windows.Controls.ComboBox voiceCombo, string lang, string defaultVoiceId)
    {
        var providerId = GetSelectedTag(providerCombo, VoiceModelCatalog.TtsProviderEdge);
        voiceCombo.Items.Clear();
        foreach (var v in VoiceModelCatalog.GetVoicesForLanguage(providerId, lang))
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

    private void ShowStep(int step)
    {
        _stepIndex = Math.Clamp(step, 1, 4);
        Step1Panel.Visibility = _stepIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = _stepIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = _stepIndex == 3 ? Visibility.Visible : Visibility.Collapsed;

        StyleRail(StepRail1, StepDot1, StepNum1, StepTitle1, "1", _stepIndex == 1, _stepIndex > 1);
        StyleRail(StepRail2, StepDot2, StepNum2, StepTitle2, "2", _stepIndex == 2, _stepIndex > 2);
        StyleRail(StepRail3, StepDot3, StepNum3, StepTitle3, "3", _stepIndex == 3, _stepIndex > 3);
        StyleRail(StepRail4, StepDot4, StepNum4, StepTitle4, "4", _stepIndex == 4, false);

        if (_stepIndex == 1)
        {
            HeaderTitle.Text = "Welcome & Installation Folder";
            HeaderSubtitle.Text = "Verify Google Antigravity CLI and choose where Desktop Pilot installs";
            FooterStepHint.Text = "Step 1 of 3 · You can change every setting later";
        }
        else if (_stepIndex == 2)
        {
            HeaderTitle.Text = "Speaking Voice (TTS Companion)";
            HeaderSubtitle.Text = "Mix & match Arabic and English voices — all 22 previews play instantly offline";
            FooterStepHint.Text = "Step 2 of 3 · Zero API keys · RAM-only audio";
        }
        else if (_stepIndex == 3)
        {
            HeaderTitle.Text = "Local Voice Transcriber (STT)";
            HeaderSubtitle.Text = "Pick your Whisper.net model tier and speech language mode";
            FooterStepHint.Text = "Step 3 of 3 · Ready to install";
            UpdateSttDiskSpaceWarning();
        }
        else
        {
            HeaderTitle.Text = "Installing Antigravity Desktop Pilot";
            HeaderSubtitle.Text = "Extracting files, verifying SHA-256 checksums, and saving your voice profile";
            FooterStepHint.Text = "Installing…";
        }

        if (!_isInstalling)
        {
            BackBtn.Visibility = _stepIndex is 2 or 3 ? Visibility.Visible : Visibility.Collapsed;
            NextBtn.Visibility = _stepIndex is 1 or 2 ? Visibility.Visible : Visibility.Collapsed;
            InstallBtn.Visibility = _stepIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void StyleRail(Border rail, Border dot, TextBlock num, TextBlock title, string numberText, bool active, bool completed)
    {
        if (active)
        {
            rail.Background = BrushFrom("#112238");
            rail.BorderBrush = BrushFrom("#38BDF8");
            dot.Background = BrushFrom("#0284C7");
            num.Text = numberText;
            num.Foreground = BrushFrom("#FFFFFF");
            title.Foreground = BrushFrom("#F8FAFC");
            title.FontWeight = FontWeights.SemiBold;
        }
        else if (completed)
        {
            rail.Background = BrushFrom("#0C1C19");
            rail.BorderBrush = BrushFrom("#134E4A");
            dot.Background = BrushFrom("#059669");
            num.Text = "✓";
            num.Foreground = BrushFrom("#FFFFFF");
            title.Foreground = BrushFrom("#A7F3D0");
            title.FontWeight = FontWeights.Medium;
        }
        else
        {
            rail.Background = System.Windows.Media.Brushes.Transparent;
            rail.BorderBrush = System.Windows.Media.Brushes.Transparent;
            dot.Background = BrushFrom("#1B263B");
            num.Text = numberText;
            num.Foreground = BrushFrom("#94A3B8");
            title.Foreground = BrushFrom("#94A3B8");
            title.FontWeight = FontWeights.Medium;
        }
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
        ShowPreviewFeedback($"Playing {voiceId}…");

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

            ShowPreviewFeedback(result.Played
                ? $"✓ Played {voiceId} (instant offline RAM preview)."
                : (result.Message ?? "Preview unavailable."));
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
    }

    private void ShowPreviewFeedback(string message)
    {
        PreviewStatusText.Text = message;
        PreviewFeedbackBanner.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isInstalling && _stepIndex > 1)
        {
            StopActivePreview();
            ShowStep(_stepIndex - 1);
        }
    }

    private void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        ErrorPanel.Visibility = Visibility.Collapsed;
        StopActivePreview();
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
            AgyCard.Background = BrushFrom("#0B1F1A");
            AgyCard.BorderBrush = BrushFrom("#10B981");
            AgyStatusTitle.Text = "✓ Google Antigravity CLI Detected";
            AgyStatusTitle.Foreground = BrushFrom("#6EE7B7");
            AgyStatusDetail.Text = agyPath;
            DownloadAgyBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            AgyCard.Background = BrushFrom("#261B0A");
            AgyCard.BorderBrush = BrushFrom("#F59E0B");
            AgyStatusTitle.Text = "⚠ Google Antigravity CLI Not Found";
            AgyStatusTitle.Foreground = BrushFrom("#FDE68A");
            AgyStatusDetail.Text = "Desktop Pilot uses your Google Antigravity login (zero API keys). Install & sign in to Antigravity before launching.";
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
            UpdateInstallDriveSpace();
        }
    }

    private async void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling) return;
        ErrorPanel.Visibility = Visibility.Collapsed;
        StopActivePreview();

        var targetDir = InstallDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            ShowError("Please select a valid installation folder.");
            return;
        }

        var sttId = _selectedSttModelId;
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
        ShowStep(4);
        ProgressPanel.Visibility = Visibility.Visible;
        FinishPanel.Visibility = Visibility.Collapsed;
        BackBtn.Visibility = Visibility.Collapsed;
        NextBtn.Visibility = Visibility.Collapsed;
        InstallBtn.Visibility = Visibility.Collapsed;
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
            CancelBtn.Visibility = Visibility.Collapsed;
            OpenFolderBtn.Visibility = Visibility.Visible;
            FinishBtn.Visibility = Visibility.Visible;
            HeaderTitle.Text = "Installation Complete";
            HeaderSubtitle.Text = "Everything is verified and ready to launch";
            FooterStepHint.Text = "✓ All components installed cleanly";
            StyleRail(StepRail4, StepDot4, StepNum4, StepTitle4, "4", active: false, completed: true);

            bool hasAgy = !string.IsNullOrWhiteSpace(InstallerEngine.FindAgyPath());
            FinishSummaryText.Text =
                $"Installed to: {targetDir}\n" +
                $"Transcriber (STT): {(downloadStt ? $"{sttId} ({opts.SttLanguageMode})" : "Skipped (add anytime in Settings)")}\n" +
                $"Speaking Voice (TTS): AR={opts.ArabicTtsProviderId}/{opts.ArabicVoiceId} · EN={opts.EnglishTtsProviderId}/{opts.EnglishVoiceId} ({opts.TtsActivationMode}, {opts.TtsSpeechRate:0.00}×)\n" +
                $"Offline Previews: All 22 clips installed locally\n" +
                $"Auto-Update Check: {(opts.EnableAutoUpdateCheck ? "Enabled" : "Disabled")} · Start with Windows: {(opts.StartWithWindows ? "Enabled" : "Disabled")}\n" +
                (hasAgy
                    ? "Google Antigravity CLI is ready."
                    : "Reminder: Finish installing & signing in to Google Antigravity before launching.");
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
        _isInstalling = false;
        ProgressPanel.Visibility = Visibility.Collapsed;
        FinishPanel.Visibility = Visibility.Collapsed;
        CancelBtn.Visibility = Visibility.Visible;
        CancelBtn.Content = "Cancel";
        ShowStep(3);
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
