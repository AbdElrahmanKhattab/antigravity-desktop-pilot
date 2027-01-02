using System.Collections.Concurrent;
using DesktopPilot.Core.Settings;

namespace DesktopPilot.Core.Voice;

public sealed record ResolvedTtsTarget(string ProviderId, string VoiceId, bool FellBackOffline);

/// <summary>
/// Mix-and-match TTS coordinator supporting independent Arabic & English providers/voices,
/// sentence-level streaming queue, RAM-only playback, immediate interruption,
/// and strict Sensitive Session online-TTS blocking (offline fallback or mute).
/// </summary>
public sealed class VoiceOutputCoordinator : IDisposable
{
    private readonly Dictionary<string, IVoiceOutputProvider> _providers;
    private readonly IAudioPlayer _player;
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly ConcurrentQueue<(string Text, UserPreferences Prefs, bool IsSensitive, long Generation)> _queue = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _workerTask;

    private CancellationTokenSource _playbackCts = new();
    private readonly object _playbackLock = new();
    private long _generation;
    private volatile bool _isSpeaking;

    public event Action<bool>? SpeakingStateChanged;
    public event Action<string, string, bool>? SentenceSpoken;

    public bool IsSpeaking => _isSpeaking;

    public VoiceOutputCoordinator(IEnumerable<IVoiceOutputProvider> providers, IAudioPlayer player)
    {
        _providers = providers.ToDictionary(p => p.ProviderId, StringComparer.OrdinalIgnoreCase);
        _player = player;
        _workerTask = Task.Run(WorkerLoopAsync);
    }

    public static bool ShouldSpeakForTurn(UserPreferences prefs, bool triggeredByVoice)
    {
        var mode = VoiceModelCatalog.NormalizeTtsActivationMode(prefs.TtsActivationMode);
        return mode switch
        {
            VoiceModelCatalog.TtsActivationAlways => true,
            VoiceModelCatalog.TtsActivationMuted => false,
            _ => triggeredByVoice
        };
    }

