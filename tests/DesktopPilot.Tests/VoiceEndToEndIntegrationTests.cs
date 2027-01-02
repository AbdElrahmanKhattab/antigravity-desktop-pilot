using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DesktopPilot.Core.Audit;
using DesktopPilot.Core.Commands;
using DesktopPilot.Core.Mcp;
using DesktopPilot.Core.Memory;
using DesktopPilot.Core.Privacy;
using DesktopPilot.Core.Safety;
using DesktopPilot.Core.Settings;
using DesktopPilot.Core.Voice;
using Xunit;

namespace DesktopPilot.Tests;

/// <summary>
/// Full cross-phase integration tests verifying Phase 1 (Catalog, Downloader, STT),
/// Phase 2 (TTS Companion, Streaming, Echo Guard, Live Steering, Detour Stack, Sensitive Guard),
/// and Phase 3 (3-Step Installer settings bridge, SettingsWindow/Slash commands, VoicePreviewService) working together.
/// </summary>
public sealed class VoiceEndToEndIntegrationTests
{
    [Fact]
    public void Phase3_InstallerSettingsJson_RoundTrips_Cleanly_Through_UserPreferencesStore_And_VoiceOutputCoordinator()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-e2e-inst-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var settingsPath = Path.Combine(tempDir, "settings.json");

            // Pre-existing user setting that Installer must preserve
            File.WriteAllText(settingsPath, "{\"SelectedModel\":\"gemini-4-neon-medium\",\"OrbLeft\":420}");

            // Simulate Phase 3 Setup Wizard writing Step 2 (TTS) + Step 3 (STT) preferences
            var store = new UserPreferencesStore(settingsPath);
            store.MergePreferences(root =>
            {
                root["EnableAutoUpdateCheck"] = true;
                root["SelectedSttModelId"] = "large-v3-turbo-q5_0";
                root["SttLanguageMode"] = "en";
                root["TtsActivationMode"] = "voice_only";
                root["EnglishTtsProviderId"] = "piper";
                root["EnglishVoiceId"] = "en_US-lessac-medium";
                root["TtsSpeechRate"] = 1.15;
                root["TtsReplyLanguage"] = "en";
                root["TtsStyle"] = "concise";
            });

            var loaded = store.Load();
            Assert.Equal("gemini-4-neon-medium", loaded.SelectedModel);
            Assert.Equal(420, loaded.OrbLeft);
            Assert.Equal("large-v3-turbo-q5_0", loaded.SelectedSttModelId);
            Assert.Equal("en", loaded.SttLanguageMode);
            Assert.Equal("voice_only", loaded.TtsActivationMode);
            Assert.Equal("piper", loaded.EnglishTtsProviderId);
            Assert.Equal("en_US-lessac-medium", loaded.EnglishVoiceId);
            Assert.Equal(1.15, loaded.TtsSpeechRate);

            var edge = new StubTtsProvider("edge", true, ["en-US-AndrewMultilingualNeural", "en-US-ChristopherNeural"]);
            var piper = new StubTtsProvider("piper", false, ["en_US-lessac-medium"]);
            using var coord = new VoiceOutputCoordinator([edge, piper], new StubPlayer());

            var en = coord.ResolveTarget(loaded, isSensitiveSessionActive: false);
            Assert.Equal("piper", en!.ProviderId);
            Assert.Equal("en_US-lessac-medium", en.VoiceId);

            // Sensitive Session keeps offline Piper working and blocks online Edge when Edge is selected
            var enSens = coord.ResolveTarget(loaded, isSensitiveSessionActive: true);
            Assert.NotNull(enSens);
            Assert.Equal("piper", enSens!.ProviderId);
            var edgeSens = coord.ResolveTarget(loaded with { EnglishTtsProviderId = "edge", EnglishVoiceId = "en-US-ChristopherNeural" }, isSensitiveSessionActive: true);
            Assert.Equal("piper", edgeSens!.ProviderId);
            Assert.True(edgeSens.FellBackOffline);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Phase3_VoicePreviewService_Plays_Live_Then_Upstream_Sample_Then_Pinned_Pack_Strictly_In_Ram()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"dp-e2e-prev-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempDir);
            var fakeMp3 = new byte[512];
            Random.Shared.NextBytes(fakeMp3);

