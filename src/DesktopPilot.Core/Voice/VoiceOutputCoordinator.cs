using System.Collections.Concurrent;
using System.Threading.Channels;
using DesktopPilot.Core.Settings;

namespace DesktopPilot.Core.Voice;

public sealed record ResolvedTtsTarget(string ProviderId, string VoiceId, bool FellBackOffline);

/// <summary>
/// Fast English-only TTS coordinator modeled on OpenUltron's 2-stage lookahead Mouth architecture:
/// - Stage 1 (SynthWorkerLoop): pre-synthesizes sentence N+1 in RAM while Stage 2 plays sentence N (zero gap).
/// - Stage 2 (PlayWorkerLoop): plays ready RAM audio and triggers Start-Sync as soon as playback begins.
/// - Latest-Wins Live Narration: newer live `speak()` calls automatically drop stale queued narration so voice never lags actions.
/// - Strict Sensitive Session Guard: online providers (Edge Neural) are NEVER called while Sensitive Session is active.
/// </summary>
public sealed class VoiceOutputCoordinator : IDisposable
{
    public const int DefaultLiveStartSyncTimeoutMs = 700;

    private sealed record PendingSpeechItem(
        string Text,
        UserPreferences Prefs,
        bool IsSensitive,
        long Generation,
        bool IsLiveNarration,
        long LiveNarrationSeq,
        TaskCompletionSource<bool>? StartedTcs);

    private sealed record ReadySpeechItem(
        string ProviderId,
        string VoiceId,
        bool FellBack,
        TtsAudioPayload Payload,
        long Generation,
        bool IsLiveNarration,
        long LiveNarrationSeq,
        TaskCompletionSource<bool>? StartedTcs);

