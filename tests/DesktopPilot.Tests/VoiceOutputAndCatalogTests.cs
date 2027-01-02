using DesktopPilot.Core.Acp;
using DesktopPilot.Core.Settings;
using DesktopPilot.Core.Voice;
using Xunit;

namespace DesktopPilot.Tests;

public sealed class VoiceOutputAndCatalogTests
{
    [Fact]
    public void SpeechTextSanitizer_Strips_Markdown_Code_Urls_Json_Paths_And_Hwnd_While_Keeping_Prose()
    {
        var raw =
            "## Summary\n" +
            "Opened **Brave** at https://chess.com/play (`hwnd=12345`) using `C:\\Users\\demo\\app.exe`.\n" +
            "```csharp\nvar x = 42;\n```\n" +
            "Check [the board](https://chess.com) and {\"executedSteps\":4,\"ok\":true}.\n" +
            "Moving knight to f3 now!";

        var clean = SpeechTextSanitizer.SanitizeForSpeech(raw);
        Assert.DoesNotContain("```", clean);
        Assert.DoesNotContain("var x = 42", clean);
        Assert.DoesNotContain("https://", clean);
        Assert.DoesNotContain("hwnd=12345", clean);
        Assert.DoesNotContain("C:\\Users", clean);
        Assert.DoesNotContain("executedSteps", clean);
        Assert.DoesNotContain("**", clean);
        Assert.Contains("Opened Brave", clean);
        Assert.Contains("the board", clean);
        Assert.Contains("Moving knight to f3 now!", clean);

        Assert.Equal("en", SpeechTextSanitizer.DetectPrimaryLanguage("Opened Brave and played 5 moves."));
    }

    [Fact]
    public void SentenceStreamBuffer_Streams_First_Complete_Sentence_Without_Splitting_Domains_Or_Code()
    {
        var buf = new SentenceStreamBuffer();

        Assert.Empty(buf.Append("Opened chess.com in 1.5 seconds"));
        var s1 = buf.Append(". Ready for your next move! ");
        Assert.Equal(2, s1.Count);
        Assert.Equal("Opened chess.com in 1.5 seconds.", s1[0]);
        Assert.Equal("Ready for your next move!", s1[1]);

        Assert.Empty(buf.Append("```json\n{\"a\":1}\n``` "));
        var s2 = buf.Append("Should I castle kingside?");
        Assert.Single(s2);
        Assert.Equal("Should I castle kingside?", s2[0]);

        buf.Append("All done");
        var tail = buf.Flush();
        Assert.Single(tail);
        Assert.Equal("All done", tail[0]);
    }

    [Fact]
    public void EdgeNeuralTtsProvider_Generates_Deterministic_SecMsGec_And_Escaped_Ssml()
    {
        var t1 = new DateTimeOffset(2027, 1, 2, 0, 12, 10, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2027, 1, 2, 0, 14, 59, TimeSpan.Zero);
        var gec1 = EdgeNeuralTtsProvider.GenerateSecMsGec(t1);
        var gec2 = EdgeNeuralTtsProvider.GenerateSecMsGec(t2);
        Assert.Equal(81, gec1.Length);
        Assert.Equal('-', gec1[16]);
        Assert.Equal(gec1, gec2);

        var knownVec = EdgeNeuralTtsProvider.GenerateSecMsGec(DateTimeOffset.FromUnixTimeSeconds(1700000000));
        Assert.Equal("2CD23A2CA0B2595A-F3C846C370E05F9CC83ACC5F995C5F5D87A4D0F14CE8936A0F902E64099E38A2", knownVec);

        Assert.Equal("+0%", EdgeNeuralTtsProvider.FormatRatePercent(1.0));
        Assert.Equal("-20%", EdgeNeuralTtsProvider.FormatRatePercent(0.5));
        Assert.Equal("+30%", EdgeNeuralTtsProvider.FormatRatePercent(2.0));

        Assert.Equal(
            "Microsoft Server Speech Text to Speech Voice (en-US, ChristopherNeural)",
            EdgeNeuralTtsProvider.ToFullEdgeVoiceName("en-US-ChristopherNeural"));

        var ssml = EdgeNeuralTtsProvider.BuildSsml("A & B < C", "en-US-ChristopherNeural", 1.15);
        Assert.Contains("Microsoft Server Speech Text to Speech Voice (en-US, ChristopherNeural)", ssml);
        Assert.Contains("A &amp; B &lt; C", ssml);
        Assert.Contains("rate='+15%'", ssml);
    }