            // Build a mock voice-previews-v1.zip for Piper pack fallback test
            var packPath = Path.Combine(tempDir, "voice-previews-v1.zip");
            using (var zip = ZipFile.Open(packPath, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("piper_en_US-amy-medium.mp3");
                using var es = entry.Open();
                es.Write(fakeMp3, 0, fakeMp3.Length);
            }

            var handler = new FakeHttpHandler(req =>
            {
                if (req.RequestUri!.AbsoluteUri.Contains("en_US/lessac/medium/samples/speaker_0.mp3", StringComparison.Ordinal))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(fakeMp3) });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var http = new HttpClient(handler);
            using var preview = new VoicePreviewService(http, tempDir, appBaseDir: tempDir, resourceAssembly: typeof(VoiceEndToEndIntegrationTests).Assembly);
            using var player = new StubPlayer();

            // 1. Live RAM synthesis (Edge Neural) when preferLiveSynthesis=true
            var rLive = await preview.PreviewVoiceAsync(
                "edge", "en-US-ChristopherNeural", 1.0, player,
                liveSynthesizeAndPlay: (_, _, _, _, _) => Task.FromResult(true),
                preferLiveSynthesis: true);
            Assert.True(rLive.Played);
            Assert.Equal("live_ram", rLive.Source);

            // 2. Uninstalled Piper voice -> fetches upstream HuggingFace sample MP3 strictly in RAM
            var rUp = await preview.PreviewVoiceAsync(
                "piper", "en_US-lessac-medium", 1.0, player,
                liveSynthesizeAndPlay: (_, _, _, _, _) => Task.FromResult(false),
                previewPackZipPath: packPath,
                preferLiveSynthesis: true);
            Assert.True(rUp.Played);
            Assert.Equal("upstream_sample_ram", rUp.Source);
            Assert.Equal(1, player.PlayCount);

            // 3. Uninstalled Piper voice whose upstream 404s -> falls back to voice-previews-v1.zip strictly in RAM
            var rPack = await preview.PreviewVoiceAsync(
                "piper", "en_US-amy-medium", 1.0, player,
                liveSynthesizeAndPlay: (_, _, _, _, _) => Task.FromResult(false),
                previewPackZipPath: packPath,
                preferLiveSynthesis: true);
            Assert.True(rPack.Played);
            Assert.Equal("preview_pack_ram", rPack.Source);
            Assert.Equal(2, player.PlayCount);

            // Verify ZERO .mp3 or .wav audio files were ever created on disk
            Assert.Empty(Directory.GetFiles(tempDir, "*.mp3", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(tempDir, "*.wav", SearchOption.AllDirectories));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task Full_Phase1_2_3_Pipeline_Download_SttPrompt_TtsStream_EchoGuard_LiveSteering_And_DetourStack()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"dp-e2e-all-{Guid.NewGuid():N}");
        try
        {
            var modelsRoot = Path.Combine(tempRoot, "models");
            var memoryDir = Path.Combine(tempRoot, "memory");
            var auditDir = Path.Combine(tempRoot, "logs");

            // PHASE 1: Download & SHA-256 verify STT model into persistent models\stt\
            byte[] modelBytes = Encoding.UTF8.GetBytes("mock-whisper-large-v3-turbo-q5_0-binary");
            string modelSha = Convert.ToHexStringLower(SHA256.HashData(modelBytes));
            using var http = new HttpClient(new FakeHttpHandler(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(modelBytes) })));
            using var downloader = new ModelDownloadService(http);

            var destStt = VoiceModelCatalog.GetSttModelPath("large-v3-turbo-q5_0", modelsRoot);
            var dlRes = await downloader.DownloadAndVerifyAsync(
                new ModelArtifactSpec("turbo", "ggml-large-v3-turbo-q5_0.bin", "https://example.test/turbo.bin", modelSha, modelBytes.Length, "stt"),
                destStt);
            Assert.True(dlRes.Succeeded);
            var (resolvedPath, resolvedTier) = VoiceModelCatalog.ResolveBestAvailableSttModel("large-v3-turbo-q5_0", modelsRoot, tempRoot);
            Assert.Equal(destStt, resolvedPath);
            Assert.Equal("large-v3-turbo-q5_0", resolvedTier!.Id);