    private readonly Dictionary<string, IVoiceOutputProvider> _providers;
    private readonly IAudioPlayer _player;
    private readonly ConcurrentQueue<PendingSpeechItem> _pendingQueue = new();
    private readonly SemaphoreSlim _pendingSignal = new(0);
    private readonly Channel<ReadySpeechItem> _readyChannel = Channel.CreateBounded<ReadySpeechItem>(
        new BoundedChannelOptions(2)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleWriter = true,
            SingleReader = true
        });
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _synthWorkerTask;
    private readonly Task _playWorkerTask;

    private CancellationTokenSource _playbackCts = new();
    private readonly object _playbackLock = new();
    private long _generation;
    private long _liveNarrationSeq;
    private int _inflightItems;
    private volatile bool _isSpeaking;

    public event Action<bool>? SpeakingStateChanged;
    public event Action<string, string, bool>? SentenceSpoken;

    public bool IsSpeaking => _isSpeaking;

    public VoiceOutputCoordinator(IEnumerable<IVoiceOutputProvider> providers, IAudioPlayer player)
    {
        _providers = providers.ToDictionary(p => p.ProviderId, StringComparer.OrdinalIgnoreCase);
        _player = player;
        _synthWorkerTask = Task.Run(SynthWorkerLoopAsync);
        _playWorkerTask = Task.Run(PlayWorkerLoopAsync);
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
    /// Pre-warms selected TTS provider (e.g. Edge clock-skew pre-sync, resident Piper voice load,
    /// and Windows OneCore COM activation) in the background on startup so Sentence 1 has zero cold penalty.
    /// Respects Sensitive Session (never touches online Edge while sensitive).
    /// </summary>
    public async Task WarmUpAsync(UserPreferences prefs, bool isSensitiveSessionActive, CancellationToken ct = default)
    {
        var tasks = new List<Task>(2);
        var (pid, vid) = VoiceModelCatalog.NormalizeEnglishTtsSelection(prefs.EnglishTtsProviderId, prefs.EnglishVoiceId);

        if (_providers.TryGetValue(pid, out var selected) && (!isSensitiveSessionActive || !selected.IsOnline))
        {
            tasks.Add(SafeWarmUpAsync(selected, vid, ct));
        }

        if (!string.Equals(pid, VoiceModelCatalog.TtsProviderWindows, StringComparison.OrdinalIgnoreCase) &&
            _providers.TryGetValue(VoiceModelCatalog.TtsProviderWindows, out var win))
        {
            tasks.Add(SafeWarmUpAsync(win, "windows-en-default", ct));
        }

        if (tasks.Count > 0)
            await Task.WhenAll(tasks);
    }

    private static async Task SafeWarmUpAsync(IVoiceOutputProvider provider, string voiceId, CancellationToken ct)
    {
        try { await provider.WarmUpAsync(voiceId, ct); }
        catch { }
    }

    /// <summary>
    /// Resolves the concrete English TTS provider + voice.
    /// Protocol-layer Sensitive Session Guard: online providers (e.g. Edge Neural) are NEVER returned
    /// while isSensitiveSessionActive == true — automatically switches to an installed offline voice or returns null (mute).
    /// </summary>
    public ResolvedTtsTarget? ResolveTarget(UserPreferences prefs, bool isSensitiveSessionActive)
    {
        var (desiredProviderId, desiredVoiceId) = VoiceModelCatalog.NormalizeEnglishTtsSelection(
            prefs.EnglishTtsProviderId,
            prefs.EnglishVoiceId);

        if (_providers.TryGetValue(desiredProviderId, out var desired) &&
            (!isSensitiveSessionActive || !desired.IsOnline) &&
            desired.IsAvailableForVoice(desiredVoiceId))
        {
            return new ResolvedTtsTarget(desired.ProviderId, desiredVoiceId, FellBackOffline: false);
        }

        // Offline fallback chain (Sensitive Session OR when selected offline Piper voice isn't installed yet)
        string[] fallbackOrder = [VoiceModelCatalog.TtsProviderPiper, VoiceModelCatalog.TtsProviderWindows];
        foreach (var fbId in fallbackOrder)
        {
            if (!_providers.TryGetValue(fbId, out var fbProvider)) continue;
            if (isSensitiveSessionActive && fbProvider.IsOnline) continue;

            foreach (var v in VoiceModelCatalog.GetVoicesForLanguage(fbId, "en"))
            {
                if (fbProvider.IsAvailableForVoice(v.VoiceId))
                    return new ResolvedTtsTarget(fbProvider.ProviderId, v.VoiceId, FellBackOffline: true);
            }
        }

        return null;
    }

    /// <summary>
    /// Enqueues a regular reply sentence into the 2-stage lookahead pipeline (plays in order with zero inter-sentence gap).
    /// </summary>
    public void EnqueueSentence(string sentence, UserPreferences prefs, bool isSensitiveSessionActive)
    {
        var clean = SpeechTextSanitizer.SanitizeForSpeech(sentence);
        if (string.IsNullOrWhiteSpace(clean)) return;

        long gen = Interlocked.Read(ref _generation);
        Interlocked.Increment(ref _inflightItems);
        _pendingQueue.Enqueue(new PendingSpeechItem(clean, prefs, isSensitiveSessionActive, gen, IsLiveNarration: false, LiveNarrationSeq: 0, StartedTcs: null));
        _pendingSignal.Release();
    }

    /// <summary>
    /// Enqueues a live `speak()` narration with Latest-Wins freshness + bounded Start-Sync:
    /// - Drops any older unsaid live narration queued behind a previous action so voice never lags 2–3 steps behind.
    /// - Waits up to <paramref name="startSyncTimeoutMs"/> for audio playback to START (not finish), so the Pilot's
    ///   next `act()` fires right as the voice begins explaining the move.
    /// </summary>
    public async Task<bool> EnqueueLiveNarrationAsync(
        string sentence,
        UserPreferences prefs,
        bool isSensitiveSessionActive,
        bool interruptCurrent = false,
        int startSyncTimeoutMs = DefaultLiveStartSyncTimeoutMs,
        CancellationToken ct = default)
    {
        var clean = SpeechTextSanitizer.SanitizeForSpeech(sentence);
        if (string.IsNullOrWhiteSpace(clean)) return false;

        if (interruptCurrent)
            InterruptImmediately();

        long liveSeq = Interlocked.Increment(ref _liveNarrationSeq);
        long gen = Interlocked.Read(ref _generation);
        var startedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        Interlocked.Increment(ref _inflightItems);
        _pendingQueue.Enqueue(new PendingSpeechItem(clean, prefs, isSensitiveSessionActive, gen, IsLiveNarration: true, LiveNarrationSeq: liveSeq, StartedTcs: startedTcs));
        _pendingSignal.Release();

        if (startSyncTimeoutMs <= 0)
            return false;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        timeoutCts.CancelAfter(startSyncTimeoutMs);
        try
        {
            var completed = await Task.WhenAny(startedTcs.Task, Task.Delay(Timeout.Infinite, timeoutCts.Token));
            return completed == startedTcs.Task && await startedTcs.Task;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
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
        Interlocked.Increment(ref _liveNarrationSeq);

        while (_pendingQueue.TryDequeue(out var dropped))
        {
            dropped.StartedTcs?.TrySetResult(false);
            DecrementInflight();
        }
        while (_readyChannel.Reader.TryRead(out var readyDropped))
        {
            readyDropped.StartedTcs?.TrySetResult(false);
            DecrementInflight();
        }

        lock (_playbackLock)
        {
            try { _playbackCts.Cancel(); } catch { }
            _playbackCts.Dispose();
            _playbackCts = new CancellationTokenSource();
        }
        try { _player.Stop(); } catch { }
        SetSpeaking(false);
    }

    private bool IsStale(long generation, bool isLiveNarration, long liveSeq)
    {
        if (generation != Interlocked.Read(ref _generation))
            return true;
        if (isLiveNarration && liveSeq < Interlocked.Read(ref _liveNarrationSeq))
            return true;
        return false;
    }

    private async Task SynthWorkerLoopAsync()
    {
        while (!_disposeCts.IsCancellationRequested)
        {
            try
            {
                await _pendingSignal.WaitAsync(_disposeCts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_pendingQueue.TryDequeue(out var item))
                continue;

            if (IsStale(item.Generation, item.IsLiveNarration, item.LiveNarrationSeq))
            {
                item.StartedTcs?.TrySetResult(false);
                DecrementInflight();
                continue;
            }

            CancellationToken playCt;
            lock (_playbackLock)
                playCt = _playbackCts.Token;

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(playCt, _disposeCts.Token);
            bool handedToPlay = false;
            try
            {
                var target = ResolveTarget(item.Prefs, item.IsSensitive);
                if (target is null || !_providers.TryGetValue(target.ProviderId, out var provider))
                    continue;

                string spokenProvider = target.ProviderId;
                string spokenVoice = target.VoiceId;
                bool fellBack = target.FellBackOffline;

                var payload = await provider.SynthesizeAsync(item.Text, target.VoiceId, item.Prefs.TtsSpeechRate, linked.Token);
                if (payload is null && !IsStale(item.Generation, item.IsLiveNarration, item.LiveNarrationSeq))
                {
                    var fallbackTarget = ResolveFallbackExcluding(target.ProviderId, item.IsSensitive);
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

                if (payload is not null && payload.Bytes.Length > 0 &&
                    !IsStale(item.Generation, item.IsLiveNarration, item.LiveNarrationSeq))
                {
                    var ready = new ReadySpeechItem(
                        spokenProvider,
                        spokenVoice,
                        fellBack,
                        payload,
                        item.Generation,
                        item.IsLiveNarration,
                        item.LiveNarrationSeq,
                        item.StartedTcs);

                    await _readyChannel.Writer.WriteAsync(ready, linked.Token);
                    handedToPlay = true;
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on InterruptImmediately or Dispose
            }
            catch
            {
                // Never crash the app if synthesis fails
            }
            finally
            {
                if (!handedToPlay)
                {
                    item.StartedTcs?.TrySetResult(false);
                    DecrementInflight();
                }
            }
        }
    }

    private async Task PlayWorkerLoopAsync()
    {
        try
        {
            while (await _readyChannel.Reader.WaitToReadAsync(_disposeCts.Token))
            {
                while (_readyChannel.Reader.TryRead(out var ready))
                {
                    if (IsStale(ready.Generation, ready.IsLiveNarration, ready.LiveNarrationSeq))
                    {
                        ready.StartedTcs?.TrySetResult(false);
                        DecrementInflight();
                        continue;
                    }

                    CancellationToken playCt;
                    lock (_playbackLock)
                        playCt = _playbackCts.Token;

                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(playCt, _disposeCts.Token);
                    try
                    {
                        SetSpeaking(true);
                        // Unblock Start-Sync the exact instant audio playback starts (not after it finishes!)
                        ready.StartedTcs?.TrySetResult(true);
                        try { SentenceSpoken?.Invoke(ready.ProviderId, ready.VoiceId, ready.FellBack); } catch { }
                        await _player.PlayAsync(ready.Payload, linked.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected on InterruptImmediately
                    }
                    catch
                    {
                        // Never crash on playback failure
                    }
                    finally
                    {
                        ready.StartedTcs?.TrySetResult(false);
                        DecrementInflight();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Dispose
        }
    }

    private void DecrementInflight()
    {
        if (Interlocked.Decrement(ref _inflightItems) <= 0)
        {
            Interlocked.Exchange(ref _inflightItems, 0);
            SetSpeaking(false);
        }
    }

    private ResolvedTtsTarget? ResolveFallbackExcluding(string excludedProviderId, bool isSensitiveSessionActive)
    {
        string[] order = [VoiceModelCatalog.TtsProviderPiper, VoiceModelCatalog.TtsProviderWindows];
        foreach (var fbId in order)
        {
            if (string.Equals(fbId, excludedProviderId, StringComparison.OrdinalIgnoreCase)) continue;
            if (!_providers.TryGetValue(fbId, out var fbProvider)) continue;
            if (isSensitiveSessionActive && fbProvider.IsOnline) continue;

            foreach (var v in VoiceModelCatalog.GetVoicesForLanguage(fbId, "en"))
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
        _readyChannel.Writer.TryComplete();
        try { _disposeCts.Cancel(); } catch { }
        try { Task.WaitAll([_synthWorkerTask, _playWorkerTask], TimeSpan.FromMilliseconds(500)); } catch { }
        _disposeCts.Dispose();
        lock (_playbackLock) _playbackCts.Dispose();
        _pendingSignal.Dispose();
        _player.Dispose();
        foreach (var p in _providers.Values)
        {
            if (p is IDisposable d)
            {
                try { d.Dispose(); } catch { }
            }
        }
    }
}
