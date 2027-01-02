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
            "الوضع ممتاز دلوقتي!";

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
        Assert.Contains("الوضع ممتاز دلوقتي!", clean);

        Assert.Equal("ar", SpeechTextSanitizer.DetectPrimaryLanguage("الوضع ممتاز في الشطرنج!"));
        Assert.Equal("en", SpeechTextSanitizer.DetectPrimaryLanguage("Opened Brave and played 5 moves."));
    }

    [Fact]
    public void SentenceStreamBuffer_Streams_First_Complete_Sentence_Without_Splitting_Domains_Or_Code()
    {
        var buf = new SentenceStreamBuffer();

        // Domain "chess.com" and decimal "1.5" must NOT split prematurely
        Assert.Empty(buf.Append("Opened chess.com in 1.5 seconds"));
        var s1 = buf.Append(". Ready for your next move! ");
        Assert.Equal(2, s1.Count);
        Assert.Equal("Opened chess.com in 1.5 seconds.", s1[0]);
        Assert.Equal("Ready for your next move!", s1[1]);

        // Code block inside stream is skipped
        Assert.Empty(buf.Append("```json\n{\"a\":1}\n``` "));
        var s2 = buf.Append("خلصت المهمة يا ريس؟");
        Assert.Single(s2);
        Assert.Equal("خلصت المهمة يا ريس؟", s2[0]);

        // Tail flushes cleanly
        buf.Append("All done");
        var tail = buf.Flush();
        Assert.Single(tail);
        Assert.Equal("All done", tail[0]);
    }

    [Fact]
    public void EdgeNeuralTtsProvider_Generates_Deterministic_SecMsGec_And_Escaped_Ssml()
    {
        var t1 = new DateTimeOffset(2027, 1, 2, 0, 12, 10, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2027, 1, 2, 0, 14, 59, TimeSpan.Zero); // same 5-min window
        var gec1 = EdgeNeuralTtsProvider.GenerateSecMsGec(t1);
        var gec2 = EdgeNeuralTtsProvider.GenerateSecMsGec(t2);
        // Sec-MS-GEC v2 format: <16-hex CS64>-<64-hex modified SHA256> = 81 chars
        Assert.Equal(81, gec1.Length);
        Assert.Equal('-', gec1[16]);
        Assert.Equal(gec1, gec2);

        // Known-answer vector verified bit-for-bit against rany2/edge-tts v7.3+ drm.py
        var knownVec = EdgeNeuralTtsProvider.GenerateSecMsGec(DateTimeOffset.FromUnixTimeSeconds(1700000000));
        Assert.Equal("2CD23A2CA0B2595A-F3C846C370E05F9CC83ACC5F995C5F5D87A4D0F14CE8936A0F902E64099E38A2", knownVec);

        Assert.Equal("+0%", EdgeNeuralTtsProvider.FormatRatePercent(1.0));
        Assert.Equal("-20%", EdgeNeuralTtsProvider.FormatRatePercent(0.5)); // clamped to 0.8
        Assert.Equal("+30%", EdgeNeuralTtsProvider.FormatRatePercent(2.0)); // clamped to 1.3

        Assert.Equal(
            "Microsoft Server Speech Text to Speech Voice (ar-EG, SalmaNeural)",
            EdgeNeuralTtsProvider.ToFullEdgeVoiceName("ar-EG-SalmaNeural"));

        var ssml = EdgeNeuralTtsProvider.BuildSsml("A & B < C", "ar-EG-SalmaNeural", 1.15);
        Assert.Contains("Microsoft Server Speech Text to Speech Voice (ar-EG, SalmaNeural)", ssml);
        Assert.Contains("A &amp; B &lt; C", ssml);
        Assert.Contains("rate='+15%'", ssml);
    }

    [Fact]
    public void Kokoro_Is_Strictly_English_Only_And_Piper_Validates_Runtime_And_Voice_Files()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dp-tts-avail-{Guid.NewGuid():N}");
        try
        {
            var kokoro = new KokoroTtsProvider(tempRoot);
            Assert.False(kokoro.IsAvailableForVoice("ar-EG-SalmaNeural"));
            Assert.False(kokoro.IsAvailableForVoice("ar_JO-kareem-medium"));
            Assert.False(kokoro.IsAvailableForVoice("af_heart")); // files not yet downloaded

            // Create mock Kokoro runtime + model files
            var rtDir = Path.Combine(tempRoot, "tts", "kokoro", "runtime", "bin");
            var modelDir = Path.Combine(tempRoot, "tts", "kokoro", "model", "kokoro-int8-en-v0_19");
            Directory.CreateDirectory(rtDir);
            Directory.CreateDirectory(modelDir);
            File.WriteAllText(Path.Combine(rtDir, "sherpa-onnx-offline-tts.exe"), "stub");
            File.WriteAllText(Path.Combine(modelDir, "model.int8.onnx"), "stub");
            File.WriteAllText(Path.Combine(modelDir, "voices.bin"), "stub");
            File.WriteAllText(Path.Combine(modelDir, "tokens.txt"), "stub");

            Assert.True(kokoro.IsAvailableForVoice("af_heart"));
            Assert.True(kokoro.IsAvailableForVoice("bm_george"));
            Assert.False(kokoro.IsAvailableForVoice("ar_JO-kareem-medium"));

            var piper = new PiperTtsProvider(tempRoot);
            Assert.False(piper.IsAvailableForVoice("ar_JO-kareem-medium"));

            var piperRt = Path.Combine(tempRoot, "tts", "piper", "runtime", "piper");
            var piperVoices = Path.Combine(tempRoot, "tts", "piper", "voices");
            Directory.CreateDirectory(piperRt);
            Directory.CreateDirectory(piperVoices);
            File.WriteAllText(Path.Combine(piperRt, "piper.exe"), "stub");
            File.WriteAllText(Path.Combine(piperVoices, "ar_JO-kareem-medium.onnx"), "stub");
            File.WriteAllText(Path.Combine(piperVoices, "ar_JO-kareem-medium.onnx.json"), "{\"audio\":{\"sample_rate\":22050}}");

            Assert.True(piper.IsAvailableForVoice("ar_JO-kareem-medium"));
            Assert.Equal(22050, PiperTtsProvider.ReadSampleRateFromConfig(piper.GetVoiceConfigPath("ar_JO-kareem-medium")));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public void VoiceOutputCoordinator_Enforces_MixAndMatch_ActivationModes_And_SensitiveSession_OfflineGuard()
    {
        var edge = new FakeTtsProvider("edge", isOnline: true, availableVoices: ["ar-EG-SalmaNeural", "en-US-AndrewMultilingualNeural"]);
        var piper = new FakeTtsProvider("piper", isOnline: false, availableVoices: ["ar_JO-kareem-medium"]);
        var kokoro = new FakeTtsProvider("kokoro", isOnline: false, availableVoices: ["af_heart"]);
        var win = new FakeTtsProvider("windows", isOnline: false, availableVoices: ["windows-en-default"]);
        var player = new FakeAudioPlayer();

        using var coord = new VoiceOutputCoordinator([edge, piper, kokoro, win], player);

        // Activation modes
        var autoPrefs = new UserPreferences { TtsActivationMode = "voice_only" };
        Assert.True(VoiceOutputCoordinator.ShouldSpeakForTurn(autoPrefs, triggeredByVoice: true));
        Assert.False(VoiceOutputCoordinator.ShouldSpeakForTurn(autoPrefs, triggeredByVoice: false));
        Assert.True(VoiceOutputCoordinator.ShouldSpeakForTurn(autoPrefs with { TtsActivationMode = "always" }, triggeredByVoice: false));
        Assert.False(VoiceOutputCoordinator.ShouldSpeakForTurn(autoPrefs with { TtsActivationMode = "muted" }, triggeredByVoice: true));

        // Normal Mix & Match: Edge Arabic + Kokoro English
        var mixPrefs = new UserPreferences
        {
            ArabicTtsProviderId = "edge",
            ArabicVoiceId = "ar-EG-SalmaNeural",
            EnglishTtsProviderId = "kokoro",
            EnglishVoiceId = "af_heart"
        };
        var arNormal = coord.ResolveTarget("ar", mixPrefs, isSensitiveSessionActive: false);
        Assert.Equal("edge", arNormal!.ProviderId);
        Assert.Equal("ar-EG-SalmaNeural", arNormal.VoiceId);
        Assert.False(arNormal.FellBackOffline);

        var enNormal = coord.ResolveTarget("en", mixPrefs, isSensitiveSessionActive: false);
        Assert.Equal("kokoro", enNormal!.ProviderId);
        Assert.Equal("af_heart", enNormal.VoiceId);

        // Sensitive Session Guard: online Edge MUST NOT be used -> auto-switches to installed offline Piper!
        var arSensitive = coord.ResolveTarget("ar", mixPrefs, isSensitiveSessionActive: true);
        Assert.NotNull(arSensitive);
        Assert.Equal("piper", arSensitive!.ProviderId);
        Assert.Equal("ar_JO-kareem-medium", arSensitive.VoiceId);
        Assert.True(arSensitive.FellBackOffline);

        // When NO offline Arabic voice exists during Sensitive Session -> mutes cleanly (returns null, NEVER Edge!)
        using var edgeOnlyCoord = new VoiceOutputCoordinator([edge], new FakeAudioPlayer());
        Assert.Null(edgeOnlyCoord.ResolveTarget("ar", mixPrefs, isSensitiveSessionActive: true));

        // Stale config attempting Kokoro for Arabic is automatically rejected/corrected
        var badKokoroAr = mixPrefs with { ArabicTtsProviderId = "kokoro", ArabicVoiceId = "af_heart" };
        var fixedAr = coord.ResolveTarget("ar", badKokoroAr, isSensitiveSessionActive: false);
        Assert.NotEqual("kokoro", fixedAr!.ProviderId);
    }

    [Fact]
    public async Task VoiceOutputCoordinator_Streams_And_Interrupts_Cleanly_Without_Online_Leak_In_SensitiveMode()
    {
        var edge = new FakeTtsProvider("edge", isOnline: true, availableVoices: ["ar-EG-SalmaNeural", "en-US-AndrewMultilingualNeural"]);
        var player = new FakeAudioPlayer();
        using var coord = new VoiceOutputCoordinator([edge], player);

        var prefs = new UserPreferences();
        // Enqueue during Sensitive Session -> Edge must NEVER be called
        coord.EnqueueSentence("Secret password info", prefs, isSensitiveSessionActive: true);
        await Task.Delay(80);
        Assert.Equal(0, edge.CallCount);
        Assert.Equal(0, player.PlayCount);

        // Enqueue in normal mode -> Edge synthesizes & RAM player plays
        coord.EnqueueSentence("Done playing chess!", prefs, isSensitiveSessionActive: false);
        for (int i = 0; i < 30 && player.PlayCount == 0; i++)
            await Task.Delay(25);
        Assert.Equal(1, edge.CallCount);
        Assert.Equal(1, player.PlayCount);

        // Interrupt immediately stops player & clears state
        coord.InterruptImmediately();
        Assert.False(coord.IsSpeaking);
        Assert.True(player.StopCount >= 1);
    }

    [Fact]
    public void AcpSessionClient_BuildVoiceReplyHint_And_Rule10_Work()
    {
        Assert.Null(AcpSessionClient.BuildVoiceReplyHint("match", "concise", voiceOutputActive: false));

        var arHint = AcpSessionClient.BuildVoiceReplyHint("ar", "narrate", voiceOutputActive: true);
        Assert.Contains("Egyptian Arabic", arHint!);
        Assert.Contains("narrate", arHint!);

        var enHint = AcpSessionClient.BuildVoiceReplyHint("en", "concise", voiceOutputActive: true);
        Assert.Contains("natural English", enHint!);
        Assert.Contains("1–2 natural sentences", enHint!);

        Assert.Contains("LIVE USER STEERING", AcpSessionClient.OperationalRules);
        Assert.Contains("PRIORITY_DETOUR_AND_RESUME", AcpSessionClient.OperationalRules);
    }

    [Fact]
    public void PiperTtsProvider_Sanitizes_MultiCodepoint_PhonemeKeys_Into_CompatSidecar_Without_Mutating_Original()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-piper-compat-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var origPath = Path.Combine(tempDir, "ar_JO-kareem-medium.onnx.json");
            const string originalJson = """
            {
              "audio": { "sample_rate": 22050 },
              "phoneme_id_map": {
                "a": [14],
                "x": [36],
                "X": [156],
                "aɪ": [161],
                "aʊ": [162]
              }
            }
            """;
            File.WriteAllText(origPath, originalJson);

            var compatPath = PiperTtsProvider.EnsureCompatibleConfigPath(origPath);
            Assert.NotEqual(origPath, compatPath);
            Assert.EndsWith(".compat.json", compatPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(compatPath));

            // Original SHA-256 verified file stays untouched
            Assert.Contains("aɪ", File.ReadAllText(origPath));

            // Compat sidecar strips multi-codepoint keys while preserving single-codepoint keys (including case-sensitive x/X)
            var compatText = File.ReadAllText(compatPath);
            Assert.DoesNotContain("aɪ", compatText);
            Assert.DoesNotContain("aʊ", compatText);
            Assert.Contains("\"a\"", compatText);
            Assert.Contains("\"x\"", compatText);
            Assert.Contains("\"X\"", compatText);
            Assert.Equal(22050, PiperTtsProvider.ReadSampleRateFromConfig(compatPath));

            // Kokoro pinned SHA-256 runtime + model pack specs exist for 1-click install
            Assert.Contains("v1.13.8", VoiceModelCatalog.KokoroWindowsRuntimeArtifact.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(64, VoiceModelCatalog.KokoroWindowsRuntimeArtifact.ExpectedSha256.Length);
            Assert.Equal(64, VoiceModelCatalog.KokoroEnglishModelArtifact.ExpectedSha256.Length);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void KokoroTtsProvider_Rejects_And_Cleans_Incompatible_V2_Runtime_In_Favor_Of_V1_13_8()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dp-kokoro-v2guard-{Guid.NewGuid():N}");
        try
        {
            var v2Dir = Path.Combine(tempRoot, "tts", "kokoro", "runtime", "sherpa-onnx-v2.0.4-win-x64-shared", "bin");
            var modelDir = Path.Combine(tempRoot, "tts", "kokoro", "model", "kokoro-int8-en-v0_19");
            Directory.CreateDirectory(v2Dir);
            Directory.CreateDirectory(modelDir);
            File.WriteAllText(Path.Combine(v2Dir, "sherpa-onnx-offline-tts.exe"), "v2-stub");
            File.WriteAllText(Path.Combine(modelDir, "model.int8.onnx"), "stub");
            File.WriteAllText(Path.Combine(modelDir, "voices.bin"), "stub");
            File.WriteAllText(Path.Combine(modelDir, "tokens.txt"), "stub");

            var kokoro = new KokoroTtsProvider(tempRoot);
            Assert.False(kokoro.IsAvailableForVoice("af_sarah"));
            Assert.DoesNotContain("sherpa-onnx-v2.", kokoro.RuntimeExePath, StringComparison.OrdinalIgnoreCase);

            var v1Dir = Path.Combine(tempRoot, "tts", "kokoro", "runtime", "sherpa-onnx-v1.13.8-win-x64-shared-MT-MinSizeRel", "bin");
            Directory.CreateDirectory(v1Dir);
            File.WriteAllText(Path.Combine(v1Dir, "sherpa-onnx-offline-tts.exe"), "v1-stub");

            Assert.Contains("v1.13.8", kokoro.RuntimeExePath, StringComparison.OrdinalIgnoreCase);
            Assert.True(kokoro.IsAvailableForVoice("af_sarah"));

            KokoroTtsProvider.CleanIncompatibleV2Runtimes(tempRoot);
            Assert.False(Directory.Exists(Path.Combine(tempRoot, "tts", "kokoro", "runtime", "sherpa-onnx-v2.0.4-win-x64-shared")));
            Assert.True(File.Exists(Path.Combine(v1Dir, "sherpa-onnx-offline-tts.exe")));
            Assert.True(kokoro.IsAvailableForVoice("af_sarah"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task VoiceOutputCoordinator_Emits_SentenceSpoken_For_Selected_Engine_And_RuntimeFallback()
    {
        var kokoroOk = new FakeTtsProvider("kokoro", isOnline: false, availableVoices: ["af_sarah"]);
        var winOk = new FakeTtsProvider("windows", isOnline: false, availableVoices: ["windows-en-default"]);
        var player = new FakeAudioPlayer();
        var spoken = new List<(string Provider, string Voice, bool FellBack)>();

        using (var coord = new VoiceOutputCoordinator([kokoroOk, winOk], player))
        {
            coord.SentenceSpoken += (p, v, fb) => spoken.Add((p, v, fb));
            var prefs = new UserPreferences
            {
                EnglishTtsProviderId = "kokoro",
                EnglishVoiceId = "af_sarah"
            };
            coord.EnqueueSentence("Knight to f3 looks strong.", prefs, isSensitiveSessionActive: false);
            for (int i = 0; i < 40 && spoken.Count == 0; i++)
                await Task.Delay(25);
        }

        Assert.Single(spoken);
        Assert.Equal(("kokoro", "af_sarah", false), spoken[0]);

        // Runtime failure of primary provider must fall back to offline Windows provider and report fellBack=true
        var kokoroFail = new FailingTtsProvider("kokoro", isOnline: false, availableVoices: ["af_sarah"]);
        var spokenFallback = new List<(string Provider, string Voice, bool FellBack)>();
        using (var coord2 = new VoiceOutputCoordinator([kokoroFail, winOk], new FakeAudioPlayer()))
        {
            coord2.SentenceSpoken += (p, v, fb) => spokenFallback.Add((p, v, fb));
            var prefs = new UserPreferences
            {
                EnglishTtsProviderId = "kokoro",
                EnglishVoiceId = "af_sarah"
            };
            coord2.EnqueueSentence("Fallback check.", prefs, isSensitiveSessionActive: false);
            for (int i = 0; i < 40 && spokenFallback.Count == 0; i++)
                await Task.Delay(25);
        }

        Assert.Single(spokenFallback);
        Assert.Equal(("windows", "windows-en-default", true), spokenFallback[0]);
    }

    private sealed class FailingTtsProvider(string id, bool isOnline, string[] availableVoices) : IVoiceOutputProvider
    {
        public string ProviderId => id;
        public bool IsOnline => isOnline;
        public bool IsAvailableForVoice(string voiceId) => availableVoices.Contains(voiceId, StringComparer.OrdinalIgnoreCase);
        public Task<TtsAudioPayload?> SynthesizeAsync(string text, string voiceId, double speechRate = 1.0, CancellationToken ct = default)
            => Task.FromResult<TtsAudioPayload?>(null);
    }

    private sealed class FakeTtsProvider(string id, bool isOnline, string[] availableVoices) : IVoiceOutputProvider
    {
        public int CallCount { get; private set; }
        public string ProviderId => id;
        public bool IsOnline => isOnline;
        public bool IsAvailableForVoice(string voiceId) => availableVoices.Contains(voiceId, StringComparer.OrdinalIgnoreCase);

        public Task<TtsAudioPayload?> SynthesizeAsync(string text, string voiceId, double speechRate = 1.0, CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult<TtsAudioPayload?>(new TtsAudioPayload([1, 2, 3, 4], "pcm16", 24000, 1, 16));
        }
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
}