            // Dynamic AppMemoryStore names flow into mixed STT prompt (and are stripped during Sensitive Session)
            var memStore = new AppMemoryStore(memoryDir);
            memStore.SaveSection("blender", new AppMemorySection("UI Map", MemoryProvenance.VerifiedPc, "4.3", "2027-01-02", null, "Canvas app", AppMemoryCategory.UiMap));
            var (_, mixedPrompt) = WhisperNetVoiceProvider.BuildModeConfiguration("mixed", knownAppNames: memStore.ListApps(), isSensitiveSessionActive: false);
            Assert.Contains("blender", mixedPrompt!);
            var (_, sensPrompt) = WhisperNetVoiceProvider.BuildModeConfiguration("mixed", knownAppNames: memStore.ListApps(), isSensitiveSessionActive: true);
            Assert.DoesNotContain("blender", sensPrompt!);

            // PHASE 2: Sentence streaming + Echo Guard + VoiceAddressGate + McpBridgeServer Live Steering + Detour Stack
            var streamBuf = new SentenceStreamBuffer();
            var s1 = streamBuf.Append("بدأت شغل في Blender. ");
            Assert.Single(s1);
            Assert.Equal("ar", SpeechTextSanitizer.DetectPrimaryLanguage(s1[0]));

            var handsFree = new HandsFreeVoiceEngine();
            handsFree.StartListening();
            var now = DateTimeOffset.UtcNow;
            handsFree.SetPilotSpeaking(true, now);
            Assert.True(handsFree.IsPilotSpeaking);
            handsFree.SetPilotSpeaking(false, now.AddMilliseconds(500));
            Assert.False(handsFree.IsPilotSpeaking);

            // Friend chatter ignored; mid-task detour detected & injected via McpBridgeServer
            Assert.Equal(VoiceDirectiveKind.Ignore,
                VoiceAddressGate.Classify("تعالى نشرب شاي يا عم", isTaskActive: true, inFollowUpWindow: false, hasPendingResume: false).Kind);

            var detourDecision = VoiceAddressGate.Classify(
                "يا بايلوت شوف الإيميل الأول وبعد كده ارجع للـ Blender",
                isTaskActive: true,
                inFollowUpWindow: false,
                hasPendingResume: false);
            Assert.Equal(VoiceDirectiveKind.DetourAndResume, detourDecision.Kind);

            var detourStack = new TaskDetourStack();
            var cp = new TaskCheckpoint("Model a chair in Blender", "blender", 7777, now);
            detourStack.Push(cp);

            await using var bridge = new McpBridgeServer(new OkBackend(), new SafetyPolicy(), new AuditLogger(auditDir), memStore);
            bridge.EnqueueLiveSteering(TaskDetourStack.BuildDetourInjectionText(detourDecision.CleanedText, cp));