    /// <summary>
    /// Resolves the concrete provider + voice for a sentence's detected language ("ar" or "en").
    /// Protocol-layer Sensitive Session Guard: online providers (e.g. Edge Neural) are NEVER returned
    /// while isSensitiveSessionActive == true — automatically switches to an installed offline voice or returns null (mute).
    /// </summary>
    public ResolvedTtsTarget? ResolveTarget(string languageCode, UserPreferences prefs, bool isSensitiveSessionActive)
    {
        var lang = string.Equals(languageCode, "ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";
        var desiredProviderId = lang == "ar" ? prefs.ArabicTtsProviderId : prefs.EnglishTtsProviderId;
        var desiredVoiceId = lang == "ar" ? prefs.ArabicVoiceId : prefs.EnglishVoiceId;

        // Enforce Kokoro English-Only even if stale config tried assigning it to Arabic
        if (!VoiceModelCatalog.IsProviderSelectableForLanguage(desiredProviderId, lang))
        {
            desiredProviderId = lang == "ar" ? VoiceModelCatalog.DefaultArabicTtsProviderId : VoiceModelCatalog.DefaultEnglishTtsProviderId;
            desiredVoiceId = lang == "ar" ? VoiceModelCatalog.DefaultArabicVoiceId : VoiceModelCatalog.DefaultEnglishVoiceId;
        }

        if (_providers.TryGetValue(desiredProviderId, out var desired) &&
            (!isSensitiveSessionActive || !desired.IsOnline) &&
            desired.IsAvailableForVoice(desiredVoiceId))
        {
            return new ResolvedTtsTarget(desired.ProviderId, desiredVoiceId, FellBackOffline: false);
        }

        // Offline fallback chain (used during Sensitive Session OR when selected offline model isn't installed yet)
        string[] fallbackOrder = lang == "ar"
            ? [VoiceModelCatalog.TtsProviderPiper, VoiceModelCatalog.TtsProviderWindows]
            : [VoiceModelCatalog.TtsProviderPiper, VoiceModelCatalog.TtsProviderKokoro, VoiceModelCatalog.TtsProviderWindows];

        foreach (var fbId in fallbackOrder)
        {
            if (!_providers.TryGetValue(fbId, out var fbProvider)) continue;
            if (isSensitiveSessionActive && fbProvider.IsOnline) continue;

            foreach (var v in VoiceModelCatalog.GetVoicesForLanguage(fbId, lang))
            {
                if (fbProvider.IsAvailableForVoice(v.VoiceId))
                    return new ResolvedTtsTarget(fbProvider.ProviderId, v.VoiceId, FellBackOffline: true);
            }
        }

        return null;
    }

    public void EnqueueSentence(string sentence, UserPreferences prefs, bool isSensitiveSessionActive)
    {
        var clean = SpeechTextSanitizer.SanitizeForSpeech(sentence);
        if (string.IsNullOrWhiteSpace(clean)) return;

        long gen = Interlocked.Read(ref _generation);
        _queue.Enqueue((clean, prefs, isSensitiveSessionActive, gen));
        _queueSignal.Release();
    }

    public async Task<bool> PreviewVoiceAsync(string providerId, string voiceId, double speechRate, string sampleText, CancellationToken ct = default)
    {
        InterruptImmediately();
        if (!_providers.TryGetValue(providerId, out var provider)) return false;
        if (!provider.IsAvailableForVoice(voiceId)) return false;

        SetSpeaking(true);
        try
        {
            var payload = await provider.SynthesizeAsync(sampleText, voiceId, speechRate, ct);
            if (payload is null || payload.Bytes.Length == 0) return false;
            await _player.PlayAsync(payload, ct);
            return true;
        }
        finally
        {
            SetSpeaking(false);
        }
    }

    public void InterruptImmediately()
    {
        Interlocked.Increment(ref _generation);
        while (_queue.TryDequeue(out _)) { }

        lock (_playbackLock)
        {
            try { _playbackCts.Cancel(); } catch { }
            _playbackCts.Dispose();
            _playbackCts = new CancellationTokenSource();
        }
        try { _player.Stop(); } catch { }
        SetSpeaking(false);
    }

    private async Task WorkerLoopAsync()
    {
        while (!_disposeCts.IsCancellationRequested)
        {
            try
            {
                await _queueSignal.WaitAsync(_disposeCts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_queue.TryDequeue(out var item))
                continue;

            if (item.Generation != Interlocked.Read(ref _generation))
                continue;

            CancellationToken playCt;
            lock (_playbackLock)
                playCt = _playbackCts.Token;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(playCt, _disposeCts.Token);
            try
            {
                var lang = SpeechTextSanitizer.DetectPrimaryLanguage(item.Text);
                var target = ResolveTarget(lang, item.Prefs, item.IsSensitive);
                if (target is null) continue;

                if (!_providers.TryGetValue(target.ProviderId, out var provider))
                    continue;

                SetSpeaking(true);
                string spokenProvider = target.ProviderId;
                string spokenVoice = target.VoiceId;
                bool fellBack = target.FellBackOffline;

                var payload = await provider.SynthesizeAsync(item.Text, target.VoiceId, item.Prefs.TtsSpeechRate, linked.Token);
                if (payload is null)
                {
                    // Graceful fallback if the primary provider failed at runtime (e.g. network drop or native TTS crash)
                    var fallbackTarget = ResolveFallbackExcluding(lang, target.ProviderId, item.IsSensitive);
                    if (fallbackTarget is not null && _providers.TryGetValue(fallbackTarget.ProviderId, out var fb))
                    {
                        payload = await fb.SynthesizeAsync(item.Text, fallbackTarget.VoiceId, item.Prefs.TtsSpeechRate, linked.Token);
                        if (payload is not null)
                        {
                            spokenProvider = fallbackTarget.ProviderId;
                            spokenVoice = fallbackTarget.VoiceId;
                            fellBack = true;
                        }
                    }
                }

                if (payload is not null && payload.Bytes.Length > 0 && item.Generation == Interlocked.Read(ref _generation))
                {
                    try { SentenceSpoken?.Invoke(spokenProvider, spokenVoice, fellBack); } catch { }
                    await _player.PlayAsync(payload, linked.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on InterruptImmediately
            }
            catch
            {
                // Never crash the app if a TTS synthesis attempt fails
            }
            finally
            {
                if (_queue.IsEmpty)
                    SetSpeaking(false);
            }
        }
    }

    private ResolvedTtsTarget? ResolveFallbackExcluding(string lang, string excludedProviderId, bool isSensitiveSessionActive)
    {
        string[] order = lang == "ar"
            ? [VoiceModelCatalog.TtsProviderPiper, VoiceModelCatalog.TtsProviderWindows]
            : [VoiceModelCatalog.TtsProviderPiper, VoiceModelCatalog.TtsProviderKokoro, VoiceModelCatalog.TtsProviderWindows];

        foreach (var fbId in order)
        {
            if (string.Equals(fbId, excludedProviderId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!_providers.TryGetValue(fbId, out var fbProvider)) continue;
            if (isSensitiveSessionActive && fbProvider.IsOnline) continue;

            foreach (var v in VoiceModelCatalog.GetVoicesForLanguage(fbId, lang))
            {
                if (fbProvider.IsAvailableForVoice(v.VoiceId))
                    return new ResolvedTtsTarget(fbProvider.ProviderId, v.VoiceId, FellBackOffline: true);
            }
        }
        return null;
    }

    private void SetSpeaking(bool speaking)
    {
        if (_isSpeaking == speaking) return;
        _isSpeaking = speaking;
        try { SpeakingStateChanged?.Invoke(speaking); } catch { }
    }

    public void Dispose()
    {
        InterruptImmediately();
        try { _disposeCts.Cancel(); } catch { }
        try { _workerTask.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        _disposeCts.Dispose();
        lock (_playbackLock) _playbackCts.Dispose();
        _queueSignal.Dispose();
        _player.Dispose();
    }
}