    [Fact]
    public void AudioPcmHelper_TrimSilencePcm16_Cuts_Leading_And_Trailing_Silence_Keeping_Natural_Margins()
    {
        const int sr = 24000;
        // 0.8s leading silence + 0.5s loud tone + 0.8s trailing silence = 2.1s total (100,800 bytes)
        int totalFrames = (int)(sr * 2.1);
        var pcm = new byte[totalFrames * 2];
        int toneStart = (int)(sr * 0.8);
        int toneEnd = (int)(sr * 1.3);
        for (int f = toneStart; f < toneEnd; f++)
        {
            short sample = 8000;
            pcm[f * 2] = (byte)(sample & 0xFF);
            pcm[f * 2 + 1] = (byte)((sample >> 8) & 0xFF);
        }

        var trimmed = AudioPcmHelper.TrimSilencePcm16(pcm, sr, channels: 1, bitsPerSample: 16);
        // Expected: ~0.03s lead + 0.50s tone + 0.12s tail = ~0.65s (~31,200 bytes) — >65% silence removed!
        Assert.InRange(trimmed.Length, 28_000, 34_000);
        Assert.True(trimmed.Length < pcm.Length / 2);
    }

    [Fact]
    public void PiperTtsProvider_Validates_Runtime_And_English_Voice_Files_And_Sanitizes_Compat_Sidecar()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dp-piper-en-{Guid.NewGuid():N}");
        try
        {
            using var piper = new PiperTtsProvider(tempRoot);
            Assert.False(piper.IsAvailableForVoice("en_US-lessac-medium"));

            var piperRt = Path.Combine(tempRoot, "tts", "piper", "runtime", "piper");
            var piperVoices = Path.Combine(tempRoot, "tts", "piper", "voices");
            Directory.CreateDirectory(piperRt);
            Directory.CreateDirectory(piperVoices);
            File.WriteAllText(Path.Combine(piperRt, "piper.exe"), "stub");
            File.WriteAllText(Path.Combine(piperVoices, "en_US-lessac-medium.onnx"), "stub");
            var origCfg = Path.Combine(piperVoices, "en_US-lessac-medium.onnx.json");
            File.WriteAllText(origCfg, """
            {
              "audio": { "sample_rate": 22050 },
              "phoneme_id_map": { "a": [14], "x": [36], "X": [156], "aɪ": [161] }
            }
            """);

            Assert.True(piper.IsAvailableForVoice("en_US-lessac-medium"));
            Assert.Equal(22050, PiperTtsProvider.ReadSampleRateFromConfig(origCfg));

            var compatPath = PiperTtsProvider.EnsureCompatibleConfigPath(origCfg);
            Assert.EndsWith(".compat.json", compatPath, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("aɪ", File.ReadAllText(origCfg)); // original SHA-256 file untouched
            Assert.DoesNotContain("aɪ", File.ReadAllText(compatPath));
            Assert.Contains("\"X\"", File.ReadAllText(compatPath));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task VoiceOutputCoordinator_Enforces_EnglishOnly_WarmUp_And_SensitiveSession_OfflineGuard()
    {
        var edge = new FakeTtsProvider("edge", isOnline: true, availableVoices: ["en-US-AndrewMultilingualNeural", "en-US-ChristopherNeural"]);
        var piper = new FakeTtsProvider("piper", isOnline: false, availableVoices: ["en_US-lessac-medium"]);
        var win = new FakeTtsProvider("windows", isOnline: false, availableVoices: ["windows-en-default"]);
        var player = new FakeAudioPlayer();

        using var coord = new VoiceOutputCoordinator([edge, piper, win], player);

        // Activation modes
        var autoPrefs = new UserPreferences { TtsActivationMode = "voice_only" };
        Assert.True(VoiceOutputCoordinator.ShouldSpeakForTurn(autoPrefs, triggeredByVoice: true));
        Assert.False(VoiceOutputCoordinator.ShouldSpeakForTurn(autoPrefs, triggeredByVoice: false));
        Assert.True(VoiceOutputCoordinator.ShouldSpeakForTurn(autoPrefs with { TtsActivationMode = "always" }, triggeredByVoice: false));
        Assert.False(VoiceOutputCoordinator.ShouldSpeakForTurn(autoPrefs with { TtsActivationMode = "muted" }, triggeredByVoice: true));

        var edgePrefs = new UserPreferences
        {
            EnglishTtsProviderId = "edge",
            EnglishVoiceId = "en-US-ChristopherNeural"
        };

        // WarmUp during Sensitive Session MUST NOT warm online Edge (only offline Windows)
        await coord.WarmUpAsync(edgePrefs, isSensitiveSessionActive: true);
        Assert.Equal(0, edge.WarmUpCount);
        Assert.Equal(1, win.WarmUpCount);

        // WarmUp in normal mode warms Edge + Windows fallback
        await coord.WarmUpAsync(edgePrefs, isSensitiveSessionActive: false);
        Assert.Equal(1, edge.WarmUpCount);

        var enNormal = coord.ResolveTarget(edgePrefs, isSensitiveSessionActive: false);
        Assert.Equal("edge", enNormal!.ProviderId);
        Assert.Equal("en-US-ChristopherNeural", enNormal.VoiceId);
        Assert.False(enNormal.FellBackOffline);

        // Sensitive Session Guard: online Edge MUST NOT be used -> auto-switches to installed offline Piper!
        var enSensitive = coord.ResolveTarget(edgePrefs, isSensitiveSessionActive: true);
        Assert.NotNull(enSensitive);
        Assert.Equal("piper", enSensitive!.ProviderId);
        Assert.Equal("en_US-lessac-medium", enSensitive.VoiceId);
        Assert.True(enSensitive.FellBackOffline);

        // When NO offline voice exists during Sensitive Session -> mutes cleanly (returns null, NEVER Edge!)
        using var edgeOnlyCoord = new VoiceOutputCoordinator([edge], new FakeAudioPlayer());
        Assert.Null(edgeOnlyCoord.ResolveTarget(edgePrefs, isSensitiveSessionActive: true));
    }

    [Fact]
    public async Task VoiceOutputCoordinator_TwoStage_Lookahead_Synthesizes_Next_Sentence_While_Current_Plays()
    {
        var secondSynthStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPlay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int synthCount = 0;

        var provider = new CustomTtsProvider("edge", false, ["en-US-AndrewMultilingualNeural"], (text, _, _) =>
        {
            int n = Interlocked.Increment(ref synthCount);
            if (n == 2) secondSynthStarted.TrySetResult(true);
            return Task.FromResult<TtsAudioPayload?>(new TtsAudioPayload([1, 2, 3, 4], "pcm16", 24000, 1, 16));
        });

        var player = new BlockingAudioPlayer(playIndex =>
            playIndex == 1 ? releaseFirstPlay.Task : Task.CompletedTask);

        using var coord = new VoiceOutputCoordinator([provider], player);
        var prefs = new UserPreferences { EnglishTtsProviderId = "edge", EnglishVoiceId = "en-US-AndrewMultilingualNeural" };

        coord.EnqueueSentence("First sentence playing now.", prefs, isSensitiveSessionActive: false);
        coord.EnqueueSentence("Second sentence should pre-synthesize while first plays.", prefs, isSensitiveSessionActive: false);

        // Sentence 2 MUST begin synthesizing BEFORE sentence 1 finishes playing!
        var winner = await Task.WhenAny(secondSynthStarted.Task, Task.Delay(1500));
        Assert.Equal(secondSynthStarted.Task, winner);
        Assert.Equal(1, player.PlayCount); // Still playing sentence 1!

        releaseFirstPlay.TrySetResult(true);
        for (int i = 0; i < 40 && player.PlayCount < 2; i++)
            await Task.Delay(20);
        Assert.Equal(2, player.PlayCount);
    }

    [Fact]
    public async Task VoiceOutputCoordinator_LiveNarration_StartSync_And_LatestWins_Drops_Stale_Moves()
    {
        var spokenTexts = new List<string>();
        var gateFirstPlay = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var provider = new CustomTtsProvider("piper", false, ["en_US-lessac-medium"], async (text, _, ct) =>
        {
            await Task.Delay(30, ct);
            lock (spokenTexts) spokenTexts.Add(text);
            return new TtsAudioPayload([1, 2, 3, 4], "pcm16", 22050, 1, 16);
        });

        var player = new BlockingAudioPlayer(playIndex =>
            playIndex == 1 ? gateFirstPlay.Task : Task.CompletedTask);

        using var coord = new VoiceOutputCoordinator([provider], player);
        var prefs = new UserPreferences { EnglishTtsProviderId = "piper", EnglishVoiceId = "en_US-lessac-medium" };

        // 1. Start-Sync returns TRUE the instant playback starts (while gateFirstPlay is still blocking playback!)
        bool started = await coord.EnqueueLiveNarrationAsync("Move 1: Knight to f3.", prefs, isSensitiveSessionActive: false, startSyncTimeoutMs: 700);
        Assert.True(started);
        Assert.Equal(1, player.PlayCount);

        // 2. While Move 1 is playing, Move 2 and Move 3 arrive rapidly -> Move 2 (stale) must be superseded by Move 3!
        var t2 = coord.EnqueueLiveNarrationAsync("Move 2: stale move.", prefs, isSensitiveSessionActive: false, startSyncTimeoutMs: 10);
        var t3 = coord.EnqueueLiveNarrationAsync("Move 3: Bishop to c4.", prefs, isSensitiveSessionActive: false, startSyncTimeoutMs: 10);
        await Task.WhenAll(t2, t3);

        // Release Move 1 so the player moves on to the latest narration
        gateFirstPlay.TrySetResult(true);
        for (int i = 0; i < 40 && player.PlayCount < 2; i++)
            await Task.Delay(25);
        await Task.Delay(120);

        // Move 3 played, and total plays is 2 (Move 1 + Move 3; stale Move 2 never played!)
        Assert.Equal(2, player.PlayCount);
    }

    [Fact]
    public async Task VoiceOutputCoordinator_Emits_SentenceSpoken_For_Selected_Engine_And_RuntimeFallback()
    {
        var piperOk = new FakeTtsProvider("piper", isOnline: false, availableVoices: ["en_US-lessac-medium"]);
        var winOk = new FakeTtsProvider("windows", isOnline: false, availableVoices: ["windows-en-default"]);
        var player = new FakeAudioPlayer();
        var spoken = new List<(string Provider, string Voice, bool FellBack)>();

        using (var coord = new VoiceOutputCoordinator([piperOk, winOk], player))
        {
            coord.SentenceSpoken += (p, v, fb) => spoken.Add((p, v, fb));
            var prefs = new UserPreferences
            {
                EnglishTtsProviderId = "piper",
                EnglishVoiceId = "en_US-lessac-medium"
            };
            coord.EnqueueSentence("Knight to f3 looks strong.", prefs, isSensitiveSessionActive: false);
            for (int i = 0; i < 40 && spoken.Count == 0; i++)
                await Task.Delay(25);
        }

        Assert.Single(spoken);
        Assert.Equal(("piper", "en_US-lessac-medium", false), spoken[0]);

        var piperFail = new FailingTtsProvider("piper", isOnline: false, availableVoices: ["en_US-lessac-medium"]);
        var spokenFallback = new List<(string Provider, string Voice, bool FellBack)>();
        using (var coord2 = new VoiceOutputCoordinator([piperFail, winOk], new FakeAudioPlayer()))
        {
            coord2.SentenceSpoken += (p, v, fb) => spokenFallback.Add((p, v, fb));
            var prefs = new UserPreferences
            {
                EnglishTtsProviderId = "piper",
                EnglishVoiceId = "en_US-lessac-medium"
            };
            coord2.EnqueueSentence("Fallback check.", prefs, isSensitiveSessionActive: false);
            for (int i = 0; i < 40 && spokenFallback.Count == 0; i++)
                await Task.Delay(25);
        }

        Assert.Single(spokenFallback);
        Assert.Equal(("windows", "windows-en-default", true), spokenFallback[0]);
    }

    [Fact]
    public void AcpSessionClient_BuildVoiceReplyHint_And_Rule11_Enforce_Concise_English_LiveSpeech()
    {
        Assert.Null(AcpSessionClient.BuildVoiceReplyHint("en", "concise", voiceOutputActive: false));

        var narrateHint = AcpSessionClient.BuildVoiceReplyHint("en", "narrate", voiceOutputActive: true);
        Assert.Contains("natural English", narrateHint!);
        Assert.Contains("narrate", narrateHint!);

        var conciseHint = AcpSessionClient.BuildVoiceReplyHint("en", "concise", voiceOutputActive: true);
        Assert.Contains("natural English", conciseHint!);
        Assert.Contains("1–2 natural sentences", conciseHint!);

        Assert.Contains("LIVE USER STEERING", AcpSessionClient.OperationalRules);
        Assert.Contains("PRIORITY_DETOUR_AND_RESUME", AcpSessionClient.OperationalRules);
        Assert.Contains("ENGLISH ONLY", AcpSessionClient.OperationalRules);
    }

    private sealed class FakeTtsProvider(string id, bool isOnline, string[] availableVoices) : IVoiceOutputProvider
    {
        public int CallCount { get; private set; }
        public int WarmUpCount { get; private set; }
        public string ProviderId => id;
        public bool IsOnline => isOnline;
        public bool IsAvailableForVoice(string voiceId) => availableVoices.Contains(voiceId, StringComparer.OrdinalIgnoreCase);

        public Task WarmUpAsync(string? voiceId = null, CancellationToken ct = default)
        {
            WarmUpCount++;
            return Task.CompletedTask;
        }

        public Task<TtsAudioPayload?> SynthesizeAsync(string text, string voiceId, double speechRate = 1.0, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult<TtsAudioPayload?>(new TtsAudioPayload([1, 2, 3, 4], "pcm16", 24000, 1, 16));
        }
    }

    private sealed class CustomTtsProvider(
        string id,
        bool isOnline,
        string[] availableVoices,
        Func<string, string, CancellationToken, Task<TtsAudioPayload?>> synth) : IVoiceOutputProvider
    {
        public string ProviderId => id;
        public bool IsOnline => isOnline;
        public bool IsAvailableForVoice(string voiceId) => availableVoices.Contains(voiceId, StringComparer.OrdinalIgnoreCase);
        public Task<TtsAudioPayload?> SynthesizeAsync(string text, string voiceId, double speechRate = 1.0, CancellationToken ct = default)
            => synth(text, voiceId, ct);
    }

    private sealed class FailingTtsProvider(string id, bool isOnline, string[] availableVoices) : IVoiceOutputProvider
    {
        public string ProviderId => id;
        public bool IsOnline => isOnline;
        public bool IsAvailableForVoice(string voiceId) => availableVoices.Contains(voiceId, StringComparer.OrdinalIgnoreCase);
        public Task<TtsAudioPayload?> SynthesizeAsync(string text, string voiceId, double speechRate = 1.0, CancellationToken ct = default)
            => Task.FromResult<TtsAudioPayload?>(null);
    }

    private sealed class FakeAudioPlayer : IAudioPlayer
    {
        public int PlayCount { get; private set; }
        public int StopCount { get; private set; }
        public bool IsPlaying { get; private set; }

        public Task PlayAsync(TtsAudioPayload payload, CancellationToken ct = default)
        {
            IsPlaying = true;
            PlayCount++;
            IsPlaying = false;
            return Task.CompletedTask;
        }

        public void Stop()
        {
            StopCount++;
            IsPlaying = false;
        }

        public void Dispose() { }
    }

    private sealed class BlockingAudioPlayer(Func<int, Task> onPlay) : IAudioPlayer
    {
        private int _playCount;
        public int PlayCount => Volatile.Read(ref _playCount);
        public bool IsPlaying { get; private set; }

        public async Task PlayAsync(TtsAudioPayload payload, CancellationToken ct = default)
        {
            IsPlaying = true;
            int idx = Interlocked.Increment(ref _playCount);
            try { await onPlay(idx); }
            finally { IsPlaying = false; }
        }

        public void Stop() => IsPlaying = false;
        public void Dispose() { }
    }
}
