using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using DesktopPilot.App.Native;
using DesktopPilot.App.UI;
using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Memory;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using DesktopPilot.Core.Settings;
using DesktopPilot.Core.Ui;
using DesktopPilot.Core.Updates;
using DesktopPilot.Core.Voice;

namespace DesktopPilot.App;

public partial class App : System.Windows.Application
{
    private NexusEngineHost? _nexusHost;
    private McpBridgeServer? _bridge;
    private AcpSessionClient? _acp;
    private OverlayWindow? _overlay;
    private PillWindow? _pill;
    private TrayController? _tray;
    private ToastNotifier? _toast;
    private MemoryViewerWindow? _memoryViewer;
    private SettingsWindow? _settingsWindow;
    private HudWindow? _hudWindow;
    private volatile bool _isHudOpen;
    private readonly HudSessionFeed _hudFeed = new();
    private HotkeyManager? _hotkeys;
    private AuditLogger? _audit;
    private SafetyPolicy? _policy;
    private AppMemoryStore? _memory;
    private SensitiveSessionState? _sensitiveState;
    private UserPreferencesStore? _prefsStore;
    private UserPreferences _prefs = new();
    private SessionQuotaTracker? _quota;
    private AccountUsageSnapshot? _lastQuotaSnapshot;
    private double _sessionUsed5h;
    private double _sessionUsedWeekly;
    private string _lastDeltaText = "--";
    private TaskAnalyticsStore? _analytics;
    private WhisperNetVoiceProvider? _voice;
    private VoiceOutputCoordinator? _tts;
    private readonly SentenceStreamBuffer _ttsSentenceBuffer = new();
    private readonly TaskDetourStack _detourStack = new();
    private CancellationTokenSource? _liveSteeringFallbackCts;
    private volatile bool _turnSpeakActive;
    private string? _activeTurnRawGoal;
    private WinMmAudioRecorder? _recorder;
    private readonly HandsFreeVoiceEngine _handsFreeEngine = new();
    private WinMmAudioRecorder? _handsFreeRecorder;
    private bool _handsFreeActive;
    private bool _isPttBusy;
    private volatile bool _turnActive;
    private Task? _activeTurnTask;
    private StringBuilder? _activeTurnBuffer;
    private TurnTelemetryRecorder? _activeTurnTelemetry;
    private DateTimeOffset _lastHudThoughtSyncUtc = DateTimeOffset.MinValue;
    private int _mcpToolCount;
    private int _turnToolCalls;
    private Mutex? _singleInstanceMutex;
    private GitHubReleaseUpdateCheckService? _updateService;
    private StartupShortcutManager? _startupManager;
    private CancellationTokenSource? _appShutdownCts;
    private string? _notifiedUpdateTag;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, exArgs) =>
        {
            var summary = DiagnosticErrorLogger.Shared.Log("AppDispatcher", exArgs.Exception);
            _audit?.Log("ui_unhandled_exception", new System.Text.Json.Nodes.JsonObject { ["error"] = exArgs.Exception.Message });
            _pill?.SetState("Error", "#EF4444", readyForInput: true, isThinkingOrActing: false);
            _pill?.SetOutput($"UI error: {summary}\nLog: {DiagnosticErrorLogger.Shared.CurrentLogFilePath}");
            _pill?.ShowModal(focusInput: false);
            exArgs.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, exArgs) =>
        {
            if (exArgs.ExceptionObject is Exception ex)
                DiagnosticErrorLogger.Shared.Log("AppDomainUnhandled", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, exArgs) =>
        {
            DiagnosticErrorLogger.Shared.Log("UnobservedTask", exArgs.Exception);
            exArgs.SetObserved();
        };

        if (e.Args.Contains("--doctor"))
        {
            var ok = await RunDoctorAsync();
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Contains("--voice-bench"))
        {
            string? customAudioDir = null;
            string? benchModelArg = null;
            bool compareModels = e.Args.Contains("--compare");
            for (int i = 0; i < e.Args.Length - 1; i++)
            {
                if (e.Args[i] == "--voice-bench" && !e.Args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    customAudioDir = e.Args[i + 1];
                else if (e.Args[i] == "--model" && !e.Args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    benchModelArg = e.Args[i + 1];
            }
            var ok = await RunVoiceBenchAsync(customAudioDir, benchModelArg, compareModels);
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Contains("--smoke-test"))
        {
            string? previewDir = null;
            for (int i = 0; i < e.Args.Length - 1; i++)
            {
                if (e.Args[i] == "--preview-states") previewDir = e.Args[i + 1];
            }
            var ok = await RunSmokeTestAsync(previewDir);
            Shutdown(ok ? 0 : 1);
            return;
        }

        _singleInstanceMutex = new Mutex(true, "Local\\AntigravityDesktopPilot_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "Antigravity Desktop Pilot is already running in the system tray.",
                "Antigravity Desktop Pilot",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        await StartInteractiveAsync();
    }

    private static string ResolveNexusExePath()
    {
        var baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "vendor", "nexus-windows", "NexusWindows.exe"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "vendor", "nexus-windows", "NexusWindows.exe"))
        ];
        return candidates.FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Pinned NexusWindows.exe not found under vendor/nexus-windows.");
    }

    private static string ResolveBridgeExePath()
    {
        var baseDir = AppContext.BaseDirectory;
        var path = Path.Combine(baseDir, "DesktopPilot.Bridge.exe");
        if (File.Exists(path)) return path;
        throw new FileNotFoundException($"DesktopPilot.Bridge.exe not found at '{path}'.");
    }

    private (string Path, SttModelTier? Tier) ResolveWhisperModel()
    {
        var (resolvedPath, tier) = VoiceModelCatalog.ResolveBestAvailableSttModel(
            _prefs.SelectedSttModelId,
            appBaseDir: AppContext.BaseDirectory);
        if (!string.IsNullOrWhiteSpace(resolvedPath))
            return (resolvedPath, tier);

        var expected = VoiceModelCatalog.GetSttModelPath(_prefs.SelectedSttModelId);
        return (expected, tier);
    }

    private async Task StartInteractiveAsync()
    {
        _audit = new AuditLogger();
        _prefsStore = new UserPreferencesStore();
        _prefs = _prefsStore.Load();
        _appShutdownCts = new CancellationTokenSource();
        _updateService = new GitHubReleaseUpdateCheckService();
        _startupManager = new StartupShortcutManager();
        _quota = new SessionQuotaTracker();
        _analytics = new TaskAnalyticsStore();
        _sensitiveState = new SensitiveSessionState();

        _policy = new SafetyPolicy
        {
            AllowGuardedVisualFallback = _prefs.VisualFallbackEnabled,
            AllowGuardedForeground = true
        };
        _memory = new AppMemoryStore();
        _memory.EnsureStarterMemories();
        var (whisperPath, _) = ResolveWhisperModel();
        _voice = new WhisperNetVoiceProvider(
            whisperPath,
            languageMode: _prefs.SttLanguageMode,
            knownAppsSupplier: () => _memory?.ListApps() ?? Array.Empty<string>(),
            isSensitiveSessionActive: () => _sensitiveState?.IsActive == true);
        if (_voice.IsAvailable) _ = _voice.WarmUpAsync();

        _handsFreeEngine.AllowVoiceBargeInWhileSpeaking = _prefs.AllowVoiceBargeInWhileSpeaking;
        _tts = new VoiceOutputCoordinator(
            [
                new EdgeNeuralTtsProvider(),
                new PiperTtsProvider(),
                new WindowsBuiltInTtsProvider()
            ],
            new Win32RamAudioPlayer());
        _ = _tts.WarmUpAsync(_prefs, isSensitiveSessionActive: false);
        _tts.SpeakingStateChanged += speaking =>
        {
            _handsFreeEngine.SetPilotSpeaking(speaking, DateTimeOffset.UtcNow);
            if (speaking)
                SyncHudState(HudOrbState.Speak, "SPEAKING");
            else if (!_turnActive && _bridge?.IsStopped != true)
                SyncHudState(HudOrbState.Idle, _sensitiveState?.IsActive == true ? "SENSITIVE STANDBY" : "STANDBY");
        };
        _tts.SentenceSpoken += (providerId, voiceId, fellBack) =>
        {
            _audit?.Log("tts_spoken", new System.Text.Json.Nodes.JsonObject
            {
                ["provider"] = providerId,
                ["voice"] = voiceId,
                ["fellBack"] = fellBack
            });
        };

        _overlay = new OverlayWindow();
        _overlay.DoubleEscStopRequested += TriggerEmergencyStop;
        _overlay.Show();
        _overlay.ClearIntent();

        _pill = new PillWindow();
        _pill.SetInitialPosition(_prefs.OrbLeft, _prefs.OrbTop);
        _pill.Show();
        _pill.SelectModelById(_prefs.SelectedModel);
        _pill.SetTtsModeState(_prefs.TtsActivationMode);
        _pill.SetState("Starting…", "#F59E0B", readyForInput: false);

        var pillHwnd = new WindowInteropHelper(_pill).Handle;
        _hotkeys = new HotkeyManager(pillHwnd);
        _hotkeys.TogglePressed += TogglePill;
        _hotkeys.EmergencyStopPressed += TriggerEmergencyStop;
        _hotkeys.PttPressed += async () => await TogglePttAsync();

        _tray = new TrayController(_audit, _memory.RootDirectory);
        _toast = new ToastNotifier(_tray, Dispatcher);
        _toast.ToastClicked += () => _pill.ShowModal(focusInput: true);
        _toast.ToastReplyReceived += async reply => await HandlePromptAsync(reply);
        _toast.UpdateToastClicked += OpenValidatedReleaseUrl;

        _tray.TogglePillRequested += TogglePill;
        _tray.NewSessionRequested += async () => await ResetSessionAsync();
        _tray.SensitiveSessionRequested += async () => await StartSensitiveSessionAsync();
        _tray.MemoryViewerRequested += OpenMemoryViewer;
        _tray.SettingsRequested += OpenSettingsWindow;
        _tray.ToggleVisualFallbackRequested += () => ToggleVisualFallback();
        _tray.ToggleBringToFrontRequested += ToggleBringToFront;
        _tray.ToggleToastsRequested += ToggleToasts;
        _tray.ToggleAutoAllowRequested += ToggleAutoAllow;
        _tray.ToggleAutoUpdateCheckRequested += ToggleAutoUpdateCheck;
        _tray.ToggleStartWithWindowsRequested += ToggleStartWithWindows;
        _tray.CheckForUpdatesNowRequested += async () => await RunUpdateCheckAsync(_appShutdownCts.Token, isManual: true);
        _tray.EmergencyStopRequested += TriggerEmergencyStop;
        _tray.ExitRequested += async () => await ShutdownCleanlyAsync();
        _tray.SyncToggleStates(
            _prefs.VisualFallbackEnabled,
            _prefs.BringLaunchedAppsToFront,
            _prefs.EnableWindowsToasts,
            false,
            _prefs.EnableAutoUpdateCheck,
            _startupManager.IsEnabled());

        _pill.StopRequested += TriggerEmergencyStop;
        _pill.UpdateReleaseOpenRequested += OpenValidatedReleaseUrl;
        _pill.PttToggleRequested += async () => await TogglePttAsync();
        _pill.NewSessionRequested += ResetSessionAsync;
        _pill.SensitiveSessionRequested += async () => await StartSensitiveSessionAsync();
        _pill.EndSensitiveSessionRequested += EndSensitiveSessionAsync;
        _pill.AutoAllowToggleRequested += ToggleAutoAllow;
        _pill.HudToggleRequested += ToggleHudWindow;
        _pill.TtsCycleRequested += CycleTtsActivationMode;
        _pill.SettingsRequested += OpenSettingsWindow;
        _pill.MemoryViewerRequested += OpenMemoryViewer;
        _pill.QuotaRefreshRequested += RefreshQuotaPanelAsync;
        _pill.VisualFallbackToggled += enabled => ToggleVisualFallback(enabled);
        _pill.PositionChanged += (left, top) =>
        {
            _prefs = _prefs with { OrbLeft = left, OrbTop = top };
            _prefsStore?.Save(_prefs);
        };
        _pill.ModelChanged += async modelId =>
        {
            _prefs = _prefs with { SelectedModel = modelId };
            _prefsStore?.Save(_prefs);
            if (_acp is not null) await _acp.SetModelAsync(modelId);
        };
        _pill.PromptSubmitted += HandlePromptAsync;

        try
        {
            _nexusHost = new NexusEngineHost(ResolveNexusExePath());
            await _nexusHost.StartAndWarmAsync();

            _bridge = new McpBridgeServer(new NexusMcpBackend(_nexusHost), _policy, _audit, _memory, keyBurstInjector: new Win32KeyBurstInjector(), sensitiveState: _sensitiveState, mouseBurstInjector: new Win32MouseBurstInjector());
            _bridge.BringLaunchedAppsToFront = _prefs.BringLaunchedAppsToFront;
            _bridge.LaunchedWindowActivated = WindowFocusHelper.BringToFront;
            _bridge.WindowRectResolver = WindowFocusHelper.TryGetWindowRect;
            _bridge.WindowProcessNameResolver = WindowFocusHelper.TryGetProcessNameByHwnd;
            _bridge.SensitiveImageCropper = SensitiveImageHelper.CropToScopeInRam;
            _bridge.VisionImageAnnotator = VisionGridStamper.StampCoordinateGrid;
            _bridge.VisionImageAnnotatorWithContext = VisionGridStamper.StampCoordinateGrid;
            _bridge.ElementFromPointResolver = NativeUiaHelper.TryGetElementAtPoint;
            _bridge.FrameThumbnailCapturer = FrameThumbnailHelper.Capture16x16Grayscale;
            _bridge.SensitiveSessionPaused += reason => Dispatcher.BeginInvoke(async () =>
            {
                bool resume = await _pill.RequestSensitiveActionAsync($"Sensitive Session paused: {reason} Click Allow to resume or Deny to end.");
                if (resume) _sensitiveState?.Resume();
                else await EndSensitiveSessionAsync();
            });
            _bridge.ScopeExpansionRequested += desc => Dispatcher.BeginInvoke(async () =>
            {
                bool allow = await _pill.RequestSensitiveActionAsync($"Scope expansion requested: {desc} Allow expanding to full window for this session?");
                if (allow && _sensitiveState?.ActiveScope is { } sc && WindowFocusHelper.TryGetWindowRect(sc.Hwnd) is { W: > 0, H: > 0 } wr)
                {
                    var fullRect = new ScopeRect(wr.X, wr.Y, wr.W, wr.H);
                    _sensitiveState.ExpandRect(fullRect);
                    _overlay?.SetScopeBorder(fullRect);
                }
            });
            _bridge.OverlayIntentRaised += intent =>
            {
                Dispatcher.BeginInvoke(() => _overlay.ShowIntent(intent));
                _hudFeed.AddAction(string.IsNullOrWhiteSpace(intent.Verb) ? "act" : intent.Verb, intent.Label);
                _hudWindow?.SetCornerAutoShrink(true);
                SyncHudState(HudOrbState.Tool, string.IsNullOrWhiteSpace(intent.Verb) ? "PILOT ACTING" : intent.Verb.ToUpperInvariant());
            };
            _bridge.BurstStepPulseRaised += pulse =>
            {
                Dispatcher.BeginInvoke(() => _overlay.ShowBurstStepPulse(pulse));
            };
            _bridge.ScreenWriteRequested += cmd => _overlay.ShowScreenMessage(cmd);
            _bridge.ScreenClearRequested += cmd => _overlay.ClearScreenMessage(cmd.IncludeCursor);
            _bridge.PilotCursorRequested += cmd => _overlay.MovePilotCursor(cmd);
            _bridge.SpeakStartSyncAsync = async (text, interrupt, ct) =>
            {
                if (_tts is null) return false;
                if (VoiceModelCatalog.NormalizeTtsActivationMode(_prefs.TtsActivationMode) == VoiceModelCatalog.TtsActivationMuted)
                    return false;
                _hudFeed.AddAction("speak", text.Length > 70 ? text[..70] + "…" : text);
                return await _tts.EnqueueLiveNarrationAsync(
                    text,
                    _prefs,
                    _sensitiveState?.IsActive == true,
                    interruptCurrent: interrupt,
                    startSyncTimeoutMs: VoiceOutputCoordinator.DefaultLiveStartSyncTimeoutMs,
                    ct: ct);
            };
            _bridge.SessionAutoAllowChanged += enabled =>
            {
                _pill.SetAutoAllowState(enabled);
                _tray?.SyncToggleStates(_prefs.VisualFallbackEnabled, _prefs.BringLaunchedAppsToFront, _prefs.EnableWindowsToasts, enabled);
            };
            _bridge.McpToolsListed += count =>
            {
                _mcpToolCount = count;
                _pill.SetFooter($"MCP: Ready ({count} tools) | Visual: {(_policy.AllowGuardedVisualFallback ? "ON" : "OFF")} | Toggle: {_hotkeys.ActiveToggleHotkey} | PTT: {_hotkeys.ActivePttHotkey} | E-Stop: {_hotkeys.ActiveStopHotkey}");
            };
            _bridge.ToolExecutionMeasured += (toolName, ms) => _activeTurnTelemetry?.RecordToolExecution(toolName, ms);
            _bridge.LiveSteeringDelivered += directive =>
            {
                CancelLiveSteeringFallbackTimer();
                _hudFeed.AddAction("steer", $"Delivered: {(directive.Length > 60 ? directive[..60] + "…" : directive)}");
                _pill?.AddStepChip("steered");
            };
            _bridge.ConfirmWithLeaseAsync = (_, reason, canLease) =>
                _isHudOpen && _hudWindow is { } hud
                    ? hud.RequestApprovalDecisionAsync(reason, canLease, _sensitiveState?.IsActive == true)
                    : _pill.RequestApprovalDecisionAsync(reason, canLease);
            _bridge.Start();

            _acp = new AcpSessionClient(memory: _memory)
            {
                UseMinimalCustomAgent = ResolveUseMinimalCustomAgent(_prefs.UseMinimalCustomAgent)
            };
            _acp.TextChunkReceived += chunk =>
            {
                _activeTurnTelemetry?.MarkFirstModelActivity();
                if (_activeTurnBuffer is null) return;
                _activeTurnBuffer.Append(chunk);
                _pill.SetOutput(_activeTurnBuffer.ToString());
                if (_turnSpeakActive && _tts is not null)
                {
                    foreach (var sentence in _ttsSentenceBuffer.Append(chunk))
                        _tts.EnqueueSentence(sentence, _prefs, _sensitiveState?.IsActive == true);
                }
            };
            _acp.ThoughtChunkReceived += thought =>
            {
                _activeTurnTelemetry?.MarkFirstModelActivity();
                _pill.SetThought(thought);
                _hudFeed.SetLiveThought(thought);
                var now = DateTimeOffset.UtcNow;
                if ((now - _lastHudThoughtSyncUtc).TotalMilliseconds >= 150)
                {
                    _lastHudThoughtSyncUtc = now;
                    SyncHudState(HudOrbState.Normal, "THINKING");
                }
            };
            _acp.ToolCallReceived += title =>
            {
                if (title.Contains(".gemini/antigravity-cli", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains(@".gemini\antigravity-cli", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                _activeTurnTelemetry?.MarkFirstModelActivity();
                _activeTurnTelemetry?.RecordLlmWaitGap();
                _turnToolCalls++;
                var shortTitle = title.Replace("MCP Tool ", "");
                _pill.AddStepChip(shortTitle);
                _pill.SetState($"Acting: {shortTitle}", "#38BDF8", readyForInput: false, isThinkingOrActing: true);
                if (shortTitle is "launch" or "windows" or "window" or "look" or "act" or "key_burst" or "repeat_until")
                {
                    _hudWindow?.SetCornerAutoShrink(true);
                }
                SyncHudState(HudOrbState.Tool, $"ACTING: {shortTitle.ToUpperInvariant()}");
            };
            _acp.PermissionRequested += async req =>
            {
                bool isPilot = IsPilotMcpTool(req.Title);
                bool allow;
                if (isPilot)
                {
                    allow = true;
                }
                else if (_sensitiveState?.IsActive == true)
                {
                    allow = false;
                }
                else if (_bridge.SessionAutoAllow)
                {
                    allow = true;
                    _audit.Log("acp_permission_auto_allowed", new System.Text.Json.Nodes.JsonObject { ["title"] = req.Title });
                }
                else
                {
                    var decision = await _pill.RequestApprovalDecisionAsync($"Non-pilot tool '{req.Title}'. Allow?", allowTaskOption: false);
                    if (decision == ApprovalDecision.AllowSession)
                    {
                        _bridge.SetSessionAutoAllow(true);
                        _audit.Log("acp_permission_auto_allowed", new System.Text.Json.Nodes.JsonObject { ["title"] = req.Title });
                    }
                    allow = decision != ApprovalDecision.Deny;
                }

                var opt = req.Options.FirstOrDefault(o =>
                    o.OptionId.Contains(allow ? "allow" : "deny", StringComparison.OrdinalIgnoreCase)).OptionId
                    ?? req.Options.LastOrDefault().OptionId
                    ?? "deny";
                req.Decision.TrySetResult(opt);
            };

            await _acp.StartAsync(ResolveBridgeExePath(), _bridge.Port, _bridge.AuthToken);
            if (!string.Equals(_acp.ActiveModel, _prefs.SelectedModel, StringComparison.OrdinalIgnoreCase))
                await _acp.SetModelAsync(_prefs.SelectedModel);

            _pill.SetState("Idle", "#38BDF8", readyForInput: true);
            _pill.SetVisualFallbackState(_policy.AllowGuardedVisualFallback);
            _pill.SetFooter($"MCP: {(_mcpToolCount > 0 ? $"{_mcpToolCount} tools" : "Connected")} | {_acp.ActiveModel} | Visual: {(_policy.AllowGuardedVisualFallback ? "ON" : "OFF")} | Focus: {(_bridge.BringLaunchedAppsToFront ? "ON" : "OFF")} | WDA: {_overlay.CaptureExcluded}");

            // Non-blocking background update check; never delays readiness or blocks UI.
            if (_prefs.EnableAutoUpdateCheck && _appShutdownCts is { } shutdownCts)
            {
                _ = RunUpdateCheckAsync(shutdownCts.Token, isManual: false);
            }
        }
        catch (Exception ex)
        {
            _audit.Log("startup_error", new System.Text.Json.Nodes.JsonObject { ["error"] = ex.Message });
            _pill.SetState("Error", "#EF4444", readyForInput: false);
            _pill.SetOutput(ex.Message);
        }
    }

    private async Task StartSensitiveSessionAsync()
    {
        if (_sensitiveState is null || _acp is null || _bridge is null || _audit is null || _pill is null || _overlay is null) return;
        if (_sensitiveState.IsActive)
        {
            await EndSensitiveSessionAsync();
            return;
        }

        var setup = new SensitiveSetupWindow();
        var scope = await setup.ShowAndConfigureAsync();
        if (scope is null) return;

        _pill.SetState("Starting Sensitive…", "#A855F7", readyForInput: false, isThinkingOrActing: true);
        _pill.ClearStepChips();
        _pill.ClearThought();
        _pill.SetOutput("");

        try
        {
            StopHandsFreeVoiceAndWipe();
            _bridge.SetSessionAutoAllow(false);
            _acp.IsSensitiveMode = true;
            await _acp.ResetSessionAsync();
            _bridge.ResetTurnState();
            _quota?.ResetSession();
            _audit.BeginSensitiveSession();
            _sensitiveState.Start(scope);
            _hudFeed.SetSensitiveMode(true);
            SyncHudState(HudOrbState.Idle, "SENSITIVE STANDBY");
            _overlay.SetScopeBorder(scope.Rect);
            _pill.SetSensitiveMode(true);
            _pill.SetState("Sensitive", "#A855F7", readyForInput: true, isThinkingOrActing: false);
            _pill.SetOutput("🔒 Sensitive Session active. Only the approved region is visible.");
            _pill.ShowModal(focusInput: true);
        }
        catch (Exception ex)
        {
            await EndSensitiveSessionAsync();
            _pill.SetState("Error", "#EF4444", readyForInput: true, isThinkingOrActing: false);
            _pill.SetOutput($"Sensitive Session start failed: {ex.Message}");
        }
    }

    private Task? _pendingSensitiveResetTask;

    private async Task EndSensitiveSessionAsync()
    {
        var resetTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingSensitiveResetTask = resetTcs.Task;
        try
        {
            StopHandsFreeVoiceAndWipe();
            var sensitiveSessionId = _acp?.SessionId;
            _bridge?.EndSensitiveSessionAndClear();
            _hudFeed.SetSensitiveMode(false);
            if (_bridge?.IsStopped != true && !_turnActive)
                SyncHudState(HudOrbState.Idle, "STANDBY");
            _overlay?.SetScopeBorder(null);
            _pill?.SetSensitiveMode(false);
            if (_acp is not null)
            {
                _acp.IsSensitiveMode = false;
                try { await _acp.ResetSessionAsync(); } catch { }
            }
            _ = AcpSessionClient.DeleteConversationAsync(sensitiveSessionId);
            // Never overwrite "STOPPED" or an active turn with "Idle" on delayed teardown.
            if (_bridge?.IsStopped != true && !_turnActive)
            {
                _pill?.SetState("Idle", "#38BDF8", readyForInput: true, isThinkingOrActing: false);
                _pill?.SetOutput("Sensitive Session ended and local state cleared.");
            }
        }
        finally
        {
            resetTcs.TrySetResult();
            if (ReferenceEquals(_pendingSensitiveResetTask, resetTcs.Task))
                _pendingSensitiveResetTask = null;
        }
    }

    private void OpenMemoryViewer()
    {
        if (_memory is null) return;
        Dispatcher.Invoke(() =>
        {
            if (_memoryViewer is { IsLoaded: true })
            {
                _memoryViewer.Activate();
                return;
            }
            _memoryViewer = new MemoryViewerWindow(_memory);
            _memoryViewer.Closed += (_, _) => _memoryViewer = null;
            _memoryViewer.Show();
        });
    }

    private void OpenSettingsWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (_settingsWindow is { IsLoaded: true })
            {
                _settingsWindow.Activate();
                return;
            }
            _settingsWindow = new SettingsWindow(_prefs, _tts, () => _voice?.ProviderName ?? "Whisper.net (not loaded)");
            _settingsWindow.PreferencesApplied += ApplyUpdatedPreferencesAsync;
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        });
    }

    private async Task ApplyUpdatedPreferencesAsync(UserPreferences updated)
    {
        bool sttModelChanged = !string.Equals(_prefs.SelectedSttModelId, updated.SelectedSttModelId, StringComparison.OrdinalIgnoreCase);
        bool ttsVoiceChanged =
            !string.Equals(_prefs.EnglishTtsProviderId, updated.EnglishTtsProviderId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_prefs.EnglishVoiceId, updated.EnglishVoiceId, StringComparison.OrdinalIgnoreCase);
        _prefs = updated;
        _prefsStore?.Save(_prefs);

        if (ttsVoiceChanged && _tts is not null)
            _ = _tts.WarmUpAsync(_prefs, _sensitiveState?.IsActive == true);

        if (_policy is not null)
            _policy.AllowGuardedVisualFallback = _prefs.VisualFallbackEnabled;
        if (_bridge is not null)
            _bridge.BringLaunchedAppsToFront = _prefs.BringLaunchedAppsToFront;
        _handsFreeEngine.AllowVoiceBargeInWhileSpeaking = _prefs.AllowVoiceBargeInWhileSpeaking;

        if (_voice is not null)
        {
            _voice.LanguageMode = _prefs.SttLanguageMode;
            if (sttModelChanged)
            {
                var (newPath, _) = ResolveWhisperModel();
                await _voice.ReloadModelAsync(newPath, _prefs.SttLanguageMode);
            }
        }

        _pill?.SetVisualFallbackState(_prefs.VisualFallbackEnabled);
        _pill?.SetTtsModeState(_prefs.TtsActivationMode);
        _tray?.SyncToggleStates(
            _prefs.VisualFallbackEnabled,
            _prefs.BringLaunchedAppsToFront,
            _prefs.EnableWindowsToasts,
            _bridge?.SessionAutoAllow == true,
            autoUpdateCheck: _prefs.EnableAutoUpdateCheck);
        SyncHudState(HudOrbState.Idle, _sensitiveState?.IsActive == true ? "SENSITIVE STANDBY" : "STANDBY");
    }

    private void CycleTtsActivationMode()
    {
        var next = VoiceModelCatalog.NormalizeTtsActivationMode(_prefs.TtsActivationMode) switch
        {
            VoiceModelCatalog.TtsActivationVoiceOnly => VoiceModelCatalog.TtsActivationAlways,
            VoiceModelCatalog.TtsActivationAlways => VoiceModelCatalog.TtsActivationMuted,
            _ => VoiceModelCatalog.TtsActivationVoiceOnly
        };
        if (next == VoiceModelCatalog.TtsActivationMuted)
            _tts?.InterruptImmediately();
        _prefs = _prefs with { TtsActivationMode = next };
        _prefsStore?.Save(_prefs);
        _pill?.SetTtsModeState(next);
        var label = next switch
        {
            VoiceModelCatalog.TtsActivationAlways => "ALWAYS SPEAK",
            VoiceModelCatalog.TtsActivationMuted => "MUTED",
            _ => "SMART AUTO (Voice-Triggered)"
        };
        _pill?.SetFooter($"🔊 Speaking Voice: {label}");
        SyncHudState(HudOrbState.Idle, _sensitiveState?.IsActive == true ? "SENSITIVE STANDBY" : "STANDBY");
    }

    private async Task RefreshQuotaPanelAsync()
    {
        if (_pill is null || _quota is null || _acp is null) return;
        _pill.UpdateSessionQuota(_quota, _acp.ActiveModel, _prefs.SessionTokenWarningThreshold);
        if (_analytics is not null)
            _pill.UpdateModelAnalytics(_analytics.GetModelSummaries());
        _pill.SetAccountQuotaLoading();
        var snap = await AgyUsageClient.FetchAsync();
        _pill.UpdateAccountQuota(snap);
    }

    private void ToggleBringToFront()
    {
        if (_bridge is null) return;
        _bridge.BringLaunchedAppsToFront = !_bridge.BringLaunchedAppsToFront;
        _prefs = _prefs with { BringLaunchedAppsToFront = _bridge.BringLaunchedAppsToFront };
        _prefsStore?.Save(_prefs);
        _tray?.SyncToggleStates(_prefs.VisualFallbackEnabled, _prefs.BringLaunchedAppsToFront, _prefs.EnableWindowsToasts, _bridge.SessionAutoAllow);
        _pill?.SetFooter($"Launch Focus: {(_bridge.BringLaunchedAppsToFront ? "ON" : "OFF")} | Visual: {(_policy?.AllowGuardedVisualFallback == true ? "ON" : "OFF")}");
    }

    private void ToggleToasts()
    {
        _prefs = _prefs with { EnableWindowsToasts = !_prefs.EnableWindowsToasts };
        _prefsStore?.Save(_prefs);
        _tray?.SyncToggleStates(_prefs.VisualFallbackEnabled, _prefs.BringLaunchedAppsToFront, _prefs.EnableWindowsToasts, _bridge?.SessionAutoAllow == true);
        _pill?.SetFooter($"Windows Toasts: {(_prefs.EnableWindowsToasts ? "ON" : "OFF")}");
    }

    private void ToggleAutoUpdateCheck()
    {
        _prefs = _prefs with { EnableAutoUpdateCheck = !_prefs.EnableAutoUpdateCheck };
        _prefsStore?.Save(_prefs);
        _tray?.SyncToggleStates(
            _prefs.VisualFallbackEnabled,
            _prefs.BringLaunchedAppsToFront,
            _prefs.EnableWindowsToasts,
            _bridge?.SessionAutoAllow == true,
            autoUpdateCheck: _prefs.EnableAutoUpdateCheck);
        _pill?.SetFooter($"Auto-Update Check: {(_prefs.EnableAutoUpdateCheck ? "ON" : "OFF")}");
    }

    private void ToggleStartWithWindows()
    {
        if (_startupManager is null) return;
        bool targetState = !_startupManager.IsEnabled();
        var result = _startupManager.SetEnabled(targetState);
        bool actualState = _startupManager.IsEnabled();
        _tray?.SyncToggleStates(
            _prefs.VisualFallbackEnabled,
            _prefs.BringLaunchedAppsToFront,
            _prefs.EnableWindowsToasts,
            _bridge?.SessionAutoAllow == true,
            startWithWindows: actualState);
        _pill?.SetFooter(result.Success
            ? $"Start with Windows: {(actualState ? "ON" : "OFF")}"
            : $"Start with Windows failed: {result.Error}");
    }

    private async Task RunUpdateCheckAsync(CancellationToken ct, bool isManual)
    {
        if (_updateService is null) return;
        try
        {
            var currentVersion = SemVer.FromAssembly(typeof(App).Assembly);
            var enabled = isManual || _prefs.EnableAutoUpdateCheck;
            var result = await _updateService.CheckForUpdateAsync(enabled, currentVersion, ct);

            if (ct.IsCancellationRequested)
                return;

            var isSensitive = _sensitiveState?.IsActive == true;
            var decision = UpdateNotificationPolicy.Evaluate(
                result,
                isSensitiveSessionActive: isSensitive,
                alreadyNotifiedTag: isManual ? null : _notifiedUpdateTag);

            if (decision.ShouldNotify && decision.ReleaseTag is not null && decision.ReleaseUrl is not null)
            {
                _notifiedUpdateTag = decision.ReleaseTag;
                _pill?.ShowUpdateBanner(decision.ReleaseTag, decision.ReleaseUrl);
                if (_prefs.EnableWindowsToasts && _sensitiveState?.IsActive != true)
                {
                    _toast?.ShowUpdateToast(decision.Title!, decision.Message!, decision.ReleaseUrl);
                }
                return;
            }

            if (isManual && !isSensitive)
            {
                var statusMsg = result.Status == UpdateCheckStatus.UpToDate
                    ? $"Up to date (v{currentVersion})."
                    : "Unable to check for updates right now.";
                _pill?.SetFooter(statusMsg);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
        catch (Exception ex)
        {
            DiagnosticErrorLogger.Shared.Log("UpdateCheck", ex);
        }
    }

    private static void OpenValidatedReleaseUrl(string url)
    {
        if (!GitHubReleaseUpdateCheckService.IsAllowedReleaseUrl(url))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagnosticErrorLogger.Shared.Log("OpenReleaseUrl", ex);
        }
    }

    private void ToggleAutoAllow()
    {
        if (_bridge is null || _pill is null) return;
        if (_sensitiveState?.IsActive == true)
        {
            _pill.SetOutput("Session Auto-Allow cannot be enabled while Sensitive Session is active.");
            _pill.ShowModal(focusInput: false);
            return;
        }

        bool next = !_bridge.SessionAutoAllow;
        _bridge.SetSessionAutoAllow(next);
        if (!_turnActive)
        {
            _pill.SetState(next ? "Auto-Allow" : "Idle", next ? "#F59E0B" : "#38BDF8", readyForInput: true, isThinkingOrActing: false);
        }
        _pill.SetFooter(next
            ? "⚡ Session Auto-Allow ON — permissions skipped until New Session, E-Stop (Ctrl+Alt+F12), or Exit"
            : "Session Auto-Allow OFF — normal confirmation gates active");
    }

    private async Task<string?> TryRunLocalBrowserFastPathAsync(BrowserFastPathIntent intent, TurnTelemetryRecorder telemetry)
    {
        if (_bridge is null || _sensitiveState?.IsActive == true) return null;
        try
        {
            var fpSw = Stopwatch.StartNew();
            _hudWindow?.SetCornerAutoShrink(true);
            _pill?.AddStepChip($"fast-open {intent.BrowserApp}");
            _overlay?.ShowTopStatus($"fast-open {intent.BrowserApp}", CursorMood.Acting, stepNumber: 1, showEscHint: true);

            // Execute through McpBridgeServer so SafetyPolicy, AuditLogger, hwnd resolution, and focus all apply!
            var launchResp = await _bridge.ProcessJsonRpcAsync(new System.Text.Json.Nodes.JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 90001,
                ["method"] = "tools/call",
                ["params"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = "launch",
                    ["arguments"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["app"] = intent.BrowserApp,
                        ["args"] = intent.Url,
                        ["wait_s"] = 2
                    }
                }
            }, CancellationToken.None);

            if (launchResp?["error"] is not null) return null;

            var launchText = launchResp?["result"]?["content"]?[0]?["text"]?.GetValue<string?>() ?? "";
            var m = System.Text.RegularExpressions.Regex.Match(launchText, @"hwnd=(\d+)");
            long hwnd = (m.Success && long.TryParse(m.Groups[1].Value, out var parsedHwnd) && parsedHwnd > 0) ? parsedHwnd : 0;

            // Cold-starting browsers can take >2s to create their top-level HWND; retry windows(filter) once before bailing
            if (hwnd <= 0)
            {
                await Task.Delay(1200);
                var winResp = await _bridge.ProcessJsonRpcAsync(new System.Text.Json.Nodes.JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 90003,
                    ["method"] = "tools/call",
                    ["params"] = new System.Text.Json.Nodes.JsonObject
                    {
                        ["name"] = "windows",
                        ["arguments"] = new System.Text.Json.Nodes.JsonObject { ["filter"] = intent.BrowserApp }
                    }
                }, CancellationToken.None);
                var winText = winResp?["result"]?["content"]?[0]?["text"]?.GetValue<string?>() ?? "";
                var wm = System.Text.RegularExpressions.Regex.Match(winText, @"""hwnd""\s*:\s*(\d+)");
                if (wm.Success && long.TryParse(wm.Groups[1].Value, out var foundHwnd) && foundHwnd > 0)
                    hwnd = foundHwnd;
            }

            if (hwnd <= 0)
                return null;

            var lookArgs = new System.Text.Json.Nodes.JsonObject
            {
                ["window"] = hwnd,
                ["show"] = "elements",
                ["max_elements"] = 45
            };
            if (!string.IsNullOrWhiteSpace(intent.SearchQuery))
                lookArgs["query"] = intent.SearchQuery;

            var lookResp = await _bridge.ProcessJsonRpcAsync(new System.Text.Json.Nodes.JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 90002,
                ["method"] = "tools/call",
                ["params"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["name"] = "look",
                    ["arguments"] = lookArgs
                }
            }, CancellationToken.None);

            fpSw.Stop();
            telemetry.RecordToolExecution("local_browser_fastpath", fpSw.ElapsedMilliseconds);
            var uiaText = lookResp?["result"]?["content"]?[0]?["text"]?.GetValue<string?>() ?? "";
            if (uiaText.Length > 2600) uiaText = uiaText[..2600] + "…";

            return $"[PRE_EXECUTED_BROWSER_CONTEXT: DesktopPilot ALREADY opened {intent.BrowserApp} to {intent.Url} locally in {fpSw.ElapsedMilliseconds}ms (hwnd={hwnd}). DO NOT call launch() or windows() again — act directly on the live UIA elements below!]\n{uiaText}";
        }
        catch (Exception ex)
        {
            DiagnosticErrorLogger.Shared.Log("LocalBrowserFastPath", ex);
            return null;
        }
    }

    private static bool ResolveUseMinimalCustomAgent(bool defaultValue)
    {
        var env = Environment.GetEnvironmentVariable("PILOT_CUSTOM_AGENT");
        if (string.Equals(env, "0", StringComparison.Ordinal) || string.Equals(env, "false", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(env, "1", StringComparison.Ordinal) || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            return true;
        return defaultValue;
    }

    private static bool IsPilotMcpTool(string title) => SafetyPolicy.IsPilotMcpToolTitle(title);

    private async Task ResetSessionAsync()
    {
        if (_acp is null || _pill is null) return;
        if (_sensitiveState?.IsActive == true)
        {
            await EndSensitiveSessionAsync();
            return;
        }
        _tts?.InterruptImmediately();
        _detourStack.Clear();
        CancelLiveSteeringFallbackTimer();
        _bridge?.SetSessionAutoAllow(false);
        _overlay?.ClearAllVisuals();
        _pill.SetState("Resetting…", "#F59E0B", readyForInput: false, isThinkingOrActing: true);
        _pill.ClearStepChips();
        _pill.ClearThought();
        _pill.SetOutput("");
        try
        {
            await _acp.ResetSessionAsync();
            _pendingSensitiveResetTask = null;
            _bridge?.ResetTurnState();
            _quota?.ResetSession();
            _sessionUsed5h = 0;
            _sessionUsedWeekly = 0;
            _lastDeltaText = "--";
            _pill.SetQuotaWarning(false);
            _pill.SetState("Idle", "#38BDF8", readyForInput: true, isThinkingOrActing: false);
            _pill.SetOutput("New session ready.");
            if (_quota is not null)
            {
                _pill.SetFooter(_quota.FormatCompactSummary(_acp.ActiveModel));
                _pill.UpdateSessionQuota(_quota, _acp.ActiveModel, _prefs.SessionTokenWarningThreshold);
            }
        }
        catch (Exception ex)
        {
            _pill.SetState("Error", "#EF4444", readyForInput: true, isThinkingOrActing: false);
            _pill.SetOutput($"Session reset failed: {ex.Message}");
        }
    }

    private void ToggleVisualFallback(bool? explicitState = null)
    {
        if (_policy is null || _pill is null || _hotkeys is null) return;
        _policy.AllowGuardedVisualFallback = explicitState ?? !_policy.AllowGuardedVisualFallback;
        _prefs = _prefs with { VisualFallbackEnabled = _policy.AllowGuardedVisualFallback };
        _prefsStore?.Save(_prefs);
        _tray?.SyncToggleStates(_prefs.VisualFallbackEnabled, _prefs.BringLaunchedAppsToFront, _prefs.EnableWindowsToasts, _bridge?.SessionAutoAllow == true);
        _pill.SetVisualFallbackState(_policy.AllowGuardedVisualFallback);
        _pill.SetFooter($"MCP: {_mcpToolCount} tools | Visual: {(_policy.AllowGuardedVisualFallback ? "ON" : "OFF")} | Toggle: {_hotkeys.ActiveToggleHotkey} | PTT: {_hotkeys.ActivePttHotkey} | E-Stop: {_hotkeys.ActiveStopHotkey}");
    }

    private Task HandlePromptAsync(string prompt) => HandlePromptAsync(prompt, triggeredByVoice: false);

    private async Task HandlePromptAsync(string prompt, bool triggeredByVoice)
    {
        if (_acp is null || _bridge is null || _pill is null || _overlay is null || _nexusHost is null) return;

        var slashCmd = SlashCommandRouter.TryParse(prompt);
        if (slashCmd != SlashCommandKind.None)
        {
            await HandleSlashCommandAsync(slashCmd);
            return;
        }

        // Wait (bounded) until cleanup for all earlier Emergency Stops finishes before capturing
        // CurrentSequence, so a queued stop cannot cancel a prompt admitted during its cleanup wait.
        if (!await _emergencyStop.WaitForCleanupIdleAsync(TimeSpan.FromSeconds(5)))
        {
            _pill.SetState("Error", "#EF4444", readyForInput: true, isThinkingOrActing: false);
            _pill.SetOutput("Emergency Stop cleanup is still finishing; please retry in a moment.");
            _pill.ShowModal(focusInput: false);
            return;
        }

        var entryStopGen = _emergencyStop.CurrentSequence;

        // Bound wait on any in-flight Sensitive Session ACP reset BEFORE turn admission / steering
        // so a new prompt never uses the pre-reset sensitive session and cannot block indefinitely.
        if (_pendingSensitiveResetTask is { IsCompleted: false } pendingReset)
        {
            var outcome = await EmergencyStopCoordinator.WaitPendingResetAsync(
                pendingReset,
                getCurrentReset: () => _pendingSensitiveResetTask,
                clearIfCurrent: t =>
                {
                    if (ReferenceEquals(_pendingSensitiveResetTask, t))
                        _pendingSensitiveResetTask = null;
                },
                invalidateAcpAsync: async () => await _acp.InvalidateProcessAsync(),
                timeout: TimeSpan.FromSeconds(5));

            if (outcome == PendingResetWaitOutcome.SupersededBeforeTimeout)
                return;

            if (outcome == PendingResetWaitOutcome.TimedOutAndInvalidated)
            {
                if (_emergencyStop.CurrentSequence == entryStopGen)
                {
                    _pill.SetState("Error", "#EF4444", readyForInput: true, isThinkingOrActing: false);
                    _pill.SetOutput("Previous Sensitive Session reset timed out. ACP session was invalidated; please retry your prompt.");
                    _pill.ShowModal(focusInput: false);
                }
                return;
            }
        }

        // Discard prompts whose stop generation changed while waiting on reset;
        // prompts submitted AFTER Emergency Stop captured the new generation and proceed normally.
        if (_emergencyStop.CurrentSequence != entryStopGen)
            return;

        if (_turnActive)
        {
            _pill.SetState("Steering…", "#F59E0B", readyForInput: false, isThinkingOrActing: true);
            await _acp.CancelAsync();
            if (_activeTurnTask is not null)
            {
                await Task.WhenAny(_activeTurnTask, Task.Delay(2500));
            }
            if (_emergencyStop.CurrentSequence != entryStopGen)
                return;
        }

        _turnActive = true;
        _handsFreeEngine.IsPilotBusy = true;
        _activeTurnRawGoal = prompt;
        _tts?.InterruptImmediately();
        _ttsSentenceBuffer.Reset();
        _turnSpeakActive = VoiceOutputCoordinator.ShouldSpeakForTurn(_prefs, triggeredByVoice) ||
            (VoiceModelCatalog.NormalizeTtsActivationMode(_prefs.TtsActivationMode) != VoiceModelCatalog.TtsActivationMuted &&
             AcpSessionClient.PromptRequestsLiveSpeech(prompt));
        CancelLiveSteeringFallbackTimer();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeTurnTask = tcs.Task;

        _bridge.IsStopped = false;
        _bridge.ResetTurnState();
        _turnToolCalls = 0;
        _activeTurnBuffer = new StringBuilder();
        _pill.ClearStepChips();
        _pill.ClearThought();
        _pill.SetThinkingMode();
        _pill.SetBusyMode(true);
        _pill.SetOutput("");
        _overlay.SetDoubleEscWatch(true);
        _overlay.ShowCursorThinking(
            _sensitiveState?.IsActive == true ? "scoped thinking…" : "looking / reading screen",
            _sensitiveState?.IsActive == true ? CursorMood.Sensitive : CursorMood.Thinking);
        _hudFeed.AddTranscript("YOU", _sensitiveState?.IsActive == true ? "[Redacted Prompt]" : prompt);
        SyncHudState(HudOrbState.Normal, "PROCESSING");

        var turnSw = Stopwatch.StartNew();
        var telemetry = new TurnTelemetryRecorder();
        _activeTurnTelemetry = telemetry;
        var beforeQuotaTask = AgyUsageClient.FetchAsync(timeoutSeconds: 12);

        try
        {
            bool engineCrashed = !_nexusHost.IsRunning || !_acp.IsRunning;
            var startupSw = Stopwatch.StartNew();
            if (!_nexusHost.IsRunning)
                await _nexusHost.StartAndWarmAsync();
            if (!_acp.IsRunning)
                await _acp.ResetSessionAsync();
            startupSw.Stop();
            telemetry.MarkAcpStartupFinished(engineCrashed ? startupSw.ElapsedMilliseconds : 0, engineCrashed);

            if (engineCrashed && _sensitiveState?.IsActive == true)
            {
                await EndSensitiveSessionAsync();
                _pill.SetBusyMode(false);
                _pill.SetOutput("Engine recovered after interruption — Sensitive Session was ended for safety.");
                _pill.ShowModal(focusInput: false);
                return;
            }

            if (_sensitiveState?.ActiveScope is { } activeScope && activeScope.RedactionOptions.RedactPrompts)
            {
                prompt = _sensitiveState.Redactor.Redact(prompt, activeScope.RedactionOptions);
            }

            var rawUserPrompt = prompt;
            var activeProcessName = _sensitiveState?.IsActive == true
                ? null
                : WindowFocusHelper.TryGetTopExternalProcessName();

            // Local Zero-LLM Browser Fast-Path (strictly disabled in Sensitive Session):
            // Opens the browser + URL and pre-reads UIA locally (~2s, 0 LLM calls) to skip 3-4 cloud round-trips!
            if (_sensitiveState?.IsActive != true &&
                BrowserFastPathParser.TryParse(prompt, out var fastBrowser) &&
                fastBrowser is not null)
            {
                var preContext = await TryRunLocalBrowserFastPathAsync(fastBrowser, telemetry);
                if (!string.IsNullOrWhiteSpace(preContext))
                    prompt = $"{preContext}\n\n[User Request]\n{prompt}";
            }

            prompt = AdhdPromptFormatter.Apply(prompt, _prefs.AdhdModeEnabled);
            var voiceHint = AcpSessionClient.BuildVoiceReplyHint(_prefs.TtsReplyLanguage, _prefs.TtsStyle, _turnSpeakActive);
            var (stopReason, usage) = await _acp.SendPromptAsync(prompt, activeProcessName: activeProcessName, voiceReplyHint: voiceHint);
            turnSw.Stop();

            if (_turnSpeakActive && _tts is not null && _bridge?.IsStopped != true)
            {
                foreach (var tailSentence in _ttsSentenceBuffer.Flush())
                    _tts.EnqueueSentence(tailSentence, _prefs, _sensitiveState?.IsActive == true);
            }

            bool inSensitive = _sensitiveState?.IsActive == true;
            var activeModelId = _acp.ActiveModel;
            var turnDurationMs = turnSw.ElapsedMilliseconds;
            var toolCallsThisTurn = _turnToolCalls;
            var turnTraceSnapshot = (!inSensitive && _bridge?.IsStopped != true && string.Equals(stopReason, "end_turn", StringComparison.OrdinalIgnoreCase))
                ? _bridge?.TakeTurnTraceSnapshot()
                : null;

            // Show result & restore Ready state IMMEDIATELY — never block turn end on AgyUsageClient.FetchAsync!
            _overlay.SetDoubleEscWatch(false);
            _overlay.ClearIntent();
            _pill.ClearThought();
            _pill.SetBusyMode(false);
            var replySummary = _activeTurnBuffer.Length == 0 ? $"Done ({stopReason})." : _activeTurnBuffer.ToString();
            _hudFeed.SetLiveThought("");
            _hudFeed.SetLiveVoiceTranscript("");
            _hudFeed.AddTranscript("PILOT", replySummary);

            if (_bridge?.IsStopped != true)
            {
                _overlay.ShowTopStatus("done", CursorMood.Done, stepNumber: 0, showEscHint: false);
                _ = Task.Delay(1600).ContinueWith(_ =>
                {
                    if (_bridge?.IsStopped != true)
                        _overlay?.HideTopStatus();
                });

                if (inSensitive)
                    _pill.SetState("Sensitive", "#A855F7", readyForInput: true, isThinkingOrActing: false);
                else if (_bridge?.SessionAutoAllow == true)
                    _pill.SetState("Auto-Allow", "#F59E0B", readyForInput: true, isThinkingOrActing: false);
                else
                    _pill.SetState("Idle", "#38BDF8", readyForInput: true, isThinkingOrActing: false);

                if (_activeTurnBuffer.Length == 0) _pill.SetOutput(replySummary);
                _hudWindow?.SetCornerAutoShrink(false);
                SyncHudState(HudOrbState.Success, "DONE");
                _ = Task.Delay(1800).ContinueWith(_ =>
                {
                    if (_bridge?.IsStopped != true)
                        SyncHudState(HudOrbState.Idle, inSensitive ? "SENSITIVE STANDBY" : "STANDBY");
                });
            }

            if (usage is not null && _quota is not null)
            {
                _quota.RecordTurn(usage);
                var health = _quota.GetContextHealth(_prefs.SessionTokenWarningThreshold);
                _pill.SetQuotaWarning(health == "Reset Recommended",
                    health == "Reset Recommended" ? $"Session {_quota.SessionTotalTokens:N0} tokens — click + New to reset context" : null);
                _pill.SetFooter($"{_quota.FormatCompactSummary(activeModelId)} | {turnDurationMs / 1000.0:0.1}s | {health}");
                _pill.UpdateSessionQuota(_quota, activeModelId, _prefs.SessionTokenWarningThreshold);
            }
            else
            {
                _pill.SetFooter($"{activeModelId} | {turnDurationMs / 1000.0:0.1}s");
            }

            _pill.ShowModal(focusInput: false);
            if (_prefs.EnableWindowsToasts)
            {
                if (inSensitive)
                    _toast?.ShowToast("Desktop Pilot", "Sensitive task finished.", withReplyBox: false);
                else
                    _toast?.ShowToast("Desktop Pilot", replySummary, withReplyBox: true);
            }
            else
            {
                _tray?.ShowBalloon("Desktop Pilot", inSensitive ? "Sensitive task finished." : $"Finished ({stopReason}).");
            }

            // Non-blocking background quota + telemetry analytics + Living App Memory auto-distillation
            var promptCopy = prompt;
            _ = Task.Run(async () =>
            {
                if (!inSensitive && _memory is not null && turnTraceSnapshot is { Entries.Count: > 0 } snap)
                {
                    try
                    {
                        var distillApp = snap.DetectedApp ?? _memory.DetectAppHint(rawUserPrompt, activeProcessName);
                        if (!string.IsNullOrWhiteSpace(distillApp))
                        {
                            var distilled = AppMemoryDistiller.DistillAndSave(
                                _memory,
                                distillApp,
                                snap.DetectedVersion,
                                rawUserPrompt,
                                snap.Entries,
                                isSensitiveMode: inSensitive);
                            if (distilled.SectionsUpdated > 0)
                            {
                                _audit?.Log("memory_auto_distilled", new System.Text.Json.Nodes.JsonObject
                                {
                                    ["app"] = distilled.AppName,
                                    ["sections"] = distilled.SectionsUpdated
                                });
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        DiagnosticErrorLogger.Shared.Log("AppMemoryDistiller.PostTurn", ex);
                    }
                }

                try
                {
                    var fetchSw = Stopwatch.StartNew();
                    var beforeQuota = await beforeQuotaTask;
                    var afterQuota = await AgyUsageClient.FetchAsync(timeoutSeconds: 12);
                    fetchSw.Stop();
                    telemetry.RecordFetchUsage(fetchSw.ElapsedMilliseconds);

                    if (string.IsNullOrWhiteSpace(afterQuota.Error) && afterQuota.Groups.Count > 0)
                        _lastQuotaSnapshot = afterQuota;

                    var (d5h, dWk, r5h, rWk) = TaskAnalyticsStore.ComputeQuotaDelta(beforeQuota, afterQuota);
                    if (d5h.HasValue) _sessionUsed5h += d5h.Value;
                    if (dWk.HasValue) _sessionUsedWeekly += dWk.Value;
                    if (d5h.HasValue || dWk.HasValue)
                        _lastDeltaText = $"5h -{d5h ?? 0:0.##}% | Wk -{dWk ?? 0:0.##}%";
                    var teleSnap = telemetry.Snapshot();

                    if (_analytics is not null && !inSensitive)
                    {
                        var preview = promptCopy.Replace('\r', ' ').Replace('\n', ' ').Trim();
                        if (preview.Length > 60) preview = preview[..60];
                        _analytics.Append(new TaskAnalyticsEntry(
                            DateTime.UtcNow,
                            activeModelId,
                            preview,
                            turnDurationMs,
                            toolCallsThisTurn,
                            usage?.InputTokens ?? 0,
                            usage?.CachedReadTokens ?? 0,
                            usage?.OutputTokens ?? 0,
                            usage?.ThoughtTokens ?? 0,
                            usage?.TotalTokens ?? 0,
                            d5h,
                            dWk,
                            r5h,
                            rWk,
                            stopReason,
                            FirstTokenMs: teleSnap.FirstTokenMs,
                            AcpStartMs: teleSnap.AcpStartMs,
                            ColdStart: teleSnap.ColdStart,
                            TotalToolMs: teleSnap.TotalToolMs,
                            AvgLlmGapMs: teleSnap.AvgLlmGapMs,
                            FetchUsageMs: teleSnap.FetchUsageMs));
                        _pill?.UpdateModelAnalytics(_analytics.GetModelSummaries());
                    }

                    _pill?.UpdateAccountQuota(afterQuota);
                    _pill?.UpdateTaskDelta(d5h, dWk, turnDurationMs);
                    if (_bridge?.IsStopped != true)
                        SyncHudState(HudOrbState.Idle, inSensitive ? "SENSITIVE STANDBY" : "STANDBY", afterQuota);
                }
                catch (Exception bgEx)
                {
                    DiagnosticErrorLogger.Shared.Log("BackgroundUsageFetch", bgEx);
                }
            });
        }
        catch (Exception ex)
        {
            var summary = DiagnosticErrorLogger.Shared.Log("HandlePromptAsync", ex);
            _overlay.SetDoubleEscWatch(false);
            _overlay.HideTopStatus();
            _overlay.ClearIntent();
            _pill.ClearThought();
            _pill.SetBusyMode(false);
            _hudFeed.AddTranscript("ERROR", summary);
            if (_bridge?.IsStopped != true)
            {
                _pill.SetState("Error", "#EF4444", readyForInput: true, isThinkingOrActing: false);
                _pill.SetOutput($"{ex.Message}\n\n[Diagnostic Log: {DiagnosticErrorLogger.Shared.CurrentLogFilePath}]");
                _pill.ShowModal(focusInput: false);
                _hudWindow?.SetCornerAutoShrink(false);
                SyncHudState(HudOrbState.Error, "ERROR");
            }
        }
        finally
        {
            _activeTurnBuffer = null;
            _activeTurnTelemetry = null;
            _turnActive = false;
            _turnSpeakActive = false;
            _activeTurnRawGoal = null;
            CancelLiveSteeringFallbackTimer();
            _handsFreeEngine.IsPilotBusy = false;
            if (_handsFreeActive)
                _handsFreeEngine.OpenFollowUpWindow(DateTimeOffset.UtcNow);
            tcs.TrySetResult();

            // Hybrid Detour Auto-Resume safety net: if a detour turn ended cleanly without resuming on its own, pop & resume
            if (_bridge?.IsStopped != true && _detourStack.TryPop(out var resumeCheckpoint) && resumeCheckpoint is not null)
            {
                var resumePrompt = TaskDetourStack.BuildAutoResumePrompt(resumeCheckpoint);
                _hudFeed.AddAction("resume", $"Auto-resuming: {resumeCheckpoint.ActiveAppName ?? "previous task"}");
                _ = Dispatcher.InvokeAsync(async () => await HandlePromptAsync(resumePrompt, triggeredByVoice: triggeredByVoice));
            }
        }
    }

    private void CancelLiveSteeringFallbackTimer()
    {
        var prev = Interlocked.Exchange(ref _liveSteeringFallbackCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
    }

    private void QueueLiveSteeringWithFallback(string directive, bool triggeredByVoice)
    {
        if (_bridge is null) return;
        _bridge.EnqueueLiveSteering(directive);
        _hudFeed.AddAction("steer", $"Queued: {(directive.Length > 60 ? directive[..60] + "…" : directive)}");
        _overlay?.ShowTopStatus("steering queued…", CursorMood.Thinking, stepNumber: 0, showEscHint: true);

        CancelLiveSteeringFallbackTimer();
        var fallbackCts = new CancellationTokenSource();
        _liveSteeringFallbackCts = fallbackCts;
        var currentGoal = _activeTurnRawGoal ?? "";

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(6000, fallbackCts.Token);
                if (fallbackCts.IsCancellationRequested || !_turnActive || _bridge?.HasPendingLiveSteering != true)
                    return;

                // No MCP tool ran within 6s (e.g. model stuck thinking) -> cleanly fall back to Cancel-and-Continue
                var drained = _bridge.DrainLiveSteering();
                if (drained.Count == 0) return;
                var combined = string.Join("\n", drained);
                var continuation = string.IsNullOrWhiteSpace(currentGoal)
                    ? combined
                    : $"Continue your current task (\"{currentGoal}\") with this immediate adjustment:\n{combined}";
                await Dispatcher.InvokeAsync(async () => await HandlePromptAsync(continuation, triggeredByVoice: triggeredByVoice));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                DiagnosticErrorLogger.Shared.Log("LiveSteeringFallback", ex);
            }
        });
    }

    private void TogglePill() => _pill?.ToggleModal();

    private async Task TogglePttAsync()
    {
        if (_isPttBusy || _pill is null) return;

        if (_recorder?.IsRecording == true)
        {
            _isPttBusy = true;
            try
            {
                _pill.SetRecordingMode(false);
                _pill.SetState("Transcribing…", "#818CF8", readyForInput: false, isThinkingOrActing: true);
                SyncHudState(HudOrbState.Normal, "TRANSCRIBING…");
                using var wav = _recorder.StopAndBuildWav();
                var text = _voice is not null ? await _voice.TranscribeWavStreamAsync(wav) : null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _hudFeed.SetLiveVoiceTranscript(text);
                    SyncHudState(HudOrbState.Wake, "VOICE RECEIVED");
                    await HandlePromptAsync(text, triggeredByVoice: true);
                }
                else
                {
                    _hudFeed.SetLiveVoiceTranscript("");
                    SyncHudState(HudOrbState.Idle, "STANDBY");
                    _pill.SetState("Idle", "#38BDF8", readyForInput: true, isThinkingOrActing: false);
                    _pill.SetOutput("No speech detected.");
                    _pill.ShowModal(focusInput: false);
                }
            }
            catch (Exception ex)
            {
                _pill.SetState("Error", "#EF4444", readyForInput: true, isThinkingOrActing: false);
                _pill.SetOutput($"Voice error: {ex.Message}");
                _pill.ShowModal(focusInput: false);
            }
            finally
            {
                _isPttBusy = false;
            }
            return;
        }

        if (_voice is null || !_voice.IsAvailable)
        {
            _pill.SetOutput("No local Whisper voice model installed. Open Settings -> Voice & Models or run setup.ps1 to download one.");
            _pill.ShowModal(focusInput: false);
            return;
        }

        if (WinMmAudioRecorder.GetInputDeviceCount() <= 0)
        {
            _pill.SetOutput("No Windows microphone input device detected.");
            _pill.ShowModal(focusInput: false);
            return;
        }

        try
        {
            _tts?.InterruptImmediately();
            _recorder ??= new WinMmAudioRecorder();
            _recorder.Start();
            _pill.SetRecordingMode(true);
            SyncHudState(HudOrbState.Listen, "LISTENING…");
        }
        catch (Exception ex)
        {
            _pill.SetRecordingMode(false);
            _pill.SetOutput($"Mic error: {ex.Message}");
            _pill.ShowModal(focusInput: false);
        }
    }

    private async Task HandleSlashCommandAsync(SlashCommandKind cmd)
    {
        if (_pill is null) return;
        switch (cmd)
        {
            case SlashCommandKind.Help:
                _pill.SetOutput(SlashCommandRouter.HelpText);
                _pill.ShowModal(focusInput: true);
                break;
            case SlashCommandKind.NewSession:
                await ResetSessionAsync();
                break;
            case SlashCommandKind.ToggleSensitive:
                await StartSensitiveSessionAsync();
                break;
            case SlashCommandKind.OpenQuota:
                await _pill.ToggleQuotaPanelAsync();
                break;
            case SlashCommandKind.OpenMemory:
                OpenMemoryViewer();
                break;
            case SlashCommandKind.OpenSettings:
                OpenSettingsWindow();
                break;
            case SlashCommandKind.CycleTtsMode:
                CycleTtsActivationMode();
                _pill.SetOutput($"Speaking Voice mode: {_prefs.TtsActivationMode}.");
                break;
            case SlashCommandKind.ToggleVisual:
                ToggleVisualFallback();
                _pill.SetOutput($"Guarded Visual Fallback: {(_policy?.AllowGuardedVisualFallback == true ? "ON" : "OFF")}.");
                break;
            case SlashCommandKind.ToggleFocus:
                ToggleBringToFront();
                _pill.SetOutput($"Bring Launched Apps to Front: {(_bridge?.BringLaunchedAppsToFront == true ? "ON" : "OFF")}.");
                break;
            case SlashCommandKind.ToggleAutoAllow:
                ToggleAutoAllow();
                if (_sensitiveState?.IsActive != true)
                    _pill.SetOutput(_bridge?.SessionAutoAllow == true
                        ? "⚡ Session Auto-Allow ON — permission prompts will be skipped for this session (resets on /new, Ctrl+Alt+F12, or exit)."
                        : "Session Auto-Allow OFF — normal confirmation gates restored.");
                break;
            case SlashCommandKind.ToggleHud:
                ToggleHudWindow();
                break;
            case SlashCommandKind.ToggleHandsFree:
                ToggleHandsFreeVoice();
                break;
            case SlashCommandKind.OpenLogs:
                try
                {
                    Directory.CreateDirectory(DiagnosticErrorLogger.Shared.LogDirectory);
                    Process.Start(new ProcessStartInfo("explorer.exe", DiagnosticErrorLogger.Shared.LogDirectory) { UseShellExecute = true });
                }
                catch { }
                _pill.SetOutput($"Logs folder: {DiagnosticErrorLogger.Shared.LogDirectory}\nError log: {DiagnosticErrorLogger.Shared.CurrentLogFilePath}\nErrors this run: {DiagnosticErrorLogger.Shared.ErrorCount}\nLast error: {DiagnosticErrorLogger.Shared.LastErrorSummary ?? "None"}");
                _pill.ShowModal(focusInput: false);
                break;
            case SlashCommandKind.ClearOutput:
                _pill.ClearStepChips();
                _pill.ClearThought();
                _hudFeed.Clear();
                SyncHudState(HudOrbState.Idle, "STANDBY");
                _overlay?.ClearAllVisuals();
                _pill.SetOutput("Cleared.");
                break;
        }
    }

    private void ToggleHudWindow()
    {
        Dispatcher.Invoke(() =>
        {
            if (_hudWindow is { IsLoaded: true })
            {
                if (_hudWindow.IsVisible)
                {
                    _hudWindow.Hide();
                }
                else
                {
                    _hudWindow.Show();
                    _hudWindow.Activate();
                    SyncHudState(HudOrbState.Idle, _sensitiveState?.IsActive == true ? "SENSITIVE STANDBY" : "STANDBY");
                }
                return;
            }

            _hudWindow = new HudWindow();
            _hudWindow.HudActiveChanged += active =>
            {
                _isHudOpen = active;
                _pill?.SetHudDockMode(active);
            };
            _hudWindow.PromptSubmitted += async txt =>
            {
                _hudFeed.SetLiveVoiceTranscript("");
                await HandlePromptAsync(txt);
            };
            _hudWindow.ModelChanged += async modelId =>
            {
                _prefs = _prefs with { SelectedModel = modelId };
                _prefsStore?.Save(_prefs);
                _pill?.SelectModelById(modelId);
                if (_acp is not null) await _acp.SetModelAsync(modelId);
                SyncHudState(HudOrbState.Idle, "STANDBY");
            };
            _hudWindow.NewSessionRequested += async () =>
            {
                await ResetSessionAsync();
                _hudFeed.Clear();
                SyncHudState(HudOrbState.Idle, "STANDBY");
            };
            _hudWindow.MemoryViewerRequested += OpenMemoryViewer;
            _hudWindow.QuotaRefreshRequested += async () =>
            {
                var snap = await AgyUsageClient.FetchAsync();
                _pill?.UpdateAccountQuota(snap);
                SyncHudState(HudOrbState.Idle, "STANDBY", snap);
            };
            _hudWindow.StopRequested += TriggerEmergencyStop;
            _hudWindow.ClearOverlayRequested += () => _overlay?.ClearAllVisuals();
            _hudWindow.PttToggleRequested += async () => await TogglePttAsync();
            _hudWindow.HandsFreeToggleRequested += ToggleHandsFreeVoice;
            _hudWindow.VisualFallbackToggled += enabled => { ToggleVisualFallback(enabled); SyncHudState(HudOrbState.Idle, "STANDBY"); };
            _hudWindow.FocusToggled += () => { ToggleBringToFront(); SyncHudState(HudOrbState.Idle, "STANDBY"); };
            _hudWindow.SensitiveToggleRequested += async () => await StartSensitiveSessionAsync();
            _hudWindow.AutoAllowToggleRequested += () => { ToggleAutoAllow(); SyncHudState(HudOrbState.Idle, "STANDBY"); };
            _hudWindow.TtsCycleRequested += CycleTtsActivationMode;
            _hudWindow.TtsStyleChanged += style =>
            {
                _prefs = _prefs with { TtsStyle = VoiceModelCatalog.NormalizeTtsStyle(style) };
                _prefsStore?.Save(_prefs);
                SyncHudState(HudOrbState.Idle, "STANDBY");
            };
            _hudWindow.VoiceSettingsRequested += OpenSettingsWindow;
            _hudWindow.AdhdModeChanged += enabled =>
            {
                _prefs = _prefs with { AdhdModeEnabled = enabled };
                _prefsStore?.Save(_prefs);
                SyncHudState(HudOrbState.Idle, "STANDBY");
            };
            _hudWindow.AccentHexChanged += hex =>
            {
                _prefs = _prefs with { HudAccentHex = hex };
                _prefsStore?.Save(_prefs);
                SyncHudState(HudOrbState.Idle, "STANDBY");
            };
            _hudWindow.Closed += (_, _) =>
            {
                _isHudOpen = false;
                _hudWindow = null;
                _pill?.SetHudDockMode(false);
            };
            _isHudOpen = true;
            _hudWindow.Show();
            _pill?.SetHudDockMode(true);
            SyncHudState(HudOrbState.Idle, _sensitiveState?.IsActive == true ? "SENSITIVE STANDBY" : "STANDBY");
            _ = Task.Run(async () =>
            {
                var snap = await AgyUsageClient.FetchAsync();
                SyncHudState(HudOrbState.Idle, _sensitiveState?.IsActive == true ? "SENSITIVE STANDBY" : "STANDBY", snap);
            });
        });
    }

    private void SyncHudState(HudOrbState state, string statusLabel, AccountUsageSnapshot? quotaSnap = null)
    {
        if (!_isHudOpen || _hudWindow is not { } hud) return;
        try
        {
            bool sensitive = _sensitiveState?.IsActive == true;
            var snap = OrbStateMapper.BuildSnapshot(state, sensitive, _prefs.HudAccentHex);

            var transcript = _hudFeed.GetTranscript()
                .Select(t => new { role = t.Role, text = t.Text })
                .ToArray();
            var actions = _hudFeed.GetActions()
                .Take(25)
                .Select(a => new { tool = a.ToolName, summary = a.Summary, time = a.TimestampUtc.ToLocalTime().ToString("HH:mm:ss") })
                .ToArray();

            double? q5h = null;
            double? qWk = null;
            var effectiveQuota = (quotaSnap is not null && string.IsNullOrWhiteSpace(quotaSnap.Error) && quotaSnap.Groups.Count > 0)
                ? quotaSnap
                : _lastQuotaSnapshot;
            if (effectiveQuota is not null)
            {
                _lastQuotaSnapshot = effectiveQuota;
                var geminiGroup = effectiveQuota.Groups.FirstOrDefault(g => g.Name.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                                  ?? effectiveQuota.Groups.FirstOrDefault();
                if (geminiGroup is not null)
                {
                    var b5 = geminiGroup.Buckets.FirstOrDefault(b => b.Window.Contains("5", StringComparison.OrdinalIgnoreCase) || b.Name.Contains("5", StringComparison.OrdinalIgnoreCase));
                    var bWk = geminiGroup.Buckets.FirstOrDefault(b => b.Window.Contains("week", StringComparison.OrdinalIgnoreCase) || b.Name.Contains("week", StringComparison.OrdinalIgnoreCase));
                    if (b5 is not null) q5h = b5.RemainingFraction * 100.0;
                    if (bWk is not null) qWk = bWk.RemainingFraction * 100.0;
                }
            }

            hud.PushState(new
            {
                orbState = state.ToString().ToLowerInvariant(),
                accentHex = snap.AccentHex,
                statusLabel = string.IsNullOrWhiteSpace(statusLabel) ? snap.StatusLabel : statusLabel,
                sensitive,
                autoAllow = _bridge?.SessionAutoAllow == true,
                visualFallback = _policy?.AllowGuardedVisualFallback == true,
                bringToFront = _bridge?.BringLaunchedAppsToFront == true,
                adhdMode = _prefs.AdhdModeEnabled,
                handsFree = _handsFreeActive,
                ttsMode = _prefs.TtsActivationMode,
                ttsStyle = _prefs.TtsStyle,
                voiceSummary = _voice?.DetectedBackend is { Length: > 0 } vb ? $"{vb} · {_prefs.TtsActivationMode}" : "Whisper.net",
                recording = _recorder?.IsRecording == true,
                liveThought = _hudFeed.LiveThought,
                voiceTranscript = _hudFeed.LiveVoiceTranscript,
                model = _acp?.ActiveModel ?? _prefs.SelectedModel,
                mcpTools = _mcpToolCount > 0 ? _mcpToolCount : 12,
                tokens = _quota?.SessionTotalTokens ?? 0,
                health = _quota?.GetContextHealth(_prefs.SessionTokenWarningThreshold) ?? "Healthy",
                q5h,
                qWk,
                sessionUsed5h = _sessionUsed5h,
                sessionUsedWk = _sessionUsedWeekly,
                lastDeltaText = _lastDeltaText,
                transcript,
                actions
            });
        }
        catch (Exception ex)
        {
            DiagnosticErrorLogger.Shared.Log("SyncHudState", ex);
        }
    }

    private async Task<bool> RunDoctorAsync()
    {
        var agyPath = AcpSessionClient.ResolveDefaultAgyPath();
        bool agyExists = File.Exists(agyPath);
        string nexusPath = "";
        bool nexusShaOk = false;
        try
        {
            nexusPath = ResolveNexusExePath();
            nexusShaOk = SafetyPolicy.VerifyEngineSha256(nexusPath);
        }
        catch { }

        _prefsStore ??= new UserPreferencesStore();
        _prefs = _prefsStore.Load();
        var (whisperPath, whisperTier) = ResolveWhisperModel();
        bool whisperExists = !string.IsNullOrWhiteSpace(whisperPath) && File.Exists(whisperPath);
        string whisperBackend = "Unloaded";
        long whisperLoadMs = 0;
        if (whisperExists)
        {
            try
            {
                using var probe = new WhisperNetVoiceProvider(whisperPath, _prefs.SttLanguageMode);
                await probe.WarmUpAsync();
                whisperBackend = probe.DetectedBackend;
                whisperLoadMs = probe.ModelLoadMs;
            }
            catch (Exception ex)
            {
                whisperBackend = $"Error ({ex.GetType().Name})";
            }
        }
        int micCount = WinMmAudioRecorder.GetInputDeviceCount();
        var usage = agyExists ? await AgyUsageClient.FetchAsync(agyPath) : new AccountUsageSnapshot(DateTime.UtcNow, Array.Empty<QuotaGroup>(), "agy.exe not found");
        bool agySignedIn = string.IsNullOrWhiteSpace(usage.Error) && usage.Groups.Count > 0;

        Console.WriteLine($"DOCTOR_DOTNET: {Environment.Version}");
        Console.WriteLine($"DOCTOR_AGY: exists={agyExists} signedIn={agySignedIn} path={agyPath}");
        Console.WriteLine($"DOCTOR_NEXUS: verifiedSha256={nexusShaOk} path={(string.IsNullOrEmpty(nexusPath) ? "MISSING" : nexusPath)}");
        Console.WriteLine($"DOCTOR_VOICE: modelExists={whisperExists} tier={whisperTier?.Id ?? "none"} backend={whisperBackend} loadMs={whisperLoadMs} languageMode={_prefs.SttLanguageMode} micDevices={micCount} path={whisperPath}");
        Console.WriteLine($"DOCTOR_STATUS: {(agyExists && nexusShaOk ? "READY" : "NEEDS_SETUP")}");
        return agyExists && nexusShaOk;
    }

    private async Task<bool> RunVoiceBenchAsync(string? customAudioDir = null, string? modelArg = null, bool compareModels = false)
    {
        _prefsStore ??= new UserPreferencesStore();
        _prefs = _prefsStore.Load();

        var audioDir = customAudioDir
            ?? Environment.GetEnvironmentVariable("PILOT_VOICE_BENCH_DIR")
            ?? Path.Combine(AppContext.BaseDirectory, "samples", "voice");
        if (!Directory.Exists(audioDir))
        {
            Console.WriteLine($"VOICE_BENCH_ERROR: Audio directory not found at '{audioDir}'. Pass directory after --voice-bench or set PILOT_VOICE_BENCH_DIR.");
            return false;
        }

        var targets = new List<(string Label, string Path)>();
        if (compareModels)
        {
            foreach (var tierId in new[] { "small-q5_1", "large-v3-turbo-q5_0" })
            {
                var (p, t) = VoiceModelCatalog.ResolveBestAvailableSttModel(tierId, appBaseDir: AppContext.BaseDirectory);
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p) && string.Equals(t?.Id, tierId, StringComparison.OrdinalIgnoreCase))
                    targets.Add((tierId, p));
            }
        }
        else if (!string.IsNullOrWhiteSpace(modelArg))
        {
            if (File.Exists(modelArg))
            {
                targets.Add((Path.GetFileName(modelArg), modelArg));
            }
            else
            {
                var (p, t) = VoiceModelCatalog.ResolveBestAvailableSttModel(modelArg, appBaseDir: AppContext.BaseDirectory);
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                    targets.Add((t?.Id ?? modelArg, p));
            }
        }
        else
        {
            var (p, t) = ResolveWhisperModel();
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                targets.Add((t?.Id ?? Path.GetFileName(p), p));
        }

        if (targets.Count == 0)
        {
            Console.WriteLine("VOICE_BENCH_ERROR: No matching Whisper model found. Download a model via setup.ps1 or Settings.");
            return false;
        }

        bool allOk = true;
        foreach (var (label, modelPath) in targets)
        {
            using var voice = new WhisperNetVoiceProvider(modelPath, _prefs.SttLanguageMode);
            await voice.WarmUpAsync();
            Console.WriteLine($"VOICE_BENCH_INIT: tier={label} provider={voice.ProviderName} backend={voice.DetectedBackend} modelLoadMs={voice.ModelLoadMs} micDevices={WinMmAudioRecorder.GetInputDeviceCount()}");

            int okCount = 0;
            long totalMs = 0;
            for (int i = 1; i <= 5; i++)
            {
                var wav = Path.Combine(audioDir, $"cmd{i}.wav");
                if (!File.Exists(wav))
                {
                    Console.WriteLine($"VOICE_BENCH_FILE: tier={label} cmd{i}.wav MISSING");
                    continue;
                }
                var sw = Stopwatch.StartNew();
                var text = await voice.TranscribeWavAsync(wav);
                sw.Stop();
                totalMs += sw.ElapsedMilliseconds;
                if (!string.IsNullOrWhiteSpace(text)) okCount++;
                Console.WriteLine($"VOICE_BENCH_FILE: tier={label} cmd{i}.wav ms={sw.ElapsedMilliseconds} text={text}");
            }
            Console.WriteLine($"VOICE_BENCH_SUMMARY: tier={label} backend={voice.DetectedBackend} loadMs={voice.ModelLoadMs} avgMs={(okCount > 0 ? totalMs / okCount : 0)} transcribed={okCount}/5");
            if (okCount < 5) allOk = false;
        }
        return allOk;
    }

    private void ToggleHandsFreeVoice()
    {
        if (_pill is null) return;
        if (_handsFreeActive)
        {
            StopHandsFreeVoiceAndWipe();
            _pill.SetOutput("Hands-Free Continuous Voice: OFF (RAM audio buffers wiped).");
            return;
        }

        if (_voice is null || !_voice.IsAvailable)
        {
            _pill.SetOutput("No local Whisper voice model installed. Open Settings -> Voice & Models or run setup.ps1 to download one.");
            _pill.ShowModal(focusInput: false);
            return;
        }

        if (!_handsFreeEngine.TryAcquireMicOwner("hands-free"))
        {
            _pill.SetOutput("Microphone is currently in use by Push-to-Talk.");
            return;
        }

        try
        {
            _handsFreeEngine.StartListening();
            _handsFreeRecorder ??= new WinMmAudioRecorder();
            _handsFreeRecorder.PcmChunkCaptured -= OnHandsFreePcmChunk;
            _handsFreeRecorder.PcmChunkCaptured += OnHandsFreePcmChunk;
            _handsFreeRecorder.Start();
            _handsFreeActive = true;
            _pill.SetState("Hands-Free", "#22D3EE", readyForInput: true, isThinkingOrActing: false);
            _pill.SetOutput("🎙 Hands-Free Continuous Voice: ON (0.4s pre-buffer, adaptive noise floor, barge-in, RAM-only). Type /handsfree or Ctrl+Alt+F12 to stop.");
            SyncHudState(HudOrbState.Listen, "HANDS-FREE");
        }
        catch (Exception ex)
        {
            _handsFreeEngine.ReleaseMicOwner("hands-free");
            _pill.SetOutput($"Hands-Free mic error: {ex.Message}");
        }
    }

    private void OnHandsFreePcmChunk(byte[] chunk, int length)
    {
        if (!_handsFreeActive) return;
        var nowUtc = DateTimeOffset.UtcNow;
        var res = _handsFreeEngine.ProcessPcmChunk(chunk.AsSpan(0, length), nowUtc);
        if (res.BargeInTriggered)
        {
            _tts?.InterruptImmediately();
            return;
        }

        if (res.UtteranceReady && res.WavStream is { } wav)
        {
            bool inFollowUp = _handsFreeEngine.IsInFollowUpWindow(nowUtc);
            _ = Task.Run(async () =>
            {
                using (wav)
                {
                    if (_voice is null) return;
                    var text = await _voice.TranscribeWavStreamAsync(wav);
                    if (string.IsNullOrWhiteSpace(text)) return;

                    var decision = VoiceAddressGate.Classify(
                        text,
                        isTaskActive: _turnActive,
                        inFollowUpWindow: inFollowUp,
                        hasPendingResume: _detourStack.HasPendingResume,
                        wakeWordsCsv: _prefs.WakeWords,
                        strictWakeWordOnly: _sensitiveState?.IsActive == true);

                    switch (decision.Kind)
                    {
                        case VoiceDirectiveKind.Ignore:
                            return;

                        case VoiceDirectiveKind.Stop:
                            _tts?.InterruptImmediately();
                            _detourStack.Clear();
                            if (_turnActive)
                                _ = _acp?.CancelAsync();
                            return;

                        case VoiceDirectiveKind.CancelPendingResume:
                            _detourStack.Clear();
                            _hudFeed.AddAction("resume", "Cancelled pending task resume");
                            return;

                        case VoiceDirectiveKind.LiveSteering:
                            _hudFeed.SetLiveVoiceTranscript(decision.CleanedText);
                            QueueLiveSteeringWithFallback(decision.CleanedText, triggeredByVoice: true);
                            return;

                        case VoiceDirectiveKind.DetourAndResume:
                            _hudFeed.SetLiveVoiceTranscript(decision.CleanedText);
                            var checkpoint = new TaskCheckpoint(
                                OriginalGoal: _activeTurnRawGoal ?? "previous task",
                                ActiveAppName: _bridge?.LastTurnAppName,
                                ActiveHwnd: _bridge?.LastActiveHwnd,
                                PausedAtUtc: DateTimeOffset.UtcNow);
                            _detourStack.Push(checkpoint);
                            QueueLiveSteeringWithFallback(
                                TaskDetourStack.BuildDetourInjectionText(decision.CleanedText, checkpoint),
                                triggeredByVoice: true);
                            return;

                        case VoiceDirectiveKind.NewPrompt:
                            _hudFeed.SetLiveVoiceTranscript(decision.CleanedText);
                            SyncHudState(HudOrbState.Wake, "VOICE RECEIVED");
                            await Dispatcher.InvokeAsync(async () => await HandlePromptAsync(decision.CleanedText, triggeredByVoice: true));
                            return;
                    }
                }
            });
        }
    }

    private void StopHandsFreeVoiceAndWipe()
    {
        _handsFreeActive = false;
        if (_handsFreeRecorder is not null)
        {
            _handsFreeRecorder.PcmChunkCaptured -= OnHandsFreePcmChunk;
            if (_handsFreeRecorder.IsRecording)
            {
                using var _ = _handsFreeRecorder.StopAndBuildWav();
            }
        }
        _handsFreeEngine.WipeAllRamBuffers();
        _handsFreeEngine.ReleaseMicOwner("hands-free");
    }

    private readonly EmergencyStopCoordinator _emergencyStop = new();

    private async void TriggerEmergencyStop()
    {
        try
        {
            await ExecuteEmergencyStopAsync();
        }
        catch (Exception ex)
        {
            _audit?.Log("emergency_stop_unhandled_error", new System.Text.Json.Nodes.JsonObject { ["error"] = ex.Message });
        }
    }

    private Task ExecuteEmergencyStopAsync() => _emergencyStop.ExecuteAsync(
        stopBridgeAndRevokeLeases: () =>
        {
            _tts?.InterruptImmediately();
            _detourStack.Clear();
            CancelLiveSteeringFallbackTimer();
            if (_bridge is not null)
            {
                _bridge.IsStopped = true;
                // RevokeLeases() already calls SetSessionAutoAllow(false).
                _bridge.RevokeLeases();
            }
        },
        stopHandsFreeVoice: StopHandsFreeVoiceAndWipe,
        stopRecorder: () =>
        {
            if (_recorder?.IsRecording == true)
            {
                using var _ = _recorder.StopAndBuildWav();
            }
            InvokeOnUiThread(() => _pill?.SetRecordingMode(false));
        },
        clearOverlays: () => InvokeOnUiThread(() => _overlay?.ClearAllVisuals()),
        cancelAcpAsync: _acp is not null ? () => _acp.CancelAsync() : null,
        isSensitiveActive: () => _sensitiveState?.IsActive == true,
        endSensitiveSessionAsync: EndSensitiveSessionAsync,
        fallbackClearSensitive: () =>
        {
            _bridge?.EndSensitiveSessionAndClear();
            InvokeOnUiThread(() =>
            {
                _overlay?.SetScopeBorder(null);
                _pill?.SetSensitiveMode(false);
            });
        },
        setStoppedUi: () => InvokeOnUiThread(() => _pill?.SetState("STOPPED", "#EF4444", readyForInput: true)),
        logStopped: errors =>
        {
            var payload = errors.Count > 0
                ? new System.Text.Json.Nodes.JsonObject { ["cleanupErrors"] = string.Join("; ", errors) }
                : null;
            _audit?.Log("emergency_stop_triggered", payload);
        });

    private void InvokeOnUiThread(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;
        if (Dispatcher.CheckAccess())
        {
            action();
            return;
        }
        Dispatcher.Invoke(action);
    }

    private async Task ShutdownCleanlyAsync()
    {
        try { _appShutdownCts?.Cancel(); } catch { }
        if (_sensitiveState?.IsActive == true)
        {
            await EndSensitiveSessionAsync();
        }
        StopHandsFreeVoiceAndWipe();
        CancelLiveSteeringFallbackTimer();
        _tts?.Dispose();
        _hotkeys?.Dispose();
        _tray?.Dispose();
        _recorder?.Dispose();
        _handsFreeRecorder?.Dispose();
        _voice?.Dispose();
        _updateService?.Dispose();
        _appShutdownCts?.Dispose();
        _settingsWindow?.Close();
        _hudWindow?.Close();
        _overlay?.Close();
        _pill?.Close();
        if (_acp is not null) await _acp.DisposeAsync();
        if (_bridge is not null) await _bridge.DisposeAsync();
        if (_nexusHost is not null) await _nexusHost.DisposeAsync();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }

    private async Task<bool> RunSmokeTestAsync(string? previewDir)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"desktop-pilot-smoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var audit = new AuditLogger(Path.Combine(tempDir, "logs"));
        var policy = new SafetyPolicy();
        var memory = new AppMemoryStore(Path.Combine(tempDir, "memory"));

        await using var nexus = new NexusEngineHost(ResolveNexusExePath(), Path.Combine(tempDir, "nexus"));
        await nexus.StartAndWarmAsync();

        await using var bridge = new McpBridgeServer(new NexusMcpBackend(nexus), policy, audit, memory);
        int toolsListed = 0;
        bridge.McpToolsListed += c => toolsListed = c;
        bridge.Start();

        var overlay = new OverlayWindow();
        overlay.Show();
        bool wdaOk = overlay.CaptureExcluded;
        overlay.ShowScreenMessage(new ScreenWriteCommand("Yes, I can hear you", null, "#EF4444", "#F20A0A0C", null, 42, "pill", "upper_center", null, null, false, 0));
        overlay.MovePilotCursor(new PilotCursorCommand("point", 320, 240, "#38BDF8", "Smoke", 120, 0));
        await Task.Delay(60);
        overlay.ClearAllVisuals();
        overlay.Close();

        if (!string.IsNullOrWhiteSpace(previewDir))
        {
            Directory.CreateDirectory(previewDir);
            var pill = new PillWindow();
            pill.Show();
            await Task.Delay(120);
            pill.SetState("Idle", "#38BDF8", true, isThinkingOrActing: false);
            await Task.Delay(80);
            pill.RenderPreviewPng(Path.Combine(previewDir, "ui_1_idle_circle.png"));

            pill.SetThinkingMode();
            await Task.Delay(180);
            pill.RenderPreviewPng(Path.Combine(previewDir, "ui_2_thinking_dots.png"));

            pill.SetState("Idle", "#38BDF8", true, isThinkingOrActing: false);
            pill.AddStepChip("launch");
            pill.AddStepChip("windows");
            pill.AddStepChip("look");
            pill.SetOutput("افتح لوحة التحكم — Verified: 0 errors, UIA-first (0 images).");
            pill.SetFooter("MCP: Ready (4 tools) | gemini-4-hydrogen-low | In: 7888 | Out: 148");
            pill.ShowModal(focusInput: false);
            await Task.Delay(120);
            pill.RenderPreviewPng(Path.Combine(previewDir, "ui_3_response_modal.png"));
            pill.Close();
        }

        // Create an unobtrusive, focus-safe WPF target window (no Notepad TabState residue, works on Win10 & Win11)
        var editor = new System.Windows.Controls.TextBox
        {
            Name = "SmokeTextEditor",
            AcceptsReturn = true,
            FontSize = 14,
            Margin = new Thickness(10, 4, 10, 10)
        };
        System.Windows.Automation.AutomationProperties.SetName(editor, "Smoke Text Editor");
        System.Windows.Automation.AutomationProperties.SetAutomationId(editor, "SmokeTextEditor");

        var panel = new System.Windows.Controls.DockPanel();
        var header = new System.Windows.Controls.TextBlock
        {
            Text = "Desktop Pilot Smoke Test — auto-closing (do not close)",
            FontSize = 11,
            Margin = new Thickness(10, 8, 10, 2)
        };
        System.Windows.Controls.DockPanel.SetDock(header, System.Windows.Controls.Dock.Top);
        panel.Children.Add(header);
        panel.Children.Add(editor);

        var workArea = SystemParameters.WorkArea;
        var smokeWin = new Window
        {
            Title = "DesktopPilot Smoke Target",
            Width = 380,
            Height = 140,
            Left = Math.Max(workArea.Left + 16, workArea.Right - 400),
            Top = Math.Max(workArea.Top + 16, workArea.Bottom - 160),
            ShowActivated = false,
            ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize,
            Content = panel
        };
        smokeWin.Show();
        await Task.Delay(250);
        int targetHwnd = new WindowInteropHelper(smokeWin).Handle.ToInt32();
        try
        {
            await using var acp = new AcpSessionClient(workspaceDir: Path.Combine(tempDir, "acp"), memory: memory)
            {
                UseMinimalCustomAgent = ResolveUseMinimalCustomAgent(defaultValue: false)
            };
            var toolCalls = new List<string>();
            acp.ToolCallReceived += t => toolCalls.Add(t);
            acp.PermissionRequested += req =>
            {
                bool isPilot = IsPilotMcpTool(req.Title);
                var opt = req.Options.FirstOrDefault(o =>
                    o.OptionId.Contains(isPilot ? "allow" : "deny", StringComparison.OrdinalIgnoreCase)).OptionId
                    ?? "deny";
                req.Decision.TrySetResult(opt);
            };

            var smokeTele = new TurnTelemetryRecorder(coldStart: true);
            bridge.ToolExecutionMeasured += (name, ms) => smokeTele.RecordToolExecution(name, ms);

            var startSw = Stopwatch.StartNew();
            await acp.StartAsync(ResolveBridgeExePath(), bridge.Port, bridge.AuthToken);
            startSw.Stop();
            smokeTele.MarkAcpStartupFinished(startSw.ElapsedMilliseconds, wasColdStart: true);

            var reply = new StringBuilder();
            acp.TextChunkReceived += c => { smokeTele.MarkFirstModelActivity(); reply.Append(c); };
            acp.ThoughtChunkReceived += _ => smokeTele.MarkFirstModelActivity();
            acp.ToolCallReceived += _ => { smokeTele.MarkFirstModelActivity(); smokeTele.RecordLlmWaitGap(); };

            var promptSw = Stopwatch.StartNew();
            var (stopReason, usage) = await acp.SendPromptAsync(
                "Find the window titled 'DesktopPilot Smoke Target' using `windows`, inspect it with `look(show=\"elements\")`, " +
                "type `PILOT_BRIDGE_OK` into its 'Smoke Text Editor' field in background mode (`then=\"none\"`), " +
                "and verify via `look(show=\"elements\")` read-back. Reply with `hwnd=<id> verified=<text>`.");
            promptSw.Stop();
            var teleSnap = smokeTele.Snapshot();

            var auditFiles = Directory.GetFiles(Path.Combine(tempDir, "logs"), "audit-*.jsonl");
            var auditText = auditFiles.Length > 0 ? File.ReadAllText(auditFiles[0]) : "";
            bool hasRealMcpCalls = auditText.Contains("\"mcp_tool_call\"", StringComparison.Ordinal) &&
                                   auditText.Contains("\"act\"", StringComparison.Ordinal);

            var replyText = reply.ToString().Trim();
            bool replyVerified = System.Text.RegularExpressions.Regex.IsMatch(replyText, @"verified=PILOT_BRIDGE_OK\b");
            bool controlTextOk = editor.Text.Contains("PILOT_BRIDGE_OK", StringComparison.Ordinal);
            bool directReadBackOk = false;
            if (targetHwnd != 0)
            {
                try
                {
                    var lookResp = await nexus.ForwardRequestAsync(
                        "tools/call",
                        new System.Text.Json.Nodes.JsonObject
                        {
                            ["name"] = "look",
                            ["arguments"] = new System.Text.Json.Nodes.JsonObject
                            {
                                ["window"] = targetHwnd,
                                ["show"] = "elements",
                                ["max_elements"] = 40
                            }
                        },
                        9999);
                    directReadBackOk = lookResp.ToJsonString().Contains("PILOT_BRIDGE_OK", StringComparison.Ordinal);
                }
                catch { }
            }

            bool verified = replyVerified && directReadBackOk && controlTextOk;
            Console.WriteLine($"SMOKE_RESULT: stop={stopReason} wda={wdaOk} toolsListed={toolsListed} hasMcpAudit={hasRealMcpCalls} replyVerified={replyVerified} directReadBack={directReadBackOk} controlTextOk={controlTextOk} verified={verified} tokens={usage?.TotalTokens ?? 0}");
            Console.WriteLine($"SMOKE_TELEMETRY: acpStartMs={teleSnap.AcpStartMs} promptMs={promptSw.ElapsedMilliseconds} firstTokenMs={teleSnap.FirstTokenMs ?? -1} totalToolMs={teleSnap.TotalToolMs} toolCount={teleSnap.Tools.Count} avgLlmGapMs={teleSnap.AvgLlmGapMs} inTokens={usage?.InputTokens ?? 0} cachedTokens={usage?.CachedReadTokens ?? 0} thoughtTokens={usage?.ThoughtTokens ?? 0} outTokens={usage?.OutputTokens ?? 0}");
            Console.WriteLine($"SMOKE_REPLY: {replyText}");
            if (!verified && !string.IsNullOrWhiteSpace(auditText))
            {
                Console.WriteLine("SMOKE_AUDIT_LOG:");
                Console.WriteLine(auditText);
            }
            return stopReason == "end_turn" && wdaOk && hasRealMcpCalls && verified;
        }
        finally
        {
            try { smokeWin.Close(); } catch { }
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