            var toolResp = await bridge.ProcessJsonRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 10,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "look",
                    ["arguments"] = new JsonObject { ["window"] = 7777, ["show"] = "elements" }
                }
            }, CancellationToken.None);

            var respText = toolResp!["result"]!["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("[LIVE_USER_STEERING", respText);
            Assert.Contains("[PRIORITY_DETOUR_AND_RESUME]", respText);
            Assert.Contains("blender", respText);

            // PHASE 3: Slash commands & cleanup
            Assert.Equal(SlashCommandKind.OpenSettings, SlashCommandRouter.TryParse("/settings"));
            Assert.Equal(SlashCommandKind.OpenSettings, SlashCommandRouter.TryParse("/voice"));
            Assert.Equal(SlashCommandKind.CycleTtsMode, SlashCommandRouter.TryParse("/tts"));
            Assert.Equal(SlashCommandKind.CycleTtsMode, SlashCommandRouter.TryParse("/mute"));

            long freed = ModelDownloadService.DeleteModelFile(destStt);
            Assert.Equal(modelBytes.Length, freed);
            Assert.Equal(0, ModelDownloadService.GetInstalledModelsDiskUsageBytes(modelsRoot));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task BundledOfflineVoicePreviews_Exist_For_Every_Catalog_Voice_And_Play_Offline_In_Ram()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var previewsDir = Path.Combine(repoRoot, "assets", "voice-previews");
        Assert.True(Directory.Exists(previewsDir), $"Missing bundled previews directory: {previewsDir}");

        // Throw if ANY network call is attempted — bundled previews MUST be 100% offline!
        using var offlineHttp = new HttpClient(new FakeHttpHandler(_ => throw new InvalidOperationException("Network must not be used for bundled voice previews.")));
        using var preview = new VoicePreviewService(
            offlineHttp,
            modelsRoot: repoRoot,
            appBaseDir: repoRoot,
            resourceAssembly: typeof(VoiceEndToEndIntegrationTests).Assembly);
        using var player = new StubPlayer();

        long totalBytes = 0;
        foreach (var v in VoiceModelCatalog.TtsVoices)
        {
            var clipPath = Path.Combine(previewsDir, VoiceModelCatalog.GetPreviewClipFileName(v.ProviderId, v.VoiceId));
            Assert.True(File.Exists(clipPath), $"Missing bundled preview clip for {v.ProviderId}/{v.VoiceId}: {clipPath}");
            var len = new FileInfo(clipPath).Length;
            Assert.InRange(len, 8_000, 200_000);
            totalBytes += len;

            var res = await preview.PreviewVoiceAsync(v.ProviderId, v.VoiceId, 1.0, player);
            Assert.True(res.Played, $"Failed to play bundled offline clip for {v.ProviderId}/{v.VoiceId}: {res.Message}");
            Assert.Equal("bundled_local_ram", res.Source);
        }

        Assert.Equal(VoiceModelCatalog.TtsVoices.Count, player.PlayCount);
        Assert.True(totalBytes < 1_500_000, $"Total bundled previews too large ({totalBytes} bytes)");
    }

    [Fact]
    public void InstallerProject_Embeds_VoicePreviews_Never_References_WhisperVulkan_And_RamPlayer_Has_Full_MfVtable()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var installerCsproj = Path.Combine(repoRoot, "src", "DesktopPilot.Installer", "DesktopPilot.Installer.csproj");
        Assert.True(File.Exists(installerCsproj));
        var xml = File.ReadAllText(installerCsproj);
        Assert.DoesNotContain("DesktopPilot.Core.csproj", xml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Whisper.net", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("VoiceModelCatalog.cs", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ModelDownloadService.cs", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("assets\\voice-previews\\*.mp3", xml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DesktopPilot.VoicePreviews.", xml, StringComparison.OrdinalIgnoreCase);

        var appCsproj = Path.Combine(repoRoot, "src", "DesktopPilot.App", "DesktopPilot.App.csproj");
        var appXml = File.ReadAllText(appCsproj);
        Assert.Contains("assets\\voice-previews\\*.mp3", appXml, StringComparison.OrdinalIgnoreCase);

        // Regression guard: IMFAttributes MUST declare all 30 methods (including SetString..CopyAllItems) before IMFSample.ConvertToContiguousBuffer
        var ramPlayerSrc = File.ReadAllText(Path.Combine(repoRoot, "src", "DesktopPilot.App", "Native", "Win32RamAudioPlayer.cs"));
        Assert.Contains("int SetString(", ramPlayerSrc, StringComparison.Ordinal);
        Assert.Contains("int CopyAllItems(", ramPlayerSrc, StringComparison.Ordinal);
        Assert.Contains("new int CopyAllItems(", ramPlayerSrc, StringComparison.Ordinal);
    }

    private sealed class StubTtsProvider(string id, bool isOnline, string[] voices) : IVoiceOutputProvider
    {
        public string ProviderId => id;
        public bool IsOnline => isOnline;
        public bool IsAvailableForVoice(string voiceId) => voices.Contains(voiceId, StringComparer.OrdinalIgnoreCase);
        public Task<TtsAudioPayload?> SynthesizeAsync(string text, string voiceId, double speechRate = 1.0, CancellationToken ct = default) =>
            Task.FromResult<TtsAudioPayload?>(new TtsAudioPayload([1, 2, 3, 4], "pcm16", 24000, 1, 16));
    }

    private sealed class StubPlayer : IAudioPlayer
    {
        public int PlayCount { get; private set; }
        public bool IsPlaying => false;
        public Task PlayAsync(TtsAudioPayload payload, CancellationToken ct = default) { PlayCount++; return Task.CompletedTask; }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => fn(request);
    }

    private sealed class OkBackend : IMcpBackend
    {
        public Task<JsonObject> ForwardRequestAsync(string method, JsonNode? @params, JsonNode? clientIdNode, CancellationToken ct = default) =>
            Task.FromResult(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = clientIdNode?.DeepClone(),
                ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "uia ok" })
                }
            });
    }
}
